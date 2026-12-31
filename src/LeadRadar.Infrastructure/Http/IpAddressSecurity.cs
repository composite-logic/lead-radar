using System;
using System.Net;
using System.Net.Sockets;

namespace LeadRadar.Infrastructure.Http;

/// <summary>
/// Validates resolved IP addresses to prevent Server-Side Request Forgery (SSRF) against loopback, RFC1918, IMDS, NAT64, 6to4, and IPv6 local networks.
/// </summary>
public static class IpAddressSecurity
{
    /// <summary>
    /// Returns <see langword="true"/> only if <paramref name="address"/> is a globally routable public unicast IP address.
    /// </summary>
    public static bool IsPublicRoutable(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> bytes = stackalloc byte[4];
            if (!address.TryWriteBytes(bytes, out _))
            {
                return false;
            }

            var b0 = bytes[0];
            var b1 = bytes[1];
            var b2 = bytes[2];

            if (b0 == 0 || b0 == 10 || b0 == 127 || b0 >= 224)
            {
                return false;
            }

            // 100.64.0.0/10 (Carrier-Grade NAT RFC6598)
            if (b0 == 100 && (b1 & 0xC0) == 64)
            {
                return false;
            }

            // 169.254.0.0/16 (link-local + AWS/GCP/Azure IMDS 169.254.169.254)
            if (b0 == 169 && b1 == 254)
            {
                return false;
            }

            // 172.16.0.0/12 (RFC1918)
            if (b0 == 172 && b1 is >= 16 and <= 31)
            {
                return false;
            }

            // 192.0.0.0/24, 192.0.2.0/24 (TEST-NET-1), 192.88.99.0/24 (6to4 Relay Anycast), 192.168.0.0/16 (RFC1918)
            if (b0 == 192 && ((b1 == 0 && (b2 == 0 || b2 == 2)) || (b1 == 88 && b2 == 99) || b1 == 168))
            {
                return false;
            }

            // 198.18.0.0/15 (benchmarking), 198.51.100.0/24 (TEST-NET-2)
            if (b0 == 198 && (b1 is 18 or 19 || (b1 == 51 && b2 == 100)))
            {
                return false;
            }

            // 203.0.113.0/24 (TEST-NET-3)
            if (b0 == 203 && b1 == 0 && b2 == 113)
            {
                return false;
            }

            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            Span<byte> bytes = stackalloc byte[16];
            if (!address.TryWriteBytes(bytes, out _))
            {
                return false;
            }

            // Strict Global Unicast allowlist: 2000::/3 only!
            // Automatically rejects ::/96, ::1, ::ffff:0:0:0/96, 64:ff9b::/96 (NAT64), 64:ff9b:1::/48,
            // 100::/64, fc00::/7 (ULA), fe80::/10 (link-local), ff00::/8 (multicast).
            if ((bytes[0] & 0xE0) != 0x20)
            {
                return false;
            }

            // Reject reserved / tunneling / documentation prefixes inside 2000::/3:
            if (bytes[0] == 0x20 && bytes[1] == 0x01)
            {
                // 2001:0000::/32 (Teredo)
                if (bytes[2] == 0x00 && bytes[3] == 0x00)
                {
                    return false;
                }

                // 2001:0002::/48 (Benchmarking)
                if (bytes[2] == 0x00 && bytes[3] == 0x02 && bytes[4] == 0x00 && bytes[5] == 0x00)
                {
                    return false;
                }

                // 2001:0010::/28 (ORCHID) and 2001:0020::/28 (ORCHIDv2)
                if (bytes[2] == 0x00 && ((bytes[3] & 0xF0) == 0x10 || (bytes[3] & 0xF0) == 0x20))
                {
                    return false;
                }

                // 2001:0db8::/32 (Documentation)
                if (bytes[2] == 0x0D && bytes[3] == 0xB8)
                {
                    return false;
                }
            }

            // 2002::/16 (6to4 — can embed private IPv4 such as 2002:a9fe:a9fe::)
            if (bytes[0] == 0x20 && bytes[1] == 0x02)
            {
                return false;
            }

            // 3fff::/20 (Documentation RFC 9637)
            if (bytes[0] == 0x3F && bytes[1] == 0xFF && (bytes[2] & 0xF0) == 0x00)
            {
                return false;
            }

            return true;
        }

        return false;
    }
}
