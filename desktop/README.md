# desktop/

The Windows app for Rigatools. It becomes the `.exe` suite.

- Framework: .NET 10 (WPF for the window, ASP.NET Core for the server).
- Design: Fluent design through the WPF-UI package (Fluent 2 styles, `FluentWindow`, Mica background). WinUI 3 was not used because it needs the Windows App SDK bootstrapper and MSIX packaging for a plain `.exe`.
- Projects: `Rigatools.Desktop` (window, tray, local dashboard), `Rigatools.Core` (protocol and server), `Rigatools.ServerHost` (command line server), `Rigatools.Tests` (xunit), `Rigatools.Installer` (WiX MSI).

## Build and run the window

Needs the .NET 10 SDK on the PATH.

```bash
dotnet build Rigatools.slnx
dotnet run --project Rigatools.Desktop
```

Note for this machine: there is no system-wide .NET install. A portable SDK sits in `%USERPROFILE%\.dotnet10`. Build with `%USERPROFILE%\.dotnet10\dotnet.exe`. To start the framework-dependent `.exe`, set `DOTNET_ROOT` to that folder, or publish self-contained as shown below.

To make the `.exe`:

```bash
dotnet publish Rigatools.Desktop/Rigatools.Desktop.csproj -c Release -r win-x64 \
  --self-contained true -p:PublishSingleFile=true
```

## Installer

The WiX project publishes the self-contained exe and wraps it in a per-user MSI.
It installs under `%LOCALAPPDATA%\Rigatools`, adds the `Rigatools` Start Menu
shortcut and an uninstall shortcut, and needs no administrator prompt.

```powershell
.\build-msi.ps1
```

The script uses `%USERPROFILE%\.dotnet10\dotnet.exe` when it exists. The MSI is
`Rigatools.Installer\bin\x64\Release\Rigatools.msi`.

## Tray and notifications

Closing the window hides it to the notification area while the server runs. The
tray menu has Show, Copy address, Copy token, Restart server and Quit. Windows
App SDK toasts cover the first connected device, finished uploads, finished
downloads and server errors.

## Offscreen screenshots

`Rigatools.exe` can render its pages without showing or activating a window. This is for visual checks and for CI. It creates an offscreen window, renders the page content to a PNG, and exits. It does not start the tray, the phone server or the dashboard.

```powershell
Rigatools.exe --screenshot <page> <output.png> [--width 1120] [--theme dark|light]
Rigatools.exe --screenshot-all <folder> [--width 1120] [--theme dark|light]
Rigatools.exe --screenshot-dashboard <output.png>
```

Pages: `home`, `fix`, `speed`, `control`, `client`, `settings`. The page screenshots land exactly at the output path. `--screenshot-all` writes `home.png`, `fix.png`, `speed.png`, `control.png`, `client.png` and `settings.png` in the folder.

`--screenshot-dashboard` starts a short-lived dashboard on port 6868, uses a temporary token and a temporary Edge profile, and writes the authenticated dashboard page. If the app already owns 6868, it uses a free loopback port instead. Edge must be installed. It does not use the owner's real token.

The window is placed offscreen with `ShowActivated=false` and `ShowInTaskbar=false`. No foreground window is taken. The screenshot page uses a fixed placeholder pairing token so a committed PNG never contains a real secret.

Automated checks use these modes or `--hidden`. Normal launch and the tray **Show** action are user actions, not agent checks; the app does not force itself forward for a screenshot.

## Local dashboard

While the window runs, the app serves `http://localhost:6868` and
`http://<tailscale-address>:6868` with the mdui pages. It shows server state,
the Tailscale addresses, token controls, peers, transferred files and the last
200 activity events. The token becomes an 8-hour HttpOnly session. Without a
session the shell is visible but peers, files, activity and the token stay
hidden. The dashboard only binds loopback and the Tailscale interface.

## AI, process and MCP tools

The window has **Fix issue**, **Speed up**, **Control computer**, **Client** and **Settings** tabs.

- **Fix issue** starts each diagnosis with Freebuff in plan mode: Rigatools writes `/plan` into the interactive session, then writes the diagnosis prompt. The CLI's plan mode refuses file writes and changing commands. `/plan` is a slash command inside the session, not a `--help` flag. The next message is the plan turn; the input returns to normal after that message. The app ends that CLI session after the answer.
- **Confirm changes** starts a new CLI session without `/plan`, in the normal Build mode, so plan mode is off before the fix turn. This is one confirmation turn, and it is recorded on the dashboard. The app does not ask for shell-command approval on this page.
- **Speed up** lists processes by CPU and memory. Actions only run on a selected row: Efficiency mode, optional Below Normal or Idle priority, and Close. Protected processes are refused. A successful action can be undone in the same session, and the measured before/after state is shown.
- **Control computer** shows the token-gated MCP endpoint at `http://127.0.0.1:6868/mcp`. Requests without the Rigatools token get 401. `run_command` is off by default and is absent from the tool list while off. Tools include window/process listing, file and folder reads, mouse, keyboard and screenshot.
- **Client** connects to an MCP server over stdio. No server is bundled; enter a command for one on this PC. The connect button does not run an empty field.
- The desktop client page is a placeholder for voice and screen sharing; it shows "not built yet" instead of pretending to work.
- **Settings** detects Freebuff and Claude Code, takes a custom Freebuff path, sets the provider working directory, and controls the MCP server and command switches. Freebuff is the default. Claude Code is built but marked unavailable/unverified on this machine because its paid CLI access is not active.

### Freebuff sign-in

The Freebuff CLI at `C:\Users\Carter\.bun\bin\freebuff.exe` is not signed in. The app shows `Freebuff · unavailable` in the provider bar, says the CLI is found but not signed in on the Settings page, and blocks Fix issue with this message: `Freebuff CLI is installed but not signed in. Sign in to use Fix issue.`

One-time sign-in: run `freebuff login` in a terminal, press Enter at the CLI login screen, then finish in the browser. Rigatools does not ask for the account password and does not open that browser for you. After sign-in, click **Detect again** on Settings. If the CLI is not on the PATH, use **Use this path** with the `freebuff.exe` location.

The `--help` flags do not list `/plan`. It is a session slash command. Run `freebuff` in a project, type `/plan`, then send the diagnosis prompt. The CLI treats that next message as the read-only plan turn and returns the input to normal after it.

After `/plan`, Rigatools waits for the CLI to show its **Plan** input label. If the label does not appear, the app does not send a raw diagnosis prompt in Build mode. It sends the diagnosis as `/plan <prompt>` instead and reports that fallback in the Fix issue status. The confirmed fix turn still starts a new session without `/plan`.

A signed-out test with a temporary config stopped at the login wall: the CLI printed `Press ENTER to login...`, then a login URL and `Waiting for login...`. It did not reach a plan session. The login URL was not opened or completed.

## The window

The window is the normal way to run the server:

- **Start server** and **Stop** control one in-process server.
- The server card shows the bound address, port and bind kind (Tailscale, loopback or forced).
- The pairing card shows the token as selectable text with **Copy**, the same token as a QR code, and **New token** to rotate it. Rotation disconnects every client, as protocol section 2.5 requires.

### Pairing QR code

When the server runs, the QR code holds the address the phone must use:

```
rigatools://connect?host=100.104.216.25&port=6767&token=<pairing token>
```

- `host` is the address the server is bound to, IPv4 only. Loopback is never written because a phone cannot reach it.
- `port` is the bound port, 6767 by default.
- `token` is the same 26-character token shown above the code.
- The code is rebuilt when the server starts or stops, so it follows the address the server binds. When the server is stopped or listens on loopback only, the code has `port` and `token` but no `host`; the phone then says the address is missing.
- Treat the whole URI as a secret, like the token.
- The clients card lists every connected client with its name, device kind, address and connect time. The list follows joins and leaves live.
- The files card shows the receive folder, with **Choose folder** (a folder picker) and **Open folder**. A new folder applies immediately while the server runs.
- The cards sit in a wrap panel, so a narrow window stacks them and a wide window shows them side by side. The window works down to 400 px wide.

## Server (port 6767)

The server follows `../shared/protocol.md` version 1. It advertises the `message` and `file` capabilities. It does the handshake, presence, messages, ping/pong, disconnect and file transfer now. Voice, screen and input messages answer with `error { code: "not_implemented" }` until their handlers land.

```bash
dotnet run --project Rigatools.ServerHost
```

Options:

| Flag | Meaning |
| --- | --- |
| `--port <n>` | Port. Default 6767. `0` picks a free port. |
| `--bind <ip>` | Bind address. Default: the Tailscale interface, else loopback. |
| `--force-bind` | Allow an address that is not loopback and not Tailscale. Command line only; it prints a plain-text warning. |
| `--token <token>` | 26-character base32 token. Default: the token file. |
| `--token-dir <dir>` | Folder for the token file. Default `%APPDATA%\Rigatools`. |
| `--config <file>` | JSON settings file. Default `%APPDATA%\Rigatools\server.json`. |
| `--print-token` | Print the token value at start. |
| `--help` | Show the options. |

The config file holds `port` and `bindAddress` in camelCase. Flags win over the file. A config file cannot set `forceBind`: a forced bind needs the `--force-bind` flag, so a config file can never widen the default. The refusal to bind a LAN or public address without the flag stays.

Binding rules, enforced by `BindAddressPolicy`:

1. Default is the first interface that owns a `100.64.0.0/10` Tailscale address, else `127.0.0.1`.
2. `0.0.0.0`, a LAN address and a public address are refused, unless `--force-bind` is set.
3. A forced bind logs a `PLAIN TEXT` warning: the token is the only protection on that link.
4. There is no port forwarding and no UPnP.

### Files over HTTP

Files use the same port as the WebSocket. Every `/files` request needs the `X-Rigatools-Token` header; a missing or wrong token gets `401` with `{ "error": "auth_failed" }`.

| Request | Meaning |
| --- | --- |
| `GET /files` | List the catalog: `transferId`, `name`, `size`, `sha256`, `createdAt`, `direction`. |
| `PUT /files/{transferId}` | Upload the bytes for an accepted `file.offer`. |
| `GET /files/{transferId}` | Download a file, with `Range` support (`206` and `Content-Range`). |
| `DELETE /files/{transferId}` | Delete a file from the folder and the catalog. |

The flow: the client sends `file.offer` over the WebSocket with `transferId`, `name`, `size` and an optional `sha256`. The server checks the name and size, reserves the id and answers `file.accept` with `uploadUrl`. The client then PUTs the exact bytes. The server writes to a temp file, checks the byte count and hash, moves the file into the receive folder and sends `file.received` with the saved path. A bad upload gets `file.failed` with `size_mismatch`, `hash_mismatch` or `io_error`. The server sends `ack { "status": "ok" }` after `file.received`.

`mime` is required. A client that did not announce the `file` capability gets `not_allowed`. An offer above the size limit gets `file.reject { "reason": "too_large" }`, and a third pending offer from one peer gets `busy`. A wrong `Content-Length` leaves the offer open for a corrected retry.

The receive folder defaults to `%USERPROFILE%\Downloads\Rigatools` and is configurable in the window. File names are stripped of paths and invalid characters, so an upload cannot land outside the folder. Files already in the folder appear in the list too. A `.rigatools-index.json` file in that folder keeps ids across restarts; it is hidden and skipped by the list.

`GET /health` needs no token. `GET /ws` is the WebSocket.

Token file: `%APPDATA%\Rigatools\token`, 26 lowercase base32 characters, compared in constant time. On first write the server uses `icacls` to remove inherited access and grant only the current Windows account.

## Test

```bash
dotnet test Rigatools.Tests
```

The suite has 56 tests. It covers the handshake, the token, bad envelopes, unknown types, the not-implemented stubs, message delivery, the health endpoint, the bind policy (including the refusal to start on a LAN or public address), and file transfer: upload plus `file.received`, list, download, byte ranges, delete, 401 without a token, wrong size, wrong hash, path tricks in the name, oversize offers, unknown ids, a corrected upload retry, capability enforcement, busy and too-large rejects and 416 for an unsatisfiable range.

## What goes here next

1. Voice relay, screen frames and input events (the `not_implemented` stubs).
2. Add a bundled MCP server for the Client tab, and voice/screen for the desktop client.
3. Exercise the Fix issue plan and Build turns after the owner signs in once.
