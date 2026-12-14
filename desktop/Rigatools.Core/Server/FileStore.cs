using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Rigatools.Core.Protocol;

namespace Rigatools.Core.Server;

public sealed record FileEntry(
    string TransferId,
    string Name,
    long Size,
    string Sha256,
    DateTimeOffset CreatedAt,
    string Direction);

public sealed record PendingUpload(
    Guid TransferId,
    string Name,
    long Size,
    string? Sha256,
    string Mime,
    Guid PeerId,
    Guid OfferId,
    DateTimeOffset CreatedAt);

public sealed record SaveResult(FileEntry? Entry, string? Error);

/// <summary>
/// Files that clients upload, and files already in the receive folder.
/// The folder holds an index file so ids survive a restart.
/// </summary>
public sealed class FileStore
{
    private const string IndexFileName = ".rigatools-index.json";
    private static readonly TimeSpan OfferLifetime = TimeSpan.FromHours(24);
    private static readonly JsonSerializerOptions IndexOptions = new() { WriteIndented = false };

    private readonly ILogger _log;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, PendingUpload> _pending = new();
    private readonly Dictionary<string, FileEntry> _catalog = new(StringComparer.OrdinalIgnoreCase);
    private string _folder;

    public FileStore(string folder, ILogger log)
    {
        _log = log;
        _folder = EnsureFolder(folder);
        LoadCatalog();
    }

    public string ReceiveFolder
    {
        get
        {
            lock (_gate)
            {
                return _folder;
            }
        }
    }

    public void ChangeFolder(string folder)
    {
        var full = EnsureFolder(folder);
        lock (_gate)
        {
            _folder = full;
            _catalog.Clear();
        }

        LoadCatalog();
        _log.LogInformation("Receive folder is now {Folder}", full);
    }

    /// <summary>Accepts an offer and reserves the transfer id for one upload.</summary>
    public bool TryCreateOffer(
        Guid transferId,
        string rawName,
        long size,
        string? sha256,
        string mime,
        Guid peerId,
        Guid offerId,
        out string? errorCode,
        out string? errorMessage)
    {
        errorCode = null;
        errorMessage = null;

        if (size < 0 || size > ProtocolConstants.MaxFileBytes)
        {
            errorCode = ErrorCodes.LimitExceeded;
            errorMessage = $"The file size must be 0 to {ProtocolConstants.MaxFileBytes} bytes.";
            return false;
        }

        if (sha256 is not null && !IsHexSha256(sha256))
        {
            errorCode = ErrorCodes.InvalidField;
            errorMessage = "sha256 must be 64 lowercase hex characters.";
            return false;
        }

        var name = SanitizeName(rawName);

        lock (_gate)
        {
            PurgeExpiredLocked();
            if (_pending.ContainsKey(transferId))
            {
                errorCode = ErrorCodes.InvalidField;
                errorMessage = "That transferId is already offered.";
                return false;
            }

            _pending[transferId] = new PendingUpload(
                transferId,
                name,
                size,
                sha256,
                string.IsNullOrWhiteSpace(mime) ? "application/octet-stream" : mime,
                peerId,
                offerId,
                DateTimeOffset.UtcNow);
        }

        return true;
    }

    /// <summary>Takes the pending offer. A second upload for the same id finds nothing.</summary>
    public bool TryClaim(Guid transferId, out PendingUpload? pending)
    {
        lock (_gate)
        {
            PurgeExpiredLocked();
            if (_pending.TryGetValue(transferId, out var found))
            {
                _pending.Remove(transferId);
                pending = found;
                return true;
            }

            _pending.Remove(transferId);
            pending = null;
            return false;
        }
    }

    /// <summary>Reads an offer without consuming it, so the header checks can run first.</summary>
    public bool TryGetOffer(Guid transferId, out PendingUpload? pending)
    {
        lock (_gate)
        {
            PurgeExpiredLocked();
            pending = _pending.GetValueOrDefault(transferId);
            return pending is not null;
        }
    }

    /// <summary>Concurrent offers this peer holds. Protocol section 5.8 allows two.</summary>
    public int PendingCountForPeer(Guid peerId)
    {
        lock (_gate)
        {
            PurgeExpiredLocked();
            return _pending.Values.Count(item => item.PeerId == peerId);
        }
    }

    public async Task<SaveResult> SaveAsync(PendingUpload pending, Stream body, CancellationToken cancellationToken)
    {
        string folder;
        lock (_gate)
        {
            folder = _folder;
        }

        var temp = Path.Combine(folder, $".incoming-{pending.TransferId:n}.tmp");
        long written = 0;
        string sha;

        try
        {
            await using (var file = new FileStream(
                temp,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[81920];
                while (true)
                {
                    var read = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    written += read;
                    if (written > pending.Size)
                    {
                        await file.DisposeAsync().ConfigureAwait(false);
                        TryDelete(temp);
                        return new SaveResult(null, "limit_exceeded");
                    }

                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }

                sha = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }

            if (written != pending.Size)
            {
                TryDelete(temp);
                return new SaveResult(null, "size_mismatch");
            }

            if (pending.Sha256 is not null && !FixedTimeEquals(pending.Sha256, sha))
            {
                TryDelete(temp);
                return new SaveResult(null, "hash_mismatch");
            }

            FileEntry entry;
            lock (_gate)
            {
                var name = ReserveNameLocked(pending.Name);
                var finalPath = Path.Combine(folder, name);
                File.Move(temp, finalPath);
                entry = new FileEntry(
                    pending.TransferId.ToString("d"),
                    name,
                    written,
                    sha,
                    DateTimeOffset.UtcNow,
                    "upload");
                _catalog[entry.TransferId] = entry;
            }

            Persist();
            _log.LogInformation("Saved {Name} ({Size} bytes) from peer {PeerId}", entry.Name, entry.Size, pending.PeerId);
            return new SaveResult(entry, null);
        }
        catch (OperationCanceledException)
        {
            TryDelete(temp);
            throw;
        }
        catch (IOException ex)
        {
            TryDelete(temp);
            _log.LogError(ex, "Could not save an upload");
            return new SaveResult(null, "io_error");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or NotSupportedException)
        {
            TryDelete(temp);
            _log.LogError(ex, "Could not save an upload");
            return new SaveResult(null, "io_error");
        }
    }

    public IReadOnlyList<FileEntry> List()
    {
        lock (_gate)
        {
            RefreshFromDiskLocked();
            return _catalog.Values
                .OrderByDescending(entry => entry.CreatedAt)
                .ToArray();
        }
    }

    public FileEntry? Get(string transferId)
    {
        lock (_gate)
        {
            RefreshFromDiskLocked();
            return _catalog.GetValueOrDefault(transferId);
        }
    }

    public string? PathFor(FileEntry entry)
    {
        string folder;
        lock (_gate)
        {
            folder = _folder;
        }

        var path = Path.Combine(folder, entry.Name);
        return File.Exists(path) ? path : null;
    }

    public bool Delete(string transferId)
    {
        string? path = null;

        lock (_gate)
        {
            if (!_catalog.TryGetValue(transferId, out var entry))
            {
                return false;
            }

            path = Path.Combine(_folder, entry.Name);
            _catalog.Remove(transferId);
        }

        if (path is not null)
        {
            TryDelete(path);
        }

        Persist();
        return true;
    }

    /// <summary>Strips folders, invalid characters, reserved names and long names.</summary>
    public static string SanitizeName(string raw)
    {
        var name = Path.GetFileName((raw ?? string.Empty).Trim());
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..")
        {
            return "file";
        }

        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '_');
        }

        name = name.Trim(' ', '.');
        if (name.Length == 0)
        {
            return "file";
        }

        var reserved = new[]
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };
        var stem = Path.GetFileNameWithoutExtension(name);
        if (reserved.Contains(stem, StringComparer.OrdinalIgnoreCase))
        {
            name = "_" + name;
        }

        if (name.Length > 120)
        {
            var extension = Path.GetExtension(name);
            if (extension.Length > 20)
            {
                extension = string.Empty;
            }

            var keep = Math.Max(1, 120 - extension.Length);
            name = name[..keep] + extension;
        }

        return name;
    }

    private void PurgeExpiredLocked()
    {
        var cutoff = DateTimeOffset.UtcNow - OfferLifetime;
        foreach (var expired in _pending.Where(pair => pair.Value.CreatedAt < cutoff).Select(pair => pair.Key).ToArray())
        {
            _pending.Remove(expired);
        }
    }

    private static string EnsureFolder(string folder)
    {
        var full = Path.GetFullPath(folder);
        Directory.CreateDirectory(full);
        return full;
    }

    private static bool IsHexSha256(string value) =>
        value.Length == 64 && value.All(c => char.IsAsciiHexDigit(c) && !char.IsUpper(c));

    private static bool FixedTimeEquals(string expected, string actual) =>
        CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(expected),
            System.Text.Encoding.ASCII.GetBytes(actual));

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // The temp file stays and can be cleaned later.
        }
    }

    private string ReserveNameLocked(string name)
    {
        var candidate = name;
        var counter = 1;
        while (File.Exists(Path.Combine(_folder, candidate)) ||
               _catalog.Values.Any(entry => string.Equals(entry.Name, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            counter++;
            var stem = Path.GetFileNameWithoutExtension(name);
            var extension = Path.GetExtension(name);
            candidate = $"{stem} ({counter}){extension}";
        }

        return candidate;
    }

    private void LoadCatalog()
    {
        string folder;
        lock (_gate)
        {
            folder = _folder;
        }

        var indexPath = Path.Combine(folder, IndexFileName);
        if (File.Exists(indexPath))
        {
            try
            {
                var entries = JsonSerializer.Deserialize<FileEntry[]>(File.ReadAllText(indexPath), IndexOptions);
                if (entries is not null)
                {
                    lock (_gate)
                    {
                        foreach (var entry in entries)
                        {
                            if (File.Exists(Path.Combine(folder, entry.Name)))
                            {
                                _catalog[entry.TransferId] = entry;
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                _log.LogWarning("Could not read the file index: {Message}", ex.Message);
            }
        }

        lock (_gate)
        {
            RefreshFromDiskLocked();
        }

        Persist();
    }

    private void RefreshFromDiskLocked()
    {
        var knownNames = new HashSet<string>(
            _catalog.Values.Select(entry => entry.Name),
            StringComparer.OrdinalIgnoreCase);

        foreach (var file in Directory.EnumerateFiles(_folder))
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith('.') || knownNames.Contains(name))
            {
                continue;
            }

            var info = new FileInfo(file);
            var sha = string.Empty;
            if (info.Length <= 1024L * 1024 * 1024)
            {
                try
                {
                    using var stream = File.OpenRead(file);
                    sha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                }
                catch (IOException)
                {
                    sha = string.Empty;
                }
            }

            var entry = new FileEntry(
                Guid.NewGuid().ToString("d"),
                name,
                info.Length,
                sha,
                info.CreationTimeUtc,
                "download");

            _catalog[entry.TransferId] = entry;
            knownNames.Add(name);
        }

        foreach (var missing in _catalog.Where(pair => !File.Exists(Path.Combine(_folder, pair.Value.Name))).ToArray())
        {
            _catalog.Remove(missing.Key);
        }
    }

    private void Persist()
    {
        string folder;
        FileEntry[] entries;
        lock (_gate)
        {
            folder = _folder;
            entries = _catalog.Values.ToArray();
        }

        try
        {
            var indexPath = Path.Combine(folder, IndexFileName);
            var temp = indexPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entries, IndexOptions));
            File.Move(temp, indexPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Could not write the file index: {Message}", ex.Message);
        }
    }
}
