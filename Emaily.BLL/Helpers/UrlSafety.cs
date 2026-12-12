using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
namespace Emaily.BLL.Helpers
{
    public static class UrlSafety
    {
        public static bool IsPrivateOrLocal(IPAddress ip)
        {
            if (IPAddress.IsLoopback(ip)) return true;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
                return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast
                       || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.IPv6Loopback)
                       || ip.GetAddressBytes()[0] is 0xFC or 0xFD;          // unique local fc00::/7
            var b = ip.GetAddressBytes();
            return b[0] == 10
                || b[0] == 127
                || b[0] == 0
                || (b[0] == 169 && b[1] == 254)  // link local, Azure metadata 169.254.169.254
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)                // CGNAT
                || b[0] >= 224;                                              // multicast / reserved
        }

        /// True when the host resolves only to public addresses.
        public static async Task<bool> IsPublicHostAsync(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return false;
            try
            {
                if (IPAddress.TryParse(host, out var literal)) return !IsPrivateOrLocal(literal);
                var addresses = await Dns.GetHostAddressesAsync(host);
                return addresses.Length > 0 && Array.TrueForAll(addresses, a => !IsPrivateOrLocal(a));
            }
            catch { return false; }
        }

        public static async Task<bool> IsPublicHttpsUrlAsync(string url)
            => Uri.TryCreate(url, UriKind.Absolute, out var u)
               && u.Scheme == Uri.UriSchemeHttps
               && await IsPublicHostAsync(u.Host);
    }
}