using System.Text.Json;

namespace Rigatools.Core.Server;

/// <summary>Optional JSON settings file. Command line flags win over the file.</summary>
public sealed class ServerConfig
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public int? Port { get; init; }
    public string? BindAddress { get; init; }
    public bool? ForceBind { get; init; }

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Rigatools", "server.json");

    public static ServerConfig Load(string? path = null)
    {
        var file = path ?? DefaultPath;
        if (!File.Exists(file))
        {
            return new ServerConfig();
        }

        try
        {
            return JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(file), JsonOptions) ?? new ServerConfig();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Config file '{file}' is not valid JSON: {ex.Message}", ex);
        }
    }
}
