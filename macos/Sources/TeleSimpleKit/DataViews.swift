import AppKit
import SwiftUI

struct SearchView: View {
  @EnvironmentObject var store: Store
  @Environment(\.dismiss) var dismiss
  @State private var query = ""
  @State private var chats: [Chat] = []
  @State private var messages: [Message] = []
  @State private var busy = false
  var body: some View {
    VStack {
      HStack {
        TextField("Search chats, people, usernames and messages", text: $query).onSubmit(search)
        Button("Search", action: search).disabled(busy)
        Button("Done") { dismiss() }
      }.padding()
      if busy { ProgressView() }
      List {
        Section("Chats and people") {
          ForEach(chats) { c in
            Button {
              store.select(c)
              dismiss()
            } label: {
              ChatRow(chat: c)
            }.buttonStyle(.plain)
          }
        }
        Section("Messages") {
          ForEach(messages) { m in
            Button {
              if let c = store.chats["\(m.account):\(m.chat)"] {
                store.select(c)
                store.focusedMessage = m.id
                dismiss()
              }
            } label: {
              VStack(alignment: .leading) {
                Text(store.chats["\(m.account):\(m.chat)"]?.title ?? "Message").font(.caption)
                Text(m.preview).lineLimit(3)
              }
            }.buttonStyle(.plain)
          }
        }
      }
    }
  }
  func search() {
    busy = true
    Task {
      await store.perform {
        var ids = Set<Int64>()
        for method in ["searchChats", "searchChatsOnServer", "searchPublicChats"] {
          if let r = try? await store.request(method, ["query": .string(query), "limit": 50]) {
            for id in r["chat_ids"].items { ids.insert(id.integer) }
          }
        }
        var result: [Chat] = []
        for id in ids {
          if let r = try? await store.request("getChat", ["chat_id": .int(id)]) {
            let c = Chat(account: store.active, value: r)
            store.chats[c.id] = c
            result.append(c)
          }
        }
        chats = result.sorted { $0.title < $1.title }
        let r = try await store.request(
          "searchMessages",
          [
            "query": .string(query), "offset": "", "limit": 100, "filter": .null,
            "chat_list": td("chatListMain"),
          ])
        messages = r["messages"].items.map { Message(account: store.active, value: $0) }
      }
      busy = false
    }
  }
}
struct NewConversationView: View {
  @EnvironmentObject var store: Store
  @Environment(\.dismiss) var dismiss
  @State private var phone = ""
  @State private var title = ""
  @State private var kind = "Message"
  @State private var contacts: [J] = []
  @State private var selected = Set<Int64>()
  var body: some View {
    VStack(spacing: 16) {
      Text("New conversation").font(.title2.bold())
      Picker("Type", selection: $kind) {
        Text("Message").tag("Message")
        Text("Group").tag("Group")
        if store.platform == "telegram" {
          Text("Channel").tag("Channel")
          Text("Secret chat").tag("Secret")
        }
      }.pickerStyle(.segmented)
      if kind == "Message" || kind == "Secret" {
        HStack {
          TextField("Phone number or Telegram username", text: $phone)
          Button("Open") { Task { await openAddress() } }
        }
      } else {
        TextField("\(kind) name", text: $title)
      }
      List(contacts, id: \.self, selection: $selected) { c in
        Text("\(c["first_name"].text) \(c["last_name"].text) \(c["phone_number"].text)").tag(
          c["id"].integer)
      }
      HStack {
        if store.platform == "telegram" {
          Button("Saved Messages") {
            Task {
              await store.perform {
                let me = try await store.request("getMe")
                try await openUser(me["id"].integer)
              }
            }
          }
        }
        Spacer()
        Button("Cancel") { dismiss() }
        Button(kind == "Message" || kind == "Secret" ? "Open selected" : "Create") {
          Task { await create() }
        }.disabled(selected.isEmpty && kind != "Channel")
      }
    }.padding(24).textFieldStyle(.roundedBorder).task { await load() }
  }
  func load() async {
    await store.perform {
      let r = try await store.request("getContacts")
      if !r["user_ids"].items.isEmpty {
        for id in r["user_ids"].items {
          let u = try await store.request("getUser", ["user_id": id])
          contacts.append(u)
        }
      } else {
        contacts = store.visibleChats.map {
          td("user", ["id": .int($0.number), "first_name": .string($0.title)])
        }
      }
    }
  }
  func openUser(_ id: Int64) async throws {
    let r = try await store.request(
      kind == "Secret" ? "createNewSecretChat" : "createPrivateChat",
      ["user_id": .int(id), "force": true])
    let c = Chat(account: store.active, value: r)
    store.chats[c.id] = c
    store.select(c)
    dismiss()
  }
  func openAddress() async {
    await store.perform {
      if phone.hasPrefix("@") && store.platform == "telegram" {
        let r = try await store.request(
          "searchPublicChat", ["username": .string(String(phone.dropFirst()))])
        let c = Chat(account: store.active, value: r)
        store.chats[c.id] = c
        store.select(c)
        dismiss()
      } else {
        let user = try await store.request(
          "searchUserByPhoneNumber", ["phone_number": .string(phone), "only_local": false])
        try await openUser(user["id"].integer)
      }
    }
  }
  func create() async {
    await store.perform {
      if kind == "Message" || kind == "Secret" {
        if let id = selected.first { try await openUser(id) }
        return
      }
      let r: J
      if kind == "Channel" {
        r = try await store.request(
          "createNewSupergroupChat",
          ["title": .string(title), "is_channel": true, "description": "", "for_import": false])
      } else {
        r = try await store.request(
          "createNewBasicGroupChat",
          [
            "title": .string(title), "user_ids": .array(selected.map(J.int)),
            "message_auto_delete_time": 0,
          ])
      }
      let c = Chat(account: store.active, value: r)
      store.chats[c.id] = c
      store.select(c)
      dismiss()
    }
  }
}
struct ProfileView: View {
  @EnvironmentObject var store: Store
  @Environment(\.dismiss) var dismiss
  let chat: Chat
  @State private var full: J = .null
  @State private var members: [J] = []
  @State private var title = ""
  @State private var shared = "Photos"
  @State private var media: [Message] = []
  @State private var invite = ""
  @State private var showJoinRequests = false
  @State private var newMember = ""
  var isTelegram: Bool { store.account(chat.account)["platform"].text == "telegram" }
  var body: some View {
    VStack {
      HStack {
        Text("Conversation info").font(.title2.bold())
        Spacer()
        Button("Done") { dismiss() }
      }.padding()
      ScrollView {
        VStack(alignment: .leading, spacing: 16) {
          HStack {
            Avatar(chat: chat, size: 72)
            VStack(alignment: .leading) {
              Text(chat.title).font(.title)
              Text(store.account(chat.account)["platform"].text.capitalized).foregroundStyle(
                .secondary)
            }
          }
          if !full["description"].text.isEmpty {
            Text(full["description"].text).textSelection(.enabled)
          }
          if !full["bio"]["text"].text.isEmpty { RichText(value: full["bio"]) }
          if !full["phone_number"].text.isEmpty {
            Text(full["phone_number"].text).textSelection(.enabled)
          }
          if let username = full["usernames"]["active_usernames"].items.first?.text {
            Link("@\(username)", destination: URL(string: "https://t.me/\(username)")!)
          }
          Text(
            chat.value["type"].type == "chatTypeSecret"
              ? "Secret chat: messages are end-to-end encrypted."
              : isTelegram
                ? "Telegram cloud chat: encrypted between this device and Telegram."
                : "Messages use the network’s end-to-end encryption. Local history is encrypted on this Mac."
          ).font(.caption).foregroundStyle(.secondary)
          HStack {
            TextField("Chat title", text: $title)
            Button("Rename") {
              store.command(
                "setChatTitle", ["chat_id": .int(chat.number), "title": .string(title)],
                account: chat.account)
            }
          }
          Menu("Notifications and chat actions") { ChatMenu(chat: chat) }
          if isTelegram {
            HStack {
              Button("Invite link") {
                Task {
                  await store.perform {
                    let r = try await store.request(
                      "createChatInviteLink",
                      [
                        "chat_id": .int(chat.number), "name": "TeleSimple", "expiration_date": 0,
                        "member_limit": 0, "creates_join_request": false,
                      ], account: chat.account)
                    invite = r["invite_link"].text
                  }
                }
              }
              Button("Join requests") { showJoinRequests = true }
              Button("Join chat") {
                store.command("joinChat", ["chat_id": .int(chat.number)], account: chat.account)
              }
            }
            if !invite.isEmpty { Text(invite).textSelection(.enabled) }
            HStack {
              TextField("Member user ID", text: $newMember)
              Button("Add member") {
                store.command(
                  "addChatMember",
                  [
                    "chat_id": .int(chat.number), "user_id": .int(Int64(newMember) ?? 0),
                    "forward_limit": 0,
                  ], account: chat.account)
              }
            }
          }
          if !members.isEmpty {
            Text("Members").font(.headline)
            ForEach(members, id: \.self) { m in
              HStack {
                Text(memberName(m))
                Spacer()
                Text(
                  m["admin"].flag
                    ? "Admin"
                    : m["status"].type.replacingOccurrences(of: "chatMemberStatus", with: "")
                ).font(.caption).foregroundStyle(.secondary)
                if isTelegram {
                  Menu {
                    Button("Remove member") {
                      store.command(
                        "setChatMemberStatus",
                        [
                          "chat_id": .int(chat.number), "member_id": m["member_id"],
                          "status": td("chatMemberStatusLeft"),
                        ], account: chat.account)
                    }
                  } label: {
                    Image(systemName: "ellipsis")
                  }
                }
              }
            }
          }
          Divider()
          Picker("Shared content", selection: $shared) {
            ForEach(["Photos", "Videos", "Files", "Links", "Audio", "Voice"], id: \.self) {
              Text($0)
            }
          }.pickerStyle(.segmented).onChange(of: shared) { _, _ in Task { await loadMedia() } }
          ForEach(media) { m in MessageContent(message: m).padding(8) }
        }.padding(24)
      }
    }.task { await load() }.sheet(isPresented: $showJoinRequests) {
      JoinRequestsView(chat: chat).frame(width: 500, height: 480)
    }
  }
  func memberName(_ m: J) -> String {
    let uid = m["member_id"]["user_id"].integer
    if let u = store.users["\(chat.account):\(uid)"] {
      return "\(u["first_name"].text) \(u["last_name"].text)"
    }
    return m["jid"].text.isEmpty ? String(uid) : m["jid"].text
  }
  func load() async {
    title = chat.title
    await store.perform {
      let type = chat.value["type"]
      switch type.type {
      case "chatTypePrivate", "chatTypeSecret":
        let user = try await store.request(
          "getUser", ["user_id": type["user_id"]], account: chat.account)
        full = try await store.request(
          "getUserFullInfo", ["user_id": type["user_id"]], account: chat.account)
        full = full.merged(user.dictionary)
      case "chatTypeBasicGroup":
        full = try await store.request(
          "getBasicGroupFullInfo", ["basic_group_id": type["basic_group_id"]], account: chat.account
        )
        members = full["members"].items.isEmpty ? full["participants"].items : full["members"].items
      case "chatTypeSupergroup":
        full = try await store.request(
          "getSupergroupFullInfo", ["supergroup_id": type["supergroup_id"]], account: chat.account)
        let r = try await store.request(
          "getSupergroupMembers",
          [
            "supergroup_id": type["supergroup_id"], "offset": 0, "limit": 200,
            "filter": td("supergroupMembersFilterRecent"),
          ], account: chat.account)
        members = r["members"].items
      default: break
      }
      for m in members {
        let uid = m["member_id"]["user_id"]
        if uid.integer > 0,
          let u = try? await store.request("getUser", ["user_id": uid], account: chat.account)
        {
          store.users["\(chat.account):\(uid.integer)"] = u
        }
      }
      await loadMedia()
    }
  }
  func loadMedia() async {
    await store.perform {
      let f =
        [
          "Photos": "Photo", "Videos": "Video", "Files": "Document", "Links": "Url",
          "Audio": "Audio", "Voice": "VoiceNote",
        ][shared] ?? "Photo"
      let r = try await store.request(
        "searchChatMessages",
        [
          "chat_id": .int(chat.number), "query": "", "from_message_id": 0, "offset": 0,
          "limit": 100, "filter": td("searchMessagesFilter\(f)"),
        ], account: chat.account)
      media = r["messages"].items.map { Message(account: chat.account, value: $0) }
    }
  }
}
struct ForwardView: View {
  @EnvironmentObject var store: Store
  @Environment(\.dismiss) var dismiss
  let chat: Chat
  let ids: [J]
  @State private var selected = Set<String>()
  @State private var hideSender = false
  var body: some View {
    VStack {
      Text("Forward messages").font(.title2)
      List(selection: $selected) {
        ForEach(
          store.chats.values.filter { $0.account == chat.account }.sorted { $0.title < $1.title }
        ) { c in Text(c.title).tag(c.id) }
      }
      if store.account(chat.account)["platform"].text == "telegram" {
        Toggle("Hide original sender", isOn: $hideSender)
      }
      HStack {
        Button("Cancel") { dismiss() }
        Spacer()
        Button("Forward to \(selected.count) chats") {
          Task {
            await store.perform {
              for key in selected {
                guard let c = store.chats[key] else { continue }
                _ = try await store.request(
                  "forwardMessages",
                  [
                    "chat_id": .int(c.number), "from_chat_id": .int(chat.number),
                    "message_ids": .array(ids), "send_copy": .bool(hideSender),
                    "remove_caption": false, "options": td("messageSendOptions"),
                  ], account: chat.account)
              }
              dismiss()
            }
          }
        }.disabled(selected.isEmpty)
      }
    }.padding(20)
  }
}
struct MessageListSheet: View {
  @EnvironmentObject var store: Store
  @Environment(\.dismiss) var dismiss
  let title: String
  let chat: Chat
  let method: String
  let args: [String: J]
  @State private var messages: [Message] = []
  var body: some View {
    VStack {
      HStack {
        Text(title).font(.title2)
        Spacer()
        Button("Done") { dismiss() }
      }.padding()
      ScrollView {
        LazyVStack {
          ForEach(messages) { m in
            VStack(alignment: .leading) {
              MessageContent(message: m)
              if method == "getChatScheduledMessages" {
                HStack {
                  Button("Send now") {
                    store.command(
                      "editMessageSchedulingState",
                      [
                        "chat_id": .int(chat.number), "message_id": .int(m.id),
                        "scheduling_state": .null,
                      ], account: chat.account)
                    messages.removeAll { $0.id == m.id }
                  }
                  Button("Delete", role: .destructive) {
                    store.command(
                      "deleteMessages",
                      [
                        "chat_id": .int(chat.number), "message_ids": .array([.int(m.id)]),
                        "revoke": false,
                      ], account: chat.account)
                    messages.removeAll { $0.id == m.id }
                  }
                }
              }
            }.padding()
          }
        }
      }
    }.task {
      await store.perform {
        let r = try await store.request(
          method, args.merging(["chat_id": .int(chat.number)]) { _, new in new },
          account: chat.account)
        messages = r["messages"].items.map { Message(account: chat.account, value: $0) }
      }
    }
  }
}
struct TopicsView: View {
  @EnvironmentObject var store: Store
  @Environment(\.dismiss) var dismiss
  let chat: Chat
  let choose: (J) -> Void
  @State private var topics: [J] = []
  @State private var name = ""
  var body: some View {
    VStack {
      Text("Topics").font(.title2)
      HStack {
        TextField("New topic", text: $name)
        Button("Create") {
          Task {
            await store.perform {
              _ = try await store.request(
                "createForumTopic",
                [
                  "chat_id": .int(chat.number), "name": .string(name),
                  "icon": td("forumTopicIcon", ["color": 7_322_096, "custom_emoji_id": 0]),
                ], account: chat.account)
              await load()
            }
          }
        }
      }
      List(topics, id: \.self) { t in
        Button(t["info"]["name"].text) {
          choose(t)
          dismiss()
        }
      }
      Button("Done") { dismiss() }
    }.padding(20).task { await load() }
  }
  func load() async {
    await store.perform {
      let r = try await store.request(
        "getForumTopics",
        [
          "chat_id": .int(chat.number), "query": "", "offset_date": 0, "offset_message_id": 0,
          "offset_message_thread_id": 0, "limit": 100,
        ], account: chat.account)
      topics = r["topics"].items
    }
  }
}
struct MediaLibraryView: View {
  @EnvironmentObject var store: Store
  @Environment(\.dismiss) var dismiss
  let chat: Chat
  @State private var tab = "Recent stickers"
  @State private var sets: [J] = []
  @State private var media: [J] = []
  @State private var query = ""
  var body: some View {
    VStack {
      HStack {
        Picker("Library", selection: $tab) {
          ForEach(["Recent stickers", "Sticker sets", "GIFs"], id: \.self) { Text($0) }
        }.pickerStyle(.segmented)
        Button("Done") { dismiss() }
      }
      HStack {
        TextField("Find sticker sets", text: $query)
        Button("Search") {
          Task {
            await store.perform {
              let r = try await store.request(
                "searchStickerSets",
                ["sticker_type": td("stickerTypeRegular"), "query": .string(query)])
              sets = r["sets"].items
              tab = "Sticker sets"
            }
          }
        }
      }
      ScrollView {
        if tab == "Sticker sets" {
          ForEach(sets, id: \.self) { set in
            HStack {
              Text(set["title"].text)
              Spacer()
              Button("Open") {
                Task {
                  await store.perform {
                    let r = try await store.request("getStickerSet", ["set_id": set["id"]])
                    media = r["stickers"].items
                    tab = "Recent stickers"
                  }
                }
              }
              Button(set["is_installed"].flag ? "Remove" : "Install") {
                store.command(
                  "changeStickerSet",
                  [
                    "set_id": set["id"], "is_installed": .bool(!set["is_installed"].flag),
                    "is_archived": false,
                  ])
              }
            }.padding(8)
          }
        } else {
          LazyVGrid(columns: [GridItem(.adaptive(minimum: 95))]) {
            ForEach(media, id: \.self) { item in
              LibraryItem(item: item, gif: tab == "GIFs") {
                Task {
                  await store.perform {
                    let gif = tab == "GIFs"
                    _ = try await store.request(
                      "sendMessage",
                      [
                        "chat_id": .int(chat.number),
                        "input_message_content": td(
                          gif ? "inputMessageAnimation" : "inputMessageSticker",
                          [
                            gif ? "animation" : "sticker": td(
                              "inputFileId", ["id": item[gif ? "animation" : "sticker"]["id"]]),
                            "width": item["width"], "height": item["height"],
                          ]),
                      ], account: chat.account)
                    dismiss()
                  }
                }
              }
            }
          }
        }
      }
    }.padding(20).task { await load() }.onChange(of: tab) { _, _ in Task { await load() } }
  }
  func load() async {
    await store.perform {
      let r = try await store.request(
        tab == "GIFs"
          ? "getSavedAnimations"
          : tab == "Sticker sets" ? "getInstalledStickerSets" : "getRecentStickers",
        ["is_attached": false, "sticker_type": td("stickerTypeRegular")])
      if tab == "Sticker sets" {
        sets = r["sets"].items
      } else {
        media = r[tab == "GIFs" ? "animations" : "stickers"].items
      }
    }
  }
}
struct LibraryItem: View {
  @EnvironmentObject var store: Store
  let item: J
  let gif: Bool
  let send: () -> Void
  @State private var image: NSImage?
  var body: some View {
    Button(action: send) {
      VStack {
        if let image {
          Image(nsImage: image).resizable().scaledToFit().frame(width: 90, height: 90)
        } else {
          Text(item["emoji"].text.isEmpty ? "GIF" : item["emoji"].text).font(.largeTitle).frame(
            width: 90, height: 90)
        }
      }
    }.buttonStyle(.plain).task {
      let file =
        item["thumbnail"]["file"] == .null
        ? item[gif ? "animation" : "sticker"] : item["thumbnail"]["file"]
      if let result = try? await store.request(
        "downloadFile", ["file_id": file["id"], "priority": 1, "synchronous": true])
      {
        image = NSImage(contentsOfFile: result["local"]["path"].text)
      }
    }
  }
}
struct InlineBotView: View {
  @EnvironmentObject var store: Store
  let chat: Chat
  let query: String
  let sent: () -> Void
  @State private var result: J = .null
  var body: some View {
    ScrollView(.horizontal) {
      HStack {
        ForEach(result["results"].items, id: \.self) { item in
          Button(
            item["title"].text.isEmpty
              ? item.type.replacingOccurrences(of: "inlineQueryResult", with: "")
              : item["title"].text
          ) {
            store.command(
              "sendInlineQueryResultMessage",
              [
                "chat_id": .int(chat.number), "query_id": result["inline_query_id"],
                "result_id": item["id"], "hide_via_bot": false,
              ], account: chat.account)
            sent()
          }.padding(8)
        }
      }
    }.task(id: query) {
      try? await Task.sleep(nanoseconds: 500_000_000)
      guard !Task.isCancelled else { return }
      let parts = query.split(separator: " ", maxSplits: 1)
      guard parts.count == 2 else { return }
      do {
        let bot = try await store.request(
          "searchPublicChat", ["username": .string(String(parts[0].dropFirst()))],
          account: chat.account)
        result = try await store.request(
          "getInlineQueryResults",
          [
            "bot_user_id": bot["type"]["user_id"], "chat_id": .int(chat.number),
            "query": .string(String(parts[1])), "offset": "",
          ], account: chat.account)
      } catch {}
    }
  }
}
struct PollComposer: View {
  @EnvironmentObject var store: Store
  @Environment(\.dismiss) var dismiss
  let chat: Chat
  @State private var question = ""
  @State private var options = ""
  @State private var multiple = false
  @State private var anonymous = true
  var body: some View {
    Form {
      Text("Create poll").font(.title2)
      TextField("Question", text: $question)
      TextField("Options, one per line", text: $options, axis: .vertical).lineLimit(3...10)
      Toggle("Multiple answers", isOn: $multiple)
      Toggle("Anonymous", isOn: $anonymous)
      HStack {
        Button("Cancel") { dismiss() }
        Button("Send") {
          Task {
            await store.perform {
              _ = try await store.request(
                "sendMessage",
                [
                  "chat_id": .int(chat.number),
                  "input_message_content": td(
                    "inputMessagePoll",
                    [
                      "question": formatted(question),
                      "options": .array(
                        options.split(separator: "\n").map {
                          td("inputPollOption", ["text": formatted(String($0))])
                        }), "is_anonymous": .bool(anonymous),
                      "type": td("pollTypeRegular", ["allow_multiple_answers": .bool(multiple)]),
                    ]),
                ], account: chat.account)
              dismiss()
            }
          }
        }.disabled(question.isEmpty || options.split(separator: "\n").count < 2)
      }
    }.padding(24)
  }
}
struct JoinRequestsView: View {
  @EnvironmentObject var store: Store
  let chat: Chat
  @State private var requests: [J] = []
  var body: some View {
    VStack {
      Text("Join requests").font(.title2)
      List(requests, id: \.self) { r in
        HStack {
          Text(String(r["user_id"].integer))
          Text(r["bio"].text)
          Spacer()
          Button("Approve") { process(r, true) }
          Button("Decline") { process(r, false) }
        }
      }
    }.padding().task {
      await store.perform {
        let r = try await store.request(
          "getChatJoinRequests", ["chat_id": .int(chat.number), "query": "", "limit": 100],
          account: chat.account)
        requests = r["requests"].items
      }
    }
  }
  func process(_ r: J, _ approve: Bool) {
    store.command(
      "processChatJoinRequest",
      ["chat_id": .int(chat.number), "user_id": r["user_id"], "approve": .bool(approve)],
      account: chat.account)
    requests.removeAll { $0 == r }
  }
}
