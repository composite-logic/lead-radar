using System;
using System.Net;
using System.Net.Sockets;

namespace LeadRadar.Infrastructure.Http;

/// <summary>
/// Validates resolved IP addresses to prevent Server-Side Request Forgery (SSRF) against loopback, RFC1918, IMDS, and IPv6 local networks.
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

            // 0.0.0.0/8 (this network)
            if (b0 == 0)
            {
                return false;
            }

            // 10.0.0.0/8 (RFC1918)
            if (b0 == 10)
            {
                return false;
            }

            // 100.64.0.0/10 (Carrier-Grade NAT RFC6598)
            if (b0 == 100 && (b1 & 0xC0) == 64)
            {
                return false;
            }

            // 127.0.0.0/8 (loopback)
            if (b0 == 127)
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

            // 192.0.0.0/24, 192.0.2.0/24 (TEST-NET-1), 192.168.0.0/16 (RFC1918)
            if (b0 == 192 && ((b1 == 0 && (b2 == 0 || b2 == 2)) || b1 == 168))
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

            // 224.0.0.0/4 (multicast) and 240.0.0.0/4 (reserved/broadcast)
            if (b0 >= 224)
            {
                return false;
            }

            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IPv6Loopback.Equals(address) ||
                IPAddress.IPv6None.Equals(address) ||
                IPAddress.IPv6Any.Equals(address) ||
                address.IsIPv6LinkLocal ||
                address.IsIPv6SiteLocal ||
                address.IsIPv6Multicast ||
                address.IsIPv6Teredo)
            {
                return false;
            }

            Span<byte> bytes = stackalloc byte[16];
            if (!address.TryWriteBytes(bytes, out _))
            {
                return false;
            }

            // fc00::/7 (Unique Local Addresses)
            if ((bytes[0] & 0xFE) == 0xFC)
            {
                return false;
            }

            // fe80::/10 (Link-Local)
            if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80)
            {
                return false;
            }

            // ff00::/8 (Multicast)
            if (bytes[0] == 0xFF)
            {
                return false;
            }

            // 2001:db8::/32 (Documentation)
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0D && bytes[3] == 0xB8)
            {
                return false;
            }

            // 100::/64 (Discard-Only RFC6666)
            if (bytes[0] == 0x01 && bytes[1] == 0x00 && bytes[2] == 0x00 && bytes[3] == 0x00 &&
                bytes[4] == 0x00 && bytes[5] == 0x00 && bytes[6] == 0x00 && bytes[7] == 0x00)
            {
                return false;
            }

            return true;
        }

        return false;
    }
}
