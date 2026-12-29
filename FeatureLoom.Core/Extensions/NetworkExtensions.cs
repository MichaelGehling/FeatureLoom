using FeatureLoom.Synchronization;
using System.Net;
using System.Threading.Tasks;

namespace FeatureLoom.Extensions
{
    /// <summary>
    /// Extension methods for network related types and conversions.
    /// </summary>
    public static class NetworkExtensions
    {
        /// <summary>
        /// Converts a string to an <see cref="IPAddress"/>. IP literals (IPv4 or IPv6) are parsed directly;
        /// other strings (host names) are resolved via DNS if <paramref name="useDns"/> is true.
        /// </summary>
        /// <param name="str">An IP literal (e.g. "127.0.0.1", "::1") or a host name (e.g. "localhost").</param>
        /// <param name="useDns">If true, strings that are no IP literal are resolved via DNS; otherwise null is returned for them.</param>
        /// <returns>
        /// The parsed address, the first address returned by DNS for a host name, or null if <paramref name="str"/> is no IP literal and <paramref name="useDns"/> is false.
        /// </returns>
        /// <remarks>
        /// For host names with multiple addresses (e.g. IPv4 and IPv6 for "localhost") the first entry of the DNS result is returned;
        /// the order depends on the operating system.
        /// </remarks>
        /// <exception cref="System.ArgumentNullException"><paramref name="str"/> is null and <paramref name="useDns"/> is true.</exception>
        /// <exception cref="System.Net.Sockets.SocketException">DNS resolution of the host name failed.</exception>
        /// <exception cref="System.IndexOutOfRangeException">DNS returned no address for the host name.</exception>
        public async static Task<IPAddress> ResolveToIpAddressAsync(this string str, bool useDns = true)
        {
            // IP literals are returned directly, because a DNS lookup may perform a reverse lookup and return a different address.
            if (IPAddress.TryParse(str, out IPAddress ipAddress)) return ipAddress;
            if (useDns)
            {
                var hostEntry = await Dns.GetHostEntryAsync(str).ConfiguredAwait();
                ipAddress = hostEntry.AddressList[0];
            }
            return ipAddress;
        }
    }
}