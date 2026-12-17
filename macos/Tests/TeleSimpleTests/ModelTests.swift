import XCTest

@testable import TeleSimpleKit

final class ModelTests: XCTestCase {
  func testIntegerRoundTripDoesNotRoundTelegramMessageID() throws {
    let id: Int64 = 9_223_372_036_854_000_001
    let value = td("message", ["id": .int(id), "chat_id": -100_123_456_789])
    XCTAssertEqual(try J.parse(value.data())["id"].integer, id)
    XCTAssertEqual(try J.parse(value.data())["chat_id"].integer, -100_123_456_789)
  }
  @MainActor func testReactionUpdateKeepsOneSentImage() {
    let store = Store()
    let m = td(
      "message",
      [
        "id": 123, "chat_id": 42, "is_outgoing": true, "date": 1,
        "content": td("messagePhoto", ["photo": .object(["sizes": .array([])])]),
      ])
    store.event(
      .object(["event": "update", "account": "one", "data": td("updateNewMessage", ["message": m])])
    )
    let reactions: J = .object([
      "reactions": .object([
        "reactions": .array([
          .object(["type": td("reactionTypeEmoji", ["emoji": "❤️"]), "total_count": 1])
        ])
      ])
    ])
    store.event(
      .object([
        "event": "update", "account": "one",
        "data": td(
          "updateMessageInteractionInfo",
          ["chat_id": 42, "message_id": 123, "interaction_info": reactions]),
      ]))
    XCTAssertEqual(store.messages["one:42"]?.count, 1)
    XCTAssertEqual(store.messages["one:42"]?.first?.content.type, "messagePhoto")
    XCTAssertEqual(store.messages["one:42"]?.first?.value["interaction_info"], reactions)
  }
  @MainActor func testMuteAndArchiveUpdatesKeepOtherChatFields() {
    let store = Store()
    let c = td(
      "chat",
      [
        "id": 42, "title": "Alice", "unread_count": 3,
        "notification_settings": td("chatNotificationSettings", ["mute_for": 0]),
      ])
    store.event(
      .object(["event": "update", "account": "one", "data": td("updateNewChat", ["chat": c])]))
    store.event(
      .object([
        "event": "update", "account": "one",
        "data": td(
          "updateChatNotificationSettings",
          [
            "chat_id": 42,
            "notification_settings": td("chatNotificationSettings", ["mute_for": 3600]),
          ]),
      ]))
    XCTAssertEqual(store.chats["one:42"]?.title, "Alice")
    XCTAssertTrue(store.chats["one:42"]?.muted ?? false)
    XCTAssertEqual(store.chats["one:42"]?.unread, 3)
  }
  @MainActor func testMessagesAreIsolatedAcrossAccountsAndSendReconciliation() {
    let store = Store()
    let a = Message(account: "a", value: td("message", ["id": 1, "date": 1, "chat_id": 5]))
    let b = Message(account: "b", value: td("message", ["id": 1, "date": 1, "chat_id": 5]))
    store.merge([a], into: "a:5")
    store.merge([b], into: "b:5")
    store.merge([a], into: "a:5")
    XCTAssertEqual(store.messages["a:5"]?.count, 1)
    XCTAssertEqual(store.messages["b:5"]?.count, 1)
  }
  func testFileExtractionForEverySupportedMediaType() {
    let file = td("file", ["id": 44])
    for (type, key, nested) in [
      ("messageVideo", "video", "video"), ("messageAnimation", "animation", "animation"),
      ("messageVoiceNote", "voice_note", "voice"), ("messageAudio", "audio", "audio"),
      ("messageDocument", "document", "document"), ("messageSticker", "sticker", "sticker"),
      ("messageVideoNote", "video_note", "video"),
    ] {
      let m = Message(
        account: "a", value: td("message", ["content": td(type, [key: .object([nested: file])])]))
      XCTAssertEqual(m.file["id"].integer, 44, type)
    }
  }
}
