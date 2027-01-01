import AVFoundation
import AppKit
import Network
import SwiftUI
import UserNotifications

@MainActor final class DesktopServices: NSObject, UNUserNotificationCenterDelegate {
  static let shared = DesktopServices()
  weak var store: Store?
  var status: NSStatusItem?
  var callController: CallController?
  var notificationTimes: [String: Date] = [:]
  var seen = Set<String>()
  var network: NWPathMonitor?
  func configure(_ store: Store) {
    self.store = store
    UNUserNotificationCenter.current().delegate = self
    let reply = UNTextInputNotificationAction(
      identifier: "reply", title: "Reply", options: [], textInputButtonTitle: "Send",
      textInputPlaceholder: "Message")
    let read = UNNotificationAction(identifier: "read", title: "Mark as read", options: [])
    UNUserNotificationCenter.current().setNotificationCategories([
      UNNotificationCategory(
        identifier: "message", actions: [reply, read], intentIdentifiers: [], options: [])
    ])
    store.onNotify = { [weak self] c, m in self?.notify(c, m) }
    store.onRead = { key in
      let center = UNUserNotificationCenter.current()
      center.getDeliveredNotifications { items in
        center.removeDeliveredNotifications(
          withIdentifiers: items.filter { $0.request.content.threadIdentifier == key }.map {
            $0.request.identifier
          })
      }
    }
    callController = CallController(store: store)
    store.onCall = { [weak self] a, v in self?.callController?.update(a, v) }
    store.onNativeEvent = { [weak self] v in self?.callController?.native(v) }
    let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
    item.button?.image = NSImage(
      systemSymbolName: "bubble.left.and.bubble.right", accessibilityDescription: "TeleSimple")
    let menu = NSMenu()
    menu.addItem(withTitle: "Open TeleSimple", action: #selector(show), keyEquivalent: "").target =
      self
    menu.addItem(withTitle: "Lock", action: #selector(lock), keyEquivalent: "").target = self
    menu.addItem(.separator())
    menu.addItem(withTitle: "Quit TeleSimple", action: #selector(quit), keyEquivalent: "q").target =
      self
    item.menu = menu
    status = item
    let monitor = NWPathMonitor()
    monitor.pathUpdateHandler = { path in
      Task { @MainActor in
        guard let store = self.store else { return }
        for a in store.accounts {
          let id = a["id"].text
          if a["platform"].text == "telegram" {
            store.command(
              "setNetworkType",
              ["type": td(path.status == .satisfied ? "networkTypeOther" : "networkTypeNone")],
              account: id)
          } else if path.status == .satisfied {
            Task { _ = try? await store.engine.call("sync", account: id) }
          }
        }
      }
    }
    monitor.start(queue: DispatchQueue(label: "TeleSimple.network"))
    network = monitor
  }
  func requestNotifications() async {
    do {
      _ = try await UNUserNotificationCenter.current().requestAuthorization(options: [
        .alert, .sound, .badge,
      ])
    } catch { store?.error = error.localizedDescription }
  }
  func notify(_ chat: Chat, _ message: Message) {
    guard let store, store.settings["notifications"] != .bool(false), !message.outgoing else {
      return
    }
    let id = "\(chat.id):\(message.id)"
    guard !seen.contains(id) else { return }
    seen.insert(id)
    if seen.count > 10000 {
      seen.removeAll(keepingCapacity: true)
      seen.insert(id)
    }
    let mentionsMe =
      message.value["contains_unread_mention"].flag
      || message.value["_raw"]["mentions"].items.contains {
        $0.text == store.account(chat.account)["me"].text
      }
    guard !chat.muted || mentionsMe else { return }
    if store.settings["quiet"].flag, let last = notificationTimes[chat.id],
      Date().timeIntervalSince(last) < 600
    {
      return
    }
    notificationTimes[chat.id] = Date()
    let content = UNMutableNotificationContent()
    content.title = store.locked ? "TeleSimple" : chat.title
    content.body =
      store.locked || store.settings["previews"] == .bool(false) ? "New message" : message.preview
    content.categoryIdentifier = store.locked ? "" : "message"
    content.threadIdentifier = chat.id
    content.userInfo = [
      "account": chat.account, "chat": String(chat.number), "message": String(message.id),
    ]
    if store.settings["sounds"] != .bool(false) { content.sound = .default }
    UNUserNotificationCenter.current().add(
      UNNotificationRequest(identifier: id, content: content, trigger: nil))
  }
  nonisolated func userNotificationCenter(
    _ center: UNUserNotificationCenter, didReceive response: UNNotificationResponse,
    withCompletionHandler completionHandler: @escaping () -> Void
  ) {
    Task { @MainActor in
      defer { completionHandler() }
      guard let store = self.store else { return }
      let data = response.notification.request.content.userInfo
      guard let a = data["account"] as? String, let c = Int64(data["chat"] as? String ?? ""),
        let chat = store.chats["\(a):\(c)"]
      else { return }
      if store.locked {
        self.show()
        return
      }
      switch response.actionIdentifier {
      case "reply":
        if let input = response as? UNTextInputNotificationResponse {
          await store.perform { try await store.send(input.userText, chat: chat) }
        }
      case "read": store.read(chat.id)
      default:
        store.active = a
        store.select(chat)
        self.show()
      }
    }
  }
  @objc func show() {
    NSApp.activate(ignoringOtherApps: true)
    NSApp.windows.first(where: { $0.identifier?.rawValue != "TeleSimple.call" })?
      .makeKeyAndOrderFront(nil)
  }
  @objc func lock() { store?.lock() }
  @objc func quit() { NSApp.terminate(nil) }
}
@MainActor final class AppDelegate: NSObject, NSApplicationDelegate, NSWindowDelegate {
  func applicationDidFinishLaunching(_ notification: Notification) {
    DispatchQueue.main.async {
      for window in NSApp.windows { window.delegate = self }
      if DesktopServices.shared.store?.settings["startMinimized"].flag == true { NSApp.hide(nil) }
    }
  }
  func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool
  {
    DesktopServices.shared.show()
    return true
  }
  func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { false }
  func windowShouldClose(_ sender: NSWindow) -> Bool {
    if DesktopServices.shared.store?.settings["closeToTray"] != .bool(false) {
      sender.orderOut(nil)
      return false
    }
    return true
  }
  func applicationWillTerminate(_ notification: Notification) {
    DesktopServices.shared.store?.engine.stop()
  }
}
public struct TeleSimpleApplication: App {
  @NSApplicationDelegateAdaptor(AppDelegate.self) private var delegate
  @StateObject private var store = Store()
  public init() {
    if let id = Bundle.main.bundleIdentifier,
      !ProcessInfo.processInfo.arguments.contains("--smoke-test"),
      let other = NSRunningApplication.runningApplications(withBundleIdentifier: id).first(where: {
        $0.processIdentifier != ProcessInfo.processInfo.processIdentifier
      })
    {
      other.activate(options: [.activateAllWindows])
      exit(0)
    }
  }
  public var body: some Scene {
    WindowGroup("TeleSimple") {
      RootView().environmentObject(store).task {
        guard !store.ready else { return }
        DesktopServices.shared.configure(store)
        await store.boot()
      }
      .onReceive(NotificationCenter.default.publisher(for: .telesimpleCall)) { event in
        guard let c = event.userInfo?["chat"] as? Chat else { return }
        Task {
          await DesktopServices.shared.callController?.start(
            c, video: event.userInfo?["video"] as? Bool ?? false)
        }
      }
      .onReceive(NotificationCenter.default.publisher(for: .telesimpleReport)) { event in
        guard let a = event.userInfo?["account"] as? String,
          let c = event.userInfo?["chat"] as? Int64, let ids = event.userInfo?["ids"] as? [Int64]
        else { return }
        Task { await report(store, a, c, ids) }
      }
    }.defaultSize(width: 1140, height: 780)
      .commands {
        CommandGroup(replacing: .appSettings) {
          Button("Settings…") {
            NotificationCenter.default.post(name: .telesimpleSettings, object: nil)
          }.keyboardShortcut(",", modifiers: .command)
        }
        CommandGroup(replacing: .newItem) {
          Button("New conversation") {
            NotificationCenter.default.post(name: .telesimpleNew, object: nil)
          }.keyboardShortcut("n", modifiers: .command)
        }
        CommandMenu("Conversations") {
          Button("Search") { NotificationCenter.default.post(name: .telesimpleSearch, object: nil) }
            .keyboardShortcut("k", modifiers: .command)
          Button("Lock") { store.lock() }.keyboardShortcut("l", modifiers: .command)
          ForEach(0..<4, id: \.self) { index in
            Button("Account \(index+1)") {
              if store.accounts.indices.contains(index) {
                store.active = store.accounts[index]["id"].text
                store.selected = nil
              }
            }.keyboardShortcut(KeyEquivalent(Character(String(index + 1))), modifiers: .command)
          }
        }
      }
  }
}
@MainActor func report(_ store: Store, _ a: String, _ c: Int64, _ ids: [Int64]) async {
  await store.perform {
    var option: J = ""
    var text: J = ""
    for _ in 0..<10 {
      let result = try await store.request(
        "reportChat",
        [
          "chat_id": .int(c), "message_ids": .array(ids.map(J.int)), "option_id": option,
          "text": text,
        ], account: a)
      if result.type == "reportChatResultOk" { return }
      let alert = NSAlert()
      alert.messageText =
        result["title"].text.isEmpty ? "Report conversation" : result["title"].text
      let choices = result["options"].items
      if !choices.isEmpty {
        for choice in choices { alert.addButton(withTitle: choice["text"].text) }
        alert.addButton(withTitle: "Cancel")
        let index =
          alert.runModal().rawValue - NSApplication.ModalResponse.alertFirstButtonReturn.rawValue
        guard choices.indices.contains(index) else { return }
        option = choices[index]["id"]
      } else {
        let field = NSTextField(frame: NSRect(x: 0, y: 0, width: 350, height: 70))
        field.placeholderString = "Tell Telegram what happened"
        alert.accessoryView = field
        alert.addButton(withTitle: "Submit report")
        alert.addButton(withTitle: "Cancel")
        guard alert.runModal() == .alertFirstButtonReturn else { return }
        text = .string(field.stringValue)
        option = result["option_id"]
      }
    }
  }
}
extension Notification.Name {
  static let telesimpleCall = Notification.Name("TeleSimple.call")
  static let telesimpleReport = Notification.Name("TeleSimple.report")
}
