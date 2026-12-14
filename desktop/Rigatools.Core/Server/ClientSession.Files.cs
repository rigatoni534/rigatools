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
        if (!_peer!.Capabilities.Contains("file", StringComparer.OrdinalIgnoreCase))
        {
            await SendErrorAsync(ErrorCodes.NotAllowed, "This client did not announce the file capability.", envelope.Id, cancellationToken).ConfigureAwait(false);
            return;
        }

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

        if (!envelope.Payload.TryGetProperty("mime", out var mimeElement) ||
            mimeElement.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(mimeElement.GetString()))
        {
            await SendErrorAsync(ErrorCodes.InvalidField, "file.offer needs a mime string.", envelope.Id, cancellationToken).ConfigureAwait(false);
            return;
        }

        string? sha256 = null;
        if (envelope.Payload.TryGetProperty("sha256", out var shaElement) && shaElement.ValueKind == JsonValueKind.String)
        {
            sha256 = shaElement.GetString();
        }

        if (_server.Files.PendingCountForPeer(_peer.PeerId) >= 2)
        {
            await SendFileRejectAsync(transferId, "busy", envelope.Id, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!_server.Files.TryCreateOffer(
                transferId,
                nameElement.GetString()!,
                size,
                sha256,
                mimeElement.GetString()!,
                _peer.PeerId,
                envelope.Id,
                out var code,
                out var message))
        {
            if (code == ErrorCodes.LimitExceeded)
            {
                await SendFileRejectAsync(transferId, "too_large", envelope.Id, cancellationToken).ConfigureAwait(false);
                return;
            }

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

    private Task SendFileRejectAsync(Guid transferId, string reason, Guid? replyTo, CancellationToken cancellationToken) =>
        SendAsync(MessageTypes.FileReject, writer =>
        {
            writer.WriteString("transferId", transferId.ToString("d"));
            writer.WriteString("reason", reason);
        }, replyTo, cancellationToken);
}
