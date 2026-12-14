namespace Rigatools.Core.Server;

/// <summary>One recent server event, kept in memory for the dashboard.</summary>
public sealed record ServerActivity(DateTimeOffset At, string Kind, string Summary);

/// <summary>A fixed-size, thread-safe ring of the most recent server events.</summary>
public sealed class ServerActivityLog
{
    public const int Capacity = 200;
    private readonly Queue<ServerActivity> _items = new();
    private readonly object _gate = new();

    public void Add(string kind, string summary)
    {
        var text = string.IsNullOrWhiteSpace(summary) ? "(empty)" : summary.Trim();
        if (text.Length > 300)
        {
            text = text[..297] + "...";
        }

        lock (_gate)
        {
            _items.Enqueue(new ServerActivity(DateTimeOffset.UtcNow, kind, text));
            while (_items.Count > Capacity)
            {
                _items.Dequeue();
            }
        }
    }

    public IReadOnlyList<ServerActivity> Snapshot()
    {
        lock (_gate)
        {
            return _items.ToArray();
        }
    }
}

public sealed class FileActivityEventArgs : EventArgs
{
    public FileActivityEventArgs(FileEntry entry, string? peerName = null)
    {
        Entry = entry;
        PeerName = peerName;
    }

    public FileEntry Entry { get; }
    public string? PeerName { get; }
}

public sealed class ServerErrorEventArgs : EventArgs
{
    public ServerErrorEventArgs(string message)
    {
        Message = message;
    }

    public string Message { get; }
}
