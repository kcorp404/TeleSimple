import AppKit
import CoreImage.CIFilterBuiltins
import SwiftUI
import UniformTypeIdentifiers

struct RootView: View {
  @EnvironmentObject var store: Store
  @State private var showAdd = false
  @State private var showSettings = false
  @State private var showNew = false
  @State private var showSearch = false
  @State private var showCalls = false
  @State private var passcode = ""
  @State private var wrongCode = false
  var body: some View {
    Group {
      if store.locked {
        VStack(spacing: 18) {
          Image(systemName: "lock.shield").font(.system(size: 48))
          Text("TeleSimple is locked").font(.title2)
          SecureField("Passcode", text: $passcode).frame(width: 240).onSubmit(unlock)
          Button("Unlock", action: unlock).keyboardShortcut(.defaultAction)
          if wrongCode { Text("Incorrect passcode").foregroundStyle(.red) }
        }.frame(maxWidth: .infinity, maxHeight: .infinity)
      } else if !store.ready {
        VStack(spacing: 16) {
          ProgressView()
          Text(store.progress)
        }.frame(maxWidth: .infinity, maxHeight: .infinity)
      } else if store.accounts.isEmpty {
        AccountChoice().frame(maxWidth: .infinity, maxHeight: .infinity)
      } else {
        NavigationSplitView {
          VStack(spacing: 0) {
            HStack {
              Text("Account").foregroundStyle(.secondary)
              Menu {
                ForEach(store.accounts, id: \.self) { a in
                  Button(a["name"].text.isEmpty ? a["platform"].text.capitalized : a["name"].text) {
                    store.active = a["id"].text
                  }
                }
              } label: {
                HStack {
                  let a = store.account(store.active)
                  Text(a["name"].text.isEmpty ? a["platform"].text.capitalized : a["name"].text)
                    .foregroundStyle(.primary)
                  Spacer()
                }
              }.menuStyle(.borderlessButton).padding(5).background(
                .quaternary, in: RoundedRectangle(cornerRadius: 5))
            }.padding()
            HStack {
              TextField("Search chats", text: $store.query).textFieldStyle(.roundedBorder)
              Button {
                showSearch = true
              } label: {
                Image(systemName: "magnifyingglass.circle")
              }.help("Search contacts, usernames and messages")
            }.padding(.horizontal)
            ScrollView(.horizontal, showsIndicators: false) {
              HStack {
                ForEach(["All", "Personal", "Groups", "Channels", "Unread"], id: \.self) { f in
                  Button(f) { store.filter = f }.buttonStyle(.borderless).foregroundStyle(
                    store.filter == f ? store.accent : .secondary)
                }
              }.padding(10)
            }
            if !store.folders.isEmpty {
              Picker("Folder", selection: $store.folder) {
                Text("All chats").tag(Int64(0))
                ForEach(store.folders, id: \.self) { f in
                  Text(f["name"]["text"].text).tag(f["id"].integer)
                }
              }.padding(.horizontal)
            }
            List(selection: $store.selected) {
              ForEach(store.visibleChats) { c in
                ChatRow(chat: c).tag(c.id).contextMenu { ChatMenu(chat: c) }
                  .onDrag { NSItemProvider(object: c.id as NSString) }
                  .onDrop(of: [UTType.text], delegate: ChatReorderDelegate(store: store, target: c))
              }
              Button(store.archive ? "Back to chats" : "Archived chats") { store.archive.toggle() }
                .buttonStyle(.plain).foregroundStyle(.secondary)
            }.listStyle(.sidebar)
            HStack {
              Text(store.connection[store.active] ?? "Connecting").font(.caption).foregroundStyle(
                .secondary)
              Spacer()
              Button {
                showSettings = true
              } label: {
                Image(systemName: "gearshape")
              }.help("Settings")
              Button {
                showNew = true
              } label: {
                Image(systemName: "square.and.pencil")
              }.help("New message")
              Button {
                showCalls = true
              } label: {
                Image(systemName: "phone")
              }.help("Call history")
            }.buttonStyle(.borderless).padding(12)
          }.navigationSplitViewColumnWidth(min: 260, ideal: 320, max: 450)
        } detail: {
          if let state = store.auth[store.active], state.type != "authorizationStateReady" {
            AuthView(state: state).id(store.active)
          } else if let c = store.current {
            ConversationView(chat: c).id(c.id)
          } else {
            ContentUnavailableView(
              "TeleSimple", systemImage: "bubble.left.and.bubble.right",
              description: Text("Choose a chat or start a new conversation."))
          }
        }
        .onChange(of: store.selected) { _, key in
          if let key, let c = store.chats[key] { store.select(c) }
        }
        .onChange(of: store.active) { _, _ in
          store.selected = nil
          store.folder = 0
        }
        .toolbar {
          ToolbarItem {
            Button {
              showAdd = true
            } label: {
              Label("Add account", systemImage: "person.badge.plus")
            }.disabled(store.accounts.count >= 4)
          }
        }
      }
    }
    .frame(minWidth: 880, minHeight: 600)
    .tint(store.accent).preferredColorScheme(store.appearance)
    .font(
      .system(
        size: CGFloat(
          store.settings["fontSize"].integer == 0 ? 14 : store.settings["fontSize"].integer))
    )
    .sheet(isPresented: $showAdd) { AccountChoice().padding(40).frame(width: 520) }
    .sheet(isPresented: $showSettings) { SettingsView().frame(width: 800, height: 650) }
    .sheet(isPresented: $showNew) { NewConversationView().frame(width: 560, height: 520) }
    .sheet(isPresented: $showSearch) { SearchView().frame(width: 700, height: 580) }
    .sheet(isPresented: $showCalls) { CallHistoryView().frame(width: 600, height: 550) }
    .alert(
      "TeleSimple",
      isPresented: Binding(
        get: { store.error != nil && !store.locked }, set: { if !$0 { store.error = nil } })
    ) {
      Button("OK") { store.error = nil }
    } message: {
      Text(store.error ?? "")
    }
    .safeAreaInset(edge: .bottom) {
      if !store.progress.isEmpty && store.ready {
        HStack {
          ProgressView().controlSize(.small)
          Text(store.progress).font(.caption)
          Spacer()
          Button {
            store.progress = ""
          } label: {
            Image(systemName: "xmark")
          }
        }.padding(8).background(.bar)
      }
    }
    .background(ActivityTracker { store.lastActivity = Date() })
    .onReceive(NotificationCenter.default.publisher(for: .telesimpleSettings)) { _ in
      showSettings = true
    }
    .onReceive(NotificationCenter.default.publisher(for: .telesimpleNew)) { _ in showNew = true }
    .onReceive(NotificationCenter.default.publisher(for: .telesimpleSearch)) { _ in
      showSearch = true
    }
  }
  func unlock() {
    wrongCode = !store.unlock(passcode)
    if !wrongCode { passcode = "" }
  }
}
struct AccountChoice: View {
  @EnvironmentObject var store: Store
  @Environment(\.dismiss) var dismiss
  var body: some View {
    VStack(spacing: 24) {
      Image(systemName: "bubble.left.and.bubble.right.fill").font(.system(size: 54))
        .foregroundStyle(store.accent)
      Text("Add an account").font(.largeTitle.bold())
      Text("Your conversations, together on your Mac.").foregroundStyle(.secondary)
      ForEach(["telegram", "whatsapp", "signal"], id: \.self) { platform in
        Button {
          Task {
            await store.add(platform)
            dismiss()
          }
        } label: {
          HStack {
            Image(systemName: platform == "telegram" ? "paperplane.fill" : "message.fill")
            Text(platform.capitalized)
            Spacer()
            Image(systemName: "chevron.right")
          }.padding(14)
        }.buttonStyle(.bordered).disabled(store.accounts.count >= 4)
      }
      Text(
        "WhatsApp and Signal connect as linked devices. Keep your phone available for setup. These integrations are unofficial."
      ).font(.caption).foregroundStyle(.secondary).multilineTextAlignment(.center)
    }.padding(32).frame(maxWidth: 480)
  }
}
struct AuthView: View {
  @EnvironmentObject var store: Store
  let state: J
  @State private var phone = ""
  @State private var code = ""
  @State private var password = ""
  @State private var name = ""
  @State private var lastName = ""
  @State private var email = ""
  @State private var recover = false
  @State private var busy = false
  var body: some View {
    VStack(spacing: 20) {
      Text("Connect \(store.platform.capitalized)").font(.largeTitle.bold())
      switch state.type {
      case "authorizationStateWaitTdlibParameters":
        Text(
          "Enter the API credentials from my.telegram.org. They are stored in your Mac Keychain."
        ).foregroundStyle(.secondary)
        TextField("API ID", text: $store.apiID)
        SecureField("API hash", text: $store.apiHash)
        Button("Continue") { Task { await store.saveAPI() } }
        Link(
          "Get Telegram API credentials", destination: URL(string: "https://my.telegram.org/apps")!)
      case "authorizationStateWaitPhoneNumber":
        TextField("Phone number, including country code", text: $phone)
        Button("Send code") {
          submit(
            "setAuthenticationPhoneNumber",
            ["phone_number": .string(phone), "settings": td("phoneNumberAuthenticationSettings")])
        }
        Button("Log in with QR code") {
          submit("requestQrCodeAuthentication", ["other_user_ids": .array([])])
        }
      case "authorizationStateWaitCode":
        Text("Enter the code Telegram sent to your devices or phone.")
        TextField("Authentication code", text: $code).onSubmit {
          submit("checkAuthenticationCode", ["code": .string(code)])
        }
        Button("Continue") { submit("checkAuthenticationCode", ["code": .string(code)]) }
        Button("Resend code") { submit("resendAuthenticationCode") }
      case "authorizationStateWaitPassword":
        Text(
          state["password_hint"].text.isEmpty
            ? "Two-step verification password" : "Hint: \(state["password_hint"].text)")
        if recover {
          TextField("Recovery code", text: $code)
          Button("Recover password") {
            submit(
              "recoverAuthenticationPassword",
              ["recovery_code": .string(code), "new_password": "", "new_hint": ""])
          }
        } else {
          SecureField("Password", text: $password)
          Button("Continue") {
            submit("checkAuthenticationPassword", ["password": .string(password)])
          }
          Button("Forgot password") {
            recover = true
            submit("requestAuthenticationPasswordRecovery")
          }
        }
      case "authorizationStateWaitEmailAddress":
        TextField("Email address", text: $email)
        Button("Send email code") {
          submit("setAuthenticationEmailAddress", ["email_address": .string(email)])
        }
      case "authorizationStateWaitEmailCode":
        TextField("Email code", text: $code)
        Button("Verify email") {
          submit(
            "checkAuthenticationEmailCode",
            ["code": td("emailAddressAuthenticationCode", ["code": .string(code)])])
        }
      case "authorizationStateWaitRegistration":
        TextField("First name", text: $name)
        TextField("Last name", text: $lastName)
        Text(state["terms_of_service"]["text"]["text"].text).font(.caption)
        Button("Accept terms and register") {
          submit(
            "registerUser",
            [
              "first_name": .string(name), "last_name": .string(lastName),
              "disable_notification": false,
            ])
        }
      case "authorizationStateWaitOtherDeviceConfirmation":
        if state["is_pairing_code"].flag {
          Text(state["link"].text).font(.largeTitle.monospaced()).textSelection(.enabled)
        } else if let image = qr(state["link"].text) {
          Image(nsImage: image).interpolation(.none).resizable().frame(width: 240, height: 240)
            .padding(14).background(.white).clipShape(RoundedRectangle(cornerRadius: 12))
        }
        Text(
          "Open \(store.platform.capitalized) on your phone, choose Linked Devices, then scan this code."
        ).multilineTextAlignment(.center)
        if store.platform == "whatsapp" {
          TextField("Or enter your phone number", text: $phone)
          Button("Get pairing code") {
            submit("setAuthenticationPhoneNumber", ["phone_number": .string(phone)])
          }
        }
      case "authorizationStateClosed":
        Text("This account is disconnected.")
        Button("Reconnect") {
          Task {
            _ = try? await store.engine.call("account.stop", account: store.active)
            await store.start(store.active)
          }
        }
      default:
        ProgressView()
        Text("Connecting…")
      }
      if busy { ProgressView() }
      Button("Remove this account", role: .destructive) {
        Task {
          await store.perform {
            _ = try await store.engine.call("account.remove", account: store.active)
            store.accounts.removeAll { $0["id"].text == store.active }
            store.active = store.accounts.first?["id"].text ?? ""
          }
        }
      }.padding(.top)
    }.textFieldStyle(.roundedBorder).frame(maxWidth: 400).padding(40).disabled(busy)
  }
  func submit(_ type: String, _ args: [String: J] = [:]) {
    busy = true
    Task {
      await store.perform { _ = try await store.request(type, args) }
      busy = false
    }
  }
  func qr(_ text: String) -> NSImage? {
    let filter = CIFilter.qrCodeGenerator()
    filter.message = Data(text.utf8)
    guard let ci = filter.outputImage?.transformed(by: CGAffineTransform(scaleX: 8, y: 8)),
      let cg = CIContext().createCGImage(ci, from: ci.extent)
    else { return nil }
    return NSImage(cgImage: cg, size: NSSize(width: ci.extent.width, height: ci.extent.height))
  }
}
struct Avatar: View {
  @EnvironmentObject var store: Store
  let chat: Chat
  var size: CGFloat = 42
  @State private var image: NSImage?
  var body: some View {
    Group {
      if let image {
        Image(nsImage: image).resizable().scaledToFill()
      } else {
        Circle().fill(store.accent.opacity(0.18)).overlay(
          Text(String(chat.title.prefix(2)).uppercased()).font(
            .system(size: size * 0.32, weight: .semibold)
          ).foregroundStyle(store.accent))
      }
    }
    .frame(width: size, height: size).clipShape(Circle())
    .task(id: chat.value["photo"]) {
      if store.account(chat.account)["platform"].text != "telegram" {
        if let result = try? await store.request(
          "getChatPhoto", ["chat_id": .int(chat.number)], account: chat.account)
        {
          image = NSImage(contentsOfFile: result["path"].text)
        }
        return
      }
      let file = chat.value["photo"]["small"]
      guard file["id"].integer > 0 else { return }
      if let result = try? await store.request(
        "downloadFile", ["file_id": file["id"], "priority": 1, "synchronous": true],
        account: chat.account)
      {
        image = NSImage(contentsOfFile: result["local"]["path"].text)
      }
    }
  }
}
struct ChatRow: View {
  @EnvironmentObject var store: Store
  let chat: Chat
  var body: some View {
    HStack(spacing: 10) {
      Avatar(chat: chat)
      VStack(alignment: .leading, spacing: 5) {
        HStack {
          Text(chat.title).fontWeight(.semibold).lineLimit(1)
          if chat.value["type"].type == "chatTypeSecret" {
            Image(systemName: "lock.fill").font(.caption2)
          }
          Spacer()
          Text(
            store.time(
              Date(timeIntervalSince1970: Double(chat.value["last_message"]["date"].integer)))
          ).font(.caption2).foregroundStyle(.secondary)
        }
        HStack {
          if let date = store.typing[chat.id], date > Date() {
            Text("typing…").foregroundStyle(store.accent)
          } else if !chat.value["draft_message"]["input_message_text"]["text"]["text"].text.isEmpty
          {
            Text("Draft: \(chat.value["draft_message"]["input_message_text"]["text"]["text"].text)")
              .foregroundStyle(.red)
          } else {
            Text(chat.preview).foregroundStyle(.secondary)
          }
          Spacer()
          if chat.muted {
            Image(systemName: "bell.slash.fill").font(.caption2).foregroundStyle(.secondary)
          }
          if chat.pinned {
            Image(systemName: "pin.fill").font(.caption2).foregroundStyle(.secondary)
          }
          if chat.unread > 0 || chat.value["is_marked_as_unread"].flag {
            Text(chat.unread > 0 ? String(chat.unread) : "•").font(.caption.bold()).padding(
              .horizontal, 6
            ).padding(.vertical, 2).background(
              chat.muted ? Color.secondary : store.accent, in: Capsule()
            ).foregroundStyle(.white)
          }
        }.font(.callout).lineLimit(1)
      }
    }.padding(.vertical, store.settings["compact"].flag ? 2 : 7)
  }
}
struct ChatMenu: View {
  @EnvironmentObject var store: Store
  let chat: Chat
  var body: some View {
    Button(chat.pinned ? "Unpin" : "Pin") {
      send(
        "toggleChatIsPinned",
        [
          "is_pinned": .bool(!chat.pinned),
          "chat_list": td(chat.archived ? "chatListArchive" : "chatListMain"),
        ])
    }
    Menu(chat.muted ? "Unmute / mute" : "Mute") {
      ForEach([0, 3600, 28800, 172800, Int(Int32.max)], id: \.self) { seconds in
        Button(
          seconds == 0
            ? "Unmute"
            : seconds == Int(Int32.max)
              ? "Forever" : seconds == 3600 ? "1 hour" : seconds == 28800 ? "8 hours" : "2 days"
        ) {
          send(
            "setChatNotificationSettings",
            [
              "notification_settings": td(
                "chatNotificationSettings",
                ["use_default_mute_for": false, "mute_for": .int(Int64(seconds))])
            ])
        }
      }
    }
    Button(chat.archived ? "Unarchive" : "Archive") {
      send("addChatToList", ["chat_list": td(chat.archived ? "chatListMain" : "chatListArchive")])
    }
    Button(chat.unread > 0 ? "Mark as read" : "Mark as unread") {
      if chat.unread > 0 {
        store.read(chat.id)
      } else {
        send("toggleChatIsMarkedAsUnread", ["is_marked_as_unread": true])
      }
    }
    if store.account(chat.account)["platform"].text == "telegram" {
      Menu("Add to folder") {
        ForEach(store.folders, id: \.self) { f in
          Button(f["name"]["text"].text) {
            Task {
              await store.perform {
                var folder = try await store.request(
                  "getChatFolder", ["chat_folder_id": f["id"]], account: chat.account)
                var ids = folder["included_chat_ids"].items
                if !ids.contains(.int(chat.number)) { ids.append(.int(chat.number)) }
                folder["included_chat_ids"] = .array(ids)
                _ = try await store.request(
                  "editChatFolder", ["chat_folder_id": f["id"], "folder": folder],
                  account: chat.account)
              }
            }
          }
        }
      }
    }
    Divider()
    Button("Block") {
      send(
        "setMessageSenderBlockList",
        [
          "sender_id": td("messageSenderUser", ["user_id": chat.value["type"]["user_id"]]),
          "block_list": td("blockListMain"),
        ])
    }
    Button("Clear history…", role: .destructive) {
      confirm(
        "Clear this chat’s history?",
        detail: "Messages will be removed from your local chat history."
      ) { send("deleteChatHistory", ["remove_from_chat_list": false, "revoke": false]) }
    }
    Button("Delete / leave…", role: .destructive) {
      confirm(
        "Remove this chat?",
        detail: "For groups and channels, you will also leave the conversation."
      ) {
        if ["chatTypeBasicGroup", "chatTypeSupergroup"].contains(chat.value["type"].type) {
          send("leaveChat")
        }
        send("deleteChatHistory", ["remove_from_chat_list": true, "revoke": false])
      }
    }
  }
  func send(_ type: String, _ args: [String: J] = [:]) {
    store.command(
      type, args.merging(["chat_id": .int(chat.number)]) { _, new in new }, account: chat.account)
  }
}
@MainActor func confirm(_ title: String, detail: String, action: () -> Void) {
  let alert = NSAlert()
  alert.messageText = title
  alert.informativeText = detail
  alert.alertStyle = .warning
  alert.addButton(withTitle: "Continue")
  alert.addButton(withTitle: "Cancel")
  if alert.runModal() == .alertFirstButtonReturn { action() }
}
struct ActivityTracker: NSViewRepresentable {
  var activity: () -> Void
  func makeNSView(context: Context) -> NSView {
    let view = NSView()
    context.coordinator.monitor = NSEvent.addLocalMonitorForEvents(matching: [
      .keyDown, .leftMouseDown, .scrollWheel,
    ]) { e in
      activity()
      return e
    }
    return view
  }
  func updateNSView(_ view: NSView, context: Context) {}
  func makeCoordinator() -> Coordinator { Coordinator() }
  final class Coordinator {
    var monitor: Any?
    deinit { if let monitor { NSEvent.removeMonitor(monitor) } }
  }
}
extension Notification.Name {
  static let telesimpleSettings = Notification.Name("TeleSimple.settings")
  static let telesimpleNew = Notification.Name("TeleSimple.new")
  static let telesimpleSearch = Notification.Name("TeleSimple.search")
}
