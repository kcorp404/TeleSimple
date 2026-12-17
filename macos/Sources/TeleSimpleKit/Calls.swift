import AVFoundation
import AppKit
import SwiftUI

@MainActor final class CallController: ObservableObject {
  weak var store: Store?
  @Published var value: J = .null
  @Published var phase = ""
  @Published var muted = false
  @Published var video = false
  @Published var local: NSImage?
  @Published var remote: NSImage?
  @Published var duration = 0
  @Published var rating = 5
  var account = ""
  var window: NSWindow?
  var prepared = false
  var connected = false
  var started: Date?
  var timer: Timer?
  init(store: Store) { self.store = store }
  func native(_ e: J) {
    guard let store else { return }
    switch e["event"].text {
    case "callSignal":
      store.command(
        "sendCallSignalingData", ["call_id": value["id"], "data": e["data"]], account: account)
    case "callConnection":
      phase =
        ["Connecting", "Connected", "Failed", "Timed out", "Ended"].indices.contains(
          Int(e["state"].integer))
        ? ["Connecting", "Connected", "Failed", "Timed out", "Ended"][Int(e["state"].integer)]
        : "Connecting"
      if e["state"].integer == 1 { started = Date() }
    case "callFrame":
      guard let data = Data(base64Encoded: e["data"].text),
        let provider = CGDataProvider(data: data as CFData),
        let cg = CGImage(
          width: Int(e["width"].integer), height: Int(e["height"].integer), bitsPerComponent: 8,
          bitsPerPixel: 32, bytesPerRow: Int(e["width"].integer) * 4,
          space: CGColorSpaceCreateDeviceRGB(),
          bitmapInfo: CGBitmapInfo(rawValue: CGImageAlphaInfo.premultipliedFirst.rawValue).union(
            .byteOrder32Little), provider: provider, decode: nil, shouldInterpolate: true,
          intent: .defaultIntent)
      else { return }
      let image = NSImage(cgImage: cg, size: .zero)
      if e["local"].flag { local = image } else { remote = image }
    default: break
    }
  }
  func media(_ command: String, _ fields: [String: J] = [:]) async throws -> J {
    guard let store else { throw AppFailure.message("Account unavailable") }
    return try await store.engine.call(
      "calls",
      args: .object(
        fields.merging([
          "command": .string(command), "user_id": value["user_id"], "video": .bool(video),
          "microphone": store.settings["microphones"], "speaker": store.settings["speakers"],
          "camera": store.settings["cameras"],
        ]) { old, _ in old }))
  }
  func permissions(_ video: Bool) async throws {
    guard await AVCaptureDevice.requestAccess(for: .audio) else {
      throw AppFailure.message("Allow microphone access in System Settings to place calls")
    }
    if video {
      guard await AVCaptureDevice.requestAccess(for: .video) else {
        throw AppFailure.message("Allow camera access in System Settings for video calls")
      }
    }
  }
  func start(_ chat: Chat, video: Bool) async {
    guard let store else { return }
    await store.perform {
      try await permissions(video)
      self.video = video
      account = chat.account
      prepared = false
      connected = false
      let protocolValue = try await store.engine.call(
        "calls", args: .object(["command": "protocol"]))
      let call = try await store.request(
        "createCall",
        [
          "user_id": chat.value["type"]["user_id"], "protocol": protocolValue,
          "is_video": .bool(video),
        ], account: chat.account)
      update(chat.account, call)
    }
  }
  func update(_ a: String, _ v: J) {
    guard let store else { return }
    if v.type == "updateNewCallSignalingData" {
      Task { _ = try? await media("signal", ["data": v["data"]]) }
      return
    }
    account = a
    value = v
    video = v["is_video"].flag
    let state = v["state"]
    switch state.type {
    case "callStatePending":
      phase = v["is_outgoing"].flag ? "Calling…" : "Incoming call"
      present()
    case "callStateExchangingKeys":
      phase = "Securing call…"
      present()
    case "callStateReady":
      present()
      guard !connected else { return }
      connected = true
      Task {
        await store.perform {
          if !prepared {
            try await permissions(video)
            _ = try await media("prepare")
            prepared = true
          }
          _ = try await media("connect", ["ready": state, "outgoing": v["is_outgoing"]])
          started = Date()
        }
      }
    case "callStateDiscarded", "callStateError":
      phase = state.type == "callStateError" ? state["error"]["message"].text : "Call ended"
      timer?.invalidate()
      Task { _ = try? await media("stop") }
      prepared = false
      connected = false
      if state["need_rating"].flag { ratingPrompt() }
    default: break
    }
  }
  func present() {
    if window == nil {
      let w = NSWindow(
        contentRect: NSRect(x: 0, y: 0, width: 640, height: 520),
        styleMask: [.titled, .closable, .resizable], backing: .buffered, defer: false)
      w.title = "TeleSimple call"
      w.identifier = NSUserInterfaceItemIdentifier("TeleSimple.call")
      w.isReleasedWhenClosed = false
      w.contentView = NSHostingView(rootView: CallView(controller: self))
      window = w
      w.center()
    }
    window?.makeKeyAndOrderFront(nil)
    if timer == nil {
      timer = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { [weak self] _ in
        Task { @MainActor in
          if let self, let started = self.started {
            self.duration = Int(Date().timeIntervalSince(started))
          }
        }
      }
    }
  }
  func accept() {
    guard let store else { return }
    Task {
      await store.perform {
        try await permissions(video)
        let p = try await media("protocol")
        _ = try await store.request(
          "acceptCall", ["call_id": value["id"], "protocol": p], account: account)
        _ = try await media("prepare")
        prepared = true
      }
    }
  }
  func hangup() {
    store?.command(
      "discardCall",
      [
        "call_id": value["id"], "is_disconnected": false, "duration": .int(Int64(duration)),
        "is_video": .bool(video), "connection_id": 0,
      ], account: account)
    Task { _ = try? await media("stop") }
    phase = "Call ended"
  }
  func toggleMute() {
    muted.toggle()
    Task { _ = try? await media("mute", ["muted": .bool(muted)]) }
  }
  func toggleCamera() {
    video.toggle()
    Task {
      do {
        if video { try await permissions(true) }
        _ = try await media("media")
      } catch { store?.error = error.localizedDescription }
    }
  }
  func ratingPrompt() {
    guard let store else { return }
    let a = NSAlert()
    a.messageText = "Rate the call"
    let stars = NSPopUpButton(frame: NSRect(x: 0, y: 0, width: 220, height: 28))
    stars.addItems(withTitles: ["★★★★★", "★★★★", "★★★", "★★", "★"])
    a.accessoryView = stars
    a.addButton(withTitle: "Send rating")
    a.addButton(withTitle: "Skip")
    if a.runModal() == .alertFirstButtonReturn {
      store.command(
        "sendCallRating",
        [
          "call_id": value["id"], "rating": .int(Int64(5 - stars.indexOfSelectedItem)),
          "comment": "", "problems": .array([]),
        ], account: account)
    }
  }
}
struct CallView: View {
  @ObservedObject var controller: CallController
  var body: some View {
    VStack(spacing: 20) {
      Text(controller.phase).font(.title2)
      Text(String(format: "%02d:%02d", controller.duration / 60, controller.duration % 60))
        .monospacedDigit()
      ZStack(alignment: .bottomTrailing) {
        if let remote = controller.remote {
          Image(nsImage: remote).resizable().scaledToFit()
        } else {
          Image(systemName: "person.crop.circle.fill").resizable().scaledToFit().foregroundStyle(
            .secondary
          ).padding(45)
        }
        if let local = controller.local {
          Image(nsImage: local).resizable().scaledToFit().frame(width: 150, height: 100).background(
            .black
          ).padding(8)
        }
      }.frame(maxHeight: 320)
      let emojis = controller.value["state"]["emojis"].items.map(\.text).joined(separator: " ")
      if !emojis.isEmpty {
        Text(emojis).font(.title2).help(
          "Compare these emoji with your contact to verify the encrypted call")
      }
      HStack(spacing: 24) {
        if controller.phase == "Incoming call" {
          Button("Accept") { controller.accept() }.tint(.green)
        }
        Button(controller.muted ? "Unmute" : "Mute") { controller.toggleMute() }
        Button(controller.video ? "Camera off" : "Camera on") { controller.toggleCamera() }
        Button("End call", role: .destructive) { controller.hangup() }
      }
    }.padding(24).frame(minWidth: 520, minHeight: 450)
  }
}
