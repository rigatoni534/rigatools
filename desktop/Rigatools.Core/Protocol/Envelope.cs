using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Rigatools.Core.Protocol;

public sealed record ProtocolError(string Code, string Message);

/// <summary>
/// One protocol message. This class owns the parsed JSON document, so dispose it after use.
/// </summary>
public sealed class Envelope : IDisposable
{
    private static readonly string[] EnvelopeFields =
        ["v", "type", "id", "ts", "replyTo", "payload"];

    private readonly JsonDocument _document;

    private Envelope(JsonDocument document, string type, Guid id, Guid? replyTo)
    {
        _document = document;
        Type = type;
        Id = id;
        ReplyTo = replyTo;
        Payload = document.RootElement.GetProperty("payload");
    }

    public string Type { get; }
    public Guid Id { get; }
    public Guid? ReplyTo { get; }
    public JsonElement Payload { get; }

    public void Dispose() => _document.Dispose();

    /// <summary>Builds one v1 envelope as compact JSON.</summary>
    public static string Create(string type, Action<Utf8JsonWriter>? payload = null, Guid? replyTo = null)
    {
        using var stream = new MemoryStream(256);
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", ProtocolConstants.Version);
            writer.WriteString("type", type);
            writer.WriteString("id", Guid.NewGuid().ToString("d"));
            writer.WriteString("ts", ProtocolConstants.Timestamp(DateTimeOffset.UtcNow));
            if (replyTo is { } reply)
            {
                writer.WriteString("replyTo", reply.ToString("d"));
            }

            writer.WritePropertyName("payload");
            writer.WriteStartObject();
            payload?.Invoke(writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Parses and checks the envelope fields. Payload fields belong to the type handler.</summary>
    public static bool TryParse(string json, out Envelope? envelope, out ProtocolError? error)
    {
        envelope = null;
        error = null;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            error = new ProtocolError(ErrorCodes.BadMessage, "The message is not valid JSON.");
            return false;
        }

        var failure = Validate(document.RootElement, out var type, out var id, out var replyTo);
        if (failure is not null)
        {
            document.Dispose();
            error = failure;
            return false;
        }

        envelope = new Envelope(document, type!, id, replyTo);
        return true;
    }

    private static ProtocolError? Validate(JsonElement root, out string? type, out Guid id, out Guid? replyTo)
    {
        type = null;
        id = Guid.Empty;
        replyTo = null;

        if (root.ValueKind != JsonValueKind.Object)
        {
            return new ProtocolError(ErrorCodes.BadMessage, "The envelope must be a JSON object.");
        }

        foreach (var property in root.EnumerateObject())
        {
            if (!EnvelopeFields.Contains(property.Name, StringComparer.Ordinal))
            {
                return new ProtocolError(ErrorCodes.BadMessage, $"Unknown envelope field '{property.Name}'.");
            }
        }

        if (!root.TryGetProperty("v", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var versionNumber))
        {
            return new ProtocolError(ErrorCodes.BadMessage, "Field 'v' must be an integer.");
        }

        if (versionNumber != ProtocolConstants.Version)
        {
            return new ProtocolError(
                ErrorCodes.UnsupportedVersion,
                $"Protocol version {versionNumber} is not supported. This server speaks version {ProtocolConstants.Version}.");
        }

        if (!root.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(typeElement.GetString()))
        {
            return new ProtocolError(ErrorCodes.BadMessage, "Field 'type' must be a non-empty string.");
        }

        type = typeElement.GetString();

        if (!root.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.String || !Guid.TryParse(idElement.GetString(), out id))
        {
            return new ProtocolError(ErrorCodes.BadMessage, "Field 'id' must be a UUID.");
        }

        if (!root.TryGetProperty("ts", out var tsElement) || tsElement.ValueKind != JsonValueKind.String ||
            !DateTimeOffset.TryParse(tsElement.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _))
        {
            return new ProtocolError(ErrorCodes.BadMessage, "Field 'ts' must be an ISO-8601 timestamp.");
        }

        if (root.TryGetProperty("replyTo", out var replyElement) && replyElement.ValueKind != JsonValueKind.Null)
        {
            if (replyElement.ValueKind != JsonValueKind.String || !Guid.TryParse(replyElement.GetString(), out var replyGuid))
            {
                return new ProtocolError(ErrorCodes.BadMessage, "Field 'replyTo' must be a UUID.");
            }

            replyTo = replyGuid;
        }

        if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
        {
            return new ProtocolError(ErrorCodes.BadMessage, "Field 'payload' must be an object.");
        }

        return null;
    }
}
