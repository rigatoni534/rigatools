# desktop/

The Windows app for Rigatools. It becomes the `.exe` suite.

- Framework: .NET 10 (WPF).
- Design: Fluent design through the WPF-UI package (Fluent 2 styles, `FluentWindow`, Mica background). WPF-UI is the Fluent implementation for WPF; WinUI 3 was not used because it needs the Windows App SDK bootstrapper and MSIX packaging for a plain `.exe`.
- Contents of this folder at the moment: one project, `Rigatools.Desktop`, with a hello-world window only.

## Build and run

Needs the .NET 10 SDK on the PATH.

```bash
dotnet build Rigatools.Desktop/Rigatools.Desktop.csproj
dotnet run --project Rigatools.Desktop
```

Note for this machine: there is no system-wide .NET install. A portable SDK sits in `%USERPROFILE%\.dotnet10`. Build with `%USERPROFILE%\.dotnet10\dotnet.exe`. To start the framework-dependent `.exe`, set `DOTNET_ROOT` to that folder, or publish self-contained as shown below. A normal user install of .NET 10 Desktop Runtime makes this step unnecessary.

To make the `.exe` later:

```bash
dotnet publish Rigatools.Desktop/Rigatools.Desktop.csproj -c Release -r win-x64 \
  --self-contained true -p:PublishSingleFile=true
```

## What goes here next

1. The server host: port 6767, WebSocket endpoint, file endpoints.
2. The client menu: the same app connects to a server.
3. Screen capture, input control, voice audio.
4. The three actions: fix issue, speed up, control computer.
5. The MCP endpoint.

The server must follow `../shared/protocol.md` exactly. Do not invent message names in this folder.
