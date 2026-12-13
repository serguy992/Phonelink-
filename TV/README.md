# PhoneLink TV

Android TV companion project for the PhoneLink ecosystem.

## Current stage: USB host + ADB packet framing foundation (0.2.0)

The app currently enumerates USB devices, locates the standard ADB interface, requests USB permission and opens the ADB bulk endpoints. The new protocol codec can encode ADB packet headers and validate packet magic, payload length and checksum.

**Screen mirroring and phone audio are not implemented yet.** USB detection and packet framing are not a complete authenticated ADB session.

## Remaining implementation

1. Implement asynchronous USB bulk I/O and the ADB CNXN/AUTH handshake with a persistent RSA identity.
2. Implement ADB stream multiplexing and shell/sync services.
3. Bundle and start a version-matched scrcpy server on the Android phone.
4. Receive video and decode it with Android MediaCodec.
5. Implement audio forwarding where the phone OS and source app allow it.
6. Tune resolution, frame rate, buffers and decoder settings for the X96Q's 1 GB RAM.

The TV must support USB host/OTG on the port used for the phone. The phone must expose USB debugging and accept the TV client's authorization prompt. Audio capture support depends on Android version and app playback-capture policy.

## Build

Open the `TV` directory in Android Studio (JDK 17, Android SDK 35), or use the repository's `Build PhoneLink TV APK` GitHub Actions workflow.

APK: `app/build/outputs/apk/debug/app-debug.apk`
