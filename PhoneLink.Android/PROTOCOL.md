# PhoneLink native video protocol v1

The Android companion captures the display with MediaProjection and encodes AVC/H.264 using the device MediaCodec hardware encoder. It listens on TCP port 27183. For USB, the Windows client will establish an ADB reverse mapping; for Wi-Fi it can connect to the phone's reachable address and port.

All integers are big-endian.

## Stream header

| Field | Size | Value |
|---|---:|---|
| Magic | 4 bytes | ASCII `PLNK` |
| Version | 4 bytes | 1 |
| Width | 4 bytes | Encoded frame width |
| Height | 4 bytes | Encoded frame height |

## Packet

Repeated until the socket closes:

| Field | Size | Meaning |
|---|---:|---|
| Flags | 4 bytes | bit 0 codec config; bit 1 key frame |
| PTS | 8 bytes | Presentation timestamp in microseconds |
| Length | 4 bytes | Payload byte count |
| Payload | Length bytes | H.264 access unit or codec configuration |

The desktop decoder must preserve packet order, feed codec configuration before dependent frames, and discard stale queued frames to minimize latency. This is a raw H.264 transport, not a decoded image stream.
