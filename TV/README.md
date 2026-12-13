# PhoneLink TV

Android TV companion project for the PhoneLink ecosystem.

## Current stage: USB host + ADB packet framing foundation (0.2.0)

This first build is a diagnostic TV app. It keeps the screen awake, provides a remote-friendly interface and enumerates USB devices through Android's USB Host API.

**It does not yet mirror the phone screen or play phone audio.** USB detection and packet framing are not yet a complete authenticated ADB session.

## Implemented foundation\n\n- Enumerate Android USB devices and locate the standard ADB interface.\n- Request Android USB permission and claim the ADB bulk endpoints.\n- Encode and validate ADB packet headers and payload checksums (CNXN/AUTH/OPEN/OKAY/CLSE/WRTE command identifiers).\n\n## Remaining implementation

1. ADB host transport over Android USB Host, including RSA authorization.
2. Push and start a version-matched scrcpy server on the Android phone.
3. Receive the video stream and decode it with Android MediaCodec.
4. Implement audio forwarding where the phone OS and source app allow it.
5. Tune resolution, frame rate, buffers and decoder settings for the X96Q's 1 GB RAM.

The TV must support USB host/OTG on the port used for the phone. The phone must expose USB debugging and accept the TV client's authorization prompt. Audio capture support depends on Android version and app playback-capture policy.

## Build

Open the `TV` directory in Android Studio (JDK 17, Android SDK 35), or use the repository's `Build PhoneLink TV APK` GitHub Actions workflow.

APK: `app/build/outputs/apk/debug/app-debug.apk`
