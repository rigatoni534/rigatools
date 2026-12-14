<img src="https://raw.githubusercontent.com/rigatoni534/rigatools/main/pages/served/favicon.png" alt="Rigatools mark" width="96" />

# Rigatools

Tools by rigatoni. A Windows desktop suite with an Android remote app.

## What it does

- Connect to Freebuff Desktop or Claude Code and run three actions:
  - **Fix issue** — describe the problem and the agent looks at it.
  - **Speed up computer** — find the apps using the most resources, put them in efficiency mode or ask to close them.
  - **Control computer** — drive the PC over MCP.
- Run a communication server on port 6767 for files, messages, voice calls, screen sharing and remote control.
- Include a client menu that talks to that server.

## Builds

- Windows `.exe` suite, Fluent design.
- Android `.apk`, Material 3 Expressive with Google's Compose libraries.

## Branches

- `main` — README and shared docs.
- `windows` — the .NET desktop app.
- `android` — the Kotlin Compose app.

## Layout

| Folder | Branch | What it is |
| --- | --- | --- |
| `shared/` | `main` | Wire protocol for port 6767: `protocol.md` and `protocol.schema.json`. |
| `desktop/` | `windows` | .NET 10 app with WPF and WPF-UI (Fluent 2). |
| `android/` | `android` | Kotlin app with Jetpack Compose and Material 3 Expressive. |

Each app branch also carries `shared/`, so the contract travels with the code.

## Start

- Desktop: `cd desktop && dotnet run --project Rigatools.Desktop`
- Android: `cd android && ./gradlew :app:assembleDebug`
- Toolchain: .NET 10 SDK; JDK 17 or newer; Android SDK platform 37.2 and build-tools 37.0.0. The Android build uses its own Gradle wrapper (9.9.3).

## Status

Foundation only. A Fluent hello-world window, a Material 3 Expressive hello-world screen, and protocol v1. No features yet.

## Security

The server binds to the tailscale interface only, needs a token on the first message, and is never port-forwarded. Remote control stays inside your own tailnet.
