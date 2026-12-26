// swift-tools-version: 5.9
import PackageDescription

let package = Package(
    name: "HearingAidsCore",
    platforms: [
        .iOS(.v16),
        .macOS(.v13)
    ],
    products: [
        .library(
            name: "HearingAidsCore",
            targets: ["HearingAidsCore"]
        )
    ],
    targets: [
        .target(
            name: "HearingAidsCore"
        ),
        .testTarget(
            name: "HearingAidsCoreTests",
            dependencies: ["HearingAidsCore"]
        )
    ]
)
