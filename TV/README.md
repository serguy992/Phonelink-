# PhoneLink TV

Android TV receiver for mirroring an Android phone directly over USB.

## Current implementation: ADB + scrcpy video (0.2.0)

The TV app now uses an Android USB Host ADB client with RSA authorization and a matching official scrcpy 4.0 server. It uploads and starts the server on the phone, opens the scrcpy video channel, and decodes H.264 with Android MediaCodec into a TV SurfaceView.

The default profile is intentionally conservative for the X96Q (1 GB RAM): 1280 px maximum dimension, 4 Mbit/s, 30 fps. The TV remote provides D-pad, OK, Back and Home key forwarding.

Audio forwarding is not implemented in this build. It is a separate next stage; Android playback-capture restrictions and the phone's Android version must be accounted for. The app does not claim audio is working.

## Requirements

- Android TV / box with Android 8.0 (API 26) or newer and USB Host/OTG support.
- Phone with USB debugging enabled and a data-capable USB cable.
- Approve the USB permission prompt on the TV and the RSA debugging prompt on the phone.
- The USB port used by the phone must operate in Host mode.

## Build

Open the TV directory in Android Studio (JDK 17, Android SDK 35), or run the repository's Build PhoneLink TV APK GitHub Actions workflow.

The build downloads the official scrcpy-server v4.0 from Genymobile's GitHub release and verifies its SHA-256 before packaging it. ADB Host is provided by com.github.Ernest-su:adb:v0.2.1 from JitPack.

APK output: app/build/outputs/apk/debug/app-debug.apk

## Current limitations / next steps

1. Add audio stream reception and AudioTrack playback (where supported by the phone).
2. Add reconnect handling for cable removal/reinsertion.
3. Add configurable quality presets and frame-rate selection.
4. Validate performance on the physical X96Q and Realme C63, then tune buffers and decoder selection.
5. Produce a signed release APK and publish it in GitHub Releases.

See THIRD_PARTY_NOTICES.md for licenses and the scrcpy server checksum.
