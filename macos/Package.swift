// swift-tools-version: 5.9

import PackageDescription

let package = Package(
  name: "TeleSimple", platforms: [.macOS("15.0")],
  products: [
    .executable(name: "TeleSimple", targets: ["TeleSimple"])
  ],
  targets: [
    .target(name: "TeleSimpleKit", resources: [.copy("Resources")]),
    .executableTarget(name: "TeleSimple", dependencies: ["TeleSimpleKit"]),
    .testTarget(name: "TeleSimpleTests", dependencies: ["TeleSimpleKit"]),
  ], swiftLanguageVersions: [.v5])
