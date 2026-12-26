import SwiftUI

@main
struct HearingAidsApp: App {
    @StateObject private var coordinator = BridgeCoordinator()

    var body: some Scene {
        WindowGroup {
            ContentView(coordinator: coordinator)
                .onAppear {
                    coordinator.start()
                }
        }
    }
}
