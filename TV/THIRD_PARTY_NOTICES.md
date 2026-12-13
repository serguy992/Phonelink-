# Third-party notices

## Android ADB client

PhoneLink TV uses the reusable Android ADB host library by Ernest-su:
https://github.com/Ernest-su/adb
Version: v0.2.1
License: Apache License 2.0
The library provides USB Host ADB transport, RSA authorization, stream multiplexing and file push.

## scrcpy server

PhoneLink TV downloads the unmodified official scrcpy-server v4.0 during the Android build:
https://github.com/Genymobile/scrcpy/releases/tag/v4.0
SHA-256: 84924bd564a1eb6089c872c7521f968058977f91f5ff02514a8c74aff3210f3a
License: Apache License 2.0
The corresponding source and license are available in the official repository above.

The bundled TV client code implements the scrcpy 4.0 wire protocol and uses Android MediaCodec for H.264 decoding.
