// swift-tools-version: 5.9
import PackageDescription

let package = Package(
    name: "BackThreadMac",
    platforms: [
        .macOS(.v14)
    ],
    products: [
        .library(name: "BackThreadMacCore", targets: ["BackThreadMacCore"]),
        .executable(name: "BackThreadMac", targets: ["BackThreadMac"])
    ],
    targets: [
        .target(
            name: "CBTWire",
            path: "Sources/CBTWire",
            publicHeadersPath: "include"
        ),
        .target(
            name: "BackThreadMacCore",
            dependencies: ["CBTWire"],
            path: "Sources/BackThreadMacCore"
        ),
        .executableTarget(
            name: "BackThreadMac",
            dependencies: ["BackThreadMacCore"],
            path: "Sources/BackThreadMac"
        ),
        .testTarget(
            name: "BackThreadMacTests",
            dependencies: ["BackThreadMacCore"],
            path: "Tests/BackThreadMacTests"
        )
    ]
)
