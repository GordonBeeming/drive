// swift-tools-version:5.9
import PackageDescription

// Wire.swift and Framing.swift are symlinks into macos/Shared so the stub speaks exactly the
// code the extension does. A .NET daemon implements macos/PROTOCOL.md instead.
let package = Package(
    name: "drive-stub-daemon",
    platforms: [.macOS(.v14)],
    targets: [
        .executableTarget(name: "drive-stub-daemon", path: "Sources/drive-stub-daemon")
    ]
)
