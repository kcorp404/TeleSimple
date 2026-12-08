use super::*;

#[test]
fn browser_identity_matches_the_target_platform() {
    let ua = chrome_user_agent();
    assert!(ua.contains("Chrome/"));
    if cfg!(target_os = "macos") {
        assert_eq!(browser_os(), "Mac OS");
        assert!(ua.contains("Macintosh; Intel Mac OS X 10_15_7"));
        assert!(!ua.contains("Windows"));
    } else if cfg!(target_os = "windows") {
        assert_eq!(browser_os(), "Windows");
        assert!(ua.contains("Windows NT"));
    }
}

#[test]
fn reaction_is_an_update_to_its_target_not_an_image() {
    let mut key = wa::MessageKey::default();
    key.id = Some("photo".into());
    let mut reaction = wa::message::ReactionMessage::default();
    reaction.key = MessageField::some(key);
    reaction.text = Some("❤️".into());
    reaction.sender_timestamp_ms = Some(200);
    let mut msg = wa::Message::default();
    msg.reaction_message = MessageField::some(reaction);
    let value = message_json("1@g.us", "reaction-id", "friend@s.whatsapp.net", false, 1, "", &msg).unwrap();
    assert_eq!(value["kind"], "reaction");
    assert_eq!(value["target"], "photo");
    assert_eq!(value["timestamp_ms"], 200);
}

#[test]
fn history_keeps_embedded_reactions_and_nullable_mute_fields() {
    let mut key = wa::MessageKey::default();
    key.id = Some("photo".into());
    let mut msg = wa::Message::default();
    msg.image_message = MessageField::some(wa::message::ImageMessage::default());
    let mut reaction_key = wa::MessageKey::default();
    reaction_key.participant = Some("friend@s.whatsapp.net".into());
    let mut reaction = wa::Reaction::default();
    reaction.key = MessageField::some(reaction_key);
    reaction.text = Some("😂".into());
    reaction.sender_timestamp_ms = Some(300);
    let mut web = wa::WebMessageInfo::default();
    web.key = MessageField::some(key);
    web.message = MessageField::some(msg);
    web.reactions.push(reaction);
    let mut history_msg = wa::HistorySyncMsg::default();
    history_msg.message = MessageField::some(web);
    let mut conversation = wa::Conversation::default();
    conversation.id = "1@g.us".into();
    conversation.messages.push(history_msg);
    let mut history = wa::HistorySync::default();
    history.conversations.push(conversation);
    let (out, mut rx) = mpsc::unbounded_channel();
    emit_history(&out, &history);
    let value: Value = serde_json::from_str(&rx.try_recv().unwrap()).unwrap();
    assert!(value["mute_end"].is_null());
    assert_eq!(value["messages"][0]["reactions"][0]["emoji"], "😂");
}
