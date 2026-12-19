// swift-tools-version:5.9
import PackageDescription

let package = Package(
    name: "BrightBar",
    platforms: [.macOS(.v13)],
    targets: [
        .executableTarget(
            name: "BrightBar",
            path: "Sources/BrightBar",
            linkerSettings: [
                .linkedFramework("IOKit"),
                .linkedFramework("CoreGraphics"),
                .linkedFramework("AppKit"),
                .linkedFramework("ServiceManagement"),
                .linkedFramework("Carbon"),
            ]
        )
    ]
)
