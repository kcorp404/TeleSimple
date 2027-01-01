import AppKit

import SwiftUI

import UniformTypeIdentifiers

struct ConversationView: View {
  @EnvironmentObject var store: Store
  let chat: Chat
  @State private var text = ""
  @State private var reply: Message?
  @State private var edit: Message?
  @State private var attachments: [URL] = []
  @State private var asFile = false
  @State private var sending = false
  @State private var info = false
  @State private var search = false
  @State private var query = ""
  @State private var results: [Message] = []
  @State private var selection = Set<Int64>()
  @State private var showForward = false
  @State private var scheduled = false
  @State private var scheduleDate = Date().addingTimeInterval(3600)
  @State private var showSchedule = false
  @State private var showLibrary = false
  @State private var showTopics = false
  @State private var topic: J = .null
  @State private var pinned: Message?
  @State private var silent = false
  @State private var showPoll = false
  @StateObject private var recorder = VoiceRecorder()
  @FocusState private var composerFocus: Bool
  var history: [Message] { search && !query.isEmpty ? results : store.messages[chat.id] ?? [] }
  var isTelegram: Bool { store.account(chat.account)["platform"].text == "telegram" }
  var unreadStart: Int64? {
    let count = store.initialUnread[chat.id] ?? 0
    return count > 0 ? history.filter { !$0.outgoing }.suffix(count).first?.id : nil
  }
  func chooseReply(_ direction: Int) {
    guard !history.isEmpty else { return }
    let current = reply.flatMap { m in history.firstIndex { $0.id == m.id } } ?? history.count
    let index = min(history.count - 1, max(0, current + direction))
    reply = history[index]
    edit = nil
  }
  var body: some View {
    VStack(spacing: 0) {
      HStack(spacing: 12) {
        Avatar(chat: chat, size: 38).onTapGesture { info = true }
        VStack(alignment: .leading) {
          Text(chat.title).font(.headline)
          Text(
            store.typing[chat.id].map {
              $0 > Date() ? "typing…" : store.account(chat.account)["platform"].text.capitalized
            } ?? store.account(chat.account)["platform"].text.capitalized
          ).font(.caption).foregroundStyle(.secondary)
        }.onTapGesture { info = true }
        Spacer()
        if isTelegram && chat.value["type"].type == "chatTypePrivate" {
          Button {
            NotificationCenter.default.post(
              name: .telesimpleCall, object: nil, userInfo: ["chat": chat, "video": false])
          } label: {
            Image(systemName: "phone")
          }
          Button {
            NotificationCenter.default.post(
              name: .telesimpleCall, object: nil, userInfo: ["chat": chat, "video": true])
          } label: {
            Image(systemName: "video")
          }
        }
        Button {
          search.toggle()
        } label: {
          Image(systemName: "magnifyingglass")
        }.keyboardShortcut("f", modifiers: .command)
        Button {
          info = true
        } label: {
          Image(systemName: "info.circle")
        }
        Menu {
          ChatMenu(chat: chat)
          Divider()
          if isTelegram {
            Button("Topics") { showTopics = true }
            Button("Scheduled messages") { scheduled = true }
          }
          Button("Export chat as text…", action: export)
        } label: {
          Image(systemName: "ellipsis.circle")
        }
      }.buttonStyle(.borderless).padding(14).background(.bar)
      if search {
        HStack {
          TextField("Search this conversation", text: $query).onSubmit(searchMessages)
          Button("Search", action: searchMessages)
          Button("Close") {
            search = false
            query = ""
          }
        }.padding(10)
      }
      if topic != .null {
        HStack {
          Text("Topic: \(topic["info"]["name"].text)")
          Spacer()
          Button("All messages") {
            topic = .null
            Task { await store.history(chat, older: false) }
          }
        }.padding(8).background(store.accent.opacity(0.1))
      }
      if let pin = pinned {
        Button {
          store.focusedMessage = pin.id
        } label: {
          HStack {
            Image(systemName: "pin.fill")
            Text(pin.preview).lineLimit(1)
            Spacer()
            Image(systemName: "chevron.up")
          }
        }.buttonStyle(.plain).padding(10).background(store.accent.opacity(0.1))
      }
      ScrollViewReader { proxy in
        ScrollView {
          LazyVStack(spacing: store.settings["compact"].flag ? 4 : 10) {
            Button("Load older messages") { Task { await store.history(chat, older: true) } }.font(
              .caption
            ).padding(10)
            ForEach(Array(history.enumerated()), id: \.element.id) { index, m in
              if index == 0
                || !Calendar.current.isDate(history[index - 1].date, inSameDayAs: m.date)
              {
                Text(m.date, style: .date).font(.caption).foregroundStyle(.secondary).padding(
                  .vertical, 10)
              }
              if m.id == unreadStart {
                Text("Unread messages").font(.caption.bold()).foregroundStyle(store.accent).padding(
                  .vertical, 8)
              }
              MessageRow(
                message: m, selected: selection.contains(m.id),
                reply: {
                  reply = m
                  composerFocus = true
                },
                edit: {
                  edit = m
                  text = m.text["text"].text
                  composerFocus = true
                },
                toggleSelect: {
                  if selection.contains(m.id) {
                    selection.remove(m.id)
                  } else {
                    selection.insert(m.id)
                  }
                },
                forward: {
                  selection = [m.id]
                  showForward = true
                }
              )
              .id(m.id)
            }
            if store.focusedMessage != nil {
              Button("Load newer messages") {
                Task { await store.history(chat, older: false, newer: true) }
              }.font(.caption).padding(8)
            }
            Color.clear.frame(height: 1).id("bottom")
          }.padding(16)
        }.background(Color(nsColor: .windowBackgroundColor)).onChange(
          of: store.messages[chat.id]?.last?.id
        ) { _, _ in
          if !search { proxy.scrollTo("bottom", anchor: .bottom) }
        }
        .onChange(of: store.focusedMessage) { _, id in
          if let id { withAnimation { proxy.scrollTo(id, anchor: .center) } }
        }
      }
      if !selection.isEmpty {
        HStack {
          Text("\(selection.count) selected")
          Button("Forward") { showForward = true }
          Button("Delete…", role: .destructive) {
            confirm(
              "Delete selected messages?", detail: "This removes the messages from your history."
            ) {
              store.command(
                "deleteMessages",
                [
                  "chat_id": .int(chat.number), "message_ids": .array(selection.map(J.int)),
                  "revoke": false,
                ], account: chat.account)
              selection.removeAll()
            }
          }
          Spacer()
          Button("Cancel") { selection.removeAll() }
        }.padding(10).background(.bar)
      }
      if chat.value["permissions"]["can_send_basic_messages"] == .bool(false) {
        HStack {
          Text("This conversation is read-only")
          Spacer()
          Menu("Notifications") { ChatMenu(chat: chat) }
        }.padding()
      } else {
        composer
      }
    }
    .sheet(isPresented: $info) { ProfileView(chat: chat).frame(width: 650, height: 650) }
    .sheet(isPresented: $showForward) {
      ForwardView(chat: chat, ids: selection.map(J.int)).frame(width: 480, height: 500)
    }
    .sheet(isPresented: $scheduled) {
      MessageListSheet(
        title: "Scheduled messages", chat: chat, method: "getChatScheduledMessages", args: [:]
      ).frame(width: 620, height: 500)
    }
    .sheet(isPresented: $showSchedule) {
      VStack(spacing: 20) {
        Text("Schedule message").font(.title2)
        DatePicker("Send at", selection: $scheduleDate, in: Date()...)
        Button("Schedule") {
          showSchedule = false
          send(schedule: scheduleDate)
        }
        Button("Cancel") { showSchedule = false }
      }.padding(30).frame(width: 400)
    }
    .sheet(isPresented: $showLibrary) {
      MediaLibraryView(chat: chat).frame(width: 650, height: 550)
    }
    .sheet(isPresented: $showTopics) {
      TopicsView(chat: chat) { value in
        topic = value
        Task {
          await store.perform {
            let r = try await store.request(
              "getMessageThreadHistory",
              [
                "chat_id": .int(chat.number), "message_id": value["info"]["message_thread_id"],
                "from_message_id": 0, "offset": 0, "limit": 50,
              ], account: chat.account)
            store.messages[chat.id] = r["messages"].items.map {
              Message(account: chat.account, value: $0)
            }.sorted { $0.date < $1.date }
          }
        }
      }.frame(width: 500, height: 500)
    }
    .sheet(isPresented: $showPoll) { PollComposer(chat: chat).frame(width: 480, height: 400) }
    .onDrop(of: [UTType.fileURL, UTType.image], isTargeted: nil) { providers in
      for p in providers {
        _ = p.loadObject(ofClass: URL.self) { url, _ in
          if let url { Task { @MainActor in attachments.append(url) } }
        }
      }
      return true
    }
    .onAppear {
      text = chat.value["draft_message"]["input_message_text"]["text"]["text"].text
      if isTelegram {
        Task {
          if let value = try? await store.request(
            "getChatPinnedMessage", ["chat_id": .int(chat.number)], account: chat.account)
          {
            pinned = Message(account: chat.account, value: value)
          }
        }
      }
    }
  }
  var composer: some View {
    VStack(spacing: 6) {
      if let target = edit ?? reply {
        HStack {
          Image(systemName: edit == nil ? "arrowshape.turn.up.left" : "pencil")
          Text(target.preview).lineLimit(1)
          Spacer()
          Button {
            reply = nil
            edit = nil
            text = ""
          } label: {
            Image(systemName: "xmark")
          }
        }.font(.callout).padding(.horizontal)
      }
      if !attachments.isEmpty {
        ScrollView(.horizontal) {
          HStack {
            ForEach(attachments, id: \.self) { u in
              HStack {
                Image(systemName: "paperclip")
                Text(u.lastPathComponent).lineLimit(1)
                Button {
                  attachments.removeAll { $0 == u }
                } label: {
                  Image(systemName: "xmark.circle")
                }
              }.padding(8).background(.quaternary, in: RoundedRectangle(cornerRadius: 8))
            }
          }
        }
        Toggle("Send as files", isOn: $asFile).toggleStyle(.checkbox).padding(.horizontal)
      }
      if recorder.recording {
        HStack {
          Image(systemName: "record.circle.fill").foregroundStyle(.red)
          Text("Recording \(Int(recorder.elapsed))s").monospacedDigit()
          WaveformView(samples: recorder.samples).frame(height: 28)
          Button("Cancel") { recorder.cancel() }
          Button("Send voice message") { Task { await sendVoice() } }
        }.padding(12)
      } else {
        HStack(alignment: .bottom, spacing: 10) {
          Menu {
            Button("Attach photos or files…", action: pickFiles)
            Button("Paste image", action: pasteImage)
            if isTelegram {
              Button("Stickers and GIFs") { showLibrary = true }
              Button("Create poll") { showPoll = true }
            }
          } label: {
            Image(systemName: "plus.circle").font(.title2)
          }.menuStyle(.borderlessButton).frame(width: 26)
          TextField("Message", text: $text, axis: .vertical).lineLimit(1...7).textFieldStyle(.plain)
            .focused($composerFocus).padding(10).background(
              .quaternary, in: RoundedRectangle(cornerRadius: 12)
            )
            .onSubmit { send() }
            .onChange(of: text) { _, value in
              store.draft(value, chat: chat)
              store.command(
                "sendChatAction", ["chat_id": .int(chat.number), "action": td("chatActionTyping")],
                account: chat.account)
            }
            .onKeyPress(.upArrow, phases: .down) { press in
              if press.modifiers.contains(.control) {
                chooseReply(-1)
                return .handled
              }
              if text.isEmpty,
                let last = history.last(where: { $0.outgoing && $0.content.type == "messageText" })
              {
                edit = last
                text = last.text["text"].text
                return .handled
              }
              return .ignored
            }
            .onKeyPress(.downArrow, phases: .down) { press in
              if press.modifiers.contains(.control) {
                chooseReply(1)
                return .handled
              }
              return .ignored
            }
          Button {
            NSApp.orderFrontCharacterPalette(nil)
          } label: {
            Image(systemName: "face.smiling").font(.title2)
          }.help("Emoji and skin tones")
          if text.isEmpty && attachments.isEmpty {
            Button {
              Task {
                do { try await recorder.start() } catch { store.error = error.localizedDescription }
              }
            } label: {
              Image(systemName: "mic").font(.title2)
            }
          } else {
            Button {
              send()
            } label: {
              Image(systemName: edit == nil ? "paperplane.fill" : "checkmark").font(.title2)
            }.disabled(sending)
            if isTelegram {
              Menu {
                Button("Send silently") { send(silent: true) }
                Button("Schedule…") { showSchedule = true }
                Button("Send when online") { send(whenOnline: true) }
              } label: {
                Image(systemName: "chevron.down")
              }.menuStyle(.borderlessButton).frame(width: 14)
            }
          }
        }.buttonStyle(.borderless).padding(12)
        if isTelegram && text.hasPrefix("@") && text.contains(" ") {
          InlineBotView(chat: chat, query: text) { text = "" }
        }
      }
    }.background(.bar)
  }
  func send(silent: Bool = false, schedule: Date? = nil, whenOnline: Bool = false) {
    guard
      !sending
        && (!text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || !attachments.isEmpty)
    else { return }
    sending = true
    let currentText = text
    let paths = attachments
    let targetReply = reply
    let targetEdit = edit
    Task {
      do {
        if whenOnline {
          _ = try await store.request(
            "sendMessage",
            [
              "chat_id": .int(chat.number),
              "input_message_content": td("inputMessageText", ["text": formatted(currentText)]),
              "options": td(
                "messageSendOptions",
                ["scheduling_state": td("messageSchedulingStateSendWhenOnline")]),
            ], account: chat.account)
        } else {
          try await store.send(
            currentText, chat: chat, reply: targetReply, edit: targetEdit, paths: paths,
            asFile: asFile, silent: silent, schedule: schedule,
            topic: topic["info"]["message_thread_id"].integer)
        }
        text = ""
        attachments.removeAll()
        reply = nil
        edit = nil
      } catch { store.error = error.localizedDescription }
      sending = false
    }
  }
  func pickFiles() {
    let panel = NSOpenPanel()
    panel.allowsMultipleSelection = true
    panel.canChooseDirectories = false
    if panel.runModal() == .OK { attachments += panel.urls }
  }
  func pasteImage() {
    guard let image = NSImage(pasteboard: NSPasteboard.general),
      let tiff = image.tiffRepresentation, let bitmap = NSBitmapImageRep(data: tiff),
      let png = bitmap.representation(using: .png, properties: [:])
    else { return }
    do {
      let folder = Paths.root.appendingPathComponent("temp")
      try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
      let url = folder.appendingPathComponent("Pasted-\(UUID().uuidString).png")
      try png.write(to: url)
      attachments.append(url)
    } catch { store.error = error.localizedDescription }
  }
  func sendVoice() async {
    guard let file = recorder.stop() else { return }
    await store.perform {
      let result = try await store.engine.call(
        "media.convert", args: .object(["path": .string(file.path), "voice": true]), timeout: 300)
      try await store.send(
        "", chat: chat, reply: reply, paths: [URL(fileURLWithPath: result["path"].text)],
        voice: true, voiceDuration: Int64(ceil(recorder.elapsed)),
        voiceWaveform: packedWaveform(recorder.samples))
      reply = nil
    }
  }
  func searchMessages() {
    Task {
      await store.perform {
        let r = try await store.request(
          "searchChatMessages",
          [
            "chat_id": .int(chat.number), "query": .string(query), "from_message_id": 0,
            "offset": 0, "limit": 100, "filter": .null,
          ], account: chat.account)
        results = r["messages"].items.map { Message(account: chat.account, value: $0) }.sorted {
          $0.date < $1.date
        }
      }
    }
  }
  func export() {
    let panel = NSSavePanel()
    panel.nameFieldStringValue = "\(chat.title).txt"
    panel.allowedContentTypes = [.plainText]
    if panel.runModal() == .OK, let url = panel.url {
      let text = history.map {
        "[\($0.date.formatted())] \($0.outgoing ? "Me" : chat.title): \($0.preview)"
      }.joined(separator: "\n")
      do { try text.write(to: url, atomically: true, encoding: .utf8) } catch {
        store.error = error.localizedDescription
      }
    }
  }
}
struct MessageRow: View {
  @EnvironmentObject var store: Store
  let message: Message
  var selected = false
  var reply: () -> Void
  var edit: () -> Void
  var toggleSelect: () -> Void
  var forward: () -> Void
  @State private var showReaction = false
  @State private var reactionText = ""
  @State private var translation = ""
  var body: some View {
    HStack(alignment: .bottom) {
      if message.outgoing { Spacer(minLength: 65) }
      if selected { Image(systemName: "checkmark.circle.fill").foregroundStyle(store.accent) }
      VStack(alignment: .leading, spacing: 6) {
        if message.value["forward_info"] != .null {
          Text("Forwarded message").font(.caption).foregroundStyle(store.accent)
        }
        if message.value["reply_to"] != .null {
          Button {
            if let chat = store.chats["\(message.account):\(message.chat)"] {
              store.jump(message.value["reply_to"]["message_id"].integer, chat: chat)
            }
          } label: {
            HStack {
              Image(systemName: "arrowshape.turn.up.left")
              Text(
                message.value["reply_to"]["quote"]["text"]["text"].text.isEmpty
                  ? "Reply to message" : message.value["reply_to"]["quote"]["text"]["text"].text
              ).lineLimit(2)
            }.font(.caption)
          }.buttonStyle(.plain).foregroundStyle(store.accent)
        }
        if !message.outgoing && message.value["sender_id"] != .null,
          let chat = store.chats["\(message.account):\(message.chat)"],
          ["chatTypeBasicGroup", "chatTypeSupergroup"].contains(chat.value["type"].type),
          !chat.value["type"]["is_channel"].flag
        {
          Text(senderName).font(.caption.bold()).foregroundStyle(store.accent)
        }
        MessageContent(message: message)
        if !translation.isEmpty {
          Divider()
          Text(translation).font(.callout).textSelection(.enabled)
        }
        if !message.value["interaction_info"]["reactions"]["reactions"].items.isEmpty {
          HStack {
            ForEach(message.value["interaction_info"]["reactions"]["reactions"].items, id: \.self) {
              reaction in
              Button {
                react(reaction["type"]["emoji"].text, remove: reaction["is_chosen"].flag)
              } label: {
                Text("\(reaction["type"]["emoji"].text) \(reaction["total_count"].integer)").font(
                  .callout
                ).padding(.horizontal, 7).padding(.vertical, 3).background(
                  reaction["is_chosen"].flag
                    ? store.accent.opacity(0.25) : Color.secondary.opacity(0.12), in: Capsule())
              }.buttonStyle(.plain)
            }
          }
        }
        HStack(spacing: 4) {
          if message.value["is_pinned"].flag { Image(systemName: "pin.fill") }
          if message.value["edit_date"].integer > 0 { Text("edited") }
          if message.value["interaction_info"]["view_count"].integer > 0 {
            Image(systemName: "eye")
            Text(String(message.value["interaction_info"]["view_count"].integer))
          }
          Text(store.time(message.date))
          if message.outgoing {
            Image(
              systemName: message.value["sending_state"].type == "messageSendingStateFailed"
                ? "exclamationmark.circle"
                : message.value["sending_state"].type == "messageSendingStatePending"
                  ? "clock" : "checkmark"
            ).foregroundStyle(isRead ? store.accent : .secondary)
          }
        }.font(.caption2).foregroundStyle(.secondary).frame(
          maxWidth: .infinity, alignment: .trailing)
      }.padding(11).frame(maxWidth: 520, alignment: .leading).background(
        message.outgoing ? bubble : Color(nsColor: .controlBackgroundColor),
        in: RoundedRectangle(cornerRadius: 14)
      )
      .overlay(
        RoundedRectangle(cornerRadius: 14).stroke(selected ? store.accent : .clear, lineWidth: 2)
      )
      .contextMenu { menu }
      if !message.outgoing { Spacer(minLength: 65) }
    }.popover(isPresented: $showReaction) {
      VStack(spacing: 12) {
        Text("React with any emoji")
        TextField("Emoji", text: $reactionText).frame(width: 180)
        Button("Emoji picker") { NSApp.orderFrontCharacterPalette(nil) }
        Button("React") {
          react(reactionText)
          showReaction = false
        }
      }.padding(20)
    }
  }
  @Environment(\.colorScheme) private var scheme
  var bubble: Color {
    let colors: [String: (Double, Double, Double)] = [
      "blue": (0.05, 0.45, 0.95), "green": (0.15, 0.65, 0.35), "purple": (0.6, 0.3, 0.85),
      "pink": (0.9, 0.25, 0.55), "orange": (0.95, 0.5, 0.1), "red": (0.85, 0.2, 0.2),
    ]
    let c = colors[store.settings["accent"].text] ?? colors["blue"]!
    let base = scheme == .dark ? 0.12 : 1.0
    let amount = scheme == .dark ? 0.3 : 0.13
    return Color(
      red: base * (1 - amount) + c.0 * amount, green: base * (1 - amount) + c.1 * amount,
      blue: base * (1 - amount) + c.2 * amount)
  }
  var senderName: String {
    let sender = message.value["sender_id"]
    if sender.type == "messageSenderChat" {
      return store.chats["\(message.account):\(sender["chat_id"].integer)"]?.title ?? "Channel"
    }
    if let user = store.users["\(message.account):\(sender["user_id"].integer)"] {
      let name = "\(user["first_name"].text) \(user["last_name"].text)".trimmingCharacters(
        in: .whitespaces)
      if !name.isEmpty { return name }
    }
    if let contact = store.chats["\(message.account):\(sender["user_id"].integer)"] {
      return contact.title
    }
    return message.value["_raw"]["push_name"].text.isEmpty
      ? "Member" : message.value["_raw"]["push_name"].text
  }
  var quickReactions: [String] {
    let saved = store.settings["reactions-" + store.account(message.account)["platform"].text].items
      .map(\.text)
    return saved.isEmpty ? ["👍", "❤️", "😂", "😮", "😢", "🙏"] : saved
  }
  var isRead: Bool {
    let c = store.chats["\(message.account):\(message.chat)"]
    return
      (store.account(message.account)["platform"].text == "telegram"
      && message.id <= (c?.value["last_read_outbox_message_id"].integer ?? 0))
      || ["read", "played"].contains(message.value["_raw"]["_receipt"].text)
  }
  @ViewBuilder var menu: some View {
    Button("Reply", action: reply)
    if message.outgoing { Button("Edit", action: edit) }
    Button("Copy text") {
      NSPasteboard.general.clearContents()
      NSPasteboard.general.setString(message.preview, forType: .string)
    }
    Button("Forward…", action: forward)
    Button(selected ? "Deselect" : "Select", action: toggleSelect)
    Menu("React") {
      ForEach(quickReactions, id: \.self) { emoji in Button(emoji) { react(emoji) }
      }
      Button("Any emoji…") { showReaction = true }
    }
    if store.account(message.account)["platform"].text == "telegram" {
      Button(message.value["is_pinned"].flag ? "Unpin" : "Pin") {
        store.command(
          message.value["is_pinned"].flag ? "unpinChatMessage" : "pinChatMessage",
          [
            "chat_id": .int(message.chat), "message_id": .int(message.id),
            "disable_notification": false, "only_for_self": false,
          ], account: message.account)
      }
      Button("Translate") {
        Task {
          await store.perform {
            let result = try await store.request(
              "translateMessageText",
              [
                "chat_id": .int(message.chat), "message_id": .int(message.id),
                "to_language_code": .string(
                  Locale.current.language.languageCode?.identifier ?? "en"),
              ], account: message.account)
            translation = result["text"].text
          }
        }
      }
      Button("Copy message link") {
        Task {
          await store.perform {
            let result = try await store.request(
              "getMessageLink", ["chat_id": .int(message.chat), "message_id": .int(message.id)],
              account: message.account)
            NSPasteboard.general.clearContents()
            NSPasteboard.general.setString(result["link"].text, forType: .string)
          }
        }
      }
      Button("Report…") {
        NotificationCenter.default.post(
          name: .telesimpleReport, object: nil,
          userInfo: ["account": message.account, "chat": message.chat, "ids": [message.id]])
      }
      if message.value["sending_state"].type == "messageSendingStateFailed" {
        Button("Retry") {
          store.command(
            "resendMessages",
            ["chat_id": .int(message.chat), "message_ids": .array([.int(message.id)])],
            account: message.account)
        }
      }
    }
    Divider()
    Button("Delete for me…", role: .destructive) { remove(false) }
    if message.outgoing { Button("Delete for everyone…", role: .destructive) { remove(true) } }
  }
  func react(_ emoji: String, remove: Bool = false) {
    guard !emoji.isEmpty else { return }
    store.command(
      remove ? "removeMessageReaction" : "addMessageReaction",
      [
        "chat_id": .int(message.chat), "message_id": .int(message.id),
        "reaction_type": td("reactionTypeEmoji", ["emoji": .string(emoji)]), "is_big": false,
        "update_recent_reactions": true,
      ], account: message.account)
  }
  func remove(_ everyone: Bool) {
    confirm(
      everyone ? "Delete for everyone?" : "Delete this message?",
      detail: everyone
        ? "This also removes the message for other participants."
        : "This removes the message from your history."
    ) {
      store.command(
        "deleteMessages",
        [
          "chat_id": .int(message.chat), "message_ids": .array([.int(message.id)]),
          "revoke": .bool(everyone),
        ], account: message.account)
    }
  }
}
