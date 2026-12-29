// swift-tools-version: 6.2
import PackageDescription

// Windows targets from liuzhao1225/codex-account-switcher, without macOS UI and tests.
let package = Package(
    name: "CodexAccountSwitcher",
    defaultLocalization: "en",
    products: [.executable(name: "SwitcherHost", targets: ["SwitcherHost"])],
    targets: [
        .target(name: "SwitcherPlatform", linkerSettings: [
            .linkedLibrary("advapi32", .when(platforms: [.windows])),
            .linkedLibrary("ole32", .when(platforms: [.windows]))
        ]),
        .target(name: "SwitcherCore", dependencies: [
            .target(name: "SwitcherPlatform", condition: .when(platforms: [.windows]))
        ]),
        .executableTarget(name: "SwitcherHost", dependencies: ["SwitcherCore"])
    ]
)
