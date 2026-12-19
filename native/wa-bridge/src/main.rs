//! TeleSimple WhatsApp bridge.
//!
//! A small process wrapping `whatsapp-rust`. TeleSimple talks to it with JSON lines:
//! commands on stdin (`{"id":1,"cmd":"send_text",...}`), events and responses on stdout.
//! Logs go to stderr. Message bodies are only ever written to stdout (to TeleSimple),
//! never to logs.

#[cfg(test)]
mod tests;

use std::str::FromStr;
use std::sync::Arc;

use base64::Engine;
use base64::engine::general_purpose::STANDARD as B64;
use serde_json::{Value, json};
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::sync::{OnceCell, mpsc};
use waproto::protobuf::Message as _;
use wacore::download::Downloadable;
use whatsapp_rust::pair_code::PairCodeOptions;
use whatsapp_rust::prelude::*;
use whatsapp_rust::wacore_binary::JidExt;
use whatsapp_rust::{MessageId, MessageRef, MessageSecret};
use whatsapp_rust::send::EditRequest;
use whatsapp_rust::features::{AppStateResyncMode, PollRef, ProfilePictureRequest, ProfilePictureTarget, ProfilePictureType, ProfilePictureLookup};
use wacore::appstate::patch_decode::WAPatchName;
use whatsapp_rust::upload::UploadOptions;
use wacore::download::MediaType;
use wacore::store::DevicePropsOverride;
use wacore::types::call::CallAction;
use whatsapp_rust::features::{GroupCreateOptions, GroupParticipantOptions, GroupSubject, MediaRetryResult, MediaReuploadRequest, PollVoteCiphertext, message_range};

type Out = mpsc::UnboundedSender<String>;

/// Chrome's release cadence is four weeks; derive a current-looking major version from the date
/// so the advertised browser never looks years out of date.
fn chrome_major() -> u64 {
    let now = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0);
    const CHROME_131: u64 = 1_731_369_600; // 2024-11-12, Chrome 131 stable
    131 + now.saturating_sub(CHROME_131) / (28 * 24 * 3600)
}

fn chrome_user_agent() -> String {
    let platform = if cfg!(target_os = "macos") { "Macintosh; Intel Mac OS X 10_15_7" }
        else if cfg!(target_os = "windows") { "Windows NT 10.0; Win64; x64" }
        else { "X11; Linux x86_64" };
    format!("Mozilla/5.0 ({platform}) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{}.0.0.0 Safari/537.36", chrome_major())
}

fn browser_os() -> &'static str {
    if cfg!(target_os = "macos") { "Mac OS" }
    else if cfg!(target_os = "windows") { "Windows" }
    else { "Linux" }
}

static HTTP: std::sync::OnceLock<ureq::Agent> = std::sync::OnceLock::new();

/// HTTP agent shared by whatsapp-rust (media, version check) and profile-photo fetches,
/// presenting itself the way WhatsApp Web in Chrome does.
fn http_agent() -> ureq::Agent {
    HTTP.get_or_init(|| {
        ureq::Agent::config_builder()
            .user_agent(chrome_user_agent())
            .http_status_as_error(false)
            .build()
            .into()
    }).clone()
}

/// WebSocket transport identical to whatsapp-rust's default, plus the headers Chrome sends on
/// the upgrade request to web.whatsapp.com.
struct BrowserTransport {
    language: String,
}

#[async_trait::async_trait]
impl wacore::net::TransportFactory for BrowserTransport {
    async fn create_transport(
        &self,
    ) -> Result<(Arc<dyn wacore::net::Transport>, async_channel::Receiver<wacore::net::TransportEvent>), Box<dyn std::error::Error + Send + Sync>> {
        let uri: http::Uri = wacore::net::WHATSAPP_WEB_WS_URL.parse()?;
        let connector = whatsapp_rust_tokio_transport::default_tls_connector();
        let mut builder = tokio_websockets::ClientBuilder::from_uri(uri).connector(&connector);
        let ua = chrome_user_agent();
        let headers: [(&str, &str); 5] = [
            ("origin", wacore::net::WHATSAPP_WEB_ORIGIN),
            ("user-agent", ua.as_str()),
            ("accept-language", self.language.as_str()),
            ("cache-control", "no-cache"),
            ("pragma", "no-cache"),
        ];
        for (name, value) in headers {
            builder = builder
                .add_header(http::HeaderName::from_static(name), http::HeaderValue::from_str(value)?)
                .map_err(|e| anyhow::anyhow!("header {name}: {e}"))?;
        }
        let (ws, _) = builder.connect().await.map_err(|e| anyhow::anyhow!("WebSocket connect failed: {e}"))?;
        Ok(whatsapp_rust_tokio_transport::from_websocket(ws))
    }
}

fn b64(v: &Value, k: &str) -> Vec<u8> {
    v.get(k).and_then(|x| x.as_str()).and_then(|x| B64.decode(x).ok()).unwrap_or_default()
}

/// Message range for app-state actions (lets other devices resolve conflicts like WA Web does).
fn range_of(cmd: &Value, chat: &Jid) -> Option<whatsapp_rust::features::SyncActionMessageRange> {
    let id = cmd.get("last_id").and_then(|x| x.as_str()).unwrap_or("");
    let ts = cmd.get("last_ts").and_then(|x| x.as_i64()).unwrap_or(0);
    if id.is_empty() || ts == 0 { return None; }
    let from_me = cmd.get("last_from_me").and_then(|x| x.as_bool()).unwrap_or(false);
    let participant = cmd.get("last_sender").and_then(|x| x.as_str()).filter(|x| !x.is_empty() && chat.to_string().ends_with("@g.us"))
        .and_then(|x| Jid::from_str(x).ok());
    let key = MessageRef::new(chat, MessageId::new(id).ok()?, participant.as_ref(), from_me).ok()?;
    Some(message_range(ts, None, vec![(key, ts)]))
}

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
    let mut m = msg.get_base_message();
    // Album photos/videos arrive wrapped as associated children of an album parent.
    if let Some(child) = m.associated_child_message.as_option().and_then(|f| f.message.as_option()) {
        m = child.get_base_message();
    }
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
        if kind == 3 {
            // Disappearing-messages timer changed (0 = off).
            o.insert("kind".into(), json!("ephemeral"));
            o.insert("expiration".into(), json!(p.ephemeral_expiration.unwrap_or(0)));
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
        o.insert("timestamp_ms".into(), json!(r.sender_timestamp_ms.unwrap_or(ts.saturating_mul(1000))));
        return Some(v);
    }

    // Housekeeping that WhatsApp's own clients never show as a bubble.
    if m.keep_in_chat_message.is_set() || m.pin_in_chat_message.is_set() || m.enc_reaction_message.is_set()
        || m.album_message.is_set() || m.message_history_notice.is_set() {
        return None;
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
    } else if let Some(i) = m.ptv_message.as_option() {
        // Round "video note".
        o.insert("kind".into(), json!("video_note"));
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
    } else if let Some(l) = m.live_location_message.as_option() {
        o.insert("kind".into(), json!("location"));
        o.insert("live".into(), json!(true));
        o.insert("lat".into(), json!(l.degrees_latitude.unwrap_or(0.0)));
        o.insert("lon".into(), json!(l.degrees_longitude.unwrap_or(0.0)));
        o.insert("text".into(), json!(l.caption.clone().unwrap_or_default()));
        context = l.context_info.as_option();
    } else if let Some(g) = m.group_invite_message.as_option() {
        let name = g.group_name.clone().unwrap_or_else(|| "a group".into());
        let caption = g.caption.clone().unwrap_or_default();
        o.insert("kind".into(), json!("text"));
        o.insert("text".into(), json!(if caption.is_empty() { format!("Invitation to join \"{name}\"") } else { format!("Invitation to join \"{name}\"\n{caption}") }));
        context = g.context_info.as_option();
    } else if let Some(ev) = m.event_message.as_option() {
        let mut text = format!("📅 {}", ev.name.clone().unwrap_or_else(|| "Event".into()));
        if let Some(d) = ev.description.clone().filter(|d| !d.is_empty()) { text.push('\n'); text.push_str(&d); }
        if ev.is_canceled.unwrap_or(false) { text.push_str("\n(cancelled)"); }
        o.insert("kind".into(), json!("text"));
        o.insert("text".into(), json!(text));
        o.insert("event_start".into(), json!(ev.start_time.unwrap_or(0)));
        context = ev.context_info.as_option();
    } else if let Some(sc) = m.scheduled_call_creation_message.as_option() {
        o.insert("kind".into(), json!("text"));
        o.insert("text".into(), json!(format!("📞 Scheduled call: {}", sc.title.clone().unwrap_or_default())));
    } else if let Some(c) = m.contact_message.as_option() {
        o.insert("kind".into(), json!("contact"));
        o.insert("text".into(), json!(c.display_name.clone().unwrap_or_default()));
        o.insert("vcard".into(), json!(c.vcard.clone().unwrap_or_default()));
    } else if let Some(p) = m.poll_creation_message.as_option()
        .or(m.poll_creation_message_v2.as_option())
        .or(m.poll_creation_message_v3.as_option()) {
        o.insert("kind".into(), json!("poll"));
        o.insert("text".into(), json!(p.name.clone().unwrap_or_default()));
        let options: Vec<String> = p.options.iter().filter_map(|x| x.option_name.clone()).collect();
        o.insert("poll_options".into(), json!(options));
        o.insert("poll_multi".into(), json!(p.selectable_options_count.unwrap_or(0) != 1));
        if let Some(secret) = msg.message_context_info.as_option().and_then(|c| c.message_secret.clone()) {
            o.insert("poll_secret".into(), json!(B64.encode(secret)));
        }
        context = p.context_info.as_option();
    } else if let Some(u) = m.poll_update_message.as_option() {
        let target = u.poll_creation_message_key.as_option().and_then(|k| k.id.clone()).unwrap_or_default();
        let vote = u.vote.as_option();
        o.insert("kind".into(), json!("poll_vote"));
        o.insert("target".into(), json!(target));
        o.insert("enc_payload".into(), json!(B64.encode(vote.and_then(|v| v.enc_payload.clone()).unwrap_or_default())));
        o.insert("enc_iv".into(), json!(B64.encode(vote.and_then(|v| v.enc_iv.clone()).unwrap_or_default())));
        return Some(v);
    } else {
        // Receipts of protocol housekeeping (sender key distribution etc.) carry no visible content.
        if m.sender_key_distribution_message.is_set() || m.message_context_info.is_set() && m.compute_size(&mut Default::default()) < 64 {
            return None;
        }
        o.insert("kind".into(), json!("unsupported"));
    }

    if matches!(o.get("kind").and_then(|k| k.as_str()), Some("image" | "video" | "gif" | "audio" | "voice" | "document" | "sticker" | "video_note")) {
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
        if !ctx.mentioned_jid.is_empty() { o.insert("mentions".into(), json!(ctx.mentioned_jid)); }
        if let Some(exp) = ctx.expiration.filter(|x| *x > 0) { o.insert("expiration".into(), json!(exp)); }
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
    let maps: Vec<Value> = hs.phone_number_to_lid_mappings.iter()
        .filter_map(|m| Some(json!({"pn": m.pn_jid.clone()?, "lid": m.lid_jid.clone()?})))
        .collect();
    if !maps.is_empty() {
        emit(out, json!({"t": "lid_map", "maps": maps}));
    }
    let calls: Vec<Value> = hs.call_log_records.iter().map(|c| json!({
        "call_id": c.call_id.clone().unwrap_or_default(),
        "creator": c.call_creator_jid.clone().unwrap_or_default(),
        "group": c.group_jid.clone().unwrap_or_default(),
        "ts": c.start_time.unwrap_or(0),
        "duration": c.duration.unwrap_or(0),
        "incoming": c.is_incoming.unwrap_or(false),
        "video": c.is_video.unwrap_or(false),
        "result": c.call_result.map(|r| r as i32).unwrap_or(-1),
    })).collect();
    if !calls.is_empty() {
        emit(out, json!({"t": "call_log", "calls": calls}));
    }
    let sync_type = format!("{:?}", hs.sync_type);
    for c in &hs.conversations {
        let mut messages = Vec::new();
        for hm in &c.messages {
            let Some(w) = hm.message.as_option() else { continue };
            let Some(key) = w.key.as_option() else { continue };
            let Some(body) = w.message.as_option() else { continue };
            let from_me = key.from_me.unwrap_or(false);
            let sender = w.participant.clone().or(key.participant.clone()).unwrap_or_else(|| if from_me { String::new() } else { c.id.clone() });
            if let Some(mut m) = message_json(&c.id, key.id.as_deref().unwrap_or(""), &sender, from_me,
                w.message_timestamp.unwrap_or(0) as i64, w.push_name.as_deref().unwrap_or(""), body) {
                let reactions: Vec<Value> = w.reactions.iter().filter_map(|r| {
                    let key = r.key.as_option()?;
                    Some(json!({"from_me": key.from_me.unwrap_or(false),
                        "sender": key.participant.as_deref().or(key.remote_jid.as_deref()).unwrap_or(""),
                        "emoji": r.text.as_deref().unwrap_or(""), "timestamp_ms": r.sender_timestamp_ms.unwrap_or(0)}))
                }).collect();
                if !reactions.is_empty() { m["reactions"] = json!(reactions); }
                messages.push(m);
            }
        }
        emit(out, json!({
            "t": "chat",
            "jid": c.id,
            "name": c.name.clone().or(c.display_name.clone()).unwrap_or_default(),
            "ts": c.conversation_timestamp.or(c.last_msg_timestamp).unwrap_or(0),
            "sync_type": sync_type,
            "unread": c.unread_count,
            "marked_unread": c.marked_as_unread,
            "pinned": c.pinned,
            "mute_end": c.mute_end_time,
            "archived": c.archived,
            "read_only": c.read_only,
            "ephemeral": c.ephemeral_expiration,
            "description": c.description.clone().unwrap_or_default(),
            "pn": c.pn_jid.clone().unwrap_or_default(),
            "lid": c.lid_jid.clone().unwrap_or_default(),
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
        Event::StreamReplaced(_) => emit(&out, json!({"t": "replaced"})),
        Event::TemporaryBan(b) => emit(&out, json!({"t": "banned", "detail": format!("{b:?}")})),
        Event::ClientOutdated(_) => emit(&out, json!({"t": "outdated"})),
        Event::Messages(batch) => {
            for m in batch.messages.iter() {
                let info = &m.info;
                let chat = jid_str(&info.source.chat);
                let sender = jid_str(&info.source.sender);
                if let Some(v) = message_json(&chat, info.id.as_str(), &sender, info.source.is_from_me,
                    info.timestamp.as_secs(), info.push_name.as_str(), &m.message) {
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
            "status": if p.status == wacore::types::presence::PresenceStatus::Unavailable { "unavailable" } else { "available" }, "last_seen": p.last_seen.map(|d| d.as_secs())})),
        Event::SelfPushNameUpdated(p) => emit(&out, json!({"t": "self_name", "name": p.new_name})),
        Event::PinUpdate(p) => emit(&out, json!({"t": "pin", "jid": jid_str(&p.jid), "pinned": p.action.pinned.unwrap_or(false)})),
        Event::MuteUpdate(p) => emit(&out, json!({"t": "mute", "jid": jid_str(&p.jid), "muted": p.action.muted.unwrap_or(false),
            "until": p.action.mute_end_timestamp.unwrap_or(0), "timestamp_ms": p.timestamp.as_millis()})),
        Event::ArchiveUpdate(p) => emit(&out, json!({"t": "archive", "jid": jid_str(&p.jid), "archived": p.action.archived.unwrap_or(false)})),
        Event::MarkChatAsReadUpdate(p) => emit(&out, json!({"t": "chat_read", "jid": jid_str(&p.jid), "read": p.action.read.unwrap_or(true)})),
        Event::DeleteChatUpdate(p) => emit(&out, json!({"t": "chat_deleted", "jid": jid_str(&p.jid)})),
        Event::ClearChatUpdate(p) => emit(&out, json!({"t": "chat_cleared", "jid": jid_str(&p.jid)})),
        Event::GroupUpdate(g) => emit(&out, json!({"t": "group_changed", "jid": jid_str(&g.group_jid)})),
        // Names as saved in the phone's address book (app-state "contact" mutations).
        Event::ContactUpdate(c) => emit(&out, json!({"t": "contact", "jid": jid_str(&c.jid),
            "full_name": c.action.full_name.clone().unwrap_or_default(),
            "first_name": c.action.first_name.clone().unwrap_or_default(),
            "lid": c.action.lid_jid.clone().unwrap_or_default(),
            "pn": c.action.pn_jid.clone().unwrap_or_default()})),
        Event::ContactNumberChanged(c) => emit(&out, json!({"t": "number_changed", "old": jid_str(&c.old_jid), "new": jid_str(&c.new_jid)})),
        Event::IncomingCall(c) => {
            let from = jid_str(&c.from);
            let ts = c.timestamp.map(|t| t.as_secs()).unwrap_or(0);
            match &c.action {
                CallAction::Offer { call_id, is_video, group_jid, .. } => emit(&out, json!({"t": "call", "kind": "offer", "from": from,
                    "call_id": call_id, "video": is_video, "group": group_jid.as_ref().map(jid_str), "ts": ts, "offline": c.offline})),
                CallAction::Terminate { call_id, .. } => emit(&out, json!({"t": "call", "kind": "terminate", "from": from, "call_id": call_id, "ts": ts})),
                CallAction::Reject { call_id, .. } => emit(&out, json!({"t": "call", "kind": "reject", "from": from, "call_id": call_id, "ts": ts})),
                CallAction::Accept { call_id, .. } => emit(&out, json!({"t": "call", "kind": "accept", "from": from, "call_id": call_id, "ts": ts})),
                _ => {}
            }
        }
        Event::MissedCall(c) => emit(&out, json!({"t": "call", "kind": "missed", "from": jid_str(&c.from), "call_id": c.call_id, "ts": c.timestamp.as_secs()})),
        Event::CallEndedElsewhere(c) => emit(&out, json!({"t": "call", "kind": "elsewhere", "from": jid_str(&c.from), "call_id": c.call_id, "ts": c.timestamp.as_secs()})),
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

fn u32_of(v: &Value, k: &str) -> u32 {
    v.get(k).and_then(|x| x.as_u64()).unwrap_or(0) as u32
}

/// Context for an outgoing message: quote, disappearing timer, mentions. None when empty.
fn context_of(cmd: &Value) -> Option<wa::ContextInfo> {
    let mut ctx = wa::ContextInfo::default();
    let mut any = false;
    let reply_id = s(cmd, "reply_to");
    if !reply_id.is_empty() {
        ctx.stanza_id = Some(reply_id.to_string());
        let rs = s(cmd, "reply_sender");
        if !rs.is_empty() { ctx.participant = Some(rs.to_string()); }
        ctx.quoted_message = MessageField::some(wa::Message::text(s(cmd, "reply_text").to_string()));
        any = true;
    }
    let exp = u32_of(cmd, "expiration");
    if exp > 0 { ctx.expiration = Some(exp); any = true; }
    if let Some(list) = cmd.get("mentions").and_then(|v| v.as_array()) {
        ctx.mentioned_jid = list.iter().filter_map(|x| x.as_str().map(String::from)).collect();
        if !ctx.mentioned_jid.is_empty() { any = true; }
    }
    any.then_some(ctx)
}

fn downloadable_of(msg: &wa::Message) -> anyhow::Result<&dyn Downloadable> {
    Ok(if let Some(x) = msg.image_message.as_option() { x }
        else if let Some(x) = msg.video_message.as_option() { x }
        else if let Some(x) = msg.ptv_message.as_option() { x }
        else if let Some(x) = msg.audio_message.as_option() { x }
        else if let Some(x) = msg.document_message.as_option() { x }
        else if let Some(x) = msg.sticker_message.as_option() { x }
        else { anyhow::bail!("message has no downloadable media") })
}

fn media_key_of(msg: &wa::Message) -> Option<Vec<u8>> {
    msg.image_message.as_option().and_then(|x| x.media_key.clone())
        .or_else(|| msg.video_message.as_option().and_then(|x| x.media_key.clone()))
        .or_else(|| msg.ptv_message.as_option().and_then(|x| x.media_key.clone()))
        .or_else(|| msg.audio_message.as_option().and_then(|x| x.media_key.clone()))
        .or_else(|| msg.document_message.as_option().and_then(|x| x.media_key.clone()))
        .or_else(|| msg.sticker_message.as_option().and_then(|x| x.media_key.clone()))
}

fn set_direct_path(msg: &mut wa::Message, dp: String) {
    macro_rules! apply { ($f:ident) => { if let Some(x) = msg.$f.as_option_mut() { x.direct_path = Some(dp.clone()); x.url = None; } } }
    apply!(image_message); apply!(video_message); apply!(ptv_message); apply!(audio_message); apply!(document_message); apply!(sticker_message);
}

/// Streams decrypted media straight to disk (no whole-file buffer in memory).
async fn download_to(client: &Arc<Client>, msg: &wa::Message, path: &str) -> anyhow::Result<u64> {
    let d = downloadable_of(msg)?;
    let file = std::fs::OpenOptions::new().create(true).read(true).write(true).truncate(true).open(path)?;
    let file = client.download_to_writer(d, file, Default::default()).await?;
    Ok(file.metadata()?.len())
}

fn looks_expired(e: &anyhow::Error) -> bool {
    let text = format!("{e:#}");
    text.contains("rejected the media reference") || text.contains(" 404") || text.contains(" 410") || text.contains("403")
}

async fn run_command(client: Arc<Client>, cmd: Value) -> anyhow::Result<Value> {
    let name = s(&cmd, "cmd");
    match name {
        "sync_chat_state" => {
            let mode = if cmd.get("snapshot").and_then(Value::as_bool).unwrap_or(false) { AppStateResyncMode::Snapshot } else { AppStateResyncMode::Incremental };
            let report = client.resync_app_state([WAPatchName::RegularHigh], mode).await?;
            if !report.all_synced() { anyhow::bail!("Chat settings sync is incomplete; check your connection and try again."); }
            Ok(json!({}))
        }
        "pair_phone" => {
            let code = client.pair_with_code(PairCodeOptions { phone_number: s(&cmd, "phone").to_string(), ..Default::default() })
                .await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            Ok(json!({"code": code}))
        }
        "send_text" => {
            let chat = parse_jid(s(&cmd, "chat"))?;
            let text = s(&cmd, "text").to_string();
            let link = s(&cmd, "link_url").to_string();
            let ctx = context_of(&cmd);
            let msg = if ctx.is_none() && link.is_empty() {
                wa::Message::text(text)
            } else {
                let mut ext = wa::message::ExtendedTextMessage::default();
                ext.text = Some(text);
                if let Some(ctx) = ctx { ext.context_info = MessageField::some(ctx); }
                if !link.is_empty() {
                    // Link preview built on this PC, like WhatsApp Web does.
                    ext.matched_text = Some(link);
                    let title = s(&cmd, "link_title");
                    if !title.is_empty() { ext.title = Some(title.to_string()); }
                    let desc = s(&cmd, "link_desc");
                    if !desc.is_empty() { ext.description = Some(desc.to_string()); }
                    let thumb = b64(&cmd, "link_thumb");
                    if !thumb.is_empty() { ext.jpeg_thumbnail = Some(thumb); }
                }
                { let mut msg = wa::Message::default(); msg.extended_text_message = MessageField::some(ext); msg }
            };
            let r = client.send_message(chat, msg).await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            Ok(json!({"message_id": r.message_id.as_str()}))
        }
        "edit" => {
            let chat = parse_jid(s(&cmd, "chat"))?;
            let id = client.edit_message(EditRequest::new(MessageRef::new(&chat, MessageId::new(s(&cmd, "target"))?, None, true)?, wa::Message::text(s(&cmd, "text").to_string())))
                .await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            Ok(json!({"message_id": id.message_id.as_str()}))
        }
        "revoke" => {
            let chat = parse_jid(s(&cmd, "chat"))?;
            client.revoke_message(&MessageRef::new(&chat, MessageId::new(s(&cmd, "target"))?, None, true)?).await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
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
            client.send_reaction_raw(&chat, key, s(&cmd, "emoji")).await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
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
            let outcome = client.profile().set_push_name(s(&cmd, "name")).await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            if matches!(outcome, whatsapp_rust::features::PushNameOutcome::SyncPending { .. }) {
                anyhow::bail!("Your name was updated locally but WhatsApp settings sync is pending. Try again after reconnecting.");
            }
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
            let mut msg = wa::Message::decode_from_slice(&bytes).map_err(|e| anyhow::anyhow!("{e:?}"))?;
            let path = s(&cmd, "path").to_string();
            match download_to(&client, &msg, &path).await {
                Ok(n) => Ok(json!({"path": path, "size": n})),
                Err(e) if looks_expired(&e) && !s(&cmd, "msg_id").is_empty() => {
                    // Old media: ask the sender's phone to upload it again (needs that phone online).
                    let chat = parse_jid(s(&cmd, "chat"))?;
                    let participant = match s(&cmd, "sender") { "" => None, x => Some(parse_jid(x)?) };
                    let key = media_key_of(&msg).ok_or_else(|| anyhow::anyhow!("This media has no key."))?;
                    let req = MediaReuploadRequest {
                        target: MessageRef::new(&chat, MessageId::new(s(&cmd, "msg_id"))?, participant.as_ref(), cmd.get("from_me").and_then(|b| b.as_bool()).unwrap_or(false))?,
                        media_key: key.as_slice().try_into().map_err(|_| anyhow::anyhow!("Invalid media key length"))?,
                    };
                    match client.media_reupload().request(&req).await.map_err(|e| anyhow::anyhow!("{e}"))? {
                        MediaRetryResult::Success { direct_path, .. } => {
                            set_direct_path(&mut msg, direct_path);
                            let n = download_to(&client, &msg, &path).await?;
                            Ok(json!({"path": path, "size": n, "blob": B64.encode(msg.encode_to_vec())}))
                        }
                        MediaRetryResult::NotFound => anyhow::bail!("This media is no longer on the sender's phone."),
                        _ => anyhow::bail!("This media has expired and the sender's phone couldn't upload it again."),
                    }
                }
                Err(e) => Err(e),
            }
        }
        "fetch_history" => {
            // On-demand history from the phone, older than the oldest message stored here.
            let chat = parse_jid(s(&cmd, "chat"))?;
            let from_me = cmd.get("from_me").and_then(|b| b.as_bool()).unwrap_or(false);
            let ts_ms = cmd.get("ts_ms").and_then(|x| x.as_i64()).unwrap_or(0);
            let count = cmd.get("count").and_then(|x| x.as_i64()).unwrap_or(50) as i32;
            let request = client.fetch_message_history(&chat, s(&cmd, "oldest_id"), from_me, ts_ms, count).await?;
            Ok(json!({"request_id": request}))
        }
        "reconnect" => {
            client.reconnect_immediately().await;
            Ok(json!({}))
        }
        "send_media" => {
            let chat = parse_jid(s(&cmd, "chat"))?;
            let path = s(&cmd, "path");
            let data = tokio::fs::read(path).await?;
            let kind = s(&cmd, "kind");
            let mime = s(&cmd, "mime").to_string();
            let caption = s(&cmd, "caption").to_string();
            let media_type = match kind { "image" => MediaType::Image, "video" => MediaType::Video, "audio" | "voice" => MediaType::Audio, _ => MediaType::Document };
            let ctx = context_of(&cmd);
            let width = u32_of(&cmd, "width");
            let height = u32_of(&cmd, "height");
            let seconds = u32_of(&cmd, "seconds");
            let thumb = b64(&cmd, "thumb");
            let waveform = b64(&cmd, "waveform");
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
                    if width > 0 && height > 0 { i.width = Some(width); i.height = Some(height); }
                    if !thumb.is_empty() { i.jpeg_thumbnail = Some(thumb.clone()); }
                    if let Some(c) = ctx.clone() { i.context_info = MessageField::some(c); }
                    msg.image_message = MessageField::some(i);
                }
                "video" => {
                    let mut i = wa::message::VideoMessage::default();
                    i.gif_playback = cmd.get("gif").and_then(Value::as_bool);
                    i.url = Some(up.url); i.direct_path = Some(up.direct_path); i.media_key = Some(up.media_key.to_vec());
                    i.file_enc_sha256 = Some(up.file_enc_sha256.to_vec()); i.file_sha256 = Some(up.file_sha256.to_vec());
                    i.file_length = Some(size); i.mimetype = Some(mime); i.media_key_timestamp = Some(up.media_key_timestamp);
                    if !caption.is_empty() { i.caption = Some(caption); }
                    if width > 0 && height > 0 { i.width = Some(width); i.height = Some(height); }
                    if seconds > 0 { i.seconds = Some(seconds); }
                    if !thumb.is_empty() { i.jpeg_thumbnail = Some(thumb.clone()); }
                    if let Some(c) = ctx.clone() { i.context_info = MessageField::some(c); }
                    msg.video_message = MessageField::some(i);
                }
                "audio" | "voice" => {
                    let mut i = wa::message::AudioMessage::default();
                    i.url = Some(up.url); i.direct_path = Some(up.direct_path); i.media_key = Some(up.media_key.to_vec());
                    i.file_enc_sha256 = Some(up.file_enc_sha256.to_vec()); i.file_sha256 = Some(up.file_sha256.to_vec());
                    i.file_length = Some(size); i.mimetype = Some(mime); i.media_key_timestamp = Some(up.media_key_timestamp);
                    i.ptt = Some(kind == "voice");
                    if seconds > 0 { i.seconds = Some(seconds); }
                    if !waveform.is_empty() { i.waveform = Some(waveform.clone()); }
                    if let Some(c) = ctx.clone() { i.context_info = MessageField::some(c); }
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
                    if !thumb.is_empty() { i.jpeg_thumbnail = Some(thumb.clone()); }
                    if let Some(c) = ctx.clone() { i.context_info = MessageField::some(c); }
                    msg.document_message = MessageField::some(i);
                }
            }
            let blob = B64.encode(msg.encode_to_vec());
            let r = client.send_message(chat, msg).await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            Ok(json!({"message_id": r.message_id.as_str(), "blob": blob}))
        }
        "mark_chat_read" => {
            let jid = parse_jid(s(&cmd, "jid"))?;
            let read = cmd.get("read").and_then(|b| b.as_bool()).unwrap_or(true);
            let range = range_of(&cmd, &jid);
            client.chat_actions().mark_chat_as_read(&jid, read, range).await.map_err(|e| anyhow::anyhow!("{e}"))?;
            Ok(json!({}))
        }
        "delete_chat" => {
            let jid = parse_jid(s(&cmd, "jid"))?;
            let range = range_of(&cmd, &jid);
            client.chat_actions().delete_chat(&jid, true, range).await.map_err(|e| anyhow::anyhow!("{e}"))?;
            Ok(json!({}))
        }
        "clear_chat" => {
            let jid = parse_jid(s(&cmd, "jid"))?;
            let range = range_of(&cmd, &jid);
            client.chat_actions().clear_chat_with_options(&jid, whatsapp_rust::features::ClearChatOptions::default(), range).await.map_err(|e| anyhow::anyhow!("{e}"))?;
            Ok(json!({}))
        }
        "delete_for_me" => {
            let chat = parse_jid(s(&cmd, "chat"))?;
            let from_me = cmd.get("from_me").and_then(|b| b.as_bool()).unwrap_or(false);
            let participant = match s(&cmd, "sender") { "" => None, x if chat.to_string().ends_with("@g.us") => Some(parse_jid(x)?), _ => None };
            let ts = cmd.get("ts").and_then(|x| x.as_i64());
            client.chat_actions().delete_message_for_me(&MessageRef::new(&chat, MessageId::new(s(&cmd, "target"))?, participant.as_ref(), from_me)?, true, ts)
                .await.map_err(|e| anyhow::anyhow!("{e}"))?;
            Ok(json!({}))
        }
        "block" | "unblock" => {
            let jid = parse_jid(s(&cmd, "jid"))?;
            if name == "block" { client.blocking().block(&jid).await } else { client.blocking().unblock(&jid).await }
                .map_err(|e| anyhow::anyhow!("{e}"))?;
            Ok(json!({}))
        }
        "blocklist" => {
            let list = client.blocking().get_blocklist().await.map_err(|e| anyhow::anyhow!("{e}"))?;
            let jids: Vec<String> = list.iter().map(|e| jid_str(&e.jid)).collect();
            Ok(json!({"jids": jids}))
        }
        "create_group" => {
            let participants: Vec<GroupParticipantOptions> = cmd.get("participants").and_then(|v| v.as_array())
                .map(|a| a.iter().filter_map(|x| x.as_str()).filter_map(|x| Jid::from_str(x).ok()).map(GroupParticipantOptions::new).collect())
                .unwrap_or_default();
            let options = GroupCreateOptions::builder().subject(s(&cmd, "subject")).participants(participants).build();
            let created = client.groups().create_group(options).await.map_err(|e| anyhow::anyhow!("{e}"))?;
            Ok(group_json(&created.metadata))
        }
        "leave_group" => {
            let jid = parse_jid(s(&cmd, "jid"))?;
            client.groups().leave(jid).await.map_err(|e| anyhow::anyhow!("{e}"))?;
            Ok(json!({}))
        }
        "set_subject" => {
            let jid = parse_jid(s(&cmd, "jid"))?;
            let subject = GroupSubject::new(s(&cmd, "subject"))?;
            client.groups().set_subject(jid, subject).await.map_err(|e| anyhow::anyhow!("{e}"))?;
            Ok(json!({}))
        }
        "avatar" => {
            let jid = parse_jid(s(&cmd, "jid"))?;
            let preview = cmd.get("preview").and_then(|b| b.as_bool()).unwrap_or(true);
            let target = if jid.is_group() { ProfilePictureTarget::Group(&jid) } else { ProfilePictureTarget::Contact(&jid) };
            let picture_type = if preview { ProfilePictureType::Preview } else { ProfilePictureType::Full };
            let lookup = client.pictures().lookup(ProfilePictureRequest::new(target, picture_type)).await?;
            let pic = match lookup {
                ProfilePictureLookup::Found(pic) => pic,
                _ => return Ok(json!({"none": true})),
            };
            if s(&cmd, "known_id") == pic.id { return Ok(json!({"id": pic.id, "unchanged": true})); }
            let url = pic.url.clone();
            let path = s(&cmd, "path").to_string();
            let bytes = tokio::task::spawn_blocking(move || -> anyhow::Result<Vec<u8>> {
                let mut resp = http_agent().get(&url).header("accept", "image/avif,image/webp,image/apng,image/*,*/*;q=0.8").call()?;
                if resp.status().as_u16() >= 400 { anyhow::bail!("profile photo HTTP {}", resp.status()); }
                Ok(resp.body_mut().with_config().limit(8 * 1024 * 1024).read_to_vec()?)
            }).await??;
            tokio::fs::write(&path, &bytes).await?;
            Ok(json!({"id": pic.id, "path": path}))
        }
        "set_photo" => {
            let data = tokio::fs::read(s(&cmd, "path")).await?;
            client.profile().set_profile_picture(data).await.map_err(|e| anyhow::anyhow!("{e}"))?;
            Ok(json!({}))
        }
        "forward" => {
            let chat = parse_jid(s(&cmd, "chat"))?;
            let mut ctx = wa::ContextInfo::default();
            ctx.is_forwarded = Some(true);
            ctx.forwarding_score = Some(1);
            let blob = b64(&cmd, "blob");
            let msg = if blob.is_empty() {
                wa::Message::text_with_context(s(&cmd, "text").to_string(), ctx)
            } else {
                let mut m = wa::Message::decode_from_slice(&blob).map_err(|e| anyhow::anyhow!("{e:?}"))?;
                if let Some(x) = m.image_message.as_option_mut() { x.context_info = MessageField::some(ctx); }
                else if let Some(x) = m.video_message.as_option_mut() { x.context_info = MessageField::some(ctx); }
                else if let Some(x) = m.audio_message.as_option_mut() { x.context_info = MessageField::some(ctx); }
                else if let Some(x) = m.document_message.as_option_mut() { x.context_info = MessageField::some(ctx); }
                else if let Some(x) = m.sticker_message.as_option_mut() { x.context_info = MessageField::some(ctx); }
                else { anyhow::bail!("nothing to forward") }
                m
            };
            let r = client.send_message(chat, msg).await.map_err(|e| anyhow::anyhow!("{e:?}"))?;
            Ok(json!({"message_id": r.message_id.as_str()}))
        }
        "poll_vote" => {
            let chat = parse_jid(s(&cmd, "chat"))?;
            let creator = parse_jid(s(&cmd, "creator"))?;
            let options: Vec<String> = cmd.get("options").and_then(|v| v.as_array())
                .map(|a| a.iter().filter_map(|x| x.as_str().map(String::from)).collect()).unwrap_or_default();
            let secret = MessageSecret::try_from(b64(&cmd, "secret").as_slice())?;
            let target = PollRef::new(MessageRef::new(&chat, MessageId::new(s(&cmd, "target"))?, Some(&creator), false)?, &creator, &secret)?;
            let r = client.polls().vote(&target, &options)
                .await.map_err(|e| anyhow::anyhow!("{e}"))?;
            Ok(json!({"message_id": r.message_id.as_str()}))
        }
        "poll_tally" => {
            let creator = parse_jid(s(&cmd, "creator"))?;
            let options: Vec<String> = cmd.get("options").and_then(|v| v.as_array())
                .map(|a| a.iter().filter_map(|x| x.as_str().map(String::from)).collect()).unwrap_or_default();
            let raw: Vec<(Jid, Vec<u8>, Vec<u8>)> = cmd.get("votes").and_then(|v| v.as_array()).map(|a| a.iter().filter_map(|v| {
                Some((Jid::from_str(v.get("voter")?.as_str()?).ok()?, b64(v, "payload"), b64(v, "iv")))
            }).collect()).unwrap_or_default();
            let votes: Vec<(&Jid, PollVoteCiphertext<'_>)> = raw.iter()
                .map(|(j, p, iv)| (j, PollVoteCiphertext { enc_payload: p, enc_iv: iv })).collect();
            let results = client.polls().aggregate_votes(&options, &votes, &b64(&cmd, "secret"), s(&cmd, "target"), &creator)
                .await.map_err(|e| anyhow::anyhow!("{e}"))?;
            let list: Vec<Value> = results.iter().map(|r| json!({"name": r.name, "voters": r.voters})).collect();
            Ok(json!({"results": list}))
        }
        "groups" => {
            let map = client.groups().list_participating().await.map_err(|e| anyhow::anyhow!("{e}"))?;
            let list: Vec<Value> = map.iter().map(|group| json!({
                "jid": jid_str(&group.id), "subject": group.subject,
                "participant_count": group.participant_count,
            })).collect();
            Ok(json!({"groups": list}))
        }
        "group_info" => {
            let jid = parse_jid(s(&cmd, "jid"))?;
            let g = client.groups().fetch_metadata(&jid).await.map_err(|e| anyhow::anyhow!("{e}"))?;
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
    let scheduler = args.iter().any(|a| a == "--scheduler");
    let phone = args.iter().position(|a| a == "--phone").and_then(|i| args.get(i + 1)).cloned();
    let language = args.iter().position(|a| a == "--lang").and_then(|i| args.get(i + 1)).cloned().unwrap_or_else(|| "en-US,en;q=0.9".into());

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

        let store = match SqliteStore::open(&db).await {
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
        // Keep linked-device registration and HTTP/WebSocket identity on the same platform.
        let mut builder = Bot::builder()
            .with_backend(store)
            .with_event_delivery(whatsapp_rust::bot::EventDelivery::Ordered { capacity: 16384 })
            .with_transport_factory(BrowserTransport { language: language.clone() })
            .with_http_client(whatsapp_rust_ureq_http_client::UreqHttpClient::with_agent(http_agent()))
            .with_device_props(DevicePropsOverride::new()
                .with_os(browser_os())
                .with_platform_type(wa::device_props::PlatformType::CHROME))
            .on_event(move |event, client| {
                let out = out.clone();
                let conn = conn.clone();
                async move {
                    // Keep incoming chat content, history and contacts out of the scheduler process.
                    if !scheduler || matches!(&*event, Event::PairingQrCode(_) | Event::PairError(_) |
                        Event::Connected(_) | Event::Disconnected(_) | Event::LoggedOut(_) |
                        Event::StreamReplaced(_) | Event::TemporaryBan(_) | Event::ClientOutdated(_)) {
                        handle_event(event, client, out, conn).await;
                    }
                }
            });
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
            if scheduler && !matches!(s(&cmd, "cmd"), "send_text" | "logout") { continue; }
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
