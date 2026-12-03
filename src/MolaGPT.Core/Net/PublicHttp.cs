using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;

namespace MolaGPT.Core.Net;

/// <summary>
/// HTTP for addresses someone other than the user chose: a URL the model passed
/// to <c>web_fetch</c>, an image link in an answer, a vendor download. Reaches the
/// public internet and nothing else.
///
/// Such a URL can just as well name the router at 192.168.1.1, a dev server on
/// localhost or a cloud metadata endpoint, and the response would come back to
/// the model as text. So: a direct connection may only land on a public address,
/// checked in the connect callback on the address actually dialled (a second DNS
/// answer cannot slip in between check and use). Redirects are checked at every
/// hop. A forward proxy could resolve the target independently, so this client
/// connects directly.
/// </summary>
public static class PublicHttp
{
    private const int MaxRedirects = 5;

    private static readonly SocketsHttpHandler Handler = new()
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        UseCookies = false,
        UseProxy = false,
        ConnectCallback = ConnectAsync,
    };

    private static readonly HttpClient Client = new(Handler) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// GET <paramref name="url"/>, following up to five redirects, each checked
    /// like the first. The caller owns the response and bounds the read.
    /// </summary>
    public static async Task<HttpResponseMessage> GetAsync(
        Uri url,
        Action<HttpRequestMessage>? configure,
        CancellationToken ct)
    {
        var current = url;
        for (var hop = 0; ; hop++)
        {
            if (!current.IsAbsoluteUri || current.Scheme is not ("http" or "https"))
                throw new HttpRequestException("只支持 http/https 地址。");

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            configure?.Invoke(request);
            var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                return response;

            var location = response.Headers.Location;
            response.Dispose();
            if (location is null) throw new HttpRequestException("重定向缺少目标地址。");
            if (hop >= MaxRedirects) throw new HttpRequestException("重定向次数过多。");
            current = location.IsAbsoluteUri ? location : new Uri(current, location);
        }
    }

    /// <summary>
    /// Decodes at most <paramref name="maxBytes"/> of the (decompressed) body as
    /// text. Truncated is true when the body was longer.
    /// </summary>
    public static async Task<(string Text, bool Truncated)> ReadTextAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken ct)
    {
        var buffer = new byte[maxBytes + 1];
        var filled = 0;
        await using (var body = await content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        {
            while (filled < buffer.Length)
            {
                var read = await body.ReadAsync(buffer.AsMemory(filled), ct).ConfigureAwait(false);
                if (read == 0) break;
                filled += read;
            }
        }

        var truncated = filled > maxBytes;
        var length = Math.Min(filled, maxBytes);
        var charset = content.Headers.ContentType?.CharSet?.Trim('"', '\'');
        var encoding = string.IsNullOrWhiteSpace(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset);
        using var reader = new StreamReader(
            new MemoryStream(buffer, 0, length, writable: false), encoding, detectEncodingFromByteOrderMarks: true);
        return (await reader.ReadToEndAsync(ct).ConfigureAwait(false), truncated);
    }

    /// <summary>
    /// Public unicast only: no loopback, private, CGNAT, link-local, unique-local,
    /// multicast or reserved ranges, including IPv4 carried inside IPv6.
    /// </summary>
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            address.TryWriteBytes(b, out _);
            return !(b[0] is 0 or 10 or 127 or >= 224
                     || (b[0] == 100 && b[1] is >= 64 and <= 127)
                     || (b[0] == 169 && b[1] == 254)
                     || (b[0] == 172 && b[1] is >= 16 and <= 31)
                     || (b[0] == 198 && b[1] is 18 or 19)
                     || (b[0] == 192 && b[1] == 168)
                     || (b[0] == 192 && b[1] == 0 && b[2] == 0));
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;

        Span<byte> v6 = stackalloc byte[16];
        address.TryWriteBytes(v6, out _);
        if (v6[..12].IndexOfAnyExcept((byte)0) < 0) return false;                  // ::, ::1, ::a.b.c.d
        if (v6[0] is 0xfc or 0xfd or 0xff) return false;                           // unique local, multicast
        if (v6[0] == 0xfe && (v6[1] & 0x80) == 0x80) return false;                 // link-local, site-local
        if (v6[0] == 0x00 && v6[1] == 0x64 && v6[2] == 0xff && v6[3] == 0x9b)      // NAT64
            return IsPublic(new IPAddress(v6[12..]));
        if (v6[0] == 0x20 && v6[1] == 0x02)                                        // 6to4
            return IsPublic(new IPAddress(v6.Slice(2, 4)));
        return true;
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = IPAddress.TryParse(endpoint.Host.Trim('[', ']'), out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(endpoint.Host, ct).ConfigureAwait(false);
        if (addresses.Length == 0 || addresses.Any(address => !IsPublic(address)))
            throw Refused(endpoint.Host);

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, endpoint.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static HttpRequestException Refused(string host) =>
        new($"{host} 不是公网地址，已拒绝访问。");
}
