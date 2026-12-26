import Foundation
import Network
import HearingAidsCore

/// Localhost TCP_NODELAY listener (127.0.0.1:49420) for Apple usbmuxd Lightning USB tunnels.
/// Uses monotonic uptimeNanoseconds for heartbeat timeout immunity against NTP/DST clock jumps (fixes M1).
final class UsbListenerService {
    private let queue = DispatchQueue(label: "com.hearingaids.usb", qos: .userInteractive)
    private var listener: NWListener?
    private var activeConnection: NWConnection?
    private let decoder = FrameDecoder()
    private var sequence: UInt32 = 0
    private var lastReceiveUptimeNs: UInt64 = DispatchTime.now().uptimeNanoseconds
    private var heartbeatTimer: DispatchSourceTimer?
    private var isStarted = false

    var onConnectionStateChanged: ((Bool, String) -> Void)?
    var onMessageReceived: ((BridgeMessage) -> Void)?

    func start() {
        queue.async { [weak self] in
            guard let self else { return }
            self.isStarted = true
            self.startListenerLocked()
        }
    }

    func stop() {
        queue.async { [weak self] in
            guard let self else { return }
            self.isStarted = false
            self.stopAllLocked()
        }
    }

    func send(_ message: BridgeMessage) {
        queue.async { [weak self] in
            self?.sendLocked(message)
        }
    }

    private func startListenerLocked() {
        guard isStarted, listener == nil else { return }

        let tcpOptions = NWProtocolTCP.Options()
        tcpOptions.noDelay = true
        tcpOptions.enableKeepalive = true
        tcpOptions.keepaliveIdle = 2

        let params = NWParameters(tls: nil, tcp: tcpOptions)
        params.allowLocalEndpointReuse = true
        guard let port = NWEndpoint.Port(rawValue: ProtocolConstants.defaultBridgeTcpPort) else { return }
        params.requiredLocalEndpoint = .hostPort(host: .ipv4(.loopback), port: port)

        do {
            let nwListener = try NWListener(using: params)
            nwListener.stateUpdateHandler = { [weak self] state in
                guard let self, self.isStarted else { return }
                switch state {
                case .ready:
                    self.onConnectionStateChanged?(false, "Ready on USB port \(ProtocolConstants.defaultBridgeTcpPort) — plug into PC")
                case .failed(let error):
                    self.onConnectionStateChanged?(false, "Listener failed: \(error.localizedDescription)")
                    self.listener?.cancel()
                    self.listener = nil
                    self.queue.asyncAfter(deadline: .now() + 1.5) { [weak self] in
                        self?.startListenerLocked()
                    }
                default:
                    break
                }
            }

            nwListener.newConnectionHandler = { [weak self] newConn in
                self?.acceptConnectionLocked(newConn)
            }

            nwListener.start(queue: queue)
            self.listener = nwListener
        } catch {
            onConnectionStateChanged?(false, "Could not start USB listener: \(error.localizedDescription)")
        }
    }

    private func acceptConnectionLocked(_ connection: NWConnection) {
        guard isStarted else {
            connection.cancel()
            return
        }

        closeActiveConnectionLocked(notifyDisconnected: false, reason: "Replaced by new PC connection")

        activeConnection = connection
        decoder.reset()
        sequence = 0
        lastReceiveUptimeNs = DispatchTime.now().uptimeNanoseconds

        connection.stateUpdateHandler = { [weak self, weak connection] state in
            guard let self, let connection, self.activeConnection === connection else { return }
            switch state {
            case .ready:
                self.lastReceiveUptimeNs = DispatchTime.now().uptimeNanoseconds
                self.sendLocked(.hello(HelloPayload(role: .iosClient)))
                self.startHeartbeatTimerLocked()
                self.onConnectionStateChanged?(true, "Connected to Windows PC via Lightning USB")
                self.receiveNextLocked(on: connection)
            case .failed(let err):
                self.closeActiveConnectionLocked(notifyDisconnected: true, reason: "USB dropped: \(err.localizedDescription)")
            case .cancelled:
                self.closeActiveConnectionLocked(notifyDisconnected: true, reason: "USB disconnected")
            default:
                break
            }
        }

        connection.start(queue: queue)
    }

    private func receiveNextLocked(on connection: NWConnection) {
        connection.receive(minimumIncompleteLength: 1, maximumLength: 16384) { [weak self, weak connection] data, _, isComplete, error in
            guard let self, let connection, self.activeConnection === connection else { return }

            if let data, !data.isEmpty {
                self.decoder.append(data)
                while let frame = self.decoder.nextFrame() {
                    self.lastReceiveUptimeNs = DispatchTime.now().uptimeNanoseconds
                    self.onMessageReceived?(frame.message)
                }
            }

            if isComplete || error != nil {
                self.closeActiveConnectionLocked(notifyDisconnected: true, reason: "PC closed USB tunnel")
                return
            }

            self.receiveNextLocked(on: connection)
        }
    }

    private func startHeartbeatTimerLocked() {
        heartbeatTimer?.cancel()
        let timer = DispatchSource.makeTimerSource(queue: queue)
        timer.schedule(deadline: .now() + ProtocolConstants.heartbeatIntervalSec, repeating: ProtocolConstants.heartbeatIntervalSec)
        timer.setEventHandler { [weak self] in
            guard let self, self.activeConnection != nil else { return }
            let nowNs = DispatchTime.now().uptimeNanoseconds
            let elapsedSec = Double(nowNs &- self.lastReceiveUptimeNs) / 1_000_000_000.0
            if elapsedSec > ProtocolConstants.heartbeatTimeoutSec {
                self.closeActiveConnectionLocked(notifyDisconnected: true, reason: "PC heartbeat timeout (1.5 s)")
                return
            }

            let nowMs = Int64(Date().timeIntervalSince1970 * 1000.0)
            self.sendLocked(.heartbeat(timestampMs: nowMs))
        }
        timer.resume()
        heartbeatTimer = timer
    }

    private func sendLocked(_ message: BridgeMessage) {
        guard let conn = activeConnection else { return }
        sequence &+= 1
        let packet = FrameCodec.encode(message, sequence: sequence)
        conn.send(content: packet, completion: .contentProcessed { [weak self, weak conn] error in
            guard let self, let conn, error != nil, self.activeConnection === conn else { return }
            self.closeActiveConnectionLocked(notifyDisconnected: true, reason: "USB send error")
        })
    }

    private func closeActiveConnectionLocked(notifyDisconnected: Bool, reason: String) {
        heartbeatTimer?.cancel()
        heartbeatTimer = nil
        if let conn = activeConnection {
            activeConnection = nil
            conn.stateUpdateHandler = nil
            conn.cancel()
            if notifyDisconnected {
                onConnectionStateChanged?(false, reason)
            }
        }
    }

    private func stopAllLocked() {
        closeActiveConnectionLocked(notifyDisconnected: false, reason: "Stopped")
        listener?.stateUpdateHandler = nil
        listener?.newConnectionHandler = nil
        listener?.cancel()
        listener = nil
    }
}
