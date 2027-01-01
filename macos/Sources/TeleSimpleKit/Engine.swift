import CryptoKit
import Foundation
import Security

enum AppFailure: LocalizedError {
  case message(String)
  var errorDescription: String? {
    if case .message(let s) = self { return s }
    return nil
  }
}
enum Secrets {
  static let service = "app.telesimple.native"
  static func read(_ name: String) throws -> Data? {
    let query: [String: Any] = [
      kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: service,
      kSecAttrAccount as String: name, kSecReturnData as String: true,
      kSecMatchLimit as String: kSecMatchLimitOne,
    ]
    var item: CFTypeRef?
    let status = SecItemCopyMatching(query as CFDictionary, &item)
    if status == errSecItemNotFound { return nil }
    guard status == errSecSuccess else {
      throw AppFailure.message(
        "Keychain is unavailable (\(status)). Existing data has been preserved.")
    }
    return item as? Data
  }
  static func write(_ name: String, _ data: Data) throws {
    let query: [String: Any] = [
      kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: service,
      kSecAttrAccount as String: name,
    ]
    let update = SecItemUpdate(
      query as CFDictionary, [kSecValueData as String: data] as CFDictionary)
    if update == errSecItemNotFound {
      var add = query
      add[kSecValueData as String] = data
      add[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
      guard SecItemAdd(add as CFDictionary, nil) == errSecSuccess else {
        throw AppFailure.message("Could not save to Keychain")
      }
    } else if update != errSecSuccess {
      throw AppFailure.message("Could not update Keychain")
    }
  }
  static func key() throws -> Data {
    if let key = try read("database-key") {
      guard key.count == 32 else {
        throw AppFailure.message("Invalid database key; data has been preserved")
      }
      return key
    }
    // A missing Keychain entry must never replace an existing encrypted database.
    guard
      !FileManager.default.fileExists(atPath: Paths.root.appendingPathComponent("state.enc").path)
    else {
      throw AppFailure.message(
        "The encrypted database exists but its Keychain key is missing. Restore the original Keychain before opening it."
      )
    }
    var bytes = [UInt8](repeating: 0, count: 32)
    guard SecRandomCopyBytes(kSecRandomDefault, bytes.count, &bytes) == errSecSuccess else {
      throw AppFailure.message("Could not generate an encryption key")
    }
    let key = Data(bytes)
    try write("database-key", key)
    return key
  }
  static func digest(_ text: String, salt: String) -> String {
    SHA256.hash(data: Data((salt + text).utf8)).map { String(format: "%02x", $0) }.joined()
  }
}
enum Paths {
  static var root: URL {
    if let p = ProcessInfo.processInfo.environment["TELESIMPLE_HOME"] {
      return URL(fileURLWithPath: p)
    }
    return FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
      .appendingPathComponent("TeleSimple", isDirectory: true)
  }
  static var binary: URL { Bundle.main.executableURL!.deletingLastPathComponent() }
  static var frameworks: URL { Bundle.main.bundleURL.appendingPathComponent("Contents/Frameworks") }
}
@MainActor final class Engine {
  var onEvent: ((J) -> Void)?
  private var process: Process?
  private var input: FileHandle?
  private var next: Int64 = 0
  private var pending: [Int64: CheckedContinuation<J, Error>] = [:]
  private var timers: [Int64: Task<Void, Never>] = [:]
  private var buffer = Data()
  func start() throws {
    try FileManager.default.createDirectory(
      at: Paths.root, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
    let p = Process()
    p.executableURL = Paths.binary.appendingPathComponent("telesimple-engine")
    p.arguments = [
      "--root", Paths.root.path, "--tdlib",
      Paths.frameworks.appendingPathComponent("libtdjson.dylib").path, "--wa",
      Paths.binary.appendingPathComponent("telesimple-wa").path,
    ]
    let output = Pipe()
    let stdin = Pipe()
    p.standardInput = stdin
    p.standardOutput = output
    p.standardError = FileHandle.nullDevice
    input = stdin.fileHandleForWriting
    output.fileHandleForReading.readabilityHandler = { [weak self] handle in
      let data = handle.availableData
      Task { @MainActor in self?.receive(data) }
    }
    p.terminationHandler = { [weak self] _ in
      Task { @MainActor in
        self?.failed("The messaging engine stopped. Restart TeleSimple to reconnect.")
      }
    }
    try p.run()
    process = p
  }
  private func receive(_ data: Data) {
    guard !data.isEmpty else { return }
    buffer.append(data)
    while let end = buffer.firstIndex(of: 10) {
      let line = buffer[..<end]
      buffer.removeSubrange(...end)
      guard let value = try? J.parse(Data(line)) else { continue }
      let id = value["id"].integer
      if id > 0, let completion = pending.removeValue(forKey: id) {
        timers.removeValue(forKey: id)?.cancel()
        if value["ok"].flag {
          completion.resume(returning: value["result"])
        } else {
          completion.resume(
            throwing: AppFailure.message(
              value["error"].text.isEmpty ? value["result"]["message"].text : value["error"].text))
        }
      } else {
        onEvent?(value)
      }
    }
  }
  private func failed(_ message: String) {
    for t in timers.values { t.cancel() }
    timers.removeAll()
    for c in pending.values { c.resume(throwing: AppFailure.message(message)) }
    pending.removeAll()
    onEvent?(.object(["event": "error", "error": .string(message)]))
  }
  func call(_ method: String, account: String = "", args: J = .object([:]), timeout: UInt64 = 120)
    async throws -> J
  {
    guard process?.isRunning == true, let input else {
      throw AppFailure.message("The messaging engine is not running")
    }
    next += 1
    let id = next
    let payload =
      try J.object([
        "id": .int(id), "method": .string(method), "account": .string(account), "args": args,
      ]).data() + Data([10])
    return try await withCheckedThrowingContinuation { c in
      pending[id] = c
      do { try input.write(contentsOf: payload) } catch {
        pending.removeValue(forKey: id)?.resume(throwing: error)
        return
      }
      timers[id] = Task { [weak self] in
        do { try await Task.sleep(nanoseconds: timeout * 1_000_000_000) } catch { return }
        self?.pending.removeValue(forKey: id)?.resume(
          throwing: AppFailure.message(
            "The request timed out. Check your connection and try again."))
        self?.timers.removeValue(forKey: id)
      }
    }
  }
  func stop() {
    try? input?.close()
    input = nil
    let p = process
    process = nil
    Task {
      try? await Task.sleep(nanoseconds: 7_000_000_000)
      if p?.isRunning == true { p?.terminate() }
    }
  }
}
