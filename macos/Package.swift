// swift-tools-version: 5.10

import PackageDescription

let package = Package(
    name: "PakArchiveCore",
    platforms: [
        .macOS(.v14),
    ],
    products: [
        .library(name: "PakArchiveCore", targets: ["PakArchiveCore"]),
    ],
    targets: [
        .target(
            name: "PakArchiveCore",
            path: "PakScape",
            exclude: [
                "Assets.xcassets",
                "PrivacyInfo.xcprivacy",
                "BspLevelMapView.swift",
                "BspLevelPreviewRenderer.swift",
                "ContentView.swift",
                "FinderServices.swift",
                "ModelPreviewWindow.swift",
                "NativeAudioPlayer.swift",
                "PakDocument.swift",
                "PakExplorerApp.swift",
                "PakIconView.swift",
                "PakImageConverter.swift",
                "PakItemInfo.swift",
                "PakListView.swift",
                "PakItemInfoWindow.swift",
                "PakQuickLook.swift",
                "PakViewModel.swift",
                "PakScape-Bridging-Header.h",
                "PasteboardWatcher.swift",
                "PreferencesView.swift",
                "QuakeModelViewer.swift",
                "SidebarSplit.swift",
                "SkyboxPreviewWindow.swift",
            ],
            sources: [
                "PakModels.swift",
                "DocumentSupport.swift",
                "PakFormatDetails.swift",
                "PakItemInfoPlacement.swift",
                "QuakeDemoInspector.swift",
                "DemoPlaybackHandoff.swift",
            ]
        ),
        .testTarget(
            name: "PakArchiveCoreTests",
            dependencies: ["PakArchiveCore"]
        ),
    ]
)
