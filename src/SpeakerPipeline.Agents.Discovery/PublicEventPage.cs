using System.Net;
using System.Net.Sockets;

namespace SpeakerPipeline.Agents.Discovery;

/// <summary>Downloads a public event page. Validate each redirect and connect only to the vetted IPs.</summary>
internal static class PublicEventPage
{
    internal const int MaxBytes = 1024 * 1024;
    private const int MaxRedirects = 4;

    private static readonly IPNetwork[] Excluded = new[]
    {
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12",
        "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15", "198.51.100.0/24",
        "203.0.113.0/24", "224.0.0.0/4", "240.0.0.0/4", "168.63.129.16/32", // Azure platform virtual IP
        "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20",
    }.Select(IPNetwork.Parse).ToArray();
    private static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");

    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && (address.ScopeId != 0 || !GlobalV6.Contains(address))) return false;
        return !Excluded.Any(network => network.Contains(address));
    }

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All, MaxResponseHeadersLength = 32,
        ConnectCallback = async (context, ct) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
            if (addresses.Length == 0 || addresses.Any(address => !IsPublic(address)))
                throw new HttpRequestException("Event pages require a public network destination.");
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    internal static void Validate(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 ||
            uri.IsLoopback || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            throw new HttpRequestException("A public HTTP(S) event URL is required.");
        if (IPAddress.TryParse(uri.IdnHost, out var ip) && !IsPublic(ip))
            throw new HttpRequestException("Event pages require a public network destination.");
        if (uri.HostNameType == UriHostNameType.Dns && !uri.IdnHost.TrimEnd('.').Contains('.'))
            throw new HttpRequestException("A fully qualified public hostname is required.");
    }

    internal static async Task<(Uri Url, string Html)> FetchAsync(HttpClient http, Uri url, CancellationToken ct,
        Func<Uri, bool>? allowed = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        for (var redirects = 0; ; redirects++)
        {
            Validate(url);
            if (allowed is not null && !allowed(url)) throw new HttpRequestException("URL outside the configured source.");
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.MovedPermanently or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (redirects >= MaxRedirects || response.Headers.Location is not { } location || !Uri.TryCreate(url, location, out var next))
                    throw new HttpRequestException("The page returned an invalid or excessive redirect.");
                url = next;
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxBytes) throw new HttpRequestException("Event page is too large.");
            await response.Content.LoadIntoBufferAsync(MaxBytes, timeout.Token);
            return (url, await response.Content.ReadAsStringAsync(timeout.Token));
        }
    }
}
