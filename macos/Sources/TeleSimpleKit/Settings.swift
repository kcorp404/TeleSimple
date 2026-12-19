import AppKit

import ServiceManagement

import SwiftUI

struct SettingsView: View {
  @EnvironmentObject var store: Store
  @Environment(\.dismiss) var dismiss
  @State private var syncing = Set<String>()
  @State private var lastSync = [String: Date]()
  @State private var tab = "Appearance"
  @State private var firstName = ""
  @State private var lastName = ""
  @State private var bio = ""
  @State private var username = ""
  @State private var passcode = ""
  @State private var proxyServer = ""
  @State private var proxyPort = "1080"
  @State private var proxyUser = ""
  @State private var proxyPassword = ""
  @State private var proxySecret = ""
  @State private var proxyType = "SOCKS5"
  @State private var proxies: [J] = []
  @State private var sessions: [J] = []
  @State private var blocked: [J] = []
  @State private var storage: J = .null
  @State private var devices: J = .null
  @State private var privacy: [String: String] = [:]
  @State private var scopes: [String: J] = [:]
  @State private var folderName = ""
  @State private var folderChats = Set<String>()
  var isTelegram: Bool { store.platform == "telegram" }
  let tabs = [
    "Profile", "Appearance", "Notifications", "Privacy", "Devices", "Calls", "Data & storage",
    "Proxy", "Folders", "Shortcuts", "Accounts",
  ]
  var body: some View {
    HStack(spacing: 0) {
      List(selection: $tab) { ForEach(tabs, id: \.self) { name in Text(name).tag(name) } }.frame(
        width: 165)
      VStack {
        HStack {
          Text(tab).font(.title2.bold())
          Spacer()
          Button("Done") { dismiss() }
        }.padding()
        Form {
          switch tab {
          case "Appearance": appearance
          case "Profile": profile
          case "Notifications": notifications
          case "Privacy": privacySettings
          case "Devices": deviceSessions
          case "Calls": callSettings
          case "Data & storage": dataSettings
          case "Proxy": proxySettings
          case "Folders": folderSettings
          case "Shortcuts": shortcuts
          default: accountSettings
          }
        }.formStyle(.grouped)
      }
    }.task(id: tab) { await load() }
  }
  var appearance: some View {
    Group {
      Picker("Theme", selection: string("theme", default: "system")) {
        Text("System").tag("system")
        Text("Light").tag("light")
        Text("Dark").tag("dark")
      }
      Picker("Accent", selection: string("accent", default: "blue")) {
        ForEach(["blue", "green", "purple", "pink", "orange", "red"], id: \.self) {
          Text($0.capitalized).tag($0)
        }
      }
      Picker("Message font size", selection: integer("fontSize", default: 14)) {
        ForEach([12, 14, 16, 18, 20], id: \.self) { Text("\($0) pt").tag(Int64($0)) }
      }
      Toggle("Compact conversation list", isOn: flag("compact"))
      Toggle("24-hour clock", isOn: flag("clock24"))
      Toggle("Keep running when the window closes", isOn: flag("closeToTray", default: true))
      Toggle("Start minimized", isOn: flag("startMinimized"))
      Toggle(
        "Open at login",
        isOn: Binding(
          get: { SMAppService.mainApp.status == .enabled },
          set: { enabled in
            do {
              if enabled {
                try SMAppService.mainApp.register()
              } else {
                try SMAppService.mainApp.unregister()
              }
            } catch { store.error = error.localizedDescription }
          }))
      Text(
        "Emoji uses Apple Color Emoji. Press Control–Command–Space for categories, search, recents and skin tones."
      ).font(.caption).foregroundStyle(.secondary)
    }
  }
  var profile: some View {
    Group {
      TextField("First name", text: $firstName)
      TextField("Last name", text: $lastName)
      TextField("About", text: $bio, axis: .vertical)
      HStack {
        Button("Save profile") {
          store.command(
            "setName", ["first_name": .string(firstName), "last_name": .string(lastName)])
          store.command("setBio", ["bio": .string(bio)])
        }
        Button("Change photo…") {
          let panel = NSOpenPanel()
          panel.allowedContentTypes = [.image]
          if panel.runModal() == .OK, let url = panel.url {
            store.command(
              "setProfilePhoto",
              [
                "photo": td(
                  "inputChatPhotoStatic",
                  ["photo": td("inputFileLocal", ["path": .string(url.path)])])
              ])
          }
        }
      }
      if isTelegram {
        TextField("Public username", text: $username)
        Button("Update username") { store.command("setUsername", ["username": .string(username)]) }
      }
    }
  }
  var notifications: some View {
    Group {
      TextField(
        "Quick reactions (space separated)",
        text: Binding(
          get: {
            let saved = store.settings["reactions-" + store.platform].items.map(\.text)
            return (saved.isEmpty ? ["👍", "❤️", "😂", "😮", "😢", "🙏"] : saved).joined(separator: " ")
          },
          set: {
            store.set(
              "reactions-" + store.platform,
              .array($0.split(separator: " ").map { J.string(String($0)) }))
          }))
      Toggle("Desktop notifications", isOn: flag("notifications", default: true))
      Toggle("Show message previews", isOn: flag("previews", default: true))
      Toggle("Play notification sounds", isOn: flag("sounds", default: true))
      Toggle("Quiet after the first notification in a chat for 10 minutes", isOn: flag("quiet"))
      Button("Allow macOS notifications") {
        Task { await DesktopServices.shared.requestNotifications() }
      }
      if isTelegram {
        ForEach(["PrivateChats", "GroupChats", "ChannelChats"], id: \.self) { scope in
          Section(scope.replacingOccurrences(of: "Chats", with: " chats")) {
            Toggle(
              "Muted",
              isOn: Binding(
                get: { (scopes[scope] ?? .null)["mute_for"].integer > 0 },
                set: { v in updateScope(scope, "mute_for", .int(v ? Int64(Int32.max) : 0)) }))
            Toggle(
              "Message previews",
              isOn: Binding(
                get: { (scopes[scope] ?? .null)["show_preview"].flag },
                set: { v in updateScope(scope, "show_preview", .bool(v)) }))
          }
        }
      }
    }
  }
  var privacySettings: some View {
    Group {
      Section("Local passcode") {
        SecureField("New passcode", text: $passcode)
        HStack {
          Button("Set passcode") {
            guard passcode.count >= 4 else {
              store.error = "Use at least four characters"
              return
            }
            let salt = UUID().uuidString
            store.settings["passcodeSalt"] = .string(salt)
            store.settings["passcodeHash"] = .string(Secrets.digest(passcode, salt: salt))
            store.saveSettings()
            passcode = ""
          }
          Button("Remove passcode") { store.set("passcodeHash", "") }.disabled(
            store.settings["passcodeHash"].text.isEmpty)
          Button("Lock now") {
            store.lock()
            dismiss()
          }
        }
        Picker("Automatically lock after", selection: integer("autolock", default: 300)) {
          Text("Never").tag(Int64(0))
          Text("1 minute").tag(Int64(60))
          Text("5 minutes").tag(Int64(300))
          Text("1 hour").tag(Int64(3600))
        }
      }
      if isTelegram {
        Section("Telegram privacy") {
          ForEach(
            [
              "ShowStatus", "ShowPhoneNumber", "ShowProfilePhoto", "AllowCalls", "AllowChatInvites",
              "AllowFindingByPhoneNumber", "ShowLinkInForwardedMessages",
            ], id: \.self
          ) { setting in
            Picker(
              settingLabel(setting),
              selection: Binding(
                get: { privacy[setting] ?? "Contacts" },
                set: { value in
                  privacy[setting] = value
                  let rule =
                    value == "Everyone"
                    ? "userPrivacySettingRuleAllowAll"
                    : value == "Nobody"
                      ? "userPrivacySettingRuleRestrictAll" : "userPrivacySettingRuleAllowContacts"
                  var rules = [td(rule)]
                  if value == "Contacts" { rules.append(td("userPrivacySettingRuleRestrictAll")) }
                  store.command(
                    "setUserPrivacySettingRules",
                    [
                      "setting": td("userPrivacySetting\(setting)"),
                      "rules": td("userPrivacySettingRules", ["rules": .array(rules)]),
                    ])
                })
            ) {
              Text("Everyone").tag("Everyone")
              Text("Contacts").tag("Contacts")
              Text("Nobody").tag("Nobody")
            }
          }
        }
      }
      Section("Blocked people") {
        ForEach(blocked, id: \.self) { sender in
          HStack {
            Text(
              sender["name"].text.isEmpty ? String(sender["user_id"].integer) : sender["name"].text)
            Spacer()
            Button("Unblock") {
              store.command(
                "setMessageSenderBlockList", ["sender_id": sender, "block_list": .null])
              blocked.removeAll { $0 == sender }
            }
          }
        }
      }
    }
  }
  var deviceSessions: some View {
    Group {
      if isTelegram {
        ForEach(sessions, id: \.self) { session in
          VStack(alignment: .leading) {
            Text("\(session["device_model"].text) · \(session["application_name"].text)")
              .fontWeight(.semibold)
            Text("\(session["ip_address"].text) · \(session["country"].text)").font(.caption)
            if session["is_current"].flag {
              Text("This Mac").foregroundStyle(.secondary)
            } else {
              Button("Terminate session", role: .destructive) {
                store.command("terminateSession", ["session_id": session["id"]])
                sessions.removeAll { $0 == session }
              }
            }
          }
        }
        Button("Terminate all other sessions…", role: .destructive) {
          confirm(
            "Sign out other Telegram devices?",
            detail: "Your current Mac session will stay connected."
          ) { store.command("terminateAllOtherSessions") }
        }
      } else {
        Text(
          "Manage linked devices in \(store.platform.capitalized) on your phone. This Mac appears as \(store.platform == "whatsapp" ? "Chrome (Mac OS)" : "TeleSimple (Mac)")."
        )
      }
    }
  }
  var callSettings: some View {
    Group {
      ForEach(["microphones", "speakers", "cameras"], id: \.self) { kind in
        Picker(kind.capitalized, selection: string(kind, default: "")) {
          Text("System default").tag("")
          ForEach(devices[kind].items, id: \.self) { device in
            Text(device["name"].text).tag(device["id"].text)
          }
        }
      }
      Button("Refresh devices") { Task { await load() } }
      Text(
        "Voice and video calls are available for Telegram private chats. WhatsApp calls are answered on your phone; Signal calls are unavailable, as on Windows."
      ).font(.caption).foregroundStyle(.secondary)
    }
  }
  var dataSettings: some View {
    Group {
      Toggle(
        "Enable automatic downloads",
        isOn: flag("autoDownload", default: true))
      Section("Automatic downloads by conversation") {
        ForEach(["Private", "Groups", "Channels"], id: \.self) { scope in
          Toggle("Photos · \(scope.lowercased())", isOn: flag("Photos" + scope, default: true))
          Toggle(
            "Videos · \(scope.lowercased())",
            isOn: flag("Videos" + scope, default: scope == "Private"))
          Toggle(
            "Files/audio · \(scope.lowercased())",
            isOn: flag("Files" + scope, default: scope == "Private"))
        }
        Toggle("Voice notes", isOn: flag("VoiceNotes", default: true))
        Toggle("Stickers and GIFs", isOn: flag("StickersAndGifs", default: true))
        Picker("Video size limit", selection: integer("maxVideoMB", default: 15)) {
          ForEach([5, 15, 25, 50], id: \.self) { Text("\($0) MB").tag(Int64($0)) }
        }
        Picker("File size limit", selection: integer("maxFileMB", default: 3)) {
          ForEach([1, 3, 10, 25], id: \.self) { Text("\($0) MB").tag(Int64($0)) }
        }
      }
      Text(
        "Cached files: \(ByteCountFormatter.string(fromByteCount:storage["files_size"].integer,countStyle:.file))"
      )
      Text(
        "Database: \(ByteCountFormatter.string(fromByteCount:storage["database_size"].integer,countStyle:.file))"
      )
      Button("Clear downloaded media cache…", role: .destructive) {
        confirm(
          "Clear media cache?",
          detail:
            "Your conversations and account sessions will be retained. Available media can be downloaded again."
        ) {
          store.command(
            "optimizeStorage",
            [
              "size": 0, "ttl": 0, "count": 0, "immunity_delay": 0, "file_types": .array([]),
              "chat_ids": .array([]), "exclude_chat_ids": .array([]),
              "return_deleted_file_statistics": true, "chat_limit": 0,
            ])
        }
      }
      Section("Downloads") {
        ForEach(store.downloaded, id: \.self) { f in
          HStack {
            Text(URL(fileURLWithPath: f["local"]["path"].text).lastPathComponent)
            Spacer()
            Button("Show in Finder") {
              NSWorkspace.shared.activateFileViewerSelecting([
                URL(fileURLWithPath: f["local"]["path"].text)
              ])
            }
          }
        }
      }
      Button("Show application data in Finder") { NSWorkspace.shared.open(Paths.root) }
    }
  }
  var proxySettings: some View {
    Group {
      if isTelegram {
        ForEach(proxies, id: \.self) { p in
          HStack {
            Text("\(p["server"].text):\(p["port"].integer)")
            Spacer()
            Button(p["is_enabled"].flag ? "Disable" : "Enable") {
              store.command(
                p["is_enabled"].flag ? "disableProxy" : "enableProxy", ["proxy_id": p["id"]])
            }
            Button("Remove") {
              store.command("removeProxy", ["proxy_id": p["id"]])
              proxies.removeAll { $0 == p }
            }
          }
        }
        Picker("Type", selection: $proxyType) {
          ForEach(["SOCKS5", "HTTP", "MTProto"], id: \.self) { Text($0) }
        }
        TextField("Server", text: $proxyServer)
        TextField("Port", text: $proxyPort)
        TextField("Username", text: $proxyUser)
        SecureField("Password", text: $proxyPassword)
        SecureField("MTProto secret", text: $proxySecret)
        Button("Add and enable") {
          let type =
            proxyType == "HTTP"
            ? td(
              "proxyTypeHttp",
              [
                "username": .string(proxyUser), "password": .string(proxyPassword),
                "http_only": false,
              ])
            : proxyType == "MTProto"
              ? td("proxyTypeMtproto", ["secret": .string(proxySecret)])
              : td(
                "proxyTypeSocks5",
                ["username": .string(proxyUser), "password": .string(proxyPassword)])
          store.command(
            "addProxy",
            [
              "server": .string(proxyServer), "port": .int(Int64(proxyPort) ?? 1080),
              "enable": true, "type": type,
            ])
        }
      } else {
        Text("Proxy settings apply to Telegram accounts.")
      }
    }
  }
  var folderSettings: some View {
    Group {
      if isTelegram {
        ForEach(store.folders, id: \.self) { f in
          HStack {
            Text(f["name"]["text"].text)
            Spacer()
            Button("Delete", role: .destructive) {
              store.command(
                "deleteChatFolder", ["chat_folder_id": f["id"], "leave_chat_ids": .array([])])
            }
          }
        }
        TextField("New folder name", text: $folderName)
        ForEach(
          store.chats.values.filter { $0.account == store.active }.sorted { $0.title < $1.title }
        ) { c in
          Toggle(
            c.title,
            isOn: Binding(
              get: { folderChats.contains(c.id) },
              set: { v in if v { folderChats.insert(c.id) } else { folderChats.remove(c.id) } }))
        }
        Button("Create folder") {
          store.command(
            "createChatFolder",
            [
              "folder": td(
                "chatFolder",
                [
                  "name": td(
                    "chatFolderName", ["text": .string(folderName), "animate_custom_emoji": false]),
                  "included_chat_ids": .array(
                    folderChats.compactMap { store.chats[$0].map { J.int($0.number) } }),
                  "pinned_chat_ids": .array([]), "excluded_chat_ids": .array([]),
                ])
            ])
        }.disabled(folderName.isEmpty)
      } else {
        Text("Chat folders are available for Telegram accounts.")
      }
    }
  }
  var shortcuts: some View {
    Group {
      Text("⌘N   New conversation")
      Text("⌘K   Search all conversations")
      Text("⌘F   Search current conversation")
      Text("⌘L   Lock TeleSimple")
      Text("⌘,   Settings")
      Text("⌘1–4   Switch accounts")
      Text("↑   Edit your last text message in an empty composer")
      Text("Control–⌘–Space   Emoji, recents and skin tones")
      Text(
        "Drag files into a conversation to attach them. Use the + menu to paste an image or send files."
      ).font(.caption).foregroundStyle(.secondary)
    }
  }
  var accountSettings: some View {
    Group {
      ForEach(store.accounts, id: \.self) { a in
        HStack {
          Text(a["platform"].text.capitalized)
          Text(a["id"].text).foregroundStyle(.secondary)
          Spacer()
          Button("Switch") {
            store.active = a["id"].text
            store.selected = nil
            dismiss()
          }
          Button("Unlink…", role: .destructive) {
            confirm(
              "Unlink this account?",
              detail:
                "The local account and its session will be removed. For Signal, also remove TeleSimple under Linked Devices on your phone."
            ) {
              Task {
                await store.perform {
                  let id = a["id"].text
                  _ = try await store.request("logOut", account: id)
                  _ = try await store.engine.call("account.remove", account: id)
                  store.accounts.removeAll { $0["id"].text == id }
                  store.chats = store.chats.filter { $0.value.account != id }
                  store.messages = store.messages.filter { !$0.key.hasPrefix(id + ":") }
                  store.active = store.accounts.first?["id"].text ?? ""
                }
              }
            }
          }
        }
      }
      if !isTelegram && !store.active.isEmpty {
        HStack {
          Button("Sync chat settings now") {
            let account = store.active
            syncing.insert(account)
            Task {
              defer { syncing.remove(account) }
              await store.perform {
                _ = try await store.engine.call("sync", account: account, timeout: 120)
                lastSync[account] = Date()
              }
            }
          }.disabled(syncing.contains(store.active))
          if syncing.contains(store.active) {
            ProgressView().controlSize(.small)
            Text("Syncing…")
          } else if let date = lastSync[store.active] {
            Text("Synced at \(date.formatted(date: .omitted, time: .standard))").foregroundStyle(
              .secondary)
          }
        }
      }
    }
  }
  func flag(_ key: String, default fallback: Bool = false) -> Binding<Bool> {
    Binding(
      get: { store.settings[key] == .null ? fallback : store.settings[key].flag },
      set: { store.set(key, .bool($0)) })
  }
  func string(_ key: String, default fallback: String) -> Binding<String> {
    Binding(
      get: { store.settings[key].text.isEmpty ? fallback : store.settings[key].text },
      set: { store.set(key, .string($0)) })
  }
  func integer(_ key: String, default fallback: Int64) -> Binding<Int64> {
    Binding(
      get: { store.settings[key] == .null ? fallback : store.settings[key].integer },
      set: { store.set(key, .int($0)) })
  }
  func settingLabel(_ s: String) -> String {
    [
      "ShowStatus": "Last seen & online", "ShowPhoneNumber": "Phone number",
      "ShowProfilePhoto": "Profile photo", "AllowCalls": "Calls",
      "AllowChatInvites": "Group invitations", "AllowFindingByPhoneNumber": "Find by phone number",
      "ShowLinkInForwardedMessages": "Forwarded-message link",
    ][s] ?? s
  }
  func updateScope(_ scope: String, _ key: String, _ value: J) {
    var settings = scopes[scope] ?? td("scopeNotificationSettings")
    settings[key] = value
    scopes[scope] = settings
    store.command(
      "setScopeNotificationSettings",
      ["scope": td("notificationSettingsScope\(scope)"), "notification_settings": settings])
  }
  func load() async {
    await store.perform {
      switch tab {
      case "Profile":
        let me = try await store.request("getMe")
        firstName = me["first_name"].text
        lastName = me["last_name"].text
        username = me["usernames"]["active_usernames"].items.first?.text ?? ""
        let full = try await store.request("getUserFullInfo", ["user_id": me["id"]])
        bio = full["bio"]["text"].text
      case "Devices":
        if isTelegram { sessions = try await store.request("getActiveSessions")["sessions"].items }
      case "Proxy":
        if isTelegram { proxies = try await store.request("getProxies")["proxies"].items }
      case "Calls":
        devices = try await store.engine.call("calls", args: .object(["command": "devices"]))
      case "Data & storage": storage = try await store.request("getStorageStatisticsFast")
      case "Privacy":
        if isTelegram {
          for setting in [
            "ShowStatus", "ShowPhoneNumber", "ShowProfilePhoto", "AllowCalls", "AllowChatInvites",
            "AllowFindingByPhoneNumber", "ShowLinkInForwardedMessages",
          ] {
            let r = try await store.request(
              "getUserPrivacySettingRules", ["setting": td("userPrivacySetting\(setting)")])
            let first = r["rules"].items.first?.type ?? ""
            privacy[setting] =
              first == "userPrivacySettingRuleAllowAll"
              ? "Everyone" : first == "userPrivacySettingRuleRestrictAll" ? "Nobody" : "Contacts"
          }
        }
        let r = try await store.request(
          "getBlockedMessageSenders",
          ["block_list": td("blockListMain"), "offset": 0, "limit": 100])
        blocked = r["senders"].items
      case "Notifications":
        if isTelegram {
          for scope in ["PrivateChats", "GroupChats", "ChannelChats"] {
            scopes[scope] = try await store.request(
              "getScopeNotificationSettings", ["scope": td("notificationSettingsScope\(scope)")])
          }
        }
      default: break
      }
    }
  }
}
