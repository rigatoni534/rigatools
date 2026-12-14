using System.Globalization;

namespace Rigatools.Core.Server;

/// <summary>
/// The text inside the pairing QR code that the desktop shows:
/// <c>rigatools://connect?host=100.64.0.1&amp;port=6767&amp;token=...</c>.
/// The host is left out when the server is not running or listens on loopback only,
/// because a phone cannot reach loopback.
/// </summary>
public static class PairingPayload
{
    public const string Scheme = "rigatools://connect";
    public const int DefaultPort = 6767;

    public static string Build(string? host, int port, string token)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(host))
        {
            parts.Add($"host={Uri.EscapeDataString(host.Trim())}");
        }

        parts.Add($"port={port.ToString(CultureInfo.InvariantCulture)}");
        parts.Add($"token={Uri.EscapeDataString(token)}");
        return $"{Scheme}?{string.Join("&", parts)}";
    }
}
