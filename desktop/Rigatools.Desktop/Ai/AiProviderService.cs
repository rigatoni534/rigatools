using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Rigatools.Desktop.Ai;

public enum AiProviderKind
{
    Freebuff,
    Claude,
}

public sealed class AiSettings
{
    public string Provider { get; set; } = "freebuff";
    public Dictionary<string, string> CustomPaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string WorkingDirectory { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Rigatools",
        "ai-settings.json");

    public static AiSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                return JsonSerializer.Deserialize<AiSettings>(File.ReadAllText(FilePath)) ?? new AiSettings();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Keep the defaults; the next save repairs the file.
        }

        return new AiSettings();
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
            // A failed save does not stop the provider from running.
        }
    }

    public AiProviderKind SelectedKind =>
        string.Equals(Provider, "claude", StringComparison.OrdinalIgnoreCase)
            ? AiProviderKind.Claude
            : AiProviderKind.Freebuff;
}

public sealed record ProviderDetection(
    AiProviderKind Kind,
    string DisplayName,
    string? Executable,
    bool Found,
    bool SignedIn,
    bool Runnable,
    bool Verified,
    string Detail);

public sealed record ProviderTurnResult(
    int ExitCode,
    string Output,
    bool Cancelled,
    string? Error,
    string? Notice = null);

public sealed record ProviderRunRequest(
    string Executable,
    string WorkingDirectory,
    string Prompt,
    bool AllowChanges);

/// <summary>One local AI provider. A real Freebuff CLI or a safe stub can sit behind this.</summary>
public interface IAiProvider
{
    AiProviderKind Kind { get; }

    Task<ProviderDetection> DetectAsync(string? customPath, CancellationToken cancellationToken);

    Task<ProviderTurnResult> RunAsync(
        ProviderRunRequest request,
        Action<string> onOutput,
        CancellationToken cancellationToken);
}

/// <summary>Runs the selected local provider and keeps one implementation behind an interface.</summary>
public sealed class AiProviderService
{
    private readonly IReadOnlyDictionary<AiProviderKind, IAiProvider> _providers;

    public AiProviderService(ILoggerFactory loggerFactory)
    {
        _providers = new Dictionary<AiProviderKind, IAiProvider>
        {
            [AiProviderKind.Freebuff] = new FreebuffCliProvider(loggerFactory),
            [AiProviderKind.Claude] = new ClaudeCodeCliProvider(loggerFactory),
        };
    }

    public static string DisplayName(AiProviderKind kind) =>
        kind == AiProviderKind.Claude ? "Claude Code" : "Freebuff";

    public Task<ProviderDetection> DetectAsync(
        AiProviderKind kind,
        string? customPath,
        CancellationToken cancellationToken = default) =>
        _providers[kind].DetectAsync(customPath, cancellationToken);

    public Task<ProviderTurnResult> RunAsync(
        AiProviderKind kind,
        string executable,
        string workingDirectory,
        string prompt,
        bool allowChanges,
        Action<string> onOutput,
        CancellationToken cancellationToken = default) =>
        _providers[kind].RunAsync(
            new ProviderRunRequest(executable, workingDirectory, prompt, allowChanges),
            onOutput,
            cancellationToken);
}

internal static class ProviderHelpers
{
    // Freebuff has no print mode. The TUI is interactive, so Rigatools sends a turn on stdin,
    // watches its output, and ends the turn when the stream is quiet. Plan mode is a slash
    // command typed inside this session (/plan), not a command-line flag. The next message is
    // sent as the plan turn; the CLI then returns its input to normal Build mode.
    // This is deliberately isolated here so a future JSON/print mode can replace it.
    public static async Task<ProviderTurnResult> RunInteractiveTuiAsync(
        string executable,
        string workingDirectory,
        string prompt,
        bool planMode,
        Action<string> onOutput,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(executable))
        {
            return new ProviderTurnResult(-1, "", false, "The Freebuff CLI executable was not found.");
        }

        if (!Directory.Exists(workingDirectory))
        {
            return new ProviderTurnResult(-1, "", false, "The working directory was not found.");
        }

        var psi = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.Environment["TERM"] = "xterm-256color";
        psi.Environment["NO_COLOR"] = "1";

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var output = new StringBuilder();
        var gate = new object();
        var lastOutput = DateTime.UtcNow;
        var completed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        void Emit(string? line)
        {
            if (line is null)
            {
                return;
            }

            var clean = StripAnsi(line).TrimEnd();
            if (clean.Length == 0)
            {
                return;
            }

            lock (gate)
            {
                output.AppendLine(clean);
                lastOutput = DateTime.UtcNow;
            }

            onOutput(clean);
        }

        process.OutputDataReceived += (_, args) => Emit(args.Data);
        process.ErrorDataReceived += (_, args) => Emit(args.Data);
        process.Exited += (_, _) => completed.TrySetResult(process.ExitCode);

        string? notice = null;

        async Task<bool> WaitForPlanLabelAsync(int before, int timeoutMs, CancellationToken token)
        {
            var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (!token.IsCancellationRequested && !process.HasExited && DateTime.UtcNow < until)
            {
                await Task.Delay(100, token);
                lock (gate)
                {
                    if (output.Length > before &&
                        Regex.IsMatch(
                            output.ToString(before, output.Length - before),
                            @"(?<![/\w])Plan(?!\w)",
                            RegexOptions.IgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        try
        {
            if (!process.Start())
            {
                return new ProviderTurnResult(-1, "", false, "The Freebuff CLI did not start.");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var registration = cancellationToken.Register(() =>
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
                    // The process exited first.
                }
            });

            await Task.Delay(TimeSpan.FromMilliseconds(1500), cancellationToken);
            var planFallback = false;
            if (planMode)
            {
                int beforePlan;
                lock (gate)
                {
                    beforePlan = output.Length;
                }

                // /plan switches the input to Plan mode. The next line is the plan turn.
                await process.StandardInput.WriteAsync("/plan\r");
                await process.StandardInput.FlushAsync(cancellationToken);
                var planConfirmed = await WaitForPlanLabelAsync(beforePlan, 2500, cancellationToken);
                if (!planConfirmed)
                {
                    // The TUI may not render its Plan label on a narrow or redirected
                    // terminal. The command form /plan <text> still sends a plan turn.
                    // Do not send a raw diagnosis prompt, because that could run in Build mode.
                    planFallback = true;
                    notice = "The CLI did not show its Plan label. Sent the diagnosis as a /plan command instead.";
                    await process.StandardInput.WriteAsync(
                        "/plan " + prompt.ReplaceLineEndings(" ") + "\r");
                    await process.StandardInput.FlushAsync(cancellationToken);
                }
            }

            if (!planFallback)
            {
                await process.StandardInput.WriteAsync(prompt.ReplaceLineEndings(" ") + "\r");
                await process.StandardInput.FlushAsync(cancellationToken);
            }

            // A TUI never exits on its own. Wait until it has produced output and then been
            // quiet for a few seconds; that is the closest safe signal without a print mode.
            var deadline = DateTime.UtcNow.AddSeconds(90);
            while (!cancellationToken.IsCancellationRequested &&
                   !process.HasExited &&
                   DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
                DateTime last;
                int length;
                lock (gate)
                {
                    last = lastOutput;
                    length = output.Length;
                }

                if (DateTime.UtcNow - last > TimeSpan.FromSeconds(8) && length > 0)
                {
                    break;
                }
            }

            if (!process.HasExited)
            {
                try
                {
                    process.StandardInput.Write('\u0003');
                    process.StandardInput.Flush();
                }
                catch (IOException)
                {
                    // It exited between checks.
                }

                if (!process.WaitForExit(2000))
                {
                    process.Kill(entireProcessTree: true);
                }
            }

            return new ProviderTurnResult(process.ExitCode, output.ToString(), cancellationToken.IsCancellationRequested, null, notice);
        }
        catch (OperationCanceledException)
        {
            return new ProviderTurnResult(-1, output.ToString(), true, null, notice);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception)
        {
            return new ProviderTurnResult(-1, output.ToString(), false, ex.Message, notice);
        }
        finally
        {
            try
            {
                process.StandardInput.Dispose();
            }
            catch (InvalidOperationException)
            {
                // Already closed.
            }
        }
    }

    public static string StripAnsi(string text) =>
        Regex.Replace(text, @"\x1B\[[0-?]*[ -/]*[@-~]", "");
}

internal sealed class ClaudeCodeCliProvider : IAiProvider
{
    private readonly ILogger _log;

    public ClaudeCodeCliProvider(ILoggerFactory loggerFactory)
    {
        _log = loggerFactory.CreateLogger("Rigatools.Ai.Claude");
    }

    public AiProviderKind Kind => AiProviderKind.Claude;

    public async Task<ProviderDetection> DetectAsync(string? customPath, CancellationToken cancellationToken)
    {
        var path = Find(customPath);
        if (path is null)
        {
            return new ProviderDetection(
                Kind, "Claude Code", null, false, false, false, false,
                "Claude Code CLI not found. It is not needed for Freebuff.");
        }

        var version = await CaptureAsync(path, "--version", cancellationToken);
        var auth = await CaptureAsync(path, "auth status", cancellationToken);
        var signedIn = false;
        try
        {
            using var document = JsonDocument.Parse(auth.Output);
            signedIn = document.RootElement.TryGetProperty("loggedIn", out var logged) &&
                       logged.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            // A missing auth status is not fatal for detection.
        }

        // The owner has Claude Desktop access, not paid CLI access. Do not spend the CLI
        // subscription or imply it is connected to the paid plan.
        return new ProviderDetection(
            Kind,
            "Claude Code",
            path,
            true,
            signedIn,
            true,
            false,
            "Found · sign-in present · unverified on this machine. The paid Claude access is in Claude Desktop. Keep this provider off.");
    }

    public Task<ProviderTurnResult> RunAsync(
        ProviderRunRequest request,
        Action<string> onOutput,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(request.Executable))
        {
            return Task.FromResult(new ProviderTurnResult(-1, "", false, "The Claude Code executable was not found."));
        }

        if (!Directory.Exists(request.WorkingDirectory))
        {
            return Task.FromResult(new ProviderTurnResult(-1, "", false, "The working directory was not found."));
        }

        var psi = new ProcessStartInfo
        {
            FileName = request.Executable,
            WorkingDirectory = request.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("--print");
        psi.ArgumentList.Add(request.Prompt);
        psi.ArgumentList.Add("--permission-mode");
        psi.ArgumentList.Add(request.AllowChanges ? "acceptEdits" : "plan");

        return RunBufferedAsync(psi, _log, "Claude", onOutput, cancellationToken);
    }

    private static async Task<ProviderTurnResult> RunBufferedAsync(
        ProcessStartInfo psi,
        ILogger log,
        string name,
        Action<string> onOutput,
        CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var output = new StringBuilder();
        var gate = new object();
        var completed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        void Emit(string? line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            var clean = ProviderHelpers.StripAnsi(line).TrimEnd();
            if (clean.Length == 0)
            {
                return;
            }

            lock (gate)
            {
                output.AppendLine(clean);
            }

            onOutput(clean);
        }

        process.OutputDataReceived += (_, args) => Emit(args.Data);
        process.ErrorDataReceived += (_, args) => Emit(args.Data);
        process.Exited += (_, _) => completed.TrySetResult(process.ExitCode);

        try
        {
            if (!process.Start())
            {
                return new ProviderTurnResult(-1, "", false, "The provider process did not start.");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using var registration = cancellationToken.Register(() =>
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
                    // It exited first.
                }
            });
            var exitCode = await completed.Task.ConfigureAwait(false);
            return new ProviderTurnResult(exitCode, output.ToString(), cancellationToken.IsCancellationRequested, null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException
                                       or System.ComponentModel.Win32Exception)
        {
            log.LogWarning("{Provider} failed: {Message}", name, ex.Message);
            return new ProviderTurnResult(-1, output.ToString(), cancellationToken.IsCancellationRequested, ex.Message);
        }
    }

    private static string? Find(string? customPath)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath))
        {
            return Path.GetFullPath(customPath);
        }

        string[] names = ["claude.exe", "claude.cmd", "claude.bat"];
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(directory.Trim('"'), name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        var local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local", "bin", "claude.exe");
        return File.Exists(local) ? local : null;
    }

    private static async Task<(int ExitCode, string Output)> CaptureAsync(
        string executable,
        string arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            using var process = Process.Start(psi);
            if (process is null)
            {
                return (-1, "");
            }

            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return (process.ExitCode, await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException
                                       or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (-1, "");
        }
    }
}

internal sealed class FreebuffCliProvider : IAiProvider
{
    private readonly ILogger _log;

    public FreebuffCliProvider(ILoggerFactory loggerFactory)
    {
        _log = loggerFactory.CreateLogger("Rigatools.Ai.Freebuff");
    }

    public AiProviderKind Kind => AiProviderKind.Freebuff;

    public async Task<ProviderDetection> DetectAsync(string? customPath, CancellationToken cancellationToken)
    {
        var path = Find(customPath);
        if (path is null)
        {
            var desktop = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "@codebufffreebuff-desktop", "Freebuff.exe");
            var desktopText = File.Exists(desktop)
                ? " Freebuff Desktop is installed, but the desktop app is not the CLI."
                : "";
            return new ProviderDetection(
                Kind, "Freebuff", null, false, false, false, false,
                "Freebuff CLI is not installed. Install it with `npm install -g freebuff`." + desktopText);
        }

        var version = await CaptureAsync(path, "--version", cancellationToken);
        var versionLine = FirstLine(version.Output);
        var doctor = await CaptureAsync(path, "doctor", cancellationToken);
        var signedIn = doctor.Output.Contains("signed in", StringComparison.OrdinalIgnoreCase) &&
                       !doctor.Output.Contains("Not signed in", StringComparison.OrdinalIgnoreCase);
        var detail = signedIn
            ? $"Ready · Freebuff CLI {versionLine} · signed in."
            : $"CLI {versionLine} found at {path}, but not signed in. Sign in in Set up Freebuff.";
        return new ProviderDetection(Kind, "Freebuff", path, true, signedIn, true, signedIn, detail);
    }

    public Task<ProviderTurnResult> RunAsync(
        ProviderRunRequest request,
        Action<string> onOutput,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(request.Executable))
        {
            return Task.FromResult(new ProviderTurnResult(-1, "", false, "The Freebuff CLI executable was not found."));
        }

        // A diagnosis turn uses /plan, which refuses file writes and changing commands.
        // A confirmed change turn starts in normal Build mode, so the next confirmation
        // cannot inherit Plan mode. Each turn is a fresh CLI session.
        return ProviderHelpers.RunInteractiveTuiAsync(
            request.Executable,
            request.WorkingDirectory,
            request.Prompt,
            planMode: !request.AllowChanges,
            onOutput,
            cancellationToken);
    }

    private static string? Find(string? customPath)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath))
        {
            return Path.GetFullPath(customPath);
        }

        string[] names = ["freebuff.exe", "freebuff.cmd", "freebuff.bat"];
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(directory.Trim('"'), name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] known =
        [
            Path.Combine(home, ".bun", "bin", "freebuff.exe"),
            Path.Combine(home, ".config", "manicode", "freebuff.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "freebuff.cmd"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "npm", "freebuff.cmd"),
        ];
        return known.FirstOrDefault(File.Exists);
    }

    private static async Task<(int ExitCode, string Output)> CaptureAsync(
        string executable,
        string arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            using var process = Process.Start(psi);
            if (process is null)
            {
                return (-1, "");
            }

            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return (process.ExitCode, await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException
                                       or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (-1, "");
        }
    }

    private static string FirstLine(string text) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim()
        ?? "version unavailable";
}
