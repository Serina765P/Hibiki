using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace LanSpeaker.Net;

/// <summary>IPv4 helpers for discovery broadcasts and manual target validation.</summary>
public static class NetworkAddressing
{
    /// <summary>
    /// Computes the directed broadcast address of an IPv4 interface from its
    /// address and subnet mask. Returns null for non-IPv4 input and /32 masks.
    /// Example: 192.168.1.50 / 255.255.255.0 -> 192.168.1.255.
    /// </summary>
    public static IPAddress? ComputeDirectedBroadcast(IPAddress address, IPAddress subnetMask)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(subnetMask);

        if (address.AddressFamily != AddressFamily.InterNetwork || subnetMask.AddressFamily != AddressFamily.InterNetwork)
        {
            return null;
        }

        byte[] ip = address.GetAddressBytes();
        byte[] mask = subnetMask.GetAddressBytes();
        var result = new byte[4];
        bool allOnes = true;
        for (int i = 0; i < 4; i++)
        {
            if (mask[i] != 0xFF)
            {
                allOnes = false;
            }

            result[i] = (byte)(ip[i] | (byte)~mask[i]);
        }

        if (allOnes)
        {
            // /32 interface: there is no directed broadcast address.
            return null;
        }

        return new IPAddress(result);
    }

    /// <summary>
    /// Returns the limited broadcast address plus the directed broadcast address of
    /// every active, non-loopback IPv4 interface. Used for multi-NIC compatibility.
    /// </summary>
    public static IReadOnlyList<IPAddress> GetBroadcastTargets()
    {
        var targets = new List<IPAddress> { IPAddress.Broadcast };
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                IPInterfaceProperties properties;
                try
                {
                    properties = nic.GetIPProperties();
                }
                catch (NetworkInformationException)
                {
                    continue;
                }

                foreach (UnicastIPAddressInformation unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask is null)
                    {
                        continue;
                    }

                    IPAddress? directed = ComputeDirectedBroadcast(unicast.Address, unicast.IPv4Mask);
                    if (directed is not null && !targets.Contains(directed))
                    {
                        targets.Add(directed);
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Fall back to limited broadcast; manual IP connections still work.
        }
        catch (PlatformNotSupportedException)
        {
            // Fall back to limited broadcast; manual IP connections still work.
        }

        return targets;
    }

    /// <summary>
    /// Strict dotted-quad IPv4 parser: exactly four decimal octets 0..255. Unlike
    /// <see cref="IPAddress.TryParse(string, out IPAddress)"/>, shorthand forms such
    /// as "192.168.1" are rejected so manual input cannot silently connect to a
    /// different host.
    /// </summary>
    public static bool TryParseIpv4(string? text, out IPAddress? address)
    {
        address = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string trimmed = text.Trim();
        string[] parts = trimmed.Split('.');
        if (parts.Length != 4)
        {
            return false;
        }

        var bytes = new byte[4];
        for (int i = 0; i < 4; i++)
        {
            string part = parts[i];
            if (part.Length is < 1 or > 3)
            {
                return false;
            }

            foreach (char c in part)
            {
                if (c < '0' || c > '9')
                {
                    return false;
                }
            }

            if (!byte.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out bytes[i]))
            {
                return false;
            }
        }

        address = new IPAddress(bytes);
        return true;
    }

    /// <summary>True for a unicast IPv4 address that can be used as a connection target.</summary>
    public static bool IsUsableUnicastTarget(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.Broadcast) || address.Equals(IPAddress.None))
        {
            return false;
        }

        byte[] bytes = address.GetAddressBytes();
        // Reject multicast 224.0.0.0/4.
        if (bytes[0] >= 224 && bytes[0] <= 239)
        {
            return false;
        }

        return true;
    }

    private static bool LooksLikeNumericAddress(string text)
    {
        bool hasDigit = false;
        foreach (char c in text)
        {
            if (c >= '0' && c <= '9')
            {
                hasDigit = true;
            }
            else if (c != '.')
            {
                return false;
            }
        }

        return hasDigit;
    }

    /// <summary>
    /// Resolves manual user input (IPv4 literal or hostname) to a single IPv4
    /// address. Never throws; returns a user-readable error on failure.
    /// </summary>
    public static async Task<(IPAddress? Address, string? Error)> ResolveTargetAsync(string? input, CancellationToken cancellationToken)
    {
        string trimmed = (input ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return (null, "Enter a receiver IP address (for example 192.168.1.50).");
        }

        if (TryParseIpv4(trimmed, out IPAddress? literal) && literal is not null)
        {
            if (!IsUsableUnicastTarget(literal))
            {
                return (null, "That IPv4 address cannot be used as a receiver target.");
            }

            return (literal, null);
        }

        if (IPAddress.TryParse(trimmed, out IPAddress? parsedAddress))
        {
            if (parsedAddress.AddressFamily != AddressFamily.InterNetwork)
            {
                return (null, "Only IPv4 addresses are supported for manual connections.");
            }

            // Accepted by the legacy parser but not four dotted octets (e.g. "192.168.1").
            return (null, "Enter a full IPv4 address with four octets, for example 192.168.1.50.");
        }

        if (LooksLikeNumericAddress(trimmed))
        {
            return (null, "Enter a valid IPv4 address such as 192.168.1.50, or a hostname.");
        }

        // Reject obvious invalid input before touching DNS.
        if (trimmed.Any(char.IsWhiteSpace) || trimmed.Contains('/') || trimmed.Contains(':'))
        {
            return (null, "Enter an IPv4 address such as 192.168.1.50 or a valid hostname.");
        }

        try
        {
            IPAddress[] resolved = await Dns.GetHostAddressesAsync(trimmed, cancellationToken).ConfigureAwait(false);
            foreach (IPAddress candidate in resolved)
            {
                if (candidate.AddressFamily == AddressFamily.InterNetwork && IsUsableUnicastTarget(candidate))
                {
                    return (candidate, null);
                }
            }

            return (null, $"No IPv4 address was found for host '{trimmed}'.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SocketException)
        {
            return (null, $"Could not resolve host '{trimmed}'. Check the name or enter its IPv4 address.");
        }
        catch (ArgumentException)
        {
            return (null, "Enter an IPv4 address such as 192.168.1.50 or a valid hostname.");
        }
    }
}
