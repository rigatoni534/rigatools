using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Rigatools.Desktop.Ai;

public sealed record ProcessSample(
    int Pid,
    string Name,
    string Description,
    double CpuPercent,
    long WorkingSet,
    string Path,
    bool Protected,
    string ProtectionReason,
    DateTime StartTime);

public sealed record ProcessActionResult(
    Guid Id,
    int Pid,
    string Name,
    string Action,
    string Before,
    string After,
    string Message,
    bool CanUndo);

/// <summary>Reads process use and applies only user-requested power and priority changes.</summary>
public sealed class ProcessControlService
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessSetInformation = 0x0200;
    private const uint ProcessQueryInformation = 0x0400;
    private const int ProcessPowerThrottling = 4;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;

    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "registry", "smss", "csrss", "wininit", "winlogon", "services",
        "lsass", "lsaiso", "fontdrvhost", "dwm", "sihost", "ctfmon", "explorer", "taskmgr",
        "audiodg", "securityhealthservice", "msmpeng", "svchost", "spoolsv",
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, (TimeSpan Cpu, DateTime At)> _cpu = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, UndoState> _undo = new();
    private readonly List<ProcessActionResult> _actions = new();

    public ProcessControlService()
    {
        using var current = Process.GetCurrentProcess();
        _cpu[Key(current.Id, current.StartTime)] = (current.TotalProcessorTime, DateTime.UtcNow);
    }

    public IReadOnlyList<ProcessActionResult> Actions
    {
        get
        {
            lock (_gate)
            {
                return _actions.ToArray();
            }
        }
    }

    public IReadOnlyList<ProcessSample> Snapshot()
    {
        var now = DateTime.UtcNow;
        var samples = new List<ProcessSample>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var process in Process.GetProcesses())
        {
            try
            {
                var start = process.StartTime.ToUniversalTime();
                var key = Key(process.Id, start);
                seen.Add(key);

                var cpu = process.TotalProcessorTime;
                var percent = 0.0;
                lock (_gate)
                {
                    if (_cpu.TryGetValue(key, out var previous))
                    {
                        var elapsed = (now - previous.At).TotalMilliseconds;
                        if (elapsed > 250)
                        {
                            percent = Math.Clamp(
                                (cpu - previous.Cpu).TotalMilliseconds / elapsed / Environment.ProcessorCount * 100,
                                0,
                                100);
                        }
                    }

                    _cpu[key] = (cpu, now);
                }

                var name = process.ProcessName;
                var path = TryPath(process);
                var protection = ProtectionReason(process, name, path);
                samples.Add(new ProcessSample(
                    process.Id,
                    name,
                    TryDescription(process, path),
                    percent,
                    process.WorkingSet64,
                    path,
                    protection is not null,
                    protection ?? "",
                    start));
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                                           or NotSupportedException or UnauthorizedAccessException)
            {
                // A process can exit or deny access while the list is built.
            }
            finally
            {
                process.Dispose();
            }
        }

        lock (_gate)
        {
            foreach (var key in _cpu.Keys.Where(key => !seen.Contains(key)).ToArray())
            {
                _cpu.Remove(key);
            }
        }

        return samples;
    }

    public ProcessActionResult ApplyEfficiency(int pid, DateTime expectedStart)
    {
        using var process = Open(pid, expectedStart, out var error);
        if (process is null)
        {
            return Failure(pid, "", "Efficiency mode", error!);
        }

        var reason = ProtectionReason(process, process.ProcessName, TryPath(process));
        if (reason is not null)
        {
            return Failure(pid, process.ProcessName, "Efficiency mode", reason);
        }

        var handle = process.Handle;
        var previous = new ProcessPowerState();
        var read = GetProcessInformation(handle, ProcessPowerThrottling, ref previous, Marshal.SizeOf<ProcessPowerState>());
        var state = new ProcessPowerState
        {
            Version = 1,
            ControlMask = ProcessPowerThrottlingExecutionSpeed,
            StateMask = ProcessPowerThrottlingExecutionSpeed,
        };
        if (!SetProcessInformation(handle, ProcessPowerThrottling, ref state, Marshal.SizeOf<ProcessPowerState>()))
        {
            return Failure(pid, process.ProcessName, "Efficiency mode", "Windows rejected the power throttling request.");
        }

        var action = new ProcessActionResult(
            Guid.NewGuid(), pid, process.ProcessName, "Efficiency mode",
            read ? $"Power mask {previous.StateMask}" : "Power state unknown",
            "Execution speed throttled",
            "Windows accepted execution-speed throttling.",
            true);
        Remember(action.Id, new UndoState(process.Id, expectedStart, previous, null));
        Record(action);
        return action;
    }

    public ProcessActionResult ApplyPriority(int pid, DateTime expectedStart, ProcessPriority priority)
    {
        using var process = Open(pid, expectedStart, out var error);
        if (process is null)
        {
            return Failure(pid, "", priority == ProcessPriority.Idle ? "Idle priority" : "Below normal priority", error!);
        }

        var reason = ProtectionReason(process, process.ProcessName, TryPath(process));
        if (reason is not null)
        {
            return Failure(pid, process.ProcessName, "Priority", reason);
        }

        var previous = GetPriorityClass(process.Handle);
        var value = priority == ProcessPriority.Idle ? 0x40u : 0x4000u;
        if (!SetPriorityClass(process.Handle, value))
        {
            return Failure(pid, process.ProcessName, "Priority", "Windows rejected the priority change.");
        }

        var action = new ProcessActionResult(
            Guid.NewGuid(), pid, process.ProcessName,
            priority == ProcessPriority.Idle ? "Idle priority" : "Below normal priority",
            PriorityName(previous),
            PriorityName(value),
            "The new priority applies while this process runs.",
            true);
        Remember(action.Id, new UndoState(process.Id, expectedStart, null, previous));
        Record(action);
        return action;
    }

    public ProcessActionResult Close(int pid, DateTime expectedStart)
    {
        using var process = Open(pid, expectedStart, out var error);
        if (process is null)
        {
            return Failure(pid, "", "Close", error!);
        }

        var reason = ProtectionReason(process, process.ProcessName, TryPath(process));
        if (reason is not null)
        {
            return Failure(pid, process.ProcessName, "Close", reason);
        }

        bool asked;
        try
        {
            asked = process.CloseMainWindow();
        }
        catch (InvalidOperationException)
        {
            asked = false;
        }

        var action = new ProcessActionResult(
            Guid.NewGuid(), pid, process.ProcessName, "Close",
            "Running", asked ? "Close request sent" : "No close request sent",
            asked
                ? "Windows sent the app a close request. It may still ask you to save work."
                : "This process has no main window. Rigatools did not kill it.",
            false);
        Record(action);
        return action;
    }

    public ProcessActionResult Undo(Guid actionId)
    {
        UndoState? undo;
        lock (_gate)
        {
            _undo.TryGetValue(actionId, out undo);
        }

        if (undo is null)
        {
            return Failure(0, "", "Undo", "The undo record is no longer available.");
        }

        using var process = Open(undo.Pid, undo.Start, out var error);
        if (process is null)
        {
            return Failure(undo.Pid, "", "Undo", error!);
        }

        var applied = false;
        if (undo.Power is { } power)
        {
            var state = new ProcessPowerState
            {
                Version = 1,
                ControlMask = ProcessPowerThrottlingExecutionSpeed,
                StateMask = power.StateMask,
            };
            applied = SetProcessInformation(process.Handle, ProcessPowerThrottling, ref state, Marshal.SizeOf<ProcessPowerState>());
        }

        if (undo.Priority is { } priority)
        {
            applied = SetPriorityClass(process.Handle, priority);
        }

        lock (_gate)
        {
            _undo.Remove(actionId);
        }

        var action = new ProcessActionResult(
            Guid.NewGuid(), process.Id, process.ProcessName, "Undo",
            "Changed", applied ? "Original state restored" : "Undo was rejected",
            applied ? "The previous power and priority state was restored." : "Windows rejected the undo request.",
            false);
        Record(action);
        return action;
    }

    private Process? Open(int pid, DateTime expectedStart, out string? error)
    {
        error = null;
        try
        {
            var process = Process.GetProcessById(pid);
            if (process.StartTime.ToUniversalTime() != expectedStart.ToUniversalTime())
            {
                process.Dispose();
                error = "That process exited and its process id was reused. Rigatools did nothing.";
                return null;
            }

            return process;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            error = "That process is no longer running.";
            return null;
        }
    }

    private void Remember(Guid id, UndoState state)
    {
        lock (_gate)
        {
            _undo[id] = state;
        }
    }

    private void Record(ProcessActionResult action)
    {
        lock (_gate)
        {
            _actions.Insert(0, action);
            if (_actions.Count > 100)
            {
                _actions.RemoveAt(_actions.Count - 1);
            }
        }
    }

    private static ProcessActionResult Failure(int pid, string name, string action, string message) =>
        new(Guid.NewGuid(), pid, name, action, "Unchanged", "Unchanged", message, false);

    private static string Key(int pid, DateTime start) => $"{pid}:{start.Ticks}";

    private static string TryPath(Process process)
    {
        try
        {
            return process.MainModule?.FileName ?? "";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return "";
        }
    }

    private static string TryDescription(Process process, string path)
    {
        try
        {
            if (path.Length > 0)
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                if (!string.IsNullOrWhiteSpace(info.FileDescription))
                {
                    return info.FileDescription.Trim();
                }
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            // Use the process name instead.
        }

        return process.ProcessName;
    }

    private static string? ProtectionReason(Process process, string name, string path)
    {
        if (process.Id <= 4 || ProtectedNames.Contains(name))
        {
            return "Windows or session process. Protected.";
        }

        if (process.SessionId == 0 || process.Id == Environment.ProcessId)
        {
            return "Session or Rigatools process. Protected.";
        }

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (path.Length > 0 && path.StartsWith(windows, StringComparison.OrdinalIgnoreCase))
        {
            return "Windows system file. Protected.";
        }

        return null;
    }

    private static string PriorityName(uint value) => value switch
    {
        0x40 => "Idle",
        0x4000 => "Below normal",
        0x20 => "Normal",
        0x80 => "High",
        0x100 => "Realtime",
        _ => $"Priority {value}",
    };

    private static uint GetPriorityClass(IntPtr handle)
    {
        return NativeGetPriorityClass(handle);
    }

    private sealed record UndoState(int Pid, DateTime Start, ProcessPowerState? Power, uint? Priority);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(
        IntPtr process,
        int informationClass,
        ref ProcessPowerState information,
        int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessInformation(
        IntPtr process,
        int informationClass,
        ref ProcessPowerState information,
        int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetPriorityClass(IntPtr process, uint priorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint NativeGetPriorityClass(IntPtr process);
}

public enum ProcessPriority
{
    Idle,
    BelowNormal,
}
