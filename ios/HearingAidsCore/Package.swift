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
        ),
        .executable(
            name: "HearingAidsCoreCLI",
            targets: ["HearingAidsCoreCLI"]
        )
    ],
    targets: [
        .target(
            name: "HearingAidsCore"
        ),
        .executableTarget(
            name: "HearingAidsCoreCLI",
            dependencies: ["HearingAidsCore"]
        ),
        .testTarget(
            name: "HearingAidsCoreTests",
            dependencies: ["HearingAidsCore"]
        )
    ]
)
