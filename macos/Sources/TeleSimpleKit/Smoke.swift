import AppKit
import SwiftUI

extension Store {
  /// Offline UI fixtures are enabled only by the explicit smoke-test switch and a fresh test
  /// directory. They never authenticate an account or reuse a person's Keychain or sessions.
  func renderSmokeFixture() async throws {
    let a = "fixture"
    accounts = [.object(["id": .string(a), "platform": "whatsapp", "name": "Mac verification"])]
    active = a
    connection[a] = "Ready"
    auth[a] = td("authorizationStateReady")
    settings["autoDownload"] = false
    let stamp = Int64(Date().timeIntervalSince1970)
    let c = td(
      "chat",
      [
        "id": 42, "title": "Team conversation",
        "permissions": .object(["can_send_basic_messages": true]),
        "type": td("chatTypeBasicGroup", ["basic_group_id": 42]), "unread_count": 0,
        "notification_settings": .object(["mute_for": 3600]),
        "positions": .array([
          .object(["list": td("chatListMain"), "order": .int(stamp), "is_pinned": true])
        ]),
      ])
    let chat = Chat(account: a, value: c)
    chats[chat.id] = chat
    let text = td(
      "message",
      [
        "id": 1, "chat_id": 42, "date": .int(stamp - 80),
        "content": td(
          "messageText",
          [
            "text": td(
              "formattedText",
              [
                "text":
                  "Native macOS conversations 😀 🇨🇦\nRich text, replies, reactions and muted chat status.",
                "entities": .array([
                  .object(["offset": 0, "length": 26, "type": td("textEntityTypeBold")])
                ]),
              ])
          ]),
      ])
    let image = NSImage(size: NSSize(width: 320, height: 160))
    image.lockFocus()
    NSColor.systemTeal.setFill()
    NSBezierPath(rect: NSRect(x: 0, y: 0, width: 320, height: 160)).fill()
    ("TeleSimple on Mac" as NSString).draw(
      at: NSPoint(x: 42, y: 66),
      withAttributes: [
        .font: NSFont.systemFont(ofSize: 24, weight: .semibold), .foregroundColor: NSColor.white,
      ])
    image.unlockFocus()
    guard let data = image.tiffRepresentation,
      let png = NSBitmapImageRep(data: data)?.representation(using: .png, properties: [:])
    else { throw AppFailure.message("Could not create media fixture") }
    let url = Paths.root.appendingPathComponent("fixture.png")
    try png.write(to: url)
    let file = td(
      "file",
      [
        "id": 900, "size": .int(Int64(png.count)),
        "local": .object(["path": .string(url.path), "is_downloading_completed": true]),
      ])
    let photo = td(
      "message",
      [
        "id": 2, "chat_id": 42, "date": .int(stamp - 20), "is_outgoing": true,
        "content": td(
          "messagePhoto",
          [
            "photo": .object([
              "sizes": .array([.object(["photo": file, "width": 320, "height": 160])])
            ]), "caption": formatted("One image, with a reaction"),
          ]),
        "interaction_info": .object([
          "reactions": .object([
            "reactions": .array([
              .object([
                "type": td("reactionTypeEmoji", ["emoji": "❤️"]), "total_count": 1,
                "is_chosen": false,
              ])
            ])
          ])
        ]),
      ])
    merge([Message(account: a, value: text), Message(account: a, value: photo)], into: chat.id)
    patch(chat.id, ["last_message": photo])
    try await Task.sleep(nanoseconds: 300_000_000)
    selected = chat.id
    try await Task.sleep(nanoseconds: 500_000_000)
    guard let path = ProcessInfo.processInfo.environment["TELESIMPLE_SMOKE_SCREENSHOT"] else {
      return
    }
    guard let view = NSApp.windows.first(where: { $0.isVisible })?.contentView else {
      throw AppFailure.message("The native conversation window did not open")
    }
    NSApp.activate(ignoringOtherApps: true)
    if let window = view.window { window.makeKeyAndOrderFront(nil) }
    for theme in ["light", "dark"] {
      settings["theme"] = .string(theme)
      try await Task.sleep(nanoseconds: 300_000_000)
      view.layoutSubtreeIfNeeded()
      if let window = view.window {
        let capture = Process()
        capture.executableURL = URL(fileURLWithPath: "/usr/sbin/screencapture")
        capture.arguments = [
          "-x", "-l", String(window.windowNumber),
          path.replacingOccurrences(of: ".png", with: "-\(theme)-window.png"),
        ]
        try? capture.run()
        capture.waitUntilExit()
      }
      guard let rep = view.bitmapImageRepForCachingDisplay(in: view.bounds) else {
        throw AppFailure.message("Could not capture native window")
      }
      view.cacheDisplay(in: view.bounds, to: rep)
      guard let png = rep.representation(using: .png, properties: [:]), png.count > 5000 else {
        throw AppFailure.message("The native window render is empty")
      }
      try png.write(
        to: URL(fileURLWithPath: path.replacingOccurrences(of: ".png", with: "-\(theme).png")))
    }
  }
}
