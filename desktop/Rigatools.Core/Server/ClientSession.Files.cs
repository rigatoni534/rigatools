using System.Text.Json;
using Microsoft.Extensions.Logging;
using Rigatools.Core.Protocol;

namespace Rigatools.Core.Server;

internal sealed partial class ClientSession
{
    /// <summary>
    /// file.offer: reserve the transfer id and tell the client where to PUT the bytes.
    /// The bytes never travel over the WebSocket in version 1.
    /// </summary>
    private async Task HandleFileOfferAsync(Envelope envelope, CancellationToken cancellationToken)
    {
        if (!envelope.Payload.TryGetProperty("transferId", out var idElement) ||
            idElement.ValueKind != JsonValueKind.String ||
            !Guid.TryParse(idElement.GetString(), out var transferId))
        {
            await SendErrorAsync(ErrorCodes.InvalidField, "file.offer needs a transferId UUID.", envelope.Id, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!envelope.Payload.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String)
        {
            await SendErrorAsync(ErrorCodes.InvalidField, "file.offer needs a name.", envelope.Id, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!envelope.Payload.TryGetProperty("size", out var sizeElement) ||
            sizeElement.ValueKind != JsonValueKind.Number ||
            !sizeElement.TryGetInt64(out var size))
        {
            await SendErrorAsync(ErrorCodes.InvalidField, "file.offer needs a size in bytes.", envelope.Id, cancellationToken).ConfigureAwait(false);
            return;
        }

        string? sha256 = null;
        if (envelope.Payload.TryGetProperty("sha256", out var shaElement) && shaElement.ValueKind == JsonValueKind.String)
        {
            sha256 = shaElement.GetString();
        }

        var mime = envelope.Payload.TryGetProperty("mime", out var mimeElement) && mimeElement.ValueKind == JsonValueKind.String
            ? mimeElement.GetString()!
            : "application/octet-stream";

        if (!_server.Files.TryCreateOffer(
                transferId,
                nameElement.GetString()!,
                size,
                sha256,
                mime,
                _peer!.PeerId,
                out var code,
                out var message))
        {
            await SendErrorAsync(code!, message!, envelope.Id, cancellationToken).ConfigureAwait(false);
            return;
        }

        await SendAsync(MessageTypes.FileAccept, writer =>
        {
            writer.WriteString("transferId", transferId.ToString("d"));
            writer.WriteString("uploadUrl", $"/files/{transferId:d}");
            writer.WriteNumber("resumeFrom", 0);
        }, envelope.Id, cancellationToken).ConfigureAwait(false);

        _log.LogInformation("Client {Name} offered a file of {Size} bytes", _peer.Name, size);
    }
}
