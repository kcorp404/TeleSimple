import AVFoundation
import AVKit
import AppKit
import LinkPresentation
import PDFKit
import SwiftUI
import UniformTypeIdentifiers
import WebKit

@MainActor func outgoingLinkPreview(_ text: String) async -> [String: J] {
  guard let detector = try? NSDataDetector(types: NSTextCheckingResult.CheckingType.link.rawValue),
    let url = detector.firstMatch(in: text, range: NSRange(text.startIndex..., in: text))?.url,
    ["https", "http"].contains(url.scheme ?? "")
  else { return [:] }
  let provider = LPMetadataProvider()
  provider.timeout = 5
  guard let metadata = try? await provider.startFetchingMetadata(for: url) else { return [:] }
  return [
    "link_preview_url": .string(url.absoluteString),
    "link_preview_title": .string(metadata.title ?? url.host ?? url.absoluteString),
  ]
}

@MainActor func mediaMetadata(_ url: URL, video: Bool) async -> [String: J] {
  var fields: [String: J] = [:]
  var preview = NSImage(contentsOf: url)
  if video {
    let asset = AVURLAsset(url: url)
    if let duration = try? await asset.load(.duration) {
      let seconds = CMTimeGetSeconds(duration)
      if seconds.isFinite { fields["duration"] = .int(Int64(max(0, seconds.rounded(.up)))) }
    }
    if let tracks = try? await asset.loadTracks(withMediaType: .video), let track = tracks.first,
      let size = try? await track.load(.naturalSize),
      let transform = try? await track.load(.preferredTransform)
    {
      let actual = size.applying(transform)
      fields["width"] = .int(Int64(abs(actual.width)))
      fields["height"] = .int(Int64(abs(actual.height)))
    }
    let generator = AVAssetImageGenerator(asset: asset)
    generator.appliesPreferredTrackTransform = true
    generator.maximumSize = CGSize(width: 320, height: 320)
    if let cg = try? generator.copyCGImage(at: .zero, actualTime: nil) {
      preview = NSImage(cgImage: cg, size: .zero)
    }
  } else if let image = preview, let bitmap = image.representations.first {
    fields["width"] = .int(Int64(bitmap.pixelsWide))
    fields["height"] = .int(Int64(bitmap.pixelsHigh))
  }
  if let image = preview, image.size.width > 0 {
    let scale = min(1, 160 / max(image.size.width, image.size.height))
    let size = NSSize(width: image.size.width * scale, height: image.size.height * scale)
    let thumbnail = NSImage(size: size)
    thumbnail.lockFocus()
    image.draw(in: NSRect(origin: .zero, size: size))
    thumbnail.unlockFocus()
    if let tiff = thumbnail.tiffRepresentation, let bitmap = NSBitmapImageRep(data: tiff),
      let jpeg = bitmap.representation(using: .jpeg, properties: [.compressionFactor: 0.7])
    {
      let folder = Paths.root.appendingPathComponent("temp")
      try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
      let path = folder.appendingPathComponent("Thumb-\(UUID().uuidString).jpg")
      if (try? jpeg.write(to: path)) != nil {
        fields["thumbnail"] = td(
          "inputThumbnail",
          [
            "thumbnail": td("inputFileLocal", ["path": .string(path.path)]),
            "width": .int(Int64(size.width)), "height": .int(Int64(size.height)),
          ])
      }
    }
  }
  return fields
}
func packedWaveform(_ samples: [CGFloat]) -> Data {
  let count = min(100, samples.count)
  guard count > 0 else { return Data() }
  var bytes = [UInt8](repeating: 0, count: (count * 5 + 7) / 8)
  for i in 0..<count {
    let v = UInt16(min(31, max(0, Int(samples[i] * 31))))
    let bit = i * 5
    let byte = bit / 8
    let shift = bit % 8
    bytes[byte] |= UInt8((v << shift) & 255)
    if byte + 1 < bytes.count { bytes[byte + 1] |= UInt8((v << shift) >> 8) }
  }
  return Data(bytes)
}
struct RichText: View {
  let value: J
  @State private var spoilers = false
  var body: some View {
    Text(attributed).textSelection(.enabled).onTapGesture { spoilers.toggle() }
  }
  var attributed: AttributedString {
    let string = value["text"].text
    var result =
      (try? AttributedString(
        markdown: string, options: .init(interpretedSyntax: .inlineOnlyPreservingWhitespace)))
      ?? AttributedString(string)
    if !value["entities"].items.isEmpty { result = AttributedString(string) }
    for entity in value["entities"].items {
      let location = Int(entity["offset"].integer)
      let length = Int(entity["length"].integer)
      guard location >= 0, length >= 0, location + length <= string.utf16.count,
        let sr = Range(NSRange(location: location, length: length), in: string),
        let range = Range(sr, in: result)
      else { continue }
      switch entity["type"].type {
      case "textEntityTypeBold": result[range].inlinePresentationIntent = .stronglyEmphasized
      case "textEntityTypeItalic": result[range].inlinePresentationIntent = .emphasized
      case "textEntityTypeStrikethrough": result[range].strikethroughStyle = .single
      case "textEntityTypeUnderline": result[range].underlineStyle = .single
      case "textEntityTypeCode", "textEntityTypePre", "textEntityTypePreCode":
        result[range].font = .system(.body, design: .monospaced)
        result[range].backgroundColor = .gray.opacity(0.12)
      case "textEntityTypeTextUrl": result[range].link = safeURL(entity["type"]["url"].text)
      case "textEntityTypeUrl": result[range].link = safeURL(String(string[sr]))
      case "textEntityTypeEmailAddress": result[range].link = URL(string: "mailto:\(string[sr])")
      case "textEntityTypeMention":
        result[range].link = URL(string: "https://t.me/\(string[sr].dropFirst())")
      case "textEntityTypeSpoiler":
        if !spoilers {
          result[range].foregroundColor = .clear
          result[range].backgroundColor = .secondary
        }
      default: break
      }
    }
    return result
  }
  func safeURL(_ value: String) -> URL? {
    let url = URL(string: value.contains(":") ? value : "https://\(value)")
    return ["https", "http", "mailto", "tg"].contains(url?.scheme ?? "") ? url : nil
  }
}
struct MessageContent: View {
  @EnvironmentObject var store: Store
  let message: Message
  @State private var url: URL?
  @State private var downloading = false
  @State private var viewer = false
  @State private var spoiler = false
  @State private var player: AVPlayer?
  var content: J { message.content }
  var actualFile: J {
    store.files["\(message.account):\(message.file["id"].integer)"] ?? message.file
  }
  var body: some View {
    VStack(alignment: .leading, spacing: 8) {
      switch content.type {
      case "messageText":
        RichText(value: content["text"])
        if content["link_preview"] != .null { linkPreview }
      case "messagePhoto", "messageSticker":
        if content["has_spoiler"].flag && !spoiler {
          Button("Reveal spoiler") { spoiler = true }.frame(width: 260, height: 180).background(
            .ultraThinMaterial)
        } else if let url, url.pathExtension == "tgs" {
          AnimatedSticker(url: url).frame(width: 240, height: 240)
        } else if let player {
          VideoPlayer(player: player).frame(width: 240, height: 240)
        } else if let url, let image = NSImage(contentsOf: url) {
          AnimatedImage(image: image).frame(maxWidth: 320, maxHeight: 300).onTapGesture {
            viewer = true
          }
        } else {
          downloadButton(image: true)
        }
        if !message.text["text"].text.isEmpty { RichText(value: message.text) }
      case "messageVideo", "messageVideoNote", "messageAnimation":
        if let player {
          VideoPlayer(player: player).frame(width: 300, height: 210).clipShape(
            RoundedRectangle(cornerRadius: 8)
          ).onAppear { if content.type == "messageAnimation" { player.play() } }.onDisappear {
            player.pause()
          }
        } else {
          downloadButton(image: true)
        }
        if !message.text["text"].text.isEmpty { RichText(value: message.text) }
      case "messageVoiceNote", "messageAudio":
        HStack {
          Button {
            if let player {
              if player.rate == 0 { player.play() } else { player.pause() }
            } else {
              download(play: true)
            }
          } label: {
            Image(
              systemName: player?.rate == 0 || player == nil
                ? "play.circle.fill" : "pause.circle.fill"
            ).font(.largeTitle)
          }.buttonStyle(.plain)
          VStack(alignment: .leading) {
            if content.type == "messageVoiceNote" {
              WaveformView(samples: waveform).frame(width: 190, height: 28)
            } else {
              Text(
                content["audio"]["title"].text.isEmpty ? "Audio" : content["audio"]["title"].text)
            }
            Text("\(duration / 60):\(String(format:"%02lld",duration % 60))").font(.caption)
              .foregroundStyle(.secondary)
          }
          if downloading { ProgressView().controlSize(.small) }
        }
        if !message.text["text"].text.isEmpty { RichText(value: message.text) }
      case "messageDocument":
        HStack {
          Image(
            systemName: content["document"]["mime_type"].text == "application/pdf"
              ? "doc.richtext" : "doc.fill"
          ).font(.largeTitle).foregroundStyle(store.accent)
          VStack(alignment: .leading) {
            Text(content["document"]["file_name"].text)
            Text(
              ByteCountFormatter.string(
                fromByteCount: actualFile["size"].integer, countStyle: .file)
            ).font(.caption).foregroundStyle(.secondary)
          }
          Spacer()
          Button(url == nil ? "Download" : "Open") {
            if url == nil { download() } else { viewer = true }
          }
        }
        if !message.text["text"].text.isEmpty { RichText(value: message.text) }
      case "messagePoll": PollView(message: message)
      case "messageLocation", "messageVenue":
        let l = content.type == "messageVenue" ? content["venue"]["location"] : content["location"]
        Link(
          destination: URL(
            string: "https://maps.apple.com/?ll=\(l["latitude"].number),\(l["longitude"].number)")!
        ) {
          Label(
            content.type == "messageVenue" ? content["venue"]["title"].text : "View location",
            systemImage: "map.fill")
        }
      case "messageContact":
        VStack(alignment: .leading) {
          Label(
            "\(content["contact"]["first_name"].text) \(content["contact"]["last_name"].text)",
            systemImage: "person.crop.circle.fill")
          Text(content["contact"]["phone_number"].text).textSelection(.enabled)
        }
      case "messageCall":
        Label(
          "\(content["is_video"].flag ? "Video" : "Voice") call · \(content["duration"].integer)s",
          systemImage: "phone.fill")
      case "messageDice":
        Text(content["emoji"].text + " " + String(content["value"].integer)).font(.largeTitle)
      default: Text(message.preview).font(.callout).foregroundStyle(.secondary)
      }
    }
    .sheet(isPresented: $viewer) {
      if let url { MediaViewer(url: url, message: message).frame(minWidth: 650, minHeight: 520) }
    }
    .contextMenu {
      if let url {
        Button("Save as…") { save(url) }
        Button("Show in Finder") { NSWorkspace.shared.activateFileViewerSelecting([url]) }
        Button("Open with default app") { open(url) }
      }
    }
    .task(id: actualFile) {
      if actualFile["local"]["is_downloading_completed"].flag {
        url = URL(fileURLWithPath: actualFile["local"]["path"].text)
        if [
          "messageVideo", "messageVideoNote", "messageAnimation", "messageVoiceNote",
          "messageAudio",
        ].contains(content.type), let url {
          await preparePlayer(url)
        }
        if content.type == "messageSticker", let url, url.pathExtension == "webm" {
          await preparePlayer(url)
        }
      } else if shouldAutoDownload {
        download()
      }
    }
  }
  var shouldAutoDownload: Bool {
    guard message.file != .null, store.settings["autoDownload"] != .bool(false) else {
      return false
    }
    let type = store.chats["\(message.account):\(message.chat)"]?.value["type"] ?? .null
    let scope =
      type["is_channel"].flag
      ? "Channels"
      : ["chatTypeBasicGroup", "chatTypeSupergroup"].contains(type.type) ? "Groups" : "Private"
    let kind: String
    let fallback: Bool
    let limit: Int64
    switch content.type {
    case "messagePhoto":
      kind = "Photos" + scope
      fallback = true
      limit = 20
    case "messageVideo", "messageVideoNote":
      kind = "Videos" + scope
      fallback = scope == "Private"
      limit = store.settings["maxVideoMB"].integer == 0 ? 15 : store.settings["maxVideoMB"].integer
    case "messageDocument", "messageAudio":
      kind = "Files" + scope
      fallback = scope == "Private"
      limit = store.settings["maxFileMB"].integer == 0 ? 3 : store.settings["maxFileMB"].integer
    case "messageVoiceNote":
      kind = "VoiceNotes"
      fallback = true
      limit = 20
    case "messageSticker", "messageAnimation":
      kind = "StickersAndGifs"
      fallback = true
      limit = 20
    default: return false
    }
    return (store.settings[kind] == .null ? fallback : store.settings[kind].flag)
      && actualFile["size"].integer < max(1, limit) * 1024 * 1024
  }
  var duration: Int64 {
    content["voice_note"]["duration"].integer + content["audio"]["duration"].integer
  }
  var waveform: [CGFloat] {
    guard let bytes = Data(base64Encoded: content["voice_note"]["waveform"].text), !bytes.isEmpty
    else { return Array(repeating: 0.3, count: 40) }
    // Telegram packs samples into 5-bit values.
    let data = Array(bytes)
    return (0..<(data.count * 8 / 5)).map { i in
      let bit = i * 5
      let byte = bit / 8
      let shift = bit % 8
      let word = UInt16(data[byte]) | (byte + 1 < data.count ? UInt16(data[byte + 1]) << 8 : 0)
      return CGFloat((word >> shift) & 31) / 31
    }
  }
  @ViewBuilder var linkPreview: some View {
    let preview = content["link_preview"]
    if let url = URL(string: preview["url"].text), ["https", "http"].contains(url.scheme ?? "") {
      Link(destination: url) {
        VStack(alignment: .leading, spacing: 4) {
          Text(preview["site_name"].text).font(.caption).foregroundStyle(store.accent)
          Text(preview["title"].text).font(.callout.bold())
          Text(preview["description"]["text"].text).font(.caption).lineLimit(4)
        }.padding(10).background(.quaternary, in: RoundedRectangle(cornerRadius: 8))
      }.buttonStyle(.plain)
    }
  }
  func downloadButton(image: Bool) -> some View {
    Button {
      download()
    } label: {
      ZStack {
        RoundedRectangle(cornerRadius: 8).fill(store.accent.opacity(0.08)).frame(
          width: 240, height: image ? 155 : 50)
        if let data = Data(base64Encoded: message.value["_raw"]["thumb"].text),
          let image = NSImage(data: data)
        {
          Image(nsImage: image).resizable().scaledToFit().frame(width: 240, height: 155).blur(
            radius: 8)
        }
        if downloading {
          ProgressView()
        } else {
          Label("Download", systemImage: "arrow.down.circle.fill").padding(10).background(
            .regularMaterial, in: Capsule())
        }
      }
    }.buttonStyle(.plain).disabled(downloading)
  }
  func download(play: Bool = false) {
    guard !downloading else { return }
    downloading = true
    Task {
      do {
        let downloaded = try await store.download(message)
        url = downloaded
        if [
          "messageVideo", "messageVideoNote", "messageAnimation", "messageVoiceNote",
          "messageAudio",
        ].contains(content.type) {
          await preparePlayer(downloaded)
          if play { player?.play() }
        }
      } catch { store.error = error.localizedDescription }
      downloading = false
    }
  }
  func preparePlayer(_ file: URL) async {
    guard player == nil else { return }
    let asset = AVURLAsset(url: file)
    if (try? await asset.load(.isPlayable)) == true {
      player = AVPlayer(playerItem: AVPlayerItem(asset: asset))
    } else {
      do {
        let video = ["messageSticker", "messageVideo", "messageVideoNote", "messageAnimation"]
          .contains(content.type)
        let result = try await store.engine.call(
          "media.convert",
          args: .object(["path": .string(file.path), "voice": false, "video": .bool(video)]),
          timeout: 300)
        player = AVPlayer(url: URL(fileURLWithPath: result["path"].text))
      } catch { store.error = error.localizedDescription }
    }
  }
}
struct PollView: View {
  @EnvironmentObject var store: Store
  let message: Message
  @State private var selected = Set<Int64>()
  var poll: J { message.content["poll"] }
  var body: some View {
    VStack(alignment: .leading, spacing: 10) {
      RichText(value: poll["question"]).fontWeight(.semibold)
      ForEach(Array(poll["options"].items.enumerated()), id: \.offset) { i, option in
        Button {
          let id = Int64(i)
          if selected.contains(id) {
            selected.remove(id)
          } else {
            if !poll["type"]["allow_multiple_answers"].flag { selected.removeAll() }
            selected.insert(id)
          }
          vote()
        } label: {
          VStack(alignment: .leading, spacing: 4) {
            HStack {
              Image(
                systemName: option["is_chosen"].flag || selected.contains(Int64(i))
                  ? "checkmark.circle.fill" : "circle")
              RichText(value: option["text"])
              Spacer()
              Text("\(option["voter_count"].integer)")
            }
            ProgressView(
              value: Double(option["voter_count"].integer),
              total: Double(max(1, poll["total_voter_count"].integer)))
          }
        }.buttonStyle(.plain).disabled(poll["is_closed"].flag)
      }
      Text("\(poll["total_voter_count"].integer) votes\(poll["is_closed"].flag ? " · Closed" : "")")
        .font(.caption).foregroundStyle(.secondary)
    }.frame(minWidth: 220)
  }
  func vote() {
    store.command(
      "setPollAnswer",
      [
        "chat_id": .int(message.chat), "message_id": .int(message.id),
        "option_ids": .array(selected.map(J.int)),
      ], account: message.account)
  }
}
struct MediaViewer: View {
  @EnvironmentObject var store: Store
  @Environment(\.dismiss) var dismiss
  let url: URL
  let message: Message
  @State private var scale: CGFloat = 1
  @State private var index = 0
  @State private var currentURL: URL?
  var displayed: URL { currentURL ?? url }
  var body: some View {
    VStack {
      HStack {
        Text(displayed.lastPathComponent).lineLimit(1)
        Spacer()
        Button {
          navigate(-1)
        } label: {
          Image(systemName: "chevron.left")
        }
        Button {
          navigate(1)
        } label: {
          Image(systemName: "chevron.right")
        }
        Button("Save as…") { save(displayed) }
        Button("Copy") {
          if let image = NSImage(contentsOf: displayed) {
            NSPasteboard.general.clearContents()
            NSPasteboard.general.writeObjects([image])
          }
        }
        Button("Open externally") { open(displayed) }
        Button("Done") { dismiss() }
      }.padding()
      if displayed.pathExtension.lowercased() == "pdf" {
        PDFDocumentView(url: displayed)
      } else if let image = NSImage(contentsOf: displayed) {
        ScrollView([.horizontal, .vertical]) {
          Image(nsImage: image).resizable().scaledToFit().frame(
            width: max(300, image.size.width * scale)
          ).padding()
        }
        Slider(value: $scale, in: 0.2...4).padding()
      } else if ["mp4", "mov", "m4v", "m4a", "mp3", "wav"].contains(
        displayed.pathExtension.lowercased())
      {
        VideoPlayer(player: AVPlayer(url: displayed))
      } else {
        ContentUnavailableView(
          "File ready", systemImage: "doc", description: Text(displayed.lastPathComponent))
        Button("Open with default application") { open(displayed) }
        Spacer()
      }
    }
  }
  func navigate(_ direction: Int) {
    let media = (store.messages["\(message.account):\(message.chat)"] ?? []).filter {
      $0.file != .null
    }
    guard !media.isEmpty else { return }
    let start = media.firstIndex { $0.id == message.id } ?? 0
    index += direction
    let next = media[(start + index % media.count + media.count) % media.count]
    Task { await store.perform { currentURL = try await store.download(next) } }
  }
}
struct PDFDocumentView: NSViewRepresentable {
  let url: URL
  func makeNSView(context: Context) -> PDFView {
    let view = PDFView()
    view.autoScales = true
    view.displayMode = .singlePageContinuous
    view.document = PDFDocument(url: url)
    return view
  }
  func updateNSView(_ view: PDFView, context: Context) {
    if view.document?.documentURL != url { view.document = PDFDocument(url: url) }
  }
}
struct AnimatedImage: NSViewRepresentable {
  let image: NSImage
  func makeNSView(context: Context) -> NSImageView {
    let v = NSImageView()
    v.imageScaling = .scaleProportionallyUpOrDown
    v.animates = true
    return v
  }
  func updateNSView(_ view: NSImageView, context: Context) { view.image = image }
}
struct AnimatedSticker: NSViewRepresentable {
  @EnvironmentObject var store: Store
  let url: URL
  func makeNSView(context: Context) -> WKWebView {
    let config = WKWebViewConfiguration()
    config.websiteDataStore = .nonPersistent()
    return WKWebView(frame: .zero, configuration: config)
  }
  func updateNSView(_ web: WKWebView, context: Context) {
    Task {
      guard
        let value = try? await store.engine.call(
          "media.tgs", args: .object(["path": .string(url.path)])), let data = try? value.data(),
        let json = String(data: data, encoding: .utf8),
        let scriptURL = Bundle.main.url(forResource: "lottie.min", withExtension: "js"),
        let js = try? String(contentsOf: scriptURL, encoding: .utf8)
      else { return }
      let html =
        "<html><head><meta http-equiv='Content-Security-Policy' content=\"default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; img-src data:;\"><style>body{margin:0}#s{width:100%;height:100%}</style></head><body><div id='s'></div><script>\(js)</script><script>lottie.loadAnimation({container:document.getElementById('s'),renderer:'svg',loop:true,autoplay:true,animationData:\(json.replacingOccurrences(of:"<",with:"\\u003c"))});</script></body></html>"
      web.loadHTMLString(html, baseURL: nil)
    }
  }
}
@MainActor final class VoiceRecorder: NSObject, ObservableObject {
  @Published var recording = false
  @Published var elapsed: TimeInterval = 0
  @Published var samples: [CGFloat] = []
  private var recorder: AVAudioRecorder?
  private var timer: Timer?
  private var url: URL?
  func start() async throws {
    guard await AVCaptureDevice.requestAccess(for: .audio) else {
      throw AppFailure.message(
        "Allow microphone access in System Settings to record voice messages")
    }
    let folder = Paths.root.appendingPathComponent("temp")
    try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    let url = folder.appendingPathComponent("Voice-\(UUID().uuidString).caf")
    self.url = url
    let recorder = try AVAudioRecorder(
      url: url,
      settings: [
        AVFormatIDKey: kAudioFormatLinearPCM, AVSampleRateKey: 48000, AVNumberOfChannelsKey: 1,
        AVLinearPCMBitDepthKey: 16, AVLinearPCMIsFloatKey: false,
      ])
    recorder.isMeteringEnabled = true
    guard recorder.record() else { throw AppFailure.message("The microphone could not start") }
    self.recorder = recorder
    recording = true
    samples = []
    elapsed = 0
    timer = Timer.scheduledTimer(withTimeInterval: 0.1, repeats: true) { [weak self] _ in
      Task { @MainActor in
        guard let self, let r = self.recorder else { return }
        r.updateMeters()
        self.elapsed = r.currentTime
        self.samples.append(CGFloat(pow(10, Double(r.averagePower(forChannel: 0)) / 30)))
        if self.samples.count > 80 { self.samples.removeFirst() }
      }
    }
  }
  func stop() -> URL? {
    timer?.invalidate()
    recorder?.stop()
    recorder = nil
    recording = false
    return url
  }
  func cancel() {
    if let url = stop() { try? FileManager.default.removeItem(at: url) }
    url = nil
  }
}
struct WaveformView: View {
  var samples: [CGFloat]
  var body: some View {
    Canvas { context, size in
      let values = samples.isEmpty ? Array(repeating: CGFloat(0.2), count: 40) : samples
      let count = min(80, values.count)
      let w = size.width / CGFloat(max(1, count))
      for i in 0..<count {
        let h = max(2, min(1, values[i]) * size.height)
        context.fill(
          Path(
            roundedRect: CGRect(
              x: CGFloat(i) * w, y: (size.height - h) / 2, width: max(1, w - 2), height: h),
            cornerRadius: 1), with: .foreground)
      }
    }
  }
}
@MainActor func save(_ url: URL) {
  let panel = NSSavePanel()
  panel.nameFieldStringValue = url.lastPathComponent
  if panel.runModal() == .OK, let dest = panel.url {
    do {
      if FileManager.default.fileExists(atPath: dest.path) {
        try FileManager.default.removeItem(at: dest)
      }
      try FileManager.default.copyItem(at: url, to: dest)
    } catch {
      let a = NSAlert(error: error)
      a.runModal()
    }
  }
}
@MainActor func open(_ url: URL) {
  if [
    "app", "command", "sh", "bash", "zsh", "py", "js", "scpt", "pkg", "dmg", "workflow", "exe",
    "bat", "ps1",
  ].contains(url.pathExtension.lowercased()) {
    confirm(
      "Open this downloaded file?",
      detail:
        "\(url.lastPathComponent) can run software on your Mac. Open it only if you trust its sender."
    ) { NSWorkspace.shared.open(url) }
  } else {
    NSWorkspace.shared.open(url)
  }
}
