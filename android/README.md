# android/

The Android app for Rigatools. It becomes the `.apk`.
It is a client: it talks to a desktop that runs the port 6767 server. It does not run a server.

- Language: Kotlin.
- UI: Jetpack Compose with Material 3 Expressive (`androidx.compose.material3:material3` 1.5.0, `MaterialExpressiveTheme`, `MotionScheme.expressive()`).
- Versions: Android Gradle plugin 9.5.3, Gradle 9.9.3, Compose BOM 2026.12.00, `compileSdk` 37.2, `targetSdk` 37, `minSdk` 26. AGP 9.6.0 is listed upstream but its artifacts are not published yet, so the project pins 9.5.3. Compose 1.13 needs compileSdk 37.1 or newer, so the build sets a minor API level.
- Contents of this folder at the moment: one module, `app`, with one screen that shows "Rigatools" in a Material 3 Expressive theme.

## Build

Needs the Android SDK with platform 37.2 and build-tools 37.0.0, and a JDK 17 or newer. The Gradle wrapper (9.9.3) is included, so no separate Gradle install is needed.

```bash
cd android
./gradlew :app:assembleDebug
# APK: app/build/outputs/apk/debug/app-debug.apk
```

Set `ANDROID_HOME`, or add `sdk.dir=...` to `android/local.properties` (that file is ignored by git).

## What goes here next

1. Connect screen: Tailscale address, port 6767, pairing token.
2. Chat, file send and receive, voice call.
3. Remote screen view and touch input, per `../shared/protocol.md`.
4. Settings for reconnects and frame quality.

The app must follow `../shared/protocol.md` exactly. Use Material 3 Expressive components from the official `material3` library, and follow the M3E guidance at <https://m3.material.io>.
