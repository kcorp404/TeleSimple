//! TeleSimple WhatsApp bridge.
//!
//! A small process wrapping `whatsapp-rust`. TeleSimple talks to it with JSON lines:
//! commands on stdin (`{"id":1,"cmd":"send_text",...}`), events and responses on stdout.
//! Logs go to stderr. Message bodies are only ever written to stdout (to TeleSimple),
//! never to logs.

use std::str::FromStr;
use std::sync::Arc;

use base64::Engine;
use base64::engine::general_purpose::STANDARD as B64;
use serde_json::{Value, json};
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::sync::{OnceCell, mpsc};
use waproto::buffa::Message as _;
use wacore::download::Downloadable;
use whatsapp_rust::pair_code::PairCodeOptions;
use whatsapp_rust::prelude::*;
use whatsapp_rust::send::RevokeType;
use whatsapp_rust::upload::UploadOptions;
use wacore::download::MediaType;

type Out = mpsc::UnboundedSender<String>;

fn emit(out: &Out, value: Value) {
    let _ = out.send(value.to_string());
}

fn jid_str(j: &Jid) -> String {
    j.to_non_ad_string()
}

fn parse_jid(s: &str) -> anyhow::Result<Jid> {
    Jid::from_str(s).map_err(|e| anyhow::anyhow!("invalid jid {s}: {e:?}"))
}

/// Normalises one WhatsApp message into TeleSimple's JSON shape.
fn message_json(chat: &str, id: &str, sender: &str, from_me: bool, ts: i64, push_name: &str, msg: &wa::Message) -> Option<Value> {
    let m = msg.get_base_message();
    let mut v = json!({
        "chat": chat, "id": id, "sender": sender, "from_me": from_me, "ts": ts, "push_name": push_name,
    });
    let o = v.as_object_mut().unwrap();

    // Protocol messages: revoke / edit
    if let Some(p) = m.protocol_message.as_option() {
        let target = p.key.as_option().and_then(|k| k.id.clone()).unwrap_or_default();
        let kind = p.r#type.map(|t| t as i32).unwrap_or(-1);
        if kind == 0 {
            o.insert("kind".into(), json!("revoke"));
            o.insert("target".into(), json!(target));
            return Some(v);
        }
        if let Some(edited) = p.edited_message.as_option() {
            o.insert("kind".into(), json!("edit"));
            o.insert("target".into(), json!(target));
            o.insert("text".into(), json!(edited.text_content().or(edited.get_caption()).unwrap_or_default()));
            return Some(v);
        }
        return None;
    }
    if let Some(r) = m.reaction_message.as_option() {
        let target = r.key.as_option().and_then(|k| k.id.clone()).unwrap_or_default();
        o.insert("kind".into(), json!("reaction"));
        o.insert("target".into(), json!(target));
        o.insert("emoji".into(), json!(r.text.clone().unwrap_or_default()));
        return Some(v);
    }

    let mut context: Option<&wa::ContextInfo> = None;
    if let Some(t) = m.conversation.as_deref() {
        o.insert("kind".into(), json!("text"));
        o.insert("text".into(), json!(t));
    } else if let Some(t) = m.extended_text_message.as_option() {
        o.insert("kind".into(), json!("text"));
        o.insert("text".into(), json!(t.text.clone().unwrap_or_default()));
        if let Some(url) = t.matched_text.clone() { o.insert("link".into(), json!(url)); }
        if let Some(title) = t.title.clone() { o.insert("link_title".into(), json!(title)); }
        if let Some(d) = t.description.clone() { o.insert("link_desc".into(), json!(d)); }
        context = t.context_info.as_option();
    } else if let Some(i) = m.image_message.as_option() {
        o.insert("kind".into(), json!("image"));
        o.insert("caption".into(), json!(i.caption.clone().unwrap_or_default()));
        o.insert("mime".into(), json!(i.mimetype.clone().unwrap_or_default()));
        o.insert("size".into(), json!(i.file_length.unwrap_or(0)));
        o.insert("width".into(), json!(i.width.unwrap_or(0)));
        o.insert("height".into(), json!(i.height.unwrap_or(0)));
        if let Some(t) = &i.jpeg_thumbnail { o.insert("thumb".into(), json!(B64.encode(t))); }
        context = i.context_info.as_option();
    } else if let Some(i) = m.video_message.as_option() {
        let gif = i.gif_playback.unwrap_or(false);
        o.insert("kind".into(), json!(if gif { "gif" } else { "video" }));
        o.insert("caption".into(), json!(i.caption.clone().unwrap_or_default()));
        o.insert("mime".into(), json!(i.mimetype.clone().unwrap_or_default()));
        o.insert("size".into(), json!(i.file_length.unwrap_or(0)));
        o.insert("width".into(), json!(i.width.unwrap_or(0)));
        o.insert("height".into(), json!(i.height.unwrap_or(0)));
        o.insert("seconds".into(), json!(i.seconds.unwrap_or(0)));
        if let Some(t) = &i.jpeg_thumbnail { o.insert("thumb".into(), json!(B64.encode(t))); }
        context = i.context_info.as_option();
    } else if let Some(a) = m.audio_message.as_option() {
        o.insert("kind".into(), json!(if a.ptt.unwrap_or(false) { "voice" } else { "audio" }));
        o.insert("mime".into(), json!(a.mimetype.clone().unwrap_or_default()));
        o.insert("size".into(), json!(a.file_length.unwrap_or(0)));
        o.insert("seconds".into(), json!(a.seconds.unwrap_or(0)));
        if let Some(w) = &a.waveform { o.insert("waveform".into(), json!(B64.encode(w))); }
        context = a.context_info.as_option();
    } else if let Some(d) = m.document_message.as_option() {
        o.insert("kind".into(), json!("document"));
        o.insert("file_name".into(), json!(d.file_name.clone().or(d.title.clone()).unwrap_or_else(|| "File".into())));
        o.insert("caption".into(), json!(d.caption.clone().unwrap_or_default()));
        o.insert("mime".into(), json!(d.mimetype.clone().unwrap_or_default()));
        o.insert("size".into(), json!(d.file_length.unwrap_or(0)));
        if let Some(t) = &d.jpeg_thumbnail { o.insert("thumb".into(), json!(B64.encode(t))); }
        context = d.context_info.as_option();
    } else if let Some(s) = m.sticker_message.as_option() {
        o.insert("kind".into(), json!("sticker"));
        o.insert("mime".into(), json!(s.mimetype.clone().unwrap_or_default()));
        o.insert("size".into(), json!(s.file_length.unwrap_or(0)));
        o.insert("width".into(), json!(s.width.unwrap_or(0)));
        o.insert("height".into(), json!(s.height.unwrap_or(0)));
        context = s.context_info.as_option();
    } else if let Some(l) = m.location_message.as_option() {
        o.insert("kind".into(), json!("location"));
        o.insert("lat".into(), json!(l.degrees_latitude.unwrap_or(0.0)));
        o.insert("lon".into(), json!(l.degrees_longitude.unwrap_or(0.0)));
        o.insert("text".into(), json!(l.name.clone().or(l.address.clone()).unwrap_or_default()));
    } else if let Some(c) = m.contact_message.as_option() {
        o.insert("kind".into(), json!("contact"));
        o.insert("text".into(), json!(c.display_name.clone().unwrap_or_default()));
        o.insert("vcard".into(), json!(c.vcard.clone().unwrap_or_default()));
    } else if m.poll_creation_message.is_set() || m.poll_creation_message_v3.is_set() {
        let p = m.poll_creation_message.as_option().or(m.poll_creation_message_v3.as_option());
        o.insert("kind".into(), json!("poll"));
        o.insert("text".into(), json!(p.and_then(|p| p.name.clone()).unwrap_or_default()));
    } else {
        // Receipts of protocol housekeeping (sender key distribution etc.) carry no visible content.
        if m.sender_key_distribution_message.is_set() || m.message_context_info.is_set() && m.compute_size(&mut Default::default()) < 64 {
            return None;
        }
        o.insert("kind".into(), json!("unsupported"));
    }

    if matches!(o.get("kind").and_then(|k| k.as_str()), Some("image" | "video" | "gif" | "audio" | "voice" | "document" | "sticker")) {
        o.insert("blob".into(), json!(B64.encode(m.encode_to_vec())));
    }
    if let Some(ctx) = context {
        if let Some(stanza) = ctx.stanza_id.clone() {
            o.insert("reply_to".into(), json!(stanza));
            if let Some(p) = ctx.participant.clone() { o.insert("reply_sender".into(), json!(p)); }
            if let Some(q) = ctx.quoted_message.as_option() {
                o.insert("reply_text".into(), json!(q.text_content().or(q.get_caption()).unwrap_or("")));
            }
        }
        if ctx.is_forwarded.unwrap_or(false) { o.insert("forwarded".into(), json!(true)); }
    }
    Some(v)
}

fn group_json(g: &whatsapp_rust::GroupMetadata) -> Value {
    let participants: Vec<Value> = g.participants.iter().map(|p| json!({
        "jid": jid_str(&p.jid),
        "pn": p.phone_number.as_ref().map(jid_str),
        "admin": p.is_admin(),
    })).collect();
    json!({
        "jid": jid_str(&g.id),
        "subject": g.subject,
        "description": g.description.clone().unwrap_or_default(),
        "participants": participants,
    })
}

fn emit_history(out: &Out, hs: &wa::HistorySync) {
    let mut names = Vec::new();
    for p in &hs.pushnames {
        if let (Some(id), Some(name)) = (&p.id, &p.pushname) {
            names.push(json!({"jid": id, "name": name}));
        }
    }
    if !names.is_empty() {
        emit(out, json!({"t": "pushnames", "names": names}));
    }
    for c in &hs.conversations {
        let mut messages = Vec::new();
        for hm in &c.messages {
            let Some(w) = hm.message.as_option() else { continue };
            let Some(key) = w.key.as_option() else { continue };
            let Some(body) = w.message.as_option() else { continue };
            let from_me = key.from_me.unwrap_or(false);
            let sender = w.participant.clone().or(key.participant.clone()).unwrap_or_else(|| if from_me { String::new() } else { c.id.clone() });
            if let Some(m) = message_json(&c.id, key.id.as_deref().unwrap_or(""), &sender, from_me,
                w.message_timestamp.unwrap_or(0) as i64, w.push_name.as_deref().unwrap_or(""), body) {
                messages.push(m);
            }
        }
        emit(out, json!({
            "t": "chat",
            "jid": c.id,
            "name": c.name.clone().or(c.display_name.clone()).unwrap_or_default(),
            "ts": c.conversation_timestamp.or(c.last_msg_timestamp).unwrap_or(0),
            "unread": c.unread_count.unwrap_or(0),
            "marked_unread": c.marked_as_unread.unwrap_or(false),
            "pinned": c.pinned.unwrap_or(0),
            "mute_end": c.mute_end_time.unwrap_or(0),
            "archived": c.archived.unwrap_or(false),
            "read_only": c.read_only.unwrap_or(false),
            "description": c.description.clone().unwrap_or_default(),
            "messages": messages,
        }));
    }
}

async fn handle_event(event: Arc<Event>, client: Arc<Client>, out: Out, connected: Arc<OnceCell<()>>) {
    match &*event {
        Event::PairingQrCode(q) => emit(&out, json!({"t": "qr", "code": q.code, "timeout": q.timeout.as_secs()})),
        Event::PairingCode(p) => emit(&out, json!({"t": "pair_code", "code": p.code, "timeout": p.timeout.as_secs()})),
        Event::PairingCodeError(e) => emit(&out, json!({"t": "pair_error", "error": format!("{e:?}")})),
        Event::PairError(e) => emit(&out, json!({"t": "pair_error", "error": format!("{e:?}")})),
        Event::PairSuccess(_) => emit(&out, json!({"t": "paired"})),
        Event::Connected(_) => {
            let _ = connected.set(());
            let me = client.pn().map(|j| jid_str(&j)).unwrap_or_default();
            let name = client.push_name();
            emit(&out, json!({"t": "connected", "me": me, "name": name}));
        }
        Event::Disconnected(_) => emit(&out, json!({"t": "disconnected"})),
        Event::LoggedOut(_) => emit(&out, json!({"t": "logged_out"})),
        Event::StreamReplaced(_) => emit(&out, json!({"t": "error", "error": "Another WhatsApp Web session replaced this one."})),
        Event::TemporaryBan(b) => emit(&out, json!({"t": "error", "error": format!("Temporarily banned by WhatsApp: {b:?}")})),
        Event::ClientOutdated(_) => emit(&out, json!({"t": "error", "error": "WhatsApp reports this client version is outdated."})),
        Event::Messages(batch) => {
            for m in batch.messages.iter() {
                let info = &m.info;
                let chat = jid_str(&info.source.chat);
                let sender = jid_str(&info.source.sender);
                if let Some(v) = message_json(&chat, info.id.as_str(), &sender, info.source.is_from_me,
                    info.timestamp.timestamp(), info.push_name.as_str(), &m.message) {
                    let mut v = v;
                    v.as_object_mut().unwrap().insert("t".into(), json!("msg"));
                    emit(&out, v);
                }
            }
        }
        Event::Receipt(r) => {
            let kind = format!("{:?}", r.r#type).to_lowercase();
            let ids: Vec<&str> = r.message_ids.iter().map(|i| i.as_str()).collect();
            emit(&out, json!({"t": "receipt", "chat": jid_str(&r.source.chat), "sender": jid_str(&r.source.sender),
                "from_me": r.source.is_from_me, "ids": ids, "type": kind}));
        }
        Event::ChatPresence(p) => emit(&out, json!({"t": "typing", "chat": jid_str(&p.source.chat), "sender": jid_str(&p.source.sender),
            "state": format!("{:?}", p.state).to_lowercase()})),
        Event::Presence(p) => emit(&out, json!({"t": "presence", "jid": jid_str(&p.from),
            "status": if p.unavailable { "unavailable" } else { "available" }, "last_seen": p.last_seen.map(|d| d.timestamp())})),
        Event::PushNameUpdate(p) => emit(&out, json!({"t": "pushnames", "names": [{"jid": jid_str(&p.jid), "name": p.new_push_name}]})),
        Event::SelfPushNameUpdated(p) => emit(&out, json!({"t": "self_name", "name": p.new_name})),
        Event::PinUpdate(p) => emit(&out, json!({"t": "pin", "jid": jid_str(&p.jid), "pinned": p.action.pinned.unwrap_or(false)})),
        Event::MuteUpdate(p) => emit(&out, json!({"t": "mute", "jid": jid_str(&p.jid), "muted": p.action.muted.unwrap_or(false),
            "until": p.action.mute_end_timestamp.unwrap_or(0)})),
        Event::ArchiveUpdate(p) => emit(&out, json!({"t": "archive", "jid": jid_str(&p.jid), "archived": p.action.archived.unwrap_or(false)})),
        Event::MarkChatAsReadUpdate(p) => emit(&out, json!({"t": "chat_read", "jid": jid_str(&p.jid), "read": p.action.read.unwrap_or(true)})),
        Event::DeleteChatUpdate(p) => emit(&out, json!({"t": "chat_deleted", "jid": jid_str(&p.jid)})),
        Event::ClearChatUpdate(p) => emit(&out, json!({"t": "chat_cleared", "jid": jid_str(&p.jid)})),
        Event::GroupUpdate(g) => emit(&out, json!({"t": "group_changed", "jid": jid_str(&g.group_jid)})),
        Event::HistorySync(lazy) => {
            if let Some(hs) = lazy.get() {
                emit_history(&out, hs);
            } else if let Ok(bytes) = lazy.decompress() {
                if let Ok(hs) = wa::HistorySync::decode_from_slice(&bytes) {
                    emit_history(&out, &hs);
                }
            }
        }
        _ => {}
    }
}

fn s<'a>(v: &'a Value, k: &str) -> &'a str {
    v.get(k).and_then(|x| x.as_str()).unwrap_or("")
}

async fn run_command(client: Arc<Client>, cmd: Value) -> anyhow::Result<Value> {
    let name = s(&cmd, "cmd");
    match name {
        "pair_phone" => {
            let code = client.pair_with_code(PairCodeOptions { phone_number: s(&cmd, "phone").to_string(), ..Default::default() })
                .await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            Ok(json!({"code": code}))
        }
        "send_text" => {
            let chat = parse_jid(s(&cmd, "chat"))?;
            let text = s(&cmd, "text").to_string();
            let reply_id = s(&cmd, "reply_to");
            let msg = if reply_id.is_empty() {
                wa::Message::text(text)
            } else {
                let mut ctx = wa::ContextInfo::default();
                ctx.stanza_id = Some(reply_id.to_string());
                let rs = s(&cmd, "reply_sender");
                if !rs.is_empty() { ctx.participant = Some(rs.to_string()); }
                ctx.quoted_message = MessageField::some(wa::Message::text(s(&cmd, "reply_text").to_string()));
                wa::Message::text_with_context(text, ctx)
            };
            let r = client.send_message(chat, msg).await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            Ok(json!({"message_id": r.message_id}))
        }
        "edit" => {
            let chat = parse_jid(s(&cmd, "chat"))?;
            let id = client.edit_message(chat, s(&cmd, "target").to_string(), wa::Message::text(s(&cmd, "text").to_string()))
                .await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            Ok(json!({"message_id": id}))
        }
        "revoke" => {
            let chat = parse_jid(s(&cmd, "chat"))?;
            client.revoke_message(chat, s(&cmd, "target").to_string(), RevokeType::Sender).await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            Ok(json!({}))
        }
        "react" => {
            let chat_s = s(&cmd, "chat").to_string();
            let chat = parse_jid(&chat_s)?;
            let mut key = wa::MessageKey::default();
            key.remote_jid = Some(chat_s.clone());
            key.id = Some(s(&cmd, "target").to_string());
            key.from_me = Some(cmd.get("from_me").and_then(|b| b.as_bool()).unwrap_or(false));
            let p = s(&cmd, "sender");
            if !p.is_empty() && chat_s.ends_with("@g.us") { key.participant = Some(p.to_string()); }
            client.send_reaction(chat, key, s(&cmd, "emoji")).await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            Ok(json!({}))
        }
        "mark_read" => {
            let chat = parse_jid(s(&cmd, "chat"))?;
            let sender = match s(&cmd, "sender") { "" => None, x => Some(parse_jid(x)?) };
            let ids: Vec<String> = cmd.get("ids").and_then(|v| v.as_array()).map(|a| a.iter().filter_map(|x| x.as_str().map(String::from)).collect()).unwrap_or_default();
            let refs: Vec<&str> = ids.iter().map(|x| x.as_str()).collect();
            client.mark_as_read(&chat, sender.as_ref(), &refs).await?;
            Ok(json!({}))
        }
        "typing" => {
            let chat = parse_jid(s(&cmd, "chat"))?;
            if cmd.get("on").and_then(|b| b.as_bool()).unwrap_or(true) {
                client.chatstate().send_composing(&chat).await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            } else {
                client.chatstate().send_paused(&chat).await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            }
            Ok(json!({}))
        }
        "presence" => {
            if cmd.get("available").and_then(|b| b.as_bool()).unwrap_or(true) {
                client.presence().set_available().await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            } else {
                client.presence().set_unavailable().await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            }
            Ok(json!({}))
        }
        "subscribe" => {
            let jid = parse_jid(s(&cmd, "jid"))?;
            client.presence().subscribe(jid).await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            Ok(json!({}))
        }
        "set_name" => {
            client.profile().set_push_name(s(&cmd, "name")).await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            Ok(json!({}))
        }
        "set_about" => {
            client.profile().set_status_text(s(&cmd, "text")).await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            Ok(json!({}))
        }
        "pin" | "unpin" | "mute" | "unmute" | "archive" | "unarchive" => {
            let jid = parse_jid(s(&cmd, "jid"))?;
            let a = client.chat_actions();
            let r = match name {
                "pin" => a.pin_chat(&jid).await,
                "unpin" => a.unpin_chat(&jid).await,
                "mute" => {
                    let until = cmd.get("until_ms").and_then(|x| x.as_i64()).unwrap_or(0);
                    if until > 0 { a.mute_chat_until(&jid, until).await } else { a.mute_chat(&jid).await }
                }
                "unmute" => a.unmute_chat(&jid).await,
                "archive" => a.archive_chat(&jid, None).await,
                _ => a.unarchive_chat(&jid, None).await,
            };
            r.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            Ok(json!({}))
        }
        "download" => {
            let bytes = B64.decode(s(&cmd, "blob"))?;
            let msg = wa::Message::decode_from_slice(&bytes).map_err(|e| anyhow::anyhow!("{e:?}"))?;
            let d: &dyn Downloadable = if let Some(x) = msg.image_message.as_option() { x }
                else if let Some(x) = msg.video_message.as_option() { x }
                else if let Some(x) = msg.audio_message.as_option() { x }
                else if let Some(x) = msg.document_message.as_option() { x }
                else if let Some(x) = msg.sticker_message.as_option() { x }
                else { anyhow::bail!("message has no downloadable media") };
            let data = client.download(d).await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            let path = s(&cmd, "path");
            tokio::fs::write(path, &data).await?;
            Ok(json!({"path": path, "size": data.len()}))
        }
        "send_media" => {
            let chat = parse_jid(s(&cmd, "chat"))?;
            let path = s(&cmd, "path");
            let data = tokio::fs::read(path).await?;
            let kind = s(&cmd, "kind");
            let mime = s(&cmd, "mime").to_string();
            let caption = s(&cmd, "caption").to_string();
            let media_type = match kind { "image" => MediaType::Image, "video" => MediaType::Video, "audio" | "voice" => MediaType::Audio, _ => MediaType::Document };
            let size = data.len() as u64;
            let up = client.upload(data, media_type, UploadOptions::default()).await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            let mut msg = wa::Message::default();
            match kind {
                "image" => {
                    let mut i = wa::message::ImageMessage::default();
                    i.url = Some(up.url); i.direct_path = Some(up.direct_path); i.media_key = Some(up.media_key.to_vec());
                    i.file_enc_sha256 = Some(up.file_enc_sha256.to_vec()); i.file_sha256 = Some(up.file_sha256.to_vec());
                    i.file_length = Some(size); i.mimetype = Some(mime); i.media_key_timestamp = Some(up.media_key_timestamp);
                    if !caption.is_empty() { i.caption = Some(caption); }
                    msg.image_message = MessageField::some(i);
                }
                "video" => {
                    let mut i = wa::message::VideoMessage::default();
                    i.url = Some(up.url); i.direct_path = Some(up.direct_path); i.media_key = Some(up.media_key.to_vec());
                    i.file_enc_sha256 = Some(up.file_enc_sha256.to_vec()); i.file_sha256 = Some(up.file_sha256.to_vec());
                    i.file_length = Some(size); i.mimetype = Some(mime); i.media_key_timestamp = Some(up.media_key_timestamp);
                    if !caption.is_empty() { i.caption = Some(caption); }
                    msg.video_message = MessageField::some(i);
                }
                "audio" | "voice" => {
                    let mut i = wa::message::AudioMessage::default();
                    i.url = Some(up.url); i.direct_path = Some(up.direct_path); i.media_key = Some(up.media_key.to_vec());
                    i.file_enc_sha256 = Some(up.file_enc_sha256.to_vec()); i.file_sha256 = Some(up.file_sha256.to_vec());
                    i.file_length = Some(size); i.mimetype = Some(mime); i.media_key_timestamp = Some(up.media_key_timestamp);
                    i.ptt = Some(kind == "voice");
                    msg.audio_message = MessageField::some(i);
                }
                _ => {
                    let mut i = wa::message::DocumentMessage::default();
                    i.url = Some(up.url); i.direct_path = Some(up.direct_path); i.media_key = Some(up.media_key.to_vec());
                    i.file_enc_sha256 = Some(up.file_enc_sha256.to_vec()); i.file_sha256 = Some(up.file_sha256.to_vec());
                    i.file_length = Some(size); i.mimetype = Some(mime); i.media_key_timestamp = Some(up.media_key_timestamp);
                    let file_name = s(&cmd, "file_name").to_string();
                    i.file_name = Some(file_name.clone()); i.title = Some(file_name);
                    if !caption.is_empty() { i.caption = Some(caption); }
                    msg.document_message = MessageField::some(i);
                }
            }
            let blob = B64.encode(msg.encode_to_vec());
            let r = client.send_message(chat, msg).await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            Ok(json!({"message_id": r.message_id, "blob": blob}))
        }
        "groups" => {
            let map = client.groups().get_participating().await.map_err(|e| anyhow::anyhow!("{e}"))?;
            let list: Vec<Value> = map.values().map(group_json).collect();
            Ok(json!({"groups": list}))
        }
        "group_info" => {
            let jid = parse_jid(s(&cmd, "jid"))?;
            let g = client.groups().get_metadata(&jid).await.map_err(|e| anyhow::anyhow!("{e}"))?;
            Ok(group_json(&g))
        }
        "logout" => {
            let report = client.logout().await;
            Ok(json!({"report": format!("{report:?}")}))
        }
        other => anyhow::bail!("unknown command {other}"),
    }
}

fn main() {
    let args: Vec<String> = std::env::args().collect();
    let db = args.iter().position(|a| a == "--db").and_then(|i| args.get(i + 1)).cloned().unwrap_or_else(|| "whatsapp.db".into());
    let phone = args.iter().position(|a| a == "--phone").and_then(|i| args.get(i + 1)).cloned();

    let rt = tokio::runtime::Builder::new_multi_thread().enable_all().build().expect("tokio runtime");
    rt.block_on(async move {
        let (tx, mut rx) = mpsc::unbounded_channel::<String>();
        // Single stdout writer: one JSON object per line.
        let writer = tokio::spawn(async move {
            let mut stdout = tokio::io::stdout();
            while let Some(line) = rx.recv().await {
                if stdout.write_all(line.as_bytes()).await.is_err() || stdout.write_all(b"\n").await.is_err() { break; }
                let _ = stdout.flush().await;
            }
        });

        let store = match SqliteStore::new(&db).await {
            Ok(s) => s,
            Err(e) => {
                emit(&tx, json!({"t": "fatal", "error": format!("Could not open the WhatsApp session store: {e}")}));
                drop(tx);
                let _ = writer.await;
                return;
            }
        };
        let connected = Arc::new(OnceCell::new());
        let out = tx.clone();
        let conn = connected.clone();
        let mut builder = Bot::builder()
            .with_backend(store)
            .on_event(move |event, client| handle_event(event, client, out.clone(), conn.clone()));
        if let Some(p) = phone {
            builder = builder.with_pair_code(PairCodeOptions { phone_number: p, ..Default::default() });
        }
        let bot = match builder.build().await {
            Ok(b) => b,
            Err(e) => {
                emit(&tx, json!({"t": "fatal", "error": format!("{e:?}")}));
                drop(tx);
                let _ = writer.await;
                return;
            }
        };
        let client = bot.client();
        let _handle = bot.spawn();
        emit(&tx, json!({"t": "ready"}));

        let mut lines = BufReader::new(tokio::io::stdin()).lines();
        while let Ok(Some(line)) = lines.next_line().await {
            let Ok(cmd) = serde_json::from_str::<Value>(&line) else { continue };
            let id = cmd.get("id").cloned().unwrap_or(Value::Null);
            let client = client.clone();
            let out = tx.clone();
            tokio::spawn(async move {
                let result = run_command(client, cmd).await;
                let msg = match result {
                    Ok(data) => json!({"t": "resp", "id": id, "ok": true, "data": data}),
                    Err(e) => json!({"t": "resp", "id": id, "ok": false, "error": e.to_string()}),
                };
                emit(&out, msg);
            });
        }
        // stdin closed: TeleSimple exited or closed the session.
        std::process::exit(0);
    });
}
