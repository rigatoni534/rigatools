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

## Security

The server binds to the tailscale interface only, needs a token on the first message, and is never port-forwarded. Remote control stays inside your own tailnet.
