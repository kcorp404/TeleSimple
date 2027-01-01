import SwiftUI

struct CallHistoryView: View {
  @EnvironmentObject var store: Store
  @Environment(\.dismiss) var dismiss
  @State private var calls: [Message] = []
  @State private var missed = false
  var body: some View {
    VStack {
      HStack {
        Text("Calls").font(.title2.bold())
        Spacer()
        Toggle("Missed only", isOn: $missed).toggleStyle(.checkbox)
        Button("Done") { dismiss() }
      }.padding()
      if store.platform == "signal" {
        ContentUnavailableView(
          "Signal calls are unavailable", systemImage: "phone",
          description: Text("Signal linked devices do not expose calls through signal-cli."))
      } else {
        List(calls) { message in
          HStack {
            Image(systemName: message.content["is_video"].flag ? "video.fill" : "phone.fill")
              .foregroundStyle(
                message.content["discard_reason"].type == "callDiscardReasonMissed"
                  ? .red : .secondary)
            VStack(alignment: .leading) {
              Text(store.chats["\(message.account):\(message.chat)"]?.title ?? "Call")
              Text(
                "\(message.outgoing ? "Outgoing" : "Incoming") · \(message.date.formatted()) · \(message.content["duration"].integer)s"
              ).font(.caption).foregroundStyle(.secondary)
            }
            Spacer()
            if store.platform == "telegram",
              let chat = store.chats["\(message.account):\(message.chat)"]
            {
              Button("Call") {
                NotificationCenter.default.post(
                  name: .telesimpleCall, object: nil,
                  userInfo: ["chat": chat, "video": message.content["is_video"].flag])
              }
            }
          }.padding(.vertical, 6)
        }
      }
      if store.platform == "whatsapp" {
        Text("Answer and place WhatsApp calls on your phone.").font(.caption).foregroundStyle(
          .secondary
        ).padding()
      }
    }.task(id: missed) {
      await store.perform {
        let result = try await store.request(
          "searchCallMessages", ["offset": "", "limit": 100, "only_missed": .bool(missed)])
        calls = result["messages"].items.map { Message(account: store.active, value: $0) }
      }
    }
  }
}
