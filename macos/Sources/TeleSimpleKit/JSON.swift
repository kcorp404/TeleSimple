/// Int64 is kept as an integer throughout IPC; Telegram message IDs exceed Double's precision.
import Foundation

public enum J: Codable, Equatable, Hashable {
  case object([String: J])
  case array([J])
  case string(String)
  case int(Int64)
  case double(Double)
  case bool(Bool)
  case null
  public init(from decoder: Decoder) throws {
    let c = try decoder.singleValueContainer()
    if c.decodeNil() {
      self = .null
    } else if let v = try? c.decode(Bool.self) {
      self = .bool(v)
    } else if let v = try? c.decode(Int64.self) {
      self = .int(v)
    } else if let v = try? c.decode(Double.self) {
      self = .double(v)
    } else if let v = try? c.decode(String.self) {
      self = .string(v)
    } else if let v = try? c.decode([J].self) {
      self = .array(v)
    } else {
      self = .object(try c.decode([String: J].self))
    }
  }
  public func encode(to encoder: Encoder) throws {
    var c = encoder.singleValueContainer()
    switch self {
    case .object(let v): try c.encode(v)
    case .array(let v): try c.encode(v)
    case .string(let v): try c.encode(v)
    case .int(let v): try c.encode(v)
    case .double(let v): try c.encode(v)
    case .bool(let v): try c.encode(v)
    case .null: try c.encodeNil()
    }
  }
  public subscript(_ key: String) -> J {
    get {
      if case .object(let o) = self { return o[key] ?? .null }
      return .null
    }
    set {
      var o = dictionary
      o[key] = newValue
      self = .object(o)
    }
  }
  public subscript(_ index: Int) -> J { items.indices.contains(index) ? items[index] : .null }
  public var dictionary: [String: J] {
    if case .object(let o) = self { return o }
    return [:]
  }
  public var items: [J] {
    if case .array(let a) = self { return a }
    return []
  }
  public var text: String {
    if case .string(let s) = self { return s }
    return ""
  }
  public var integer: Int64 {
    if case .int(let i) = self { return i }
    if case .string(let s) = self { return Int64(s) ?? 0 }
    return 0
  }
  public var number: Double {
    if case .double(let d) = self { return d }
    return Double(integer)
  }
  public var flag: Bool { self == .bool(true) }
  public var type: String { self["@type"].text }
  public func merged(_ patch: [String: J]) -> J {
    .object(dictionary.merging(patch) { _, new in new })
  }
  public func data() throws -> Data { try JSONEncoder().encode(self) }
  public static func parse(_ data: Data) throws -> J {
    try JSONDecoder().decode(J.self, from: data)
  }
}
extension J: ExpressibleByStringLiteral {
  public init(stringLiteral value: String) { self = .string(value) }
}
extension J: ExpressibleByIntegerLiteral {
  public init(integerLiteral value: Int64) { self = .int(value) }
}
extension J: ExpressibleByBooleanLiteral {
  public init(booleanLiteral value: Bool) { self = .bool(value) }
}
public func td(_ type: String, _ args: [String: J] = [:]) -> J {
  .object(args.merging(["@type": .string(type)]) { _, new in new })
}
public func formatted(_ text: String) -> J {
  td("formattedText", ["text": .string(text), "entities": .array([])])
}
func splitFormatted(_ value: J, limit: Int = 4096) -> [J] {
  let text = value["text"].text
  if text.utf16.count <= limit { return [value] }
  var chunks: [J] = []
  var start = text.startIndex
  var offset = 0
  while start < text.endIndex {
    var end = start
    var length = 0
    while end < text.endIndex {
      let next = text.index(after: end)
      let size = text[end..<next].utf16.count
      if length > 0 && length + size > limit { break }
      length += size
      end = next
    }
    let entities = value["entities"].items.compactMap { entity -> J? in
      let a = Int(entity["offset"].integer)
      let z = a + Int(entity["length"].integer)
      let from = max(a, offset)
      let to = min(z, offset + length)
      guard from < to else { return nil }
      return entity.merged(["offset": .int(Int64(from - offset)), "length": .int(Int64(to - from))])
    }
    chunks.append(
      td(
        "formattedText", ["text": .string(String(text[start..<end])), "entities": .array(entities)])
    )
    start = end
    offset += length
  }
  return chunks
}
struct Chat: Identifiable, Hashable {
  var account: String
  var value: J
  var id: String { "\(account):\(number)" }
  var number: Int64 { value["id"].integer }
  var title: String { value["title"].text }
  var archived: Bool { value["positions"].items.contains { $0["list"].type == "chatListArchive" } }
  var pinned: Bool { value["positions"].items.contains { $0["is_pinned"].flag } }
  var order: Int64 { value["positions"].items.map { $0["order"].integer }.max() ?? 0 }
  var muted: Bool { value["notification_settings"]["mute_for"].integer > 0 }
  var unread: Int64 { value["unread_count"].integer }
  var preview: String { Message(account: account, value: value["last_message"]).preview }
}
struct Message: Identifiable, Hashable {
  var account: String
  var value: J
  var id: Int64 { value["id"].integer }
  var chat: Int64 { value["chat_id"].integer }
  var content: J { value["content"] }
  var outgoing: Bool { value["is_outgoing"].flag }
  var date: Date { Date(timeIntervalSince1970: Double(value["date"].integer)) }
  var text: J { content.type == "messageText" ? content["text"] : content["caption"] }
  var preview: String {
    if !text["text"].text.isEmpty { return text["text"].text }
    switch content.type {
    case "messagePhoto": return "Photo"
    case "messageVideo", "messageVideoNote": return "Video"
    case "messageAnimation": return "GIF"
    case "messageVoiceNote": return "Voice message"
    case "messageAudio": return "Audio"
    case "messageDocument": return content["document"]["file_name"].text
    case "messageSticker": return "Sticker \(content["sticker"]["emoji"].text)"
    case "messagePoll": return content["poll"]["question"]["text"].text
    case "messageLocation", "messageVenue": return "Location"
    case "messageCall": return "Call"
    default:
      return content["text"].text.isEmpty
        ? content.type.replacingOccurrences(of: "message", with: "") : content["text"].text
    }
  }
  var file: J {
    switch content.type {
    case "messagePhoto": return content["photo"]["sizes"].items.last?["photo"] ?? .null
    case "messageVideo": return content["video"]["video"]
    case "messageVideoNote": return content["video_note"]["video"]
    case "messageVoiceNote": return content["voice_note"]["voice"]
    case "messageAnimation": return content["animation"]["animation"]
    case "messageAudio": return content["audio"]["audio"]
    case "messageDocument": return content["document"]["document"]
    case "messageSticker": return content["sticker"]["sticker"]
    default: return .null
    }
  }
}
