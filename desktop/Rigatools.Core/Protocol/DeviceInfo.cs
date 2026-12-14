using System.Text.Json;

namespace Rigatools.Core.Protocol;

/// <summary>The device object from shared/protocol.md section 3.4.</summary>
internal sealed record DeviceInfo(string Kind, string Name, string AppVersion, string[] Capabilities)
{
    private static readonly IReadOnlySet<string> Kinds =
        new HashSet<string>(StringComparer.Ordinal) { "desktop", "android", "cli" };

    private static readonly IReadOnlySet<string> AllowedCapabilities =
        new HashSet<string>(StringComparer.Ordinal) { "message", "file", "voice", "screen.share", "screen.view", "input" };

    public static bool TryRead(JsonElement payload, out DeviceInfo? device)
    {
        device = null;
        if (!payload.TryGetProperty("device", out var element) || element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!element.TryGetProperty("kind", out var kindElement) || kindElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var kind = kindElement.GetString()!;
        if (!Kinds.Contains(kind))
        {
            return false;
        }

        if (!element.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var name = nameElement.GetString()!.Trim();
        if (name.Length is < 1 or > 64)
        {
            return false;
        }

        if (!element.TryGetProperty("appVersion", out var versionElement) || versionElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var appVersion = versionElement.GetString()!;
        if (appVersion.Length is < 1 or > 32)
        {
            return false;
        }

        if (!element.TryGetProperty("capabilities", out var capsElement) || capsElement.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var capabilities = new List<string>();
        foreach (var capability in capsElement.EnumerateArray())
        {
            if (capability.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var value = capability.GetString()!;
            if (!AllowedCapabilities.Contains(value) || capabilities.Contains(value, StringComparer.Ordinal))
            {
                return false;
            }

            capabilities.Add(value);
        }

        device = new DeviceInfo(kind, name, appVersion, capabilities.ToArray());
        return true;
    }

    public void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("kind", Kind);
        writer.WriteString("name", Name);
        writer.WriteString("appVersion", AppVersion);
        writer.WritePropertyName("capabilities");
        writer.WriteStartArray();
        foreach (var capability in Capabilities)
        {
            writer.WriteStringValue(capability);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}
