import AppKit

import SwiftUI

import UserNotifications

@MainActor final class Store: ObservableObject {
  let engine = Engine()
  @Published var accounts: [J] = []
  @Published var active = ""
  @Published var chats: [String: Chat] = [:]
  @Published var messages: [String: [Message]] = [:]
  @Published var users: [String: J] = [:]
  @Published var files: [String: J] = [:]
  @Published var auth: [String: J] = [:]
  @Published var connection: [String: String] = [:]
  @Published var folders: [J] = []
  @Published var selected: String?
  @Published var settings: J = .object([:])
  @Published var error: String?
  @Published var progress = "Starting the Rust messaging engine…"
  @Published var ready = false
  @Published var locked = false
  @Published var filter = "All"
  @Published var query = ""
  @Published var archive = false
  @Published var folder: Int64 = 0
  @Published var typing: [String: Date] = [:]
  @Published var downloaded: [J] = []
  @Published var focusedMessage: Int64?
  @Published var call: J = .null
  @Published var apiID = ""
  @Published var apiHash = ""
  var databaseKey = Data()
  var onNotify: ((Chat, Message) -> Void)?
  var onCall: ((String, J) -> Void)?
  var onNativeEvent: ((J) -> Void)?
  var onRead: ((String) -> Void)?
  var isFixture: Bool {
    ProcessInfo.processInfo.arguments.contains("--smoke-test")
      || ProcessInfo.processInfo.arguments.contains("--ui-fixture")
  }
  var draftTasks: [String: Task<Void, Never>] = [:]
  var loading = Set<String>()
  var initialUnread: [String: Int] = [:]
  var lastActivity = Date()
  private var timer: Timer?
  var current: Chat? { selected.flatMap { chats[$0] } }
  var platform: String { account(active)["platform"].text }
  var appearance: ColorScheme? {
    settings["theme"].text == "dark" ? .dark : settings["theme"].text == "light" ? .light : nil
  }
  var accent: Color {
    switch settings["accent"].text {
    case "green": return .green
    case "purple": return .purple
    case "pink": return .pink
    case "orange": return .orange
    case "red": return .red
    default: return .blue
    }
  }
  func time(_ date: Date) -> String {
    let f = DateFormatter()
    f.locale = Locale.current
    f.dateFormat = settings["clock24"].flag ? "HH:mm" : "h:mm a"
    return f.string(from: date)
  }
  func account(_ id: String) -> J { accounts.first { $0["id"].text == id } ?? .null }
  var visibleChats: [Chat] {
    chats.values.filter { c in
      guard c.account == active, c.archived == archive, !c.value["positions"].items.isEmpty else {
        return false
      }
      if folder != 0
        && !c.value["positions"].items.contains(where: {
          $0["list"]["chat_folder_id"].integer == folder
        })
      {
        return false
      }
      if !query.isEmpty && !c.title.localizedCaseInsensitiveContains(query)
        && !c.preview.localizedCaseInsensitiveContains(query)
      {
        return false
      }
      switch filter {
      case "Unread": return c.unread > 0 || c.value["is_marked_as_unread"].flag
      case "Personal": return ["chatTypePrivate", "chatTypeSecret"].contains(c.value["type"].type)
      case "Groups":
        return c.value["type"].type == "chatTypeBasicGroup"
          || (c.value["type"].type == "chatTypeSupergroup" && !c.value["type"]["is_channel"].flag)
      case "Channels": return c.value["type"]["is_channel"].flag
      default: return true
      }
    }.sorted {
      $0.pinned != $1.pinned
        ? $0.pinned : $0.order != $1.order ? $0.order > $1.order : $0.id < $1.id
    }
  }
  func boot() async {
    do {
      if isFixture {
        guard ProcessInfo.processInfo.environment["TELESIMPLE_HOME"] != nil,
          !FileManager.default.fileExists(
            atPath: Paths.root.appendingPathComponent("state.enc").path)
        else { throw AppFailure.message("Smoke tests require a fresh TELESIMPLE_HOME directory") }
        databaseKey = Data((0..<32).map { _ in UInt8.random(in: 0...255) })
      } else {
        databaseKey = try Secrets.key()
      }
      if !isFixture, let credentials = try Secrets.read("telegram-api"),
        let v = try? J.parse(credentials)
      {
        apiID = v["id"].text
        apiHash = v["hash"].text
      }
      engine.onEvent = { [weak self] event in self?.event(event) }
      try engine.start()
      let snapshot = try await engine.call(
        "initialize", args: .object(["key": .string(databaseKey.base64EncodedString())]))
      accounts = snapshot["accounts"].items
      settings = snapshot["settings"]
      active = accounts.first?["id"].text ?? ""
      locked = !settings["passcodeHash"].text.isEmpty
      ready = true
      for a in accounts { await start(a["id"].text) }
      progress = ""
      timer = Timer.scheduledTimer(withTimeInterval: 5, repeats: true) { [weak self] _ in
        Task { @MainActor in self?.tick() }
      }
      if ProcessInfo.processInfo.arguments.contains("--smoke-test") { await smokeTest() }
    } catch {
      self.error = error.localizedDescription
      progress = "Startup failed; your data has been preserved"
    }
  }
  func start(_ a: String) async {
    await perform { _ = try await self.engine.call("account.start", account: a, timeout: 900) }
  }
  func add(_ platform: String) async {
    await perform {
      let value = try await self.engine.call(
        "account.add", args: .object(["platform": .string(platform)]))
      self.accounts.append(value)
      self.active = value["id"].text
      self.selected = nil
      await self.start(self.active)
    }
  }
  func request(_ type: String, _ args: [String: J] = [:], account: String? = nil) async throws -> J
  {
    try await engine.call("td", account: account ?? active, args: td(type, args), timeout: 900)
  }
  func perform(_ action: () async throws -> Void) async {
    do { try await action() } catch { self.error = error.localizedDescription }
  }
  func command(_ type: String, _ args: [String: J] = [:], account: String? = nil) {
    guard !isFixture else { return }
    Task { await perform { _ = try await self.request(type, args, account: account) } }
  }
  func event(_ event: J) {
    let kind = event["event"].text
    if kind.hasPrefix("call") {
      onNativeEvent?(event)
      return
    }
    if kind == "progress" {
      progress = event["text"].text
      return
    }
    if kind == "error" {
      error = event["error"].text
      return
    }
    if kind == "helperStopped" {
      let a = event["account"].text
      Task {
        try? await Task.sleep(nanoseconds: 2_000_000_000)
        guard accounts.contains(where: { $0["id"].text == a }),
          auth[a]?.type != "authorizationStateClosed"
        else { return }
        _ = try? await engine.call("account.stop", account: a)
        await start(a)
      }
      return
    }
    if kind == "pollChanged" {
      let a = event["account"].text
      Task {
        _ = try? await request(
          "refreshPoll", ["chat_id": event["chat_id"], "message_id": event["message_id"]],
          account: a)
      }
      return
    }
    if kind == "groupChanged" {
      let a = event["account"].text
      Task {
        _ = try? await request(
          "getBasicGroupFullInfo", ["basic_group_id": event["chat_id"]], account: a)
      }
      return
    }
    if kind == "linkedCall" {
      if event["data"]["kind"].text == "offer" {
        progress = "Incoming WhatsApp call — answer on your phone"
      }
      return
    }
    guard kind == "update" else { return }
    let a = event["account"].text
    let u = event["data"]
    let cid = u["chat_id"].integer
    let key = "\(a):\(cid)"
    switch u.type {
    case "updateAuthorizationState":
      let state = u["authorization_state"]
      auth[a] = state
      if state.type == "authorizationStateWaitTdlibParameters" {
        Task { await configureTelegram(a) }
      }
      if state.type == "authorizationStateReady" {
        Task {
          await perform {
            await self.sessionReady(a)
            _ = try await self.request(
              "loadChats", ["chat_list": td("chatListMain"), "limit": 200], account: a)
            if self.account(a)["platform"].text == "telegram" {
              self.command(
                "loadChats", ["chat_list": td("chatListArchive"), "limit": 100], account: a)
            }
          }
        }
      }
    case "updateConnectionState":
      connection[a] = u["state"].type.replacingOccurrences(of: "connectionState", with: "")
    case "updateNewChat":
      let c = Chat(account: a, value: u["chat"])
      chats[c.id] = c
      if c.unread == 0 { onRead?(c.id) }
    case "updateDeleteChat":
      chats.removeValue(forKey: key)
      messages.removeValue(forKey: key)
      if selected == key { selected = nil }
    case "updateChatTitle": patch(key, ["title": u["title"]])
    case "updateChatPhoto": patch(key, ["photo": u["photo"]])
    case "updateChatLastMessage":
      patch(key, ["last_message": u["last_message"], "positions": u["positions"]])
    case "updateChatPosition":
      var positions = chats[key]?.value["positions"].items ?? []
      positions.removeAll { $0["list"] == u["position"]["list"] }
      positions.append(u["position"])
      patch(key, ["positions": .array(positions)])
    case "updateChatReadInbox":
      patch(
        key,
        [
          "unread_count": u["unread_count"],
          "last_read_inbox_message_id": u["last_read_inbox_message_id"],
        ])
      if u["unread_count"].integer == 0 { onRead?(key) }
    case "updateChatReadOutbox":
      patch(key, ["last_read_outbox_message_id": u["last_read_outbox_message_id"]])
    case "updateChatIsMarkedAsUnread": patch(key, ["is_marked_as_unread": u["is_marked_as_unread"]])
    case "updateChatNotificationSettings":
      patch(key, ["notification_settings": u["notification_settings"]])
    case "updateChatDraftMessage": patch(key, ["draft_message": u["draft_message"]])
    case "updateLinkedMessage":
      // Receipts, edits and reactions must never mark an unread conversation as read.
      let changed = Message(account: a, value: u["message"])
      let conversation = "\(a):\(changed.chat)"
      if let index = messages[conversation]?.firstIndex(where: { $0.id == changed.id }) {
        messages[conversation]?[index] = changed
      }
    case "updateNewMessage", "updateMessageSendSucceeded", "updateMessageSendFailed":
      let m = Message(account: a, value: u["message"])
      let mk = "\(a):\(m.chat)"
      // Keep unopened history in the Rust store. Opening a conversation pages it in.
      if m.value["_raw"]["_history"].flag && selected != mk && messages[mk] == nil { return }
      let existed = messages[mk]?.contains { $0.id == m.id } ?? false
      if u["old_message_id"].integer != 0 {
        messages[mk]?.removeAll { $0.id == u["old_message_id"].integer }
      }
      merge([m], into: mk)
      if !existed && !m.outgoing && !m.value["_raw"]["_history"].flag
        && account(a)["platform"].text != "telegram" && m.date.timeIntervalSinceNow > -60
        && (selected != mk || !NSApp.isActive || locked), let c = chats[mk]
      {
        onNotify?(c, m)
      }
      if selected == mk && NSApp.isActive && !locked && !m.value["_raw"]["_history"].flag {
        read(mk)
      }
    case "updateMessageContent":
      modifyMessage(key, u["message_id"].integer, ["content": u["new_content"]])
    case "updateMessageEdited":
      modifyMessage(key, u["message_id"].integer, ["edit_date": u["edit_date"]])
    case "updateMessageInteractionInfo":
      modifyMessage(key, u["message_id"].integer, ["interaction_info": u["interaction_info"]])
    case "updateMessageIsPinned":
      modifyMessage(key, u["message_id"].integer, ["is_pinned": u["is_pinned"]])
    case "updateDeleteMessages":
      let ids = Set(u["message_ids"].items.map(\.integer))
      messages[key]?.removeAll { ids.contains($0.id) }
    case "updateFile": files["\(a):\(u["file"]["id"].integer)"] = u["file"]
    case "updateUser": users["\(a):\(u["user"]["id"].integer)"] = u["user"]
    case "updateUserStatus":
      var user = users["\(a):\(u["user_id"].integer)"] ?? .object([:])
      user["status"] = u["status"]
      users["\(a):\(u["user_id"].integer)"] = user
    case "updateChatAction":
      if u["action"].type != "chatActionCancel" {
        typing[key] = Date().addingTimeInterval(6)
      } else {
        typing.removeValue(forKey: key)
      }
    case "updateChatFolders": folders = u["chat_folders"].items
    case "updateCall":
      call = u["call"]
      onCall?(a, call)
    case "updateNewCallSignalingData": onCall?(a, u)
    case "updateNotificationGroup": handleNotifications(a, u)
    case "error": error = u["message"].text
    default: break
    }
    refreshBadge()
  }
  func patch(_ key: String, _ fields: [String: J]) {
    guard var c = chats[key] else { return }
    c.value = c.value.merged(fields)
    chats[key] = c
  }
  func sessionReady(_ a: String) async {
    if let me = try? await request("getMe", account: a),
      let index = accounts.firstIndex(where: { $0["id"].text == a })
    {
      let name = "\(me["first_name"].text) \(me["last_name"].text)".trimmingCharacters(
        in: .whitespaces)
      accounts[index]["name"] = .string(name)
      if account(a)["platform"].text != "telegram" {
        accounts[index]["me"] = .string(me["phone_number"].text + "@s.whatsapp.net")
      }
      _ = try? await engine.call(
        "account.update", account: a, args: .object(["name": .string(name)]))
    }
    if account(a)["platform"].text == "telegram" {
      for (name, value) in [
        ("notification_group_count_max", td("optionValueInteger", ["value": 10])),
        ("notification_group_size_max", td("optionValueInteger", ["value": 3])),
        ("use_storage_optimizer", td("optionValueBoolean", ["value": true])),
      ] { command("setOption", ["name": .string(name), "value": value], account: a) }
    }
  }
  func modifyMessage(_ key: String, _ id: Int64, _ fields: [String: J]) {
    guard let index = messages[key]?.firstIndex(where: { $0.id == id }) else { return }
    messages[key]![index].value = messages[key]![index].value.merged(fields)
  }
  func merge(_ incoming: [Message], into key: String) {
    var byID = Dictionary(
      (messages[key] ?? []).map { ($0.id, $0) }, uniquingKeysWith: { _, new in new })
    for m in incoming { byID[m.id] = m }
    messages[key] = byID.values.sorted { $0.date != $1.date ? $0.date < $1.date : $0.id < $1.id }
  }
  func configureTelegram(_ a: String) async {
    guard let id = Int64(apiID), id > 0, apiHash.count == 32 else { return }
    let root = Paths.root.appendingPathComponent("accounts/\(a)")
    await perform {
      _ = try await self.request(
        "setTdlibParameters",
        [
          "database_directory": .string(root.appendingPathComponent("td").path),
          "files_directory": .string(root.appendingPathComponent("files").path),
          "database_encryption_key": .string(self.databaseKey.base64EncodedString()),
          "use_message_database": true, "use_chat_info_database": true, "use_file_database": true,
          "use_secret_chats": true, "api_id": .int(id), "api_hash": .string(self.apiHash),
          "system_language_code": "en", "device_model": "Mac",
          "system_version": .string(ProcessInfo.processInfo.operatingSystemVersionString),
          "application_version": "0.10.0",
        ], account: a)
    }
  }
  func saveAPI() async {
    await perform {
      guard Int(apiID) != nil, apiHash.count == 32 else {
        throw AppFailure.message("Enter a valid Telegram API ID and 32-character API hash")
      }
      try Secrets.write(
        "telegram-api", try J.object(["id": .string(apiID), "hash": .string(apiHash)]).data())
      await configureTelegram(active)
    }
  }
  func select(_ chat: Chat) {
    if let old = current {
      command("closeChat", ["chat_id": .int(old.number)], account: old.account)
    }
    initialUnread[chat.id] = Int(chat.unread)
    selected = chat.id
    active = chat.account
    if isFixture { return }
    focusedMessage = nil
    lastActivity = Date()
    command("openChat", ["chat_id": .int(chat.number)], account: chat.account)
    Task {
      await history(chat, older: false)
      read(chat.id)
    }
  }
  func history(_ chat: Chat, older: Bool, topic: Int64 = 0, newer: Bool = false) async {
    guard !loading.contains(chat.id) else { return }
    loading.insert(chat.id)
    defer { loading.remove(chat.id) }
    await perform {
      let result = try await self.request(
        "getChatHistory",
        [
          "chat_id": .int(chat.number),
          "from_message_id": .int(
            older
              ? (self.messages[chat.id]?.first?.id ?? 0)
              : newer ? (self.messages[chat.id]?.last?.id ?? 0) : 0),
          "offset": .int(newer ? -25 : 0), "limit": 50, "only_local": false,
        ], account: chat.account)
      self.merge(
        result["messages"].items.map { Message(account: chat.account, value: $0) }, into: chat.id)
    }
  }
  func read(_ key: String) {
    guard let c = chats[key], !locked else { return }
    var ids = (messages[key] ?? []).suffix(100).filter { !$0.outgoing }.map { J.int($0.id) }
    if ids.isEmpty && c.value["last_message"]["id"].integer > 0 {
      ids = [c.value["last_message"]["id"]]
    }
    onRead?(key)
    if !ids.isEmpty {
      command(
        "viewMessages",
        [
          "chat_id": .int(c.number), "message_ids": .array(ids), "force_read": true,
          "source": td("messageSourceChatHistory"),
        ], account: c.account)
    }
  }
  func jump(_ id: Int64, chat: Chat) {
    Task {
      await perform {
        if !(messages[chat.id] ?? []).contains(where: { $0.id == id }) {
          let result = try await request(
            "getChatHistory",
            [
              "chat_id": .int(chat.number), "from_message_id": .int(id), "offset": -25, "limit": 50,
              "only_local": false,
            ], account: chat.account)
          merge(
            result["messages"].items.map { Message(account: chat.account, value: $0) },
            into: chat.id)
        }
        focusedMessage = id
      }
    }
  }
  func draft(_ text: String, chat: Chat) {
    draftTasks[chat.id]?.cancel()
    draftTasks[chat.id] = Task {
      try? await Task.sleep(nanoseconds: 700_000_000)
      guard !Task.isCancelled else { return }
      command(
        "setChatDraftMessage",
        [
          "chat_id": .int(chat.number),
          "draft_message": text.isEmpty
            ? .null
            : td(
              "draftMessage",
              ["input_message_text": td("inputMessageText", ["text": formatted(text)])]),
        ], account: chat.account)
    }
  }
  func send(
    _ text: String, chat: Chat, reply: Message? = nil, edit: Message? = nil, paths: [URL] = [],
    asFile: Bool = false, silent: Bool = false, schedule: Date? = nil, topic: Int64 = 0,
    voice: Bool = false, voiceDuration: Int64 = 0, voiceWaveform: Data = Data()
  ) async throws {
    var ft = formatted(text)
    do {
      ft = try await engine.call(
        "td.execute",
        args: td(
          "parseMarkdown",
          ["text": formatted(text)]))
    }
    if let edit {
      let type = edit.content.type == "messageText" ? "editMessageText" : "editMessageCaption"
      _ = try await request(
        type,
        [
          "chat_id": .int(chat.number), "message_id": .int(edit.id),
          "input_message_content": td("inputMessageText", ["text": ft]), "caption": ft,
        ], account: chat.account)
      return
    }
    var options: [String: J] = ["disable_notification": .bool(silent)]
    if let schedule {
      options["scheduling_state"] = td(
        "messageSchedulingStateSendAtDate",
        ["send_date": .int(Int64(schedule.timeIntervalSince1970))])
    }
    var contents: [J] = []
    for url in paths {
      let ext = url.pathExtension.lowercased()
      var kind = "Document"
      var key = "document"
      if voice {
        kind = "VoiceNote"
        key = "voice_note"
      } else if !asFile && ["png", "jpg", "jpeg", "heic", "webp"].contains(ext) {
        kind = "Photo"
        key = "photo"
      } else if !asFile && ["mp4", "mov", "m4v"].contains(ext) {
        kind = "Video"
        key = "video"
      } else if !asFile && ext == "gif" {
        kind = "Animation"
        key = "animation"
      } else if !asFile && ["mp3", "m4a", "flac", "wav"].contains(ext) {
        kind = "Audio"
        key = "audio"
      }
      var source = url
      if kind == "Animation" && account(chat.account)["platform"].text != "telegram" {
        let converted = try await engine.call(
          "media.convert", args: .object(["path": .string(url.path), "video": true]), timeout: 300)
        source = URL(fileURLWithPath: converted["path"].text)
      }
      var metadata = await mediaMetadata(
        source, video: ["Video", "Animation", "Audio"].contains(kind))
      metadata[key] = td("inputFileLocal", ["path": .string(source.path)])
      metadata["caption"] = contents.isEmpty ? splitFormatted(ft, limit: 1024)[0] : formatted("")
      metadata["supports_streaming"] = true
      if voice {
        metadata["duration"] = .int(voiceDuration)
        metadata["waveform"] = .string(voiceWaveform.base64EncodedString())
      }
      contents.append(td("inputMessage\(kind)", metadata))
    }
    if contents.isEmpty {
      let preview =
        account(chat.account)["platform"].text == "telegram"
        ? [:] : await outgoingLinkPreview(ft["text"].text)
      contents = splitFormatted(ft).enumerated().map { index, part in
        td(
          "inputMessageText",
          ["text": part, "link_preview_options": .null, "clear_draft": true].merging(
            index == 0 ? preview : [:]
          ) { _, new in new })
      }
    } else if ft["text"].text.utf16.count > 1024 {
      let overflow = splitFormatted(ft, limit: 1024).dropFirst().map {
        td("inputMessageText", ["text": $0])
      }
      contents.append(contentsOf: overflow)
    }
    var args: [String: J] = [
      "chat_id": .int(chat.number), "options": td("messageSendOptions", options),
      "reply_to": reply.map { td("inputMessageReplyToMessage", ["message_id": .int($0.id)]) }
        ?? .null, "message_thread_id": .int(topic),
    ]
    // TDLib limits albums to 10 items. Singles and non-album attachments use the same queue.
    if contents.count > 1 && contents.count <= 10
      && contents.allSatisfy({ ["inputMessagePhoto", "inputMessageVideo"].contains($0.type) })
    {
      args["input_message_contents"] = .array(contents)
      let r = try await request("sendMessageAlbum", args, account: chat.account)
      merge(r["messages"].items.map { Message(account: chat.account, value: $0) }, into: chat.id)
    } else {
      for content in contents {
        args["input_message_content"] = content
        let r = try await request("sendMessage", args, account: chat.account)
        merge([Message(account: chat.account, value: r)], into: chat.id)
      }
    }
    draft("", chat: chat)
  }
  func download(_ m: Message) async throws -> URL {
    let file = files["\(m.account):\(m.file["id"].integer)"] ?? m.file
    if file["local"]["is_downloading_completed"].flag {
      return URL(fileURLWithPath: file["local"]["path"].text)
    }
    let result = try await request(
      "downloadFile", ["file_id": file["id"], "priority": 32, "synchronous": true],
      account: m.account)
    files["\(m.account):\(result["id"].integer)"] = result
    downloaded.append(result)
    guard !result["local"]["path"].text.isEmpty else {
      throw AppFailure.message("Download is pending. Try again when it completes.")
    }
    return URL(fileURLWithPath: result["local"]["path"].text)
  }
  func saveSettings() {
    Task { await perform { _ = try await self.engine.call("settings", args: self.settings) } }
  }
  func set(_ key: String, _ value: J) {
    settings[key] = value
    saveSettings()
  }
  func tick() {
    let seconds = settings["autolock"].integer
    if seconds > 0 && Date().timeIntervalSince(lastActivity) > Double(seconds)
      && !settings["passcodeHash"].text.isEmpty
    {
      lock()
    }
    typing = typing.filter { $0.value > Date() }
    refreshBadge()
  }
  func lock() {
    guard !settings["passcodeHash"].text.isEmpty else { return }
    locked = true
    UNUserNotificationCenter.current().removeAllDeliveredNotifications()
    NSApp?.dockTile.badgeLabel = nil
  }
  func unlock(_ passcode: String) -> Bool {
    guard
      Secrets.digest(passcode, salt: settings["passcodeSalt"].text) == settings["passcodeHash"].text
    else { return false }
    locked = false
    lastActivity = Date()
    return true
  }
  func refreshBadge() {
    let count = chats.values.filter { !$0.muted }.reduce(0) { $0 + $1.unread }
    NSApp?.dockTile.badgeLabel = locked || count == 0 ? nil : String(count)
  }
  func handleNotifications(_ a: String, _ u: J) {
    for item in u["added_notifications"].items {
      if item["type"].type == "notificationTypeNewMessage",
        let chat = chats["\(a):\(u["chat_id"].integer)"]
      {
        onNotify?(chat, Message(account: a, value: item["type"]["message"]))
      }
    }
  }
  func smokeTest() async {
    do {
      let v = try await engine.call("td.execute", args: td("getOption", ["name": "version"]))
      guard !v["value"].text.isEmpty else { throw AppFailure.message("TDLib version check failed") }
      guard
        let manifest = Bundle.main.url(forResource: "parity", withExtension: "json")
          ?? Bundle.module.url(
            forResource: "parity", withExtension: "json", subdirectory: "Resources")
      else { throw AppFailure.message("The application manifest is missing") }
      _ = try J.parse(Data(contentsOf: manifest))
      let protocolValue = try await engine.call("calls", args: .object(["command": "protocol"]))
      guard !protocolValue["library_versions"].items.isEmpty else {
        throw AppFailure.message("The native call engine did not load")
      }
      try await renderSmokeFixture()
      print("Native Swift frontend and Rust/TDLib IPC smoke test passed")
      _ = try await engine.call("shutdown")
      NSApp.terminate(nil)
    } catch {
      print("Smoke test failed: \(error)")
      exit(1)
    }
  }
}
