import XCTest

@testable import TeleSimpleKit

final class ModelTests: XCTestCase {
  @MainActor func testCallClosureIsTerminalForLatePendingUpdates() {
    let store = Store()
    let controller = CallController(store: store)
    let ended = td("call", ["id": 1, "user_id": 42, "state": td("callStateDiscarded")])
    controller.update("account", ended)
    controller.update(
      "account", td("call", ["id": 1, "user_id": 42, "state": td("callStatePending")]))
    XCTAssertEqual(controller.value["state"].type, "callStateDiscarded")
    XCTAssertEqual(controller.phase, "Call ended")
  }
  @MainActor func testNativeCallCallbacksCannotCrossParticipants() {
    let store = Store()
    let controller = CallController(store: store)
    controller.value = td("call", ["id": 1, "user_id": 42])
    controller.native(.object(["event": "callConnection", "user_id": 43, "state": 1]))
    XCTAssertEqual(controller.phase, "")
    XCTAssertNil(controller.started)
  }
  @MainActor func testContactRecordsStayOutOfTheConversationList() {
    let store = Store()
    store.active = "a"
    let contact = Chat(
      account: "a", value: td("chat", ["id": 1, "title": "Contact", "positions": .array([])]))
    let chat = Chat(
      account: "a",
      value: td(
        "chat",
        [
          "id": 2, "title": "Conversation",
          "positions": .array([.object(["order": 1, "list": td("chatListMain")])]),
        ]))
    store.chats[contact.id] = contact
    store.chats[chat.id] = chat
    XCTAssertEqual(store.visibleChats.map(\.number), [2])
  }
  func testLongMessagesKeepUnicodeAndFormattingAcrossChunks() {
    let text = String(repeating: "😀 *hello* 🇨🇦 ", count: 600)
    let original = formatted(text).merged([
      "entities": .array([.object(["offset": 3, "length": 7000, "type": td("textEntityTypeBold")])])
    ])
    let chunks = splitFormatted(original)
    XCTAssertEqual(chunks.map { $0["text"].text }.joined(), text)
    XCTAssertTrue(chunks.allSatisfy { $0["text"].text.utf16.count <= 4096 })
    for chunk in chunks {
      for entity in chunk["entities"].items {
        XCTAssertGreaterThanOrEqual(entity["offset"].integer, 0)
        XCTAssertLessThanOrEqual(
          entity["offset"].integer + entity["length"].integer, Int64(chunk["text"].text.utf16.count)
        )
      }
    }
  }
  @MainActor func testFileIDsCannotCrossAccountBoundaries() {
    let store = Store()
    for a in ["a", "b"] {
      store.event(
        .object([
          "event": "update", "account": .string(a),
          "data": td(
            "updateFile",
            ["file": td("file", ["id": 7, "local": .object(["path": .string("/\(a)/photo.jpg")])])]),
        ]))
    }
    XCTAssertEqual(store.files["a:7"]?["local"]["path"].text, "/a/photo.jpg")
    XCTAssertEqual(store.files["b:7"]?["local"]["path"].text, "/b/photo.jpg")
  }
  func testIntegerRoundTripDoesNotRoundTelegramMessageID() throws {
    let id: Int64 = 9_223_372_036_854_000_001
    let value = td("message", ["id": .int(id), "chat_id": -100_123_456_789])
    XCTAssertEqual(try J.parse(value.data())["id"].integer, id)
    XCTAssertEqual(try J.parse(value.data())["chat_id"].integer, -100_123_456_789)
  }
  @MainActor func testUnopenedHistoryDoesNotPopulateTheViewCache() {
    let store = Store()
    let row = td("message", ["id": 5, "chat_id": 2, "_raw": .object(["_history": true])])
    let update = td("updateNewMessage", ["message": row])
    store.event(.object(["event": "update", "account": "a", "data": update]))
    XCTAssertNil(store.messages["a:2"])
  }
  @MainActor func testLinkedUpdateOnlyChangesLoadedRows() {
    let store = Store()
    let photo = td("message", ["id": 5, "chat_id": 2, "is_outgoing": true])
    let update = td("updateLinkedMessage", ["message": photo.merged(["edit_date": 123])])
    let event = J.object(["event": "update", "account": "a", "data": update])
    store.event(event)
    XCTAssertNil(store.messages["a:2"])
    store.merge([Message(account: "a", value: photo)], into: "a:2")
    store.event(event)
    XCTAssertEqual(store.messages["a:2"]?.count, 1)
    XCTAssertEqual(store.messages["a:2"]?.first?.value["edit_date"].integer, 123)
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
