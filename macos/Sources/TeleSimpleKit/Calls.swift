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
  @Published var localRotation = 0.0
  @Published var remoteRotation = 0.0
  @Published var remoteMuted = false
  @Published var remoteCameraOff = false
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
    guard let store, value["id"].integer > 0, e["user_id"].integer == value["user_id"].integer
    else { return }
    switch e["event"].text {
    case "callRemoteMedia":
      remoteMuted = e["muted"].flag
      remoteCameraOff = e["camera_off"].flag
      if remoteCameraOff { remote = nil }
    case "callSignal":
      store.command(
        "sendCallSignalingData", ["call_id": value["id"], "data": e["data"]], account: account)
    case "callConnection":
      phase =
        ["Connecting", "Connected", "Failed", "Timed out", "Ended"].indices.contains(
          Int(e["state"].integer))
        ? ["Connecting", "Connected", "Failed", "Timed out", "Ended"][Int(e["state"].integer)]
        : "Connecting"
      if e["state"].integer == 1 && started == nil { started = Date() }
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
      if e["local"].flag {
        local = image
        localRotation = Double(e["rotation"].integer) * 90
      } else {
        remote = image
        remoteRotation = Double(e["rotation"].integer) * 90
      }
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
      guard
        !prepared && !connected
          && !["callStatePending", "callStateExchangingKeys"].contains(value["state"].type)
      else { throw AppFailure.message("End the current call before starting another") }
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
      guard a == account, v["call_id"] == value["id"] else { return }
      Task { _ = try? await media("signal", ["data": v["data"]]) }
      return
    }
    if value["id"].integer > 0, a != account || v["id"] != value["id"],
      ["callStatePending", "callStateExchangingKeys", "callStateReady"].contains(
        value["state"].type)
    {
      if v["state"].type == "callStatePending" && !v["is_outgoing"].flag {
        store.command(
          "discardCall",
          [
            "call_id": v["id"], "is_disconnected": false, "duration": 0, "is_video": v["is_video"],
            "connection_id": 0,
          ], account: a)
      }
      return
    }
    let rank: [String: Int] = [
      "callStatePending": 1, "callStateExchangingKeys": 2, "callStateReady": 3,
      "callStateDiscarded": 4, "callStateError": 4,
    ]
    if a == account, v["id"] == value["id"],
      (rank[value["state"].type] ?? 0) > (rank[v["state"].type] ?? 0)
    {
      return
    }
    if a != account || v["id"] != value["id"] {
      local = nil
      remote = nil
      remoteMuted = false
      remoteCameraOff = false
      duration = 0
      started = nil
      muted = false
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
      timer = nil
      started = nil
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
        _ = try await media("prepare")
        prepared = true
        do {
          _ = try await store.request(
            "acceptCall", ["call_id": value["id"], "protocol": p], account: account)
        } catch {
          _ = try? await media("stop")
          prepared = false
          throw error
        }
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
      Text(
        controller.store?.chats.values.first(where: {
          $0.account == controller.account
            && $0.value["type"]["user_id"] == controller.value["user_id"]
        })?.title ?? "Telegram call"
      ).font(.title2.bold())
      Text(controller.phase).foregroundStyle(.secondary)
      if controller.remoteMuted {
        Label("Contact’s microphone is muted", systemImage: "mic.slash").font(.caption)
      }
      Text(String(format: "%02d:%02d", controller.duration / 60, controller.duration % 60))
        .monospacedDigit()
      ZStack(alignment: .bottomTrailing) {
        if let remote = controller.remote {
          Image(nsImage: remote).resizable().scaledToFit().rotationEffect(
            .degrees(controller.remoteRotation))
        } else {
          Image(systemName: "person.crop.circle.fill").resizable().scaledToFit().foregroundStyle(
            .secondary
          ).padding(45)
        }
        if let local = controller.local {
          Image(nsImage: local).resizable().scaledToFit().rotationEffect(
            .degrees(controller.localRotation)
          ).frame(width: 150, height: 100).background(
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
