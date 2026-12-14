using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Rigatools.Core.Server;

public enum BindKind
{
    Loopback,
    Tailscale,
    Forced,
}

public sealed record BindDecision(IPAddress Address, int Port, BindKind Kind, string? InterfaceName, string? Warning);

/// <summary>Thrown when the server must not start on the requested address.</summary>
public sealed class BindRejectedException : Exception
{
    public BindRejectedException(string message) : base(message)
    {
    }
}

/// <summary>
/// Protocol rule: listen on loopback or the Tailscale interface. Nothing else,
/// unless the user explicitly forces it.
/// </summary>
public static class BindAddressPolicy
{
    public static BindDecision Resolve(ServerOptions options)
    {
        if (options.Port is < 0 or > 65535)
        {
            throw new BindRejectedException($"Port {options.Port} is not valid. Use 1 to 65535, or 0 for any free port.");
        }

        if (!string.IsNullOrWhiteSpace(options.BindAddress))
        {
            if (!IPAddress.TryParse(options.BindAddress.Trim(), out var address))
            {
                throw new BindRejectedException($"'{options.BindAddress}' is not an IP address.");
            }

            var kind = Classify(address, options.ForceBind);
            var warning = kind == BindKind.Forced
                ? $"Forced bind to {address}. PLAIN TEXT: this address is not loopback and not Tailscale. Anyone who can reach it can connect; the token is the only protection."
                : null;
            return new BindDecision(address, options.Port, kind, null, warning);
        }

        var tailscale = FindTailscale();
        if (tailscale is { } found)
        {
            return new BindDecision(found.Address, options.Port, BindKind.Tailscale, found.Name, null);
        }

        return new BindDecision(
            IPAddress.Loopback,
            options.Port,
            BindKind.Loopback,
            null,
            "Tailscale was not found. Listening on loopback only.");
    }

    public static bool IsTailscale(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] == 100 && bytes[1] is >= 64 and <= 127;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            ReadOnlySpan<byte> prefix = [0xfd, 0x7a, 0x11, 0x5c, 0xa1, 0xe0];
            return address.GetAddressBytes().AsSpan().StartsWith(prefix);
        }

        return false;
    }

    private static BindKind Classify(IPAddress address, bool force)
    {
        if (IPAddress.IsLoopback(address))
        {
            return BindKind.Loopback;
        }

        if (IsTailscale(address))
        {
            return BindKind.Tailscale;
        }

        if (force)
        {
            return BindKind.Forced;
        }

        throw new BindRejectedException(
            $"Refusing to bind {address}. Rigatools listens on loopback or the Tailscale interface (100.64.0.0/10) only. Set ForceBind or pass --force-bind to override.");
    }

    private static (IPAddress Address, string Name)? FindTailscale()
    {
        var candidates = new List<(IPAddress Address, string Name)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily == AddressFamily.InterNetwork && IsTailscale(unicast.Address))
                {
                    candidates.Add((unicast.Address, nic.Name));
                }
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        foreach (var candidate in candidates)
        {
            if (candidate.Name.Contains("tailscale", StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return candidates[0];
    }
}
