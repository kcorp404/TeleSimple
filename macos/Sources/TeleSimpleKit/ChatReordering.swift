import SwiftUI
import UniformTypeIdentifiers

extension Store {
  func reorderPinned(_ source: String, to target: Chat) {
    guard let from = chats[source], from.account == target.account, from.pinned, target.pinned
    else { return }
    let pinned = chats.values.filter {
      $0.account == active && $0.pinned && $0.archived == archive
        && (folder == 0
          || $0.value["positions"].items.contains { $0["list"]["chat_folder_id"].integer == folder })
    }.sorted { $0.order > $1.order }
    var ids = pinned.map { J.int($0.number) }
    guard let old = ids.firstIndex(of: .int(from.number)),
      let new = ids.firstIndex(of: .int(target.number))
    else { return }
    let value = ids.remove(at: old)
    ids.insert(value, at: min(new, ids.count))
    let list =
      folder > 0
      ? td("chatListFolder", ["chat_folder_id": .int(folder)])
      : td(archive ? "chatListArchive" : "chatListMain")
    command("setPinnedChats", ["chat_list": list, "chat_ids": .array(ids)], account: active)
  }
}
struct ChatReorderDelegate: DropDelegate {
  let store: Store
  let target: Chat
  func validateDrop(info: DropInfo) -> Bool { target.pinned }
  func dropUpdated(info: DropInfo) -> DropProposal? { DropProposal(operation: .move) }
  func performDrop(info: DropInfo) -> Bool {
    guard target.pinned, let provider = info.itemProviders(for: [UTType.text]).first else {
      return false
    }
    provider.loadItem(forTypeIdentifier: UTType.text.identifier, options: nil) { value, _ in
      let key = (value as? String) ?? (value as? Data).flatMap { String(data: $0, encoding: .utf8) }
      if let key { Task { @MainActor in store.reorderPinned(key, to: target) } }
    }
    return true
  }
}
