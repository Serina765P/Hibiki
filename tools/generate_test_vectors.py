#!/usr/bin/env python3
"""Generate docs/test-vectors.json for LAN-Speaker protocol version 1.

This script is the reproducible source of the cross-language golden vectors.
It intentionally computes sizes and offsets from the protocol tables below so
that any accidental change fails obviously in review.
"""

from __future__ import annotations

import json
import struct
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "docs" / "test-vectors.json"

DISCOVERY_PORT = 47820
CONTROL_PORT = 47821
AUDIO_PORT = 47822
SAMPLE_RATE = 48000
CHANNELS = 2
PROTOCOL_VERSION = 1

AUDIO_MAGIC = b"LSPK"
NACK_MAGIC = b"LSNK"
DISCOVERY_MAGIC = "LAN-SPEAKER"

AUDIO_HEADER_BYTES = 28
NACK_HEADER_BYTES = 16
NACK_MAX_SEQUENCES = 64

FLAG_SILENCE = 0x01
FLAG_RETRANSMIT = 0x02

FORMAT_PCM16 = 1
FORMAT_FLOAT32 = 2

MODES = {
    "low": {
        "id": 0,
        "formatId": FORMAT_PCM16,
        "format": "pcm16",
        "packetMs": 5,
        "frameCount": 240,
        "initialTargetMs": 20,
        "targetMinMs": 15,
        "targetMaxMs": 25,
        "maxBufferMs": 40,
        "nackEnabled": False,
    },
    "balanced": {
        "id": 1,
        "formatId": FORMAT_PCM16,
        "format": "pcm16",
        "packetMs": 10,
        "frameCount": 480,
        "initialTargetMs": 60,
        "targetMinMs": 50,
        "targetMaxMs": 80,
        "maxBufferMs": 120,
        "nackEnabled": False,
    },
    "music": {
        "id": 2,
        "formatId": FORMAT_FLOAT32,
        "format": "float32",
        "packetMs": 20,
        "frameCount": 960,
        "initialTargetMs": 320,
        "targetMinMs": 300,
        "targetMaxMs": 400,
        "maxBufferMs": 600,
        "nackEnabled": True,
    },
}

for _mode in MODES.values():
    bytes_per_frame = CHANNELS * (2 if _mode["formatId"] == FORMAT_PCM16 else 4)
    _mode["payloadBytes"] = _mode["frameCount"] * bytes_per_frame
    _mode["packetsPerSecond"] = 1000 // _mode["packetMs"]
    _mode["bitrateBps"] = _mode["payloadBytes"] * 8 * _mode["packetsPerSecond"]


def pcm16_pattern(frame_count: int) -> bytes:
    """Full-range deterministic signed 16-bit stereo pattern (big-endian)."""
    out = bytearray()
    for i in range(frame_count):
        left = ((i * 131) % 65536) - 32768
        right = ((i * 257 + 1000) % 65536) - 32768
        out += struct.pack(">hh", left, right)
    return bytes(out)


FLOAT_CYCLE = (0.0, 0.5, -0.5, 1.0, -1.0, 0.25, -0.25, 0.125)


def float32_pattern(frame_count: int) -> bytes:
    """Exact IEEE-754 binary32 stereo pattern (big-endian network order)."""
    out = bytearray()
    for i in range(frame_count):
        left = FLOAT_CYCLE[i % len(FLOAT_CYCLE)]
        right = FLOAT_CYCLE[(i * 3 + 1) % len(FLOAT_CYCLE)]
        out += struct.pack(">ff", left, right)
    return bytes(out)


def build_audio(mode: str, session_id: int, sequence: int, timestamp_us: int,
                flags: int, payload: bytes) -> dict:
    spec = MODES[mode]
    header = struct.pack(
        ">4sBBBBIIQHH",
        AUDIO_MAGIC,
        PROTOCOL_VERSION,
        spec["id"],
        spec["formatId"],
        flags,
        session_id,
        sequence,
        timestamp_us,
        spec["frameCount"],
        len(payload),
    )
    assert len(header) == AUDIO_HEADER_BYTES
    packet = header + payload
    return {
        "mode": mode,
        "modeId": spec["id"],
        "format": spec["format"],
        "formatId": spec["formatId"],
        "flags": flags,
        "sessionId": session_id,
        "sequence": sequence,
        "timestampUs": timestamp_us,
        "frameCount": spec["frameCount"],
        "payloadLength": len(payload),
        "headerHex": header.hex(),
        "payloadHex": payload.hex(),
        "packetHex": packet.hex(),
        "packetBytes": len(packet),
    }


def build_nack(session_id: int, request_id: int, sequences: list[int]) -> dict:
    header = struct.pack(
        ">4sBBHIHH",
        NACK_MAGIC,
        PROTOCOL_VERSION,
        MODES["music"]["id"],
        len(sequences),
        session_id,
        request_id,
        0,
    )
    assert len(header) == NACK_HEADER_BYTES
    body = b"".join(struct.pack(">I", s) for s in sequences)
    packet = header + body
    return {
        "mode": "music",
        "modeId": MODES["music"]["id"],
        "requestId": request_id,
        "count": len(sequences),
        "sessionId": session_id,
        "sequences": sequences,
        "headerHex": header.hex(),
        "packetHex": packet.hex(),
        "packetBytes": len(packet),
    }


def compact(obj: dict) -> str:
    return json.dumps(obj, separators=(",", ":"), ensure_ascii=True)


def main() -> None:
    low = MODES["low"]
    balanced = MODES["balanced"]
    music = MODES["music"]

    audio_packets = [
        {
            "name": "low_silence_heartbeat",
            "description": "Low-latency 5 ms silence packet used to keep the stream cadence alive while WASAPI loopback is silent.",
            **build_audio(
                "low", 0x12345678, 0, 1_000_000, FLAG_SILENCE,
                b"\x00" * low["payloadBytes"],
            ),
        },
        {
            "name": "low_pcm16_stereo",
            "description": "Low-latency PCM16 stereo packet with a deterministic full-range payload.",
            **build_audio(
                "low", 0x00C0FFEE, 1234, 5_000_000, 0,
                pcm16_pattern(low["frameCount"]),
            ),
        },
        {
            "name": "balanced_pcm16_stereo",
            "description": "Balanced PCM16 stereo packet. Uses a session id above 2^31 to exercise unsigned 32-bit handling.",
            **build_audio(
                "balanced", 0xF1234567, 77, 250_000, 0,
                pcm16_pattern(balanced["frameCount"]),
            ),
        },
        {
            "name": "music_float32_stereo",
            "description": "Music-mode IEEE-754 binary32 stereo packet carrying exact endian test values.",
            **build_audio(
                "music", 0x0000002A, 1600, 9_000_000_000, 0,
                float32_pattern(music["frameCount"]),
            ),
        },
        {
            "name": "music_float32_retransmit",
            "description": "Music-mode retransmission: identical packet with the retransmit flag set.",
            **build_audio(
                "music", 0x0000002A, 1599, 8_980_000_000, FLAG_RETRANSMIT,
                float32_pattern(music["frameCount"]),
            ),
        },
    ]

    nack_packets = [
        {
            "name": "nack_music_single",
            **build_nack(0x12345678, 7, [42]),
        },
        {
            "name": "nack_music_multiple",
            "description": "Several missing sequence numbers in one NACK datagram.",
            **build_nack(0x0000002A, 65535, [1598, 1599, 1601, 1602]),
        },
    ]

    discovery_messages = [
        {
            "name": "discover_request",
            "direction": "pc->broadcast",
            "line": compact({
                "magic": DISCOVERY_MAGIC,
                "type": "discover",
                "protocolVersion": PROTOCOL_VERSION,
                "deviceId": "pc-3f2a9c1b7d4e5f60",
                "deviceName": "DESKTOP-7Q2K9M",
                "requestId": "0b0e7a1e-6f1a-4d1e-9a8e-3a5f5c9d2b10",
            }),
        },
        {
            "name": "announce_response",
            "direction": "android->pc-unicast",
            "line": compact({
                "magic": DISCOVERY_MAGIC,
                "type": "announce",
                "protocolVersion": PROTOCOL_VERSION,
                "deviceId": "android-8f3c2a1b4d5e6f70",
                "deviceName": "Pixel Tablet",
                "controlPort": CONTROL_PORT,
                "audioPort": AUDIO_PORT,
                "state": "listening",
                "modes": ["low", "balanced", "music"],
                "requestId": "0b0e7a1e-6f1a-4d1e-9a8e-3a5f5c9d2b10",
            }),
        },
        {
            "name": "announce_streaming",
            "direction": "android->pc-unicast",
            "line": compact({
                "magic": DISCOVERY_MAGIC,
                "type": "announce",
                "protocolVersion": PROTOCOL_VERSION,
                "deviceId": "android-8f3c2a1b4d5e6f70",
                "deviceName": "Pixel Tablet",
                "controlPort": CONTROL_PORT,
                "audioPort": AUDIO_PORT,
                "state": "streaming",
                "modes": ["low", "balanced", "music"],
                "requestId": "6a1b0e94-8f2d-4f63-9f0c-2b4e6a8c0d1e",
            }),
        },
    ]

    control_messages = [
        {
            "name": "hello_balanced",
            "direction": "pc->android",
            "type": "hello",
            "line": compact({
                "type": "hello",
                "protocolVersion": PROTOCOL_VERSION,
                "deviceId": "pc-3f2a9c1b7d4e5f60",
                "deviceName": "DESKTOP-7Q2K9M",
                "sessionId": 0x12345678,
                "preferredMode": "balanced",
            }),
        },
        {
            "name": "hello_ack_balanced",
            "direction": "android->pc",
            "type": "helloAck",
            "line": compact({
                "type": "helloAck",
                "protocolVersion": PROTOCOL_VERSION,
                "deviceId": "android-8f3c2a1b4d5e6f70",
                "deviceName": "Pixel Tablet",
                "sessionId": 0x12345678,
                "mode": "balanced",
                "udpAudioPort": AUDIO_PORT,
                "sampleRate": SAMPLE_RATE,
                "channels": CHANNELS,
                "format": "pcm16",
            }),
        },
        {
            "name": "set_mode_to_music",
            "direction": "pc->android",
            "type": "setMode",
            "line": compact({
                "type": "setMode",
                "requestId": "3c1b9e0e-9f8b-4a49-b7cc-1e2d3f4a5b6c",
                "mode": "music",
            }),
        },
        {
            "name": "mode_changed_ok",
            "direction": "android->pc",
            "type": "modeChanged",
            "line": compact({
                "type": "modeChanged",
                "requestId": "3c1b9e0e-9f8b-4a49-b7cc-1e2d3f4a5b6c",
                "mode": "music",
                "ok": True,
            }),
        },
        {
            "name": "mode_changed_rejected",
            "direction": "android->pc",
            "type": "modeChanged",
            "line": compact({
                "type": "modeChanged",
                "requestId": "3c1b9e0e-9f8b-4a49-b7cc-1e2d3f4a5b6c",
                "mode": "balanced",
                "ok": False,
                "error": "switchInProgress",
            }),
        },
        {
            "name": "heartbeat",
            "direction": "android->pc",
            "type": "heartbeat",
            "line": compact({
                "type": "heartbeat",
                "seq": 17,
                "clientTimeMs": 1_767_225_600_000,
            }),
        },
        {
            "name": "stats_music",
            "direction": "android->pc",
            "type": "stats",
            "line": compact({
                "type": "stats",
                "mode": "music",
                "playing": True,
                "bufferMs": 312.5,
                "latencyMs": 348.0,
                "jitterMs": 2.4,
                "packetsReceived": 1600,
                "packetsLost": 4,
                "packetsRecovered": 3,
                "nackRequests": 4,
                "underruns": 0,
            }),
        },
        {
            "name": "bye",
            "direction": "android->pc",
            "type": "bye",
            "line": compact({
                "type": "bye",
                "reason": "userStopped",
            }),
        },
        {
            "name": "error_busy",
            "direction": "android->pc",
            "type": "error",
            "line": compact({
                "type": "error",
                "code": "busy",
                "message": "A sender is already connected.",
            }),
        },
    ]

    vectors = {
        "protocolVersion": PROTOCOL_VERSION,
        "description": (
            "LAN-Speaker protocol v1 golden vectors. All multi-byte integers and PCM "
            "samples in UDP audio/NACK packets are big-endian. Control/discovery "
            "messages are single-line UTF-8 JSON."
        ),
        "constants": {
            "ports": {
                "discoveryUdp": DISCOVERY_PORT,
                "controlTcp": CONTROL_PORT,
                "audioUdp": AUDIO_PORT,
            },
            "sampleRate": SAMPLE_RATE,
            "channels": CHANNELS,
            "audioMagic": AUDIO_MAGIC.decode("ascii"),
            "nackMagic": NACK_MAGIC.decode("ascii"),
            "discoveryMagic": DISCOVERY_MAGIC,
            "audioHeaderBytes": AUDIO_HEADER_BYTES,
            "nackHeaderBytes": NACK_HEADER_BYTES,
            "nackMaxSequences": NACK_MAX_SEQUENCES,
            "flagSilence": FLAG_SILENCE,
            "flagRetransmit": FLAG_RETRANSMIT,
            "retransmitWindowMs": 600,
            "retransmitWindowPacketsMusic": 600 // music["packetMs"],
            "modeOrder": ["low", "balanced", "music"],
            "modes": [
                {"name": name, **spec} for name, spec in MODES.items()
            ],
            "discovery": {
                "requestIntervalMs": 2000,
                "deviceExpiryMs": 7000,
                "maxDatagramBytes": 1200,
            },
            "control": {
                "maxLineBytes": 4096,
                "handshakeTimeoutMs": 3000,
                "heartbeatIntervalMs": 1000,
                "idleTimeoutMs": 5000,
                "statsIntervalMs": 500,
                "modeSwitchTimeoutMs": 2000,
            },
            "nack": {
                "maxAttemptsPerPacket": 3,
                "retryIntervalMs": 25,
            },
        },
        "audioPackets": audio_packets,
        "nackPackets": nack_packets,
        "discoveryMessages": discovery_messages,
        "controlMessages": control_messages,
    }

    OUT.parent.mkdir(parents=True, exist_ok=True)
    OUT.write_text(json.dumps(vectors, indent=2, ensure_ascii=True) + "\n", encoding="utf-8")
    print(f"Wrote {OUT} ({OUT.stat().st_size} bytes)")


if __name__ == "__main__":
    main()
