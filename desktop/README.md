# desktop/

The Windows app for Rigatools. It becomes the `.exe` suite.

- Framework: .NET 10 (WPF for the window, ASP.NET Core for the server).
- Design: Fluent design through the WPF-UI package (Fluent 2 styles, `FluentWindow`, Mica background). WinUI 3 was not used because it needs the Windows App SDK bootstrapper and MSIX packaging for a plain `.exe`.
- Projects: `Rigatools.Desktop` (window), `Rigatools.Core` (protocol and server), `Rigatools.ServerHost` (command line server), `Rigatools.Tests` (xunit).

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

## Server (port 6767)

The server follows `../shared/protocol.md` version 1. It advertises only the `message` capability until the other handlers exist. It does the handshake, presence, messages, ping/pong and disconnect now. File, voice, screen and input messages answer with `error { code: "not_implemented" }` until their handlers land.

```bash
dotnet run --project Rigatools.ServerHost
```

Options:

| Flag | Meaning |
| --- | --- |
| `--port <n>` | Port. Default 6767. `0` picks a free port. |
| `--bind <ip>` | Bind address. Default: the Tailscale interface, else loopback. |
| `--force-bind` | Allow an address that is not loopback and not Tailscale. |
| `--token <token>` | 26-character base32 token. Default: the token file. |
| `--token-dir <dir>` | Folder for the token file. Default `%APPDATA%\Rigatools`. |
| `--config <file>` | JSON settings file. Default `%APPDATA%\Rigatools\server.json`. |
| `--print-token` | Print the token value at start. |
| `--help` | Show the options. |

The config file holds `port`, `bindAddress` and `forceBind` in camelCase. Flags win over the file.

Binding rules, enforced by `BindAddressPolicy`:

1. Default is the first interface that owns a `100.64.0.0/10` Tailscale address, else `127.0.0.1`.
2. `0.0.0.0`, a LAN address and a public address are refused, unless `--force-bind` is set.
3. There is no port forwarding and no UPnP.

HTTP on the same port: `GET /health` (no token), `GET /ws` (WebSocket), `/files` (answers `501 not_implemented` for now).

Token file: `%APPDATA%\Rigatools\token`, 26 lowercase base32 characters, compared in constant time. On first write the server uses `icacls` to remove inherited access and grant only the current Windows account.

## Test

```bash
dotnet test Rigatools.Tests
```

The suite has 39 tests. It covers the handshake, the token, bad envelopes, unknown types, the not-implemented stubs, message delivery, the health endpoint and the bind policy (including the refusal to start on a LAN or public address).

## What goes here next

1. Serve the real feature messages: files over HTTP, then screen frames and input.
2. Voice relay.
3. The three actions: fix issue, speed up, control computer.
4. The MCP endpoint.
5. Wire the server into the window with a start/stop button and the pairing token.
