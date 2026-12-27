"""Independent Python reference codec for the HAID v1 binary wire protocol
and a real multi-device Mock Apple usbmuxd TCP server for end-to-end testing."""

from __future__ import annotations

import plistlib
import queue
import socket
import struct
import threading
from dataclasses import dataclass
from typing import Any

MAGIC = b"HAID"
VERSION = 1
HEADER_FMT = "<4sBBHI"
HEADER_SIZE = 12
MAX_PAYLOAD_BYTES = 16384

MSG_HELLO = 1
MSG_HEARTBEAT = 2
MSG_AUDIO_DOWN = 3
MSG_AUDIO_UP = 4
MSG_GAMEPAD_STATE = 5
MSG_RUMBLE_STATE = 6
MSG_CONTROL_SYNC = 7


def htons(port: int) -> int:
    return ((port & 0xFF) << 8) | ((port >> 8) & 0xFF)


def encode_frame(msg_type: int, payload: bytes, sequence: int) -> bytes:
    header = struct.pack(HEADER_FMT, MAGIC, VERSION, msg_type, len(payload), sequence)
    return header + payload


def encode_hello(
    sample_rate: int = 48000,
    down_channels: int = 2,
    up_channels: int = 1,
    bits_per_sample: int = 16,
    down_frame_ms: int = 5,
    up_frame_ms: int = 10,
    role: int = 2,
    sequence: int = 1,
) -> bytes:
    payload = struct.pack(
        "<IBBBBBBH",
        sample_rate,
        down_channels,
        up_channels,
        bits_per_sample,
        down_frame_ms,
        up_frame_ms,
        role,
        0,
    )
    return encode_frame(MSG_HELLO, payload, sequence)


def encode_heartbeat(timestamp_ms: int, sequence: int) -> bytes:
    return encode_frame(MSG_HEARTBEAT, struct.pack("<q", timestamp_ms), sequence)


def encode_audio_down(pcm_bytes: bytes, sequence: int) -> bytes:
    return encode_frame(MSG_AUDIO_DOWN, pcm_bytes, sequence)


def encode_audio_up(pcm_bytes: bytes, sequence: int) -> bytes:
    return encode_frame(MSG_AUDIO_UP, pcm_bytes, sequence)


def encode_gamepad(
    buttons: int = 0,
    lt: int = 0,
    rt: int = 0,
    lx: int = 0,
    ly: int = 0,
    rx: int = 0,
    ry: int = 0,
    sequence: int = 1,
) -> bytes:
    payload = struct.pack("<HBBhhhh", buttons, lt, rt, lx, ly, rx, ry)
    return encode_frame(MSG_GAMEPAD_STATE, payload, sequence)


def encode_rumble(large_motor: int, small_motor: int, duration_ms: int = 0, sequence: int = 1) -> bytes:
    return encode_frame(MSG_RUMBLE_STATE, struct.pack("<BBH", large_motor, small_motor, duration_ms), sequence)


def encode_control_sync(
    mic_mode: int,
    game_gain: int,
    chat_gain: int,
    master_gain: int,
    mic_muted: bool,
    audio_sharing_likely: bool,
    session_category: int,
    bt_profile: int,
    route_name: str,
    controller_name: str,
    telemetry_only: bool = False,
    sequence: int = 1,
) -> bytes:
    route_b = route_name.encode("utf-8")[:128]
    ctrl_b = controller_name.encode("utf-8")[:128]
    flags = 0
    if mic_muted:
        flags |= 0x01
    if audio_sharing_likely:
        flags |= 0x02
    if telemetry_only:
        flags |= 0x04
    header = struct.pack(
        "<BBBBBBBBB",
        mic_mode,
        min(game_gain, 100),
        min(chat_gain, 100),
        min(master_gain, 100),
        flags,
        session_category,
        bt_profile,
        len(route_b),
        len(ctrl_b),
    )
    return encode_frame(MSG_CONTROL_SYNC, header + route_b + ctrl_b, sequence)


@dataclass
class DecodedFrame:
    msg_type: int
    sequence: int
    payload: bytes


class StreamDecoder:
    def __init__(self) -> None:
        self._buf = bytearray()

    def feed(self, chunk: bytes) -> list[DecodedFrame]:
        self._buf.extend(chunk)
        out: list[DecodedFrame] = []
        while len(self._buf) >= HEADER_SIZE:
            idx = self._buf.find(MAGIC)
            if idx < 0:
                del self._buf[:-3]
                break
            if idx > 0:
                del self._buf[:idx]
            if len(self._buf) < HEADER_SIZE:
                break
            _, ver, mtype, plen, seq = struct.unpack_from(HEADER_FMT, self._buf, 0)
            if ver != VERSION or plen > MAX_PAYLOAD_BYTES:
                del self._buf[:1]
                continue
            total = HEADER_SIZE + plen
            if len(self._buf) < total:
                break
            payload = bytes(self._buf[HEADER_SIZE:total])
            del self._buf[:total]
            out.append(DecodedFrame(mtype, seq, payload))
        return out


def recv_exact(sock: socket.socket, n: int) -> bytes:
    buf = bytearray()
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            raise EOFError("Socket closed prematurely")
        buf.extend(chunk)
    return bytes(buf)


def send_usbmuxd_plist(sock: socket.socket, tag: int, body: dict[str, Any]) -> None:
    xml_bytes = plistlib.dumps(body, fmt=plistlib.FMT_XML)
    header = struct.pack("<IIII", 16 + len(xml_bytes), 1, 8, tag)
    sock.sendall(header + xml_bytes)


def recv_usbmuxd_plist(sock: socket.socket) -> tuple[int, dict[str, Any]]:
    header = recv_exact(sock, 16)
    total_len, _ver, _mtype, tag = struct.unpack("<IIII", header)
    xml_bytes = recv_exact(sock, total_len - 16)
    return tag, plistlib.loads(xml_bytes)


class MockUsbmuxdServer:
    """Real TCP server implementing Apple usbmuxd plist Listen + Connect tunneling."""

    def __init__(
        self,
        devices: list[dict[str, Any]],
        listening_device_id: int,
        expected_bridge_port: int = 49420,
    ) -> None:
        self._devices = devices
        self._listening_device_id = listening_device_id
        self._expected_net_port = htons(expected_bridge_port)
        self._srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self._srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self._srv.bind(("127.0.0.1", 0))
        self._srv.listen(8)
        self._srv.settimeout(0.2)
        self.port: int = self._srv.getsockname()[1]

        self._stop = threading.Event()
        self.connect_attempts: list[tuple[int, int]] = []
        self.tunnel_queue: queue.Queue[socket.socket] = queue.Queue()
        self._held_sockets: list[socket.socket] = []
        self._thread = threading.Thread(target=self._accept_loop, daemon=True)

    def start(self) -> None:
        self._thread.start()

    def stop(self) -> None:
        self._stop.set()
        self._srv.close()
        self._thread.join(timeout=2.0)
        for s in self._held_sockets:
            try:
                s.close()
            except OSError:
                pass

    def _accept_loop(self) -> None:
        while not self._stop.is_set():
            try:
                conn, _ = self._srv.accept()
            except TimeoutError:
                continue
            except OSError:
                break
            conn.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            self._held_sockets.append(conn)
            threading.Thread(target=self._handle_client, args=(conn,), daemon=True).start()

    def _handle_client(self, conn: socket.socket) -> None:
        try:
            tag, req = recv_usbmuxd_plist(conn)
            mtype = req.get("MessageType")
            if mtype == "Listen":
                send_usbmuxd_plist(conn, tag, {"MessageType": "Result", "Number": 0})
                for dev in self._devices:
                    send_usbmuxd_plist(
                        conn,
                        0,
                        {
                            "MessageType": "Attached",
                            "DeviceID": dev["DeviceID"],
                            "Properties": dev,
                        },
                    )
                # Keep listen stream open until stopped
                while not self._stop.is_set():
                    self._stop.wait(0.1)
            elif mtype == "Connect":
                dev_id = int(req.get("DeviceID", 0))
                port_num = int(req.get("PortNumber", 0))
                self.connect_attempts.append((dev_id, port_num))
                if dev_id == self._listening_device_id and port_num == self._expected_net_port:
                    send_usbmuxd_plist(conn, tag, {"MessageType": "Result", "Number": 0})
                    # Hand over the raw TCP socket directly as the simulated iPhone bridge tunnel!
                    self.tunnel_queue.put(conn)
                else:
                    send_usbmuxd_plist(conn, tag, {"MessageType": "Result", "Number": 3})
                    conn.close()
        except Exception:
            try:
                conn.close()
            except OSError:
                pass
