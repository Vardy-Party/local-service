using System.Net;
using System.Text;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// One WireGuard file. The private key stays in <see cref="Raw"/>
/// and is never part of <see cref="Describe"/>.
/// </summary>
public sealed record WireGuardProfile(
    string Raw,
    string DeviceName,
    string ServerLabel,
    string Dns,
    string ServerKey = "")
{
    public string Describe() => $"{DeviceName} {ServerLabel}";

    /// <summary>
    /// True when <see cref="ServerLabel"/> is a known Mullvad relay host, so
    /// egress self-test may use that provider's exit-assert endpoint. Any
    /// other WireGuard Endpoint uses the generic probe.
    /// </summary>
    public bool UsesProviderExitAssert =>
        IsMullvadRelayEndpoint(ServerLabel);

    /// <summary>Endpoint host looks like a Mullvad WireGuard relay.</summary>
    public static bool IsMullvadRelayEndpoint(string? endpointHostPort)
    {
        if (string.IsNullOrWhiteSpace(endpointHostPort))
        {
            return false;
        }

        var host = endpointHostPort;
        var colon = host.LastIndexOf(':');
        if (colon > 0)
        {
            host = host[..colon];
        }

        if (host.StartsWith('[') && host.EndsWith(']'))
        {
            host = host[1..^1];
        }

        host = host.Trim().TrimEnd('.');
        return host.Equals("mullvad.net", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".mullvad.net", StringComparison.OrdinalIgnoreCase);
    }
}

public static class WireGuardProfileParser
{
    public const int MaxBytes = 16 * 1024;

    public static bool TryParse(string? text, out WireGuardProfile? profile, out string? error)
    {
        profile = null;
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "WireGuard profile is empty";
            return false;
        }

        if (Encoding.UTF8.GetByteCount(text) > MaxBytes)
        {
            error = "WireGuard profile is too large";
            return false;
        }

        string? section = null;
        string? privateKey = null;
        string? address = null;
        string? dns = null;
        string? publicKey = null;
        string? endpoint = null;
        string? device = null;
        var peers = 0;

        foreach (var rawLine in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("# Device:", StringComparison.OrdinalIgnoreCase))
            {
                device = line["# Device:".Length..].Trim();
                continue;
            }

            if (line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim();
                if (section.Equals("Peer", StringComparison.OrdinalIgnoreCase))
                {
                    peers++;
                }

                continue;
            }

            var split = line.IndexOf('=');
            if (split <= 0 || section is null)
            {
                continue;
            }

            var key = line[..split].Trim();
            var value = line[(split + 1)..].Trim();
            if (section.Equals("Interface", StringComparison.OrdinalIgnoreCase))
            {
                if (key.Equals("PrivateKey", StringComparison.OrdinalIgnoreCase))
                {
                    privateKey = value;
                }
                else if (key.Equals("Address", StringComparison.OrdinalIgnoreCase))
                {
                    address = value;
                }
                else if (key.Equals("DNS", StringComparison.OrdinalIgnoreCase))
                {
                    dns = value;
                }
            }
            else if (section.Equals("Peer", StringComparison.OrdinalIgnoreCase))
            {
                if (key.Equals("PublicKey", StringComparison.OrdinalIgnoreCase))
                {
                    publicKey = value;
                }
                else if (key.Equals("Endpoint", StringComparison.OrdinalIgnoreCase))
                {
                    endpoint = value;
                }
            }
        }

        if (peers != 1)
        {
            error = peers == 0
                ? "WireGuard profile has no [Peer] section"
                : "WireGuard profile has " + peers + " [Peer] sections; need exactly one";
            return false;
        }

        if (!IsKey(privateKey))
        {
            error = string.IsNullOrWhiteSpace(privateKey)
                ? "WireGuard profile is missing Interface PrivateKey"
                : "WireGuard profile Interface PrivateKey is not a 32-byte key";
            return false;
        }

        if (string.IsNullOrWhiteSpace(address))
        {
            error = "WireGuard profile is missing Interface Address";
            return false;
        }

        if (string.IsNullOrWhiteSpace(dns))
        {
            error = "WireGuard profile is missing Interface DNS";
            return false;
        }

        if (!IsKey(publicKey))
        {
            error = string.IsNullOrWhiteSpace(publicKey)
                ? "WireGuard profile is missing Peer PublicKey"
                : "WireGuard profile Peer PublicKey is not a 32-byte key";
            return false;
        }

        if (!IsEndpoint(endpoint))
        {
            error = string.IsNullOrWhiteSpace(endpoint)
                ? "WireGuard profile is missing Peer Endpoint"
                : "WireGuard profile Peer Endpoint is not host:port";
            return false;
        }

        var name = string.IsNullOrWhiteSpace(device) ? "WireGuard" : device;
        profile = new WireGuardProfile(text, name!, endpoint!, dns!, publicKey!);
        return true;
    }

    private static bool IsKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            return Convert.FromBase64String(value).Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool IsEndpoint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var colon = value.LastIndexOf(':');
        if (colon <= 0 || colon == value.Length - 1)
        {
            return false;
        }

        var host = value[..colon];
        if (host.StartsWith('[') && host.EndsWith(']'))
        {
            host = host[1..^1];
        }

        return int.TryParse(value[(colon + 1)..], out var port)
            && port is > 0 and <= 65535
            && (IPAddress.TryParse(host, out _) || Uri.CheckHostName(host) == UriHostNameType.Dns);
    }
}
