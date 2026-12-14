using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Rigatools.Desktop.Ai;

public sealed class McpControlSettings
{
    public bool ServerEnabled { get; set; } = true;
    public bool CommandEnabled { get; set; }

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Rigatools",
        "mcp-settings.json");

    public static McpControlSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                return JsonSerializer.Deserialize<McpControlSettings>(File.ReadAllText(FilePath)) ?? new McpControlSettings();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Keep the safe defaults.
        }

        return new McpControlSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The tools stay at their current in-memory settings.
        }
    }
}

public sealed record McpToolDefinition(string Name, string Description, JsonObject InputSchema);

public sealed record McpToolResult(string Text, bool IsError, string? ImageBase64 = null);

/// <summary>The small, token-gated tool set exposed at /mcp.</summary>
public sealed class McpControlService
{
    private readonly ILogger _log;
    private readonly ProcessControlService _processes = new();

    public McpControlService(ILoggerFactory loggerFactory)
    {
        _log = loggerFactory.CreateLogger("Rigatools.Mcp");
        Settings = McpControlSettings.Load();
    }

    public McpControlSettings Settings { get; }

    public IReadOnlyList<McpToolDefinition> Tools { get; } =
    [
        new("list_windows", "List visible top-level windows with process ids and bounds.", Schema("""
            {"type":"object","properties":{},"additionalProperties":false}
            """)),
        new("list_processes", "List running processes by memory use with cpu, path and protection state.", Schema("""
            {"type":"object","properties":{"limit":{"type":"integer","minimum":1,"maximum":100}},"additionalProperties":false}
            """)),
        new("read_file", "Read a UTF-8 text file up to 64 KB.", Schema("""
            {"type":"object","properties":{"path":{"type":"string"}},"required":["path"],"additionalProperties":false}
            """)),
        new("list_folder", "List a folder up to 200 entries.", Schema("""
            {"type":"object","properties":{"path":{"type":"string"}},"required":["path"],"additionalProperties":false}
            """)),
        new("move_mouse", "Move the mouse pointer to screen coordinates.", Schema("""
            {"type":"object","properties":{"x":{"type":"integer"},"y":{"type":"integer"}},"required":["x","y"],"additionalProperties":false}
            """)),
        new("click", "Move and click the mouse at screen coordinates.", Schema("""
            {"type":"object","properties":{"x":{"type":"integer"},"y":{"type":"integer"},"button":{"type":"string","enum":["left","right"]}},"required":["x","y"],"additionalProperties":false}
            """)),
        new("type_text", "Type text into the foreground window (up to 2000 characters).", Schema("""
            {"type":"object","properties":{"text":{"type":"string"}},"required":["text"],"additionalProperties":false}
            """)),
        new("press_keys", "Press a key combination such as CTRL+S or ENTER.", Schema("""
            {"type":"object","properties":{"keys":{"type":"string"}},"required":["keys"],"additionalProperties":false}
            """)),
        new("screenshot", "Take a screenshot of the primary screen.", Schema("""
            {"type":"object","properties":{},"additionalProperties":false}
            """)),
        new("run_command", "Run a short command in cmd.exe. Disabled unless the owner enables it in Settings.", Schema("""
            {"type":"object","properties":{"command":{"type":"string"}},"required":["command"],"additionalProperties":false}
            """)),
    ];

    public JsonObject ToolsList()
    {
        var array = new JsonArray();
        foreach (var tool in Tools)
        {
            if (tool.Name == "run_command" && !Settings.CommandEnabled)
            {
                continue;
            }

            array.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["inputSchema"] = tool.InputSchema.DeepClone(),
            });
        }

        return new JsonObject { ["tools"] = array };
    }

    public async Task<McpToolResult> InvokeAsync(string name, JsonElement arguments, CancellationToken cancellationToken)
    {
        _log.LogInformation("MCP tool {Tool}", name);
        try
        {
            return name switch
            {
                "list_windows" => new McpToolResult(ListWindows(), false),
                "list_processes" => new McpToolResult(ListProcesses(arguments), false),
                "read_file" => new McpToolResult(ReadFile(arguments), false),
                "list_folder" => new McpToolResult(ListFolder(arguments), false),
                "move_mouse" => new McpToolResult(MoveMouse(arguments), false),
                "click" => new McpToolResult(Click(arguments), false),
                "type_text" => new McpToolResult(TypeText(arguments), false),
                "press_keys" => new McpToolResult(PressKeys(arguments), false),
                "screenshot" => Screenshot(),
                "run_command" => new McpToolResult(await RunCommandAsync(arguments, cancellationToken).ConfigureAwait(false), false),
                _ => new McpToolResult($"Unknown tool: {name}", true),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException
                                       or UnauthorizedAccessException or System.ComponentModel.Win32Exception
                                       or JsonException)
        {
            _log.LogWarning("MCP tool {Tool} failed: {Message}", name, ex.Message);
            return new McpToolResult(ex.Message, true);
        }
    }

    private string ListProcesses(JsonElement arguments)
    {
        var limit = 40;
        if (arguments.ValueKind == JsonValueKind.Object &&
            arguments.TryGetProperty("limit", out var limitValue) &&
            limitValue.TryGetInt32(out var requested))
        {
            limit = Math.Clamp(requested, 1, 100);
        }

        var rows = _processes.Snapshot()
            .OrderByDescending(process => process.WorkingSet)
            .Take(limit)
            .Select(process =>
                $"{process.Pid,6}  {process.Name,-28} {process.CpuPercent,6:0.0}%  " +
                $"{process.WorkingSet / 1024.0 / 1024.0,8:0.0} MB  " +
                $"{(process.Protected ? "PROTECTED" : "user")}  {process.Path}");
        return string.Join(Environment.NewLine, rows);
    }

    private static string ListWindows()
    {
        var rows = new List<string>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
            {
                return true;
            }

            var title = new StringBuilder(512);
            GetWindowText(hwnd, title, title.Capacity);
            if (title.Length == 0)
            {
                return true;
            }

            GetWindowThreadProcessId(hwnd, out var pid);
            GetWindowRect(hwnd, out var rect);
            rows.Add($"{pid,6}  {title,-50}  {rect.Left},{rect.Top} {rect.Right - rect.Left}x{rect.Bottom - rect.Top}");
            return true;
        }, IntPtr.Zero);

        return rows.Count == 0 ? "No visible windows." : string.Join(Environment.NewLine, rows.Take(100));
    }

    private static string ReadFile(JsonElement arguments)
    {
        var path = Required(arguments, "path");
        var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
        var info = new FileInfo(full);
        if (!info.Exists)
        {
            throw new FileNotFoundException($"File not found: {full}");
        }

        if (info.Length > 64 * 1024)
        {
            throw new InvalidOperationException("The file is larger than 64 KB.");
        }

        return File.ReadAllText(full);
    }

    private static string ListFolder(JsonElement arguments)
    {
        var path = Required(arguments, "path");
        var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
        if (!Directory.Exists(full))
        {
            throw new DirectoryNotFoundException($"Folder not found: {full}");
        }

        var rows = new List<string>();
        foreach (var entry in new DirectoryInfo(full).EnumerateFileSystemInfos().OrderBy(entry => entry.Name).Take(200))
        {
            var kind = entry is DirectoryInfo ? "folder" : $"{((FileInfo)entry).Length} bytes";
            rows.Add($"{kind,-20} {entry.LastWriteTimeUtc:O}  {entry.Name}");
        }

        return rows.Count == 0 ? "Folder is empty." : string.Join(Environment.NewLine, rows);
    }

    private static string MoveMouse(JsonElement arguments)
    {
        var x = RequiredInt(arguments, "x");
        var y = RequiredInt(arguments, "y");
        if (!SetCursorPos(x, y))
        {
            throw new InvalidOperationException("Windows rejected the mouse move.");
        }

        return $"Mouse moved to {x},{y}.";
    }

    private static string Click(JsonElement arguments)
    {
        MoveMouse(arguments);
        var button = arguments.TryGetProperty("button", out var value) ? value.GetString() : "left";
        var (down, up) = button == "right" ? (MouseRightDown, MouseRightUp) : (MouseLeftDown, MouseLeftUp);
        mouse_event(down, 0, 0, 0, UIntPtr.Zero);
        mouse_event(up, 0, 0, 0, UIntPtr.Zero);
        return $"Mouse clicked at {RequiredInt(arguments, "x")},{RequiredInt(arguments, "y")} ({button}).";
    }

    private static string TypeText(JsonElement arguments)
    {
        var text = Required(arguments, "text");
        if (text.Length > 2000)
        {
            throw new InvalidOperationException("Text is limited to 2000 characters.");
        }

        foreach (var character in text)
        {
            SendUnicode(character, down: true);
            SendUnicode(character, down: false);
        }

        return $"Typed {text.Length} characters into the foreground window.";
    }

    private static string PressKeys(JsonElement arguments)
    {
        var spec = Required(arguments, "keys");
        var parts = spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            throw new ArgumentException("No keys were given.");
        }

        var modifiers = new List<int>();
        foreach (var part in parts[..^1])
        {
            modifiers.Add(part.ToUpperInvariant() switch
            {
                "CTRL" or "CONTROL" => 0x11,
                "SHIFT" => 0x10,
                "ALT" => 0x12,
                "WIN" or "WINDOWS" => 0x5B,
                _ => throw new ArgumentException($"Unknown modifier: {part}"),
            });
        }

        var key = KeyCode(parts[^1]);
        foreach (var modifier in modifiers)
        {
            keybd_event((byte)modifier, 0, 0, UIntPtr.Zero);
        }

        keybd_event((byte)key, 0, 0, UIntPtr.Zero);
        keybd_event((byte)key, 0, 2, UIntPtr.Zero);
        for (var i = modifiers.Count - 1; i >= 0; i--)
        {
            keybd_event((byte)modifiers[i], 0, 2, UIntPtr.Zero);
        }

        return $"Pressed {spec}.";
    }

    private McpToolResult Screenshot()
    {
        var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds
            ?? new Rectangle(0, 0, 1024, 768);
        using var bitmap = new Bitmap(bounds.Width, bounds.Height);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bitmap.Size);
        }

        using var memory = new MemoryStream();
        bitmap.Save(memory, ImageFormat.Png);
        var bytes = memory.ToArray();
        return new McpToolResult($"Screenshot: {bounds.Width}x{bounds.Height}, {bytes.Length} bytes.", false,
            Convert.ToBase64String(bytes));
    }

    private async Task<string> RunCommandAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        if (!Settings.CommandEnabled)
        {
            throw new InvalidOperationException("run_command is disabled in Rigatools Settings.");
        }

        var command = Required(arguments, "command");
        if (command.Length > 2000)
        {
            throw new ArgumentException("Command is limited to 2000 characters.");
        }

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                Arguments = $"/d /s /c \"{command}\"",
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };
        process.Start();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
            var error = await process.StandardError.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var text = (output + error).Trim();
            return text.Length > 8000 ? text[..8000] + "\n[truncated]" : text;
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
                // It exited already.
            }

            throw new InvalidOperationException("The command timed out after 15 seconds.");
        }
    }

    private static JsonObject Schema(string json) => JsonNode.Parse(json)!.AsObject();

    private static string Required(JsonElement arguments, string name)
    {
        if (arguments.ValueKind != JsonValueKind.Object ||
            !arguments.TryGetProperty(name, out var value) ||
            value.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new ArgumentException($"Missing string argument: {name}");
        }

        return value.GetString()!;
    }

    private static int RequiredInt(JsonElement arguments, string name)
    {
        if (arguments.ValueKind != JsonValueKind.Object ||
            !arguments.TryGetProperty(name, out var value) ||
            !value.TryGetInt32(out var number))
        {
            throw new ArgumentException($"Missing integer argument: {name}");
        }

        return number;
    }

    private static int KeyCode(string key)
    {
        var upper = key.ToUpperInvariant();
        if (upper.Length == 1 && upper[0] is >= 'A' and <= 'Z')
        {
            return upper[0];
        }

        if (upper.Length == 1 && upper[0] is >= '0' and <= '9')
        {
            return upper[0];
        }

        return upper switch
        {
            "ENTER" => 0x0D,
            "TAB" => 0x09,
            "ESC" or "ESCAPE" => 0x1B,
            "SPACE" => 0x20,
            "BACKSPACE" => 0x08,
            "DELETE" or "DEL" => 0x2E,
            "HOME" => 0x24,
            "END" => 0x23,
            "PAGEUP" => 0x21,
            "PAGEDOWN" => 0x22,
            "UP" => 0x26,
            "DOWN" => 0x28,
            "LEFT" => 0x25,
            "RIGHT" => 0x27,
            "F1" => 0x70,
            "F2" => 0x71,
            "F3" => 0x72,
            "F4" => 0x73,
            "F5" => 0x74,
            "F6" => 0x75,
            "F7" => 0x76,
            "F8" => 0x77,
            "F9" => 0x78,
            "F10" => 0x79,
            "F11" => 0x7A,
            "F12" => 0x7B,
            _ => throw new ArgumentException($"Unsupported key: {key}"),
        };
    }

    private static void SendUnicode(char character, bool down)
    {
        var input = new Input
        {
            Type = 1,
            Union = new InputUnion
            {
                Keyboard = new KeyboardInput
                {
                    Scan = character,
                    Flags = 0x0004 | (down ? 0u : 0x0002u),
                },
            },
        };
        SendInput(1, [input], Marshal.SizeOf<Input>());
    }

    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private const uint MouseRightDown = 0x0008;
    private const uint MouseRightUp = 0x0010;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extraInfo);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte virtualKey, byte scanCode, uint flags, UIntPtr extraInfo);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int count);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }
}
