use crate::{b, n, now, s};
use serde_json::{Value, json};
pub fn id(text: &str) -> i64 {
    let mut h = 14695981039346656037u64;
    for byte in text.bytes() {
        h ^= byte as u64;
        h = h.wrapping_mul(1099511628211)
    }
    (h & 0x001f_ffff_ffff_ffff).max(1) as i64
}
pub fn chat_id(jid: &str) -> i64 {
    if jid.ends_with("@g.us") {
        -id(jid)
    } else {
        id(jid)
    }
}
pub fn formatted(text: &str) -> Value {
    json!({"@type":"formattedText","text":text,"entities":[]})
}
pub fn file(m: &Value) -> Value {
    let path = s(m, "_local");
    json!({"@type":"file","id":id(s(m,"id"))&0x7fff_ffff,"size":n(m,"size"),"expected_size":n(m,"size"),"local":{"path":path,"can_be_downloaded":true,"is_downloading_completed":!path.is_empty(),"is_downloading_active":false,"downloaded_size":if path.is_empty(){0}else{n(m,"size")}},"remote":{"id":s(m,"blob"),"is_uploading_completed":true}})
}
pub fn message(m: &Value) -> Value {
    let caption = formatted(s(m, "caption"));
    let f = file(m);
    let text = formatted(s(m, "text"));
    let content = match s(m, "kind") {
        "text" | "edit" => {
            json!({"@type":"messageText","text":text,"link_preview":m["link_preview"]})
        }
        "image" => {
            json!({"@type":"messagePhoto","caption":caption,"photo":{"sizes":[{"type":"x","width":n(m,"width"),"height":n(m,"height"),"photo":f}]}})
        }
        "video" | "gif" => {
            let animation = s(m, "kind") == "gif" || b(m, "gif");
            let key = if animation { "animation" } else { "video" };
            json!({"@type":if animation{"messageAnimation"}else{"messageVideo"},"caption":caption,key:{"duration":n(m,"seconds"),"width":n(m,"width"),"height":n(m,"height"),"mime_type":s(m,"mime"),key:f}})
        }
        "voice" => {
            json!({"@type":"messageVoiceNote","caption":caption,"voice_note":{"duration":n(m,"seconds"),"waveform":s(m,"waveform"),"voice":f}})
        }
        "audio" => {
            json!({"@type":"messageAudio","caption":caption,"audio":{"duration":n(m,"seconds"),"title":s(m,"file_name"),"audio":f}})
        }
        "sticker" => {
            json!({"@type":"messageSticker","sticker":{"sticker":f,"width":n(m,"width"),"height":n(m,"height"),"emoji":s(m,"emoji")}})
        }
        "location" | "live_location" => {
            json!({"@type":"messageLocation","location":{"latitude":m["lat"],"longitude":m["lon"]},"live_period":n(m,"live_period")})
        }
        "poll" => {
            let options=m["options"].as_array().cloned().unwrap_or_default().iter().map(|v|json!({"text":formatted(v.as_str().unwrap_or("")),"voter_count":0,"is_chosen":false})).collect::<Vec<_>>();
            json!({"@type":"messagePoll","poll":{"id":id(s(m,"id")),"question":formatted(s(m,"text")),"options":options,"total_voter_count":0,"type":{"@type":"pollTypeRegular","allow_multiple_answers":n(m,"selectable")>1}}})
        }
        "call" => {
            json!({"@type":"messageCall","is_video":b(m,"video"),"duration":n(m,"duration"),"discard_reason":{"@type":if s(m,"result")=="missed"{"callDiscardReasonMissed"}else{"callDiscardReasonDisconnected"}}})
        }
        "contact" => {
            json!({"@type":"messageContact","contact":{"first_name":s(m,"name"),"phone_number":s(m,"phone"),"vcard":s(m,"vcard")}})
        }
        "document" => {
            json!({"@type":"messageDocument","caption":caption,"document":{"file_name":s(m,"file_name"),"mime_type":s(m,"mime"),"document":f}})
        }
        "revoke" => json!({"@type":"messageUnsupported","text":"Message deleted"}),
        other => {
            json!({"@type":"messageUnsupported","text":if s(m,"text").is_empty(){other}else{s(m,"text")}})
        }
    };
    let mut reactions = std::collections::BTreeMap::<String, (usize, bool)>::new();
    if let Some(r) = m["_reactions"].as_object() {
        for value in r.values() {
            let emoji = s(value, "emoji");
            if emoji.is_empty() {
                continue;
            }
            let entry = reactions.entry(emoji.into()).or_default();
            entry.0 += 1;
            entry.1 |= b(value, "from_me");
        }
    }
    json!({"@type":"message","id":m["_id"].as_i64().unwrap_or_else(||id(s(m,"id"))),"chat_id":chat_id(s(m,"chat")),"sender_id":{"@type":"messageSenderUser","user_id":id(s(m,"sender"))},"is_outgoing":b(m,"from_me"),"date":n(m,"ts"),"edit_date":n(m,"edit_date"),"content":content,"_raw":m,"reply_to":if s(m,"reply_id").is_empty(){Value::Null}else{json!({"@type":"messageReplyToMessage","chat_id":chat_id(s(m,"chat")),"message_id":id(s(m,"reply_id"))})},"interaction_info":{"reactions":{"reactions":reactions.iter().map(|(emoji,(count,chosen))|json!({"type":{"@type":"reactionTypeEmoji","emoji":emoji},"total_count":count,"is_chosen":chosen})).collect::<Vec<_>>()}}})
}
pub fn chat(jid: &str, c: &Value, messages: &[Value]) -> Value {
    let last = messages
        .iter()
        .filter(|m| !["reaction", "edit", "revoke"].contains(&s(m, "kind")))
        .max_by_key(|m| n(m, "ts"));
    let end = n(c, "mute_end");
    let mute = if end < 0 || end >= i32::MAX as i64 {
        i32::MAX as i64
    } else {
        (end - now() / 1000).clamp(0, i32::MAX as i64)
    };
    let title = if s(c, "name").is_empty() {
        jid.split('@').next().unwrap_or(jid)
    } else {
        s(c, "name")
    };
    let order = (last.map(|m| n(m, "ts")).unwrap_or(n(c, "ts"))).max(1);
    json!({"@type":"chat","id":chat_id(jid),"title":title,"_jid":jid,"type":if jid.ends_with("@g.us"){json!({"@type":"chatTypeBasicGroup","basic_group_id":chat_id(jid)})}else{json!({"@type":"chatTypePrivate","user_id":id(jid)})},"positions":[{"list":{"@type":if b(c,"archived"){"chatListArchive"}else{"chatListMain"}},"order":order,"is_pinned":b(c,"pinned")}],"notification_settings":{"mute_for":mute,"use_default_mute_for":false},"unread_count":n(c,"unread"),"is_marked_as_unread":b(c,"marked_unread"),"last_message":last.map(message),"draft_message":c["draft"],"permissions":{"can_send_basic_messages":!b(c,"read_only"),"can_send_photos":!b(c,"read_only")},"message_auto_delete_time":n(c,"ephemeral")})
}
pub fn merge_message(list: &mut Vec<Value>, mut incoming: Value) {
    if s(&incoming, "id").is_empty() {
        return;
    }
    if let Some(old) = list.iter_mut().find(|m| s(m, "id") == s(&incoming, "id")) {
        // A sent echo can be less complete than the local upload. Retain its identity and media.
        for key in ["_id", "_local", "_reactions", "_pending_reactions"] {
            if !old[key].is_null() {
                incoming[key] = old[key].clone()
            }
        }
        for key in ["caption", "blob", "mime", "file_name"] {
            if s(&incoming, key).is_empty() && !s(old, key).is_empty() {
                incoming[key] = old[key].clone()
            }
        }
        *old = incoming;
    } else {
        incoming["_id"] = json!(id(s(&incoming, "id")));
        list.push(incoming)
    }
    list.sort_by_key(|m| (n(m, "ts"), n(m, "_id")));
}
pub fn reaction(message: &mut Value, r: &Value, canonical_sender: &str) {
    if !message["_reactions"].is_object() {
        message["_reactions"] = json!({})
    }
    let key = if b(r, "from_me") {
        "self"
    } else {
        canonical_sender
    };
    let old = &message["_reactions"][key];
    let stamp = n(r, "timestamp_ms").max(n(r, "ts") * 1000);
    if !old.is_null() && n(old, "timestamp_ms") > stamp {
        return;
    }
    let mut r = r.clone();
    r["timestamp_ms"] = json!(stamp);
    message["_reactions"][key] = r;
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn echo_with_reaction_does_not_duplicate_photo() {
        let mut v = vec![];
        merge_message(
            &mut v,
            json!({"id":"one","kind":"image","from_me":true,"_local":"photo.jpg","caption":"hello"}),
        );
        reaction(&mut v[0], &json!({"emoji":"❤️","timestamp_ms":20}), "user");
        merge_message(&mut v, json!({"id":"one","kind":"image","from_me":true}));
        assert_eq!(v.len(), 1);
        assert_eq!(v[0]["_local"], "photo.jpg");
        assert_eq!(
            message(&v[0])["interaction_info"]["reactions"]["reactions"][0]["total_count"],
            1
        );
    }
    #[test]
    fn stale_reaction_cannot_replace_removal() {
        let mut m = json!({});
        reaction(&mut m, &json!({"emoji":"","timestamp_ms":20}), "a");
        reaction(&mut m, &json!({"emoji":"👍","timestamp_ms":10}), "a");
        assert_eq!(s(&m["_reactions"]["a"], "emoji"), "");
    }
    #[test]
    fn ids_are_stable_and_safe_for_json_clients() {
        assert_eq!(id("a"), id("a"));
        assert_ne!(id("a"), id("b"));
        assert!(id("123") < 1i64 << 53);
        assert!(chat_id("group@g.us") < 0);
    }
}
