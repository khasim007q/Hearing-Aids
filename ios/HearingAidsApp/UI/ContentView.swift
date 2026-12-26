import SwiftUI
import HearingAidsCore

struct ContentView: View {
    @ObservedObject var coordinator: BridgeCoordinator

    var body: some View {
        NavigationStack {
            ScrollView {
                VStack(spacing: 16) {
                    statusCard
                    telemetryCard
                    micControlCard
                    chatMixCard

                    Button {
                        coordinator.setGamingMode(true)
                    } label: {
                        Label("Enter OLED Gaming Mode (Screen Awake)", systemImage: "gamecontroller.fill")
                            .font(.headline)
                            .frame(maxWidth: .infinity)
                            .padding(.vertical, 14)
                    }
                    .buttonStyle(.borderedProminent)
                    .tint(.blue)
                }
                .padding()
            }
            .background(Color(red: 0.06, green: 0.07, blue: 0.09).ignoresSafeArea())
            .navigationTitle("Hearing Aids Hub")
            .preferredColorScheme(.dark)
        }
        .fullScreenCover(isPresented: Binding(
            get: { coordinator.isGamingMode },
            set: { coordinator.setGamingMode($0) }
        )) {
            GamingModeView(coordinator: coordinator)
        }
    }

    private var statusCard: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                Circle()
                    .fill(coordinator.isConnected ? Color.green : Color.orange)
                    .frame(width: 10, height: 10)
                Text(coordinator.isConnected ? "USB BRIDGE LIVE" : "STANDBY")
                    .font(.caption.bold())
                    .foregroundStyle(coordinator.isConnected ? .green : .orange)
                Spacer()
                Text("Port \(ProtocolConstants.defaultBridgeTcpPort)")
                    .font(.caption.monospaced())
                    .foregroundStyle(.secondary)
            }
            Text(coordinator.connectionStatus)
                .font(.headline)
        }
        .padding()
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Color(white: 0.12), in: RoundedRectangle(cornerRadius: 14))
    }

    private var telemetryCard: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("AUDIO & CONTROLLER STATUS")
                .font(.caption.bold())
                .foregroundStyle(.blue)

            LabeledContent("Headphones / Route") {
                Text("\(coordinator.routeName) (\(coordinator.bluetoothProfile.displayName))")
                    .multilineTextAlignment(.trailing)
            }
            LabeledContent("iOS Audio Session") {
                Text(coordinator.sessionCategory == .playback ? ".playback (Audio Sharing Ready)" : ".playAndRecord")
                    .foregroundStyle(coordinator.sessionCategory == .playback ? .green : .primary)
            }
            LabeledContent("Xbox Controller") {
                Text(coordinator.controllerName.isEmpty ? "Not paired" : coordinator.controllerName)
            }
            LabeledContent("Rumble Haptics") {
                Text(coordinator.rumbleSummary)
                    .font(.caption.monospaced())
            }
        }
        .padding()
        .background(Color(white: 0.12), in: RoundedRectangle(cornerRadius: 14))
    }

    private var micControlCard: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("MICROPHONE & AUDIO SHARING POLICY")
                .font(.caption.bold())
                .foregroundStyle(.blue)

            Picker("Mic Mode", selection: Binding(
                get: { coordinator.micMode },
                set: { coordinator.setMicMode($0) }
            )) {
                ForEach(MicMode.allCases) { mode in
                    Text(mode.displayName).tag(mode)
                }
            }
            .pickerStyle(.menu)
            .frame(maxWidth: .infinity, alignment: .leading)

            Button {
                coordinator.toggleMicMute()
            } label: {
                Label(
                    coordinator.micMuted ? "Mic Muted (Pure .playback Active)" : "Mute Mic (Switch to Pure .playback)",
                    systemImage: coordinator.micMuted ? "mic.slash.fill" : "mic.fill"
                )
                .frame(maxWidth: .infinity)
                .padding(.vertical, 10)
            }
            .buttonStyle(.borderedProminent)
            .tint(coordinator.micMuted ? .red : .gray)

            Text(coordinator.statusHint)
                .font(.footnote)
                .foregroundStyle(coordinator.hfpMonoWarning ? .orange : .secondary)
        }
        .padding()
        .background(Color(white: 0.12), in: RoundedRectangle(cornerRadius: 14))
    }

    private var chatMixCard: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("CHATMIX & VOLUME (SYNCED WITH PC)")
                .font(.caption.bold())
                .foregroundStyle(.blue)

            sliderRow(
                title: "Game / Main",
                value: Binding(get: { coordinator.gameGain }, set: { coordinator.setGameGainFromUser($0) })
            )
            sliderRow(
                title: "Discord / Chat",
                value: Binding(get: { coordinator.chatGain }, set: { coordinator.setChatGainFromUser($0) })
            )
            sliderRow(
                title: "Master",
                value: Binding(get: { coordinator.masterGain }, set: { coordinator.setMasterGainFromUser($0) })
            )
        }
        .padding()
        .background(Color(white: 0.12), in: RoundedRectangle(cornerRadius: 14))
    }

    private func sliderRow(title: String, value: Binding<Double>) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack {
                Text(title)
                Spacer()
                Text("\(Int(round(value.wrappedValue)))%")
                    .font(.caption.monospacedDigit())
                    .foregroundStyle(.secondary)
            }
            Slider(value: value, in: 0...100, step: 1)
        }
    }
}
