import SwiftUI
import HearingAidsCore

/// True OLED-black screen-awake Gaming Mode so iOS keeps GCController active in foreground
/// with minimal battery drain and instant access to route status, Mic Mode dropdown,
/// Mic Mute toggle, and ChatMix + Master sliders (Goal 7).
struct GamingModeView: View {
    @ObservedObject var coordinator: BridgeCoordinator
    @State private var ultraDimVeil = false

    var body: some View {
        ZStack {
            Color.black.ignoresSafeArea()

            if ultraDimVeil {
                VStack(spacing: 12) {
                    Circle()
                        .fill(coordinator.isConnected ? Color.green.opacity(0.35) : Color.orange.opacity(0.35))
                        .frame(width: 8, height: 8)
                    Text("OLED Gaming Mode Active — Tap to show controls")
                        .font(.caption2)
                        .foregroundStyle(Color.white.opacity(0.18))
                }
                .contentShape(Rectangle())
                .onTapGesture {
                    ultraDimVeil = false
                }
            } else {
                VStack(spacing: 16) {
                    HStack {
                        HStack(spacing: 8) {
                            Circle()
                                .fill(coordinator.isConnected ? Color.green : Color.orange)
                                .frame(width: 8, height: 8)
                            Text(coordinator.isConnected ? "USB Live" : "Waiting for PC")
                                .font(.caption.bold())
                                .foregroundStyle(.white.opacity(0.7))
                        }
                        Spacer()
                        Button("Exit") {
                            coordinator.setGamingMode(false)
                        }
                        .font(.caption.bold())
                        .foregroundStyle(.white.opacity(0.6))
                    }

                    Spacer()

                    VStack(spacing: 6) {
                        Text(coordinator.routeName)
                            .font(.title3.bold())
                            .foregroundStyle(.white.opacity(0.85))
                        Text("\(coordinator.bluetoothProfile.displayName) • \(coordinator.sessionCategory == .playback ? ".playback" : ".playAndRecord")")
                            .font(.caption)
                            .foregroundStyle(coordinator.hfpMonoWarning ? .orange : .white.opacity(0.5))
                        Text(coordinator.controllerName.isEmpty ? "No Xbox controller" : coordinator.controllerName)
                            .font(.caption)
                            .foregroundStyle(.white.opacity(0.5))
                    }

                    // Mic Mode dropdown (Spec Goal 7)
                    HStack {
                        Text("Mic Mode")
                            .font(.caption)
                            .foregroundStyle(.white.opacity(0.6))
                        Spacer()
                        Picker("Mic Mode", selection: Binding(
                            get: { coordinator.micMode },
                            set: { coordinator.setMicMode($0) }
                        )) {
                            ForEach(MicMode.allCases) { mode in
                                Text(mode.displayName).tag(mode)
                            }
                        }
                        .pickerStyle(.menu)
                        .tint(.white.opacity(0.85))
                    }
                    .padding(.horizontal, 12)
                    .padding(.vertical, 8)
                    .background(Color.white.opacity(0.06), in: RoundedRectangle(cornerRadius: 10))

                    Button {
                        coordinator.toggleMicMute()
                    } label: {
                        Label(
                            coordinator.micMuted ? "Mic Muted (.playback)" : "Mute Mic",
                            systemImage: coordinator.micMuted ? "mic.slash.fill" : "mic.fill"
                        )
                        .frame(maxWidth: .infinity)
                        .padding(.vertical, 12)
                    }
                    .buttonStyle(.borderedProminent)
                    .tint(coordinator.micMuted ? .red.opacity(0.75) : .gray.opacity(0.35))

                    VStack(spacing: 8) {
                        HStack {
                            Text("Game \(Int(round(coordinator.gameGain)))%")
                            Spacer()
                            Text("Chat \(Int(round(coordinator.chatGain)))%")
                            Spacer()
                            Text("Master \(Int(round(coordinator.masterGain)))%")
                        }
                        .font(.caption.monospacedDigit())
                        .foregroundStyle(.white.opacity(0.6))

                        Slider(
                            value: Binding(get: { coordinator.gameGain }, set: { coordinator.setGameGainFromUser($0) }),
                            in: 0...100,
                            step: 1
                        )
                        .tint(.white.opacity(0.6))

                        Slider(
                            value: Binding(get: { coordinator.chatGain }, set: { coordinator.setChatGainFromUser($0) }),
                            in: 0...100,
                            step: 1
                        )
                        .tint(.blue.opacity(0.7))

                        Slider(
                            value: Binding(get: { coordinator.masterGain }, set: { coordinator.setMasterGainFromUser($0) }),
                            in: 0...100,
                            step: 1
                        )
                        .tint(.green.opacity(0.65))
                    }
                    .padding(.horizontal, 4)

                    Spacer()

                    Button {
                        ultraDimVeil = true
                    } label: {
                        Label("Dim to Pure Black (Save OLED Battery)", systemImage: "moon.fill")
                            .font(.footnote)
                            .frame(maxWidth: .infinity)
                            .padding(.vertical, 10)
                    }
                    .buttonStyle(.bordered)
                    .tint(.white.opacity(0.45))
                }
                .padding(24)
            }
        }
        .statusBarHidden(true)
        .persistentSystemOverlays(.hidden)
    }
}
