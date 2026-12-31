using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Infrastructure.Telemetry;

namespace LeadRadar.Infrastructure.Http;

/// <summary>
/// Abstraction over DNS resolution enabling deterministic SSRF unit tests and <see cref="SocketsHttpHandler.ConnectCallback"/> IP pinning.
/// </summary>
public interface IDnsResolver
{
    /// <summary>Resolves all IP addresses for the specified hostname.</summary>
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken);
}

/// <summary>Default system DNS resolver backed by <see cref="Dns.GetHostAddressesAsync(string, CancellationToken)"/>.</summary>
public sealed class SystemDnsResolver : IDnsResolver
{
    /// <inheritdoc />
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) =>
        Dns.GetHostAddressesAsync(host, cancellationToken);
}

/// <summary>Thrown when an outbound HTTP request targets a forbidden scheme or non-public/private IP address.</summary>
public sealed class SsrfBlockedException(string message) : InvalidOperationException(message);

/// <summary>Thrown when a remote HTTP response exceeds the configured streaming byte cap.</summary>
public sealed class ResponseTooLargeException(string message) : InvalidOperationException(message);

/// <summary>Result payload returned by <see cref="SafePublicHttpClient"/>.</summary>
public sealed record SafeHttpResponse(
    HttpStatusCode StatusCode,
    string Body,
    string? ETag,
    int? RateLimitRemaining,
    int? RetryAfterSeconds,
    Uri FinalUri);

/// <summary>
/// SSRF-hardened HTTP client enforcing IP validation inside <see cref="SocketsHttpHandler.ConnectCallback"/>, full-origin redirect header stripping, end-to-end timeouts, and a strict streaming byte cap.
/// </summary>
public sealed class SafePublicHttpClient : IDisposable
{
    /// <summary>Default polite User-Agent sent on all public HTTP requests.</summary>
    public const string DefaultUserAgent = "CompositeLogic-LeadRadar/1.0 (+https://github.com/composite-logic/lead-radar)";

    private const int MaxRedirects = 3;
    private static readonly HashSet<string> OriginScopedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization",
        "Proxy-Authorization",
        "Cookie",
        "If-None-Match"
    };

    private readonly HttpClient _httpClient;
    private readonly IDnsResolver _dnsResolver;
    private readonly int _maxResponseBytes;
    private readonly TimeSpan _requestTimeout;

    /// <summary>
    /// Creates a production <see cref="SafePublicHttpClient"/> backed by <see cref="SocketsHttpHandler"/> with <see cref="SocketsHttpHandler.ConnectCallback"/> IP pinning.
    /// </summary>
    public SafePublicHttpClient(
        IDnsResolver? dnsResolver = null,
        int maxResponseBytes = 1_048_576,
        TimeSpan? timeout = null)
    {
        _dnsResolver = dnsResolver ?? new SystemDnsResolver();
        _maxResponseBytes = maxResponseBytes;
        _requestTimeout = timeout ?? TimeSpan.FromSeconds(10);

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            ConnectCallback = ConnectValidatedSocketAsync
        };

        _httpClient = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    /// <summary>
    /// Creates a <see cref="SafePublicHttpClient"/> wrapping a custom <see cref="HttpMessageHandler"/> for deterministic unit testing.
    /// </summary>
    public SafePublicHttpClient(
        HttpMessageHandler innerHandler,
        IDnsResolver dnsResolver,
        int maxResponseBytes = 1_048_576,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(innerHandler);
        ArgumentNullException.ThrowIfNull(dnsResolver);

        _dnsResolver = dnsResolver;
        _maxResponseBytes = maxResponseBytes;
        _requestTimeout = timeout ?? TimeSpan.FromSeconds(10);
        _httpClient = new HttpClient(innerHandler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    /// <summary>
    /// Performs a GET request with scheme validation, DNS SSRF checks, full-origin redirect header hygiene (max 3 hops), total request timeout (headers + body), and streaming byte-cap enforcement.
    /// </summary>
    public async Task<SafeHttpResponse> GetStringAsync(
        Uri uri,
        IReadOnlyDictionary<string, string>? headers = null,
        string? ifNoneMatch = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_requestTimeout);
        var effectiveCt = timeoutCts.Token;

        var currentUri = uri;

        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            await ValidateUriAndDnsAsync(currentUri, effectiveCt);

            var sameOrigin = IsSameOrigin(uri, currentUri);
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.UserAgent.ParseAdd(DefaultUserAgent);

            if (!string.IsNullOrWhiteSpace(ifNoneMatch) && sameOrigin)
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
            }

            if (headers is not null)
            {
                foreach (var kvp in headers)
                {
                    if (!sameOrigin && OriginScopedHeaders.Contains(kvp.Key))
                    {
                        continue;
                    }

                    request.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
                }
            }

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, effectiveCt);

            if (IsRedirect(response.StatusCode) && response.Headers.Location is not null)
            {
                if (hop == MaxRedirects)
                {
                    throw new InvalidOperationException($"Exceeded maximum redirects ({MaxRedirects}) fetching '{uri}'.");
                }

                currentUri = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location
                    : new Uri(currentUri, response.Headers.Location);
                continue;
            }

            var etag = response.Headers.ETag?.Tag;
            var rateLimitRemaining = TryReadIntHeader(response.Headers, "X-RateLimit-Remaining");
            var retryAfter = response.Headers.RetryAfter?.Delta is TimeSpan delta
                ? (int)Math.Ceiling(delta.TotalSeconds)
                : TryReadIntHeader(response.Headers, "Retry-After");

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                return new SafeHttpResponse(response.StatusCode, string.Empty, etag, rateLimitRemaining, retryAfter, currentUri);
            }

            var body = await ReadBoundedStringAsync(response.Content, effectiveCt);
            return new SafeHttpResponse(response.StatusCode, body, etag, rateLimitRemaining, retryAfter, currentUri);
        }

        throw new InvalidOperationException($"Failed to resolve redirects for '{uri}'.");
    }

    private static bool IsSameOrigin(Uri original, Uri candidate) =>
        original.Scheme.Equals(candidate.Scheme, StringComparison.OrdinalIgnoreCase) &&
        original.IdnHost.Equals(candidate.IdnHost, StringComparison.OrdinalIgnoreCase) &&
        original.Port == candidate.Port;

    private async Task ValidateUriAndDnsAsync(Uri uri, CancellationToken cancellationToken)
    {
        if (!uri.IsAbsoluteUri ||
            (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
             !uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)))
        {
            LeadRadarTelemetry.SsrfBlockedCounter.Add(1);
            throw new SsrfBlockedException($"Blocked non-HTTP(S) URI scheme: '{uri.Scheme}'.");
        }

        var rawHost = uri.DnsSafeHost;
        if (IPAddress.TryParse(rawHost, out var literalIp))
        {
            if (!IpAddressSecurity.IsPublicRoutable(literalIp))
            {
                LeadRadarTelemetry.SsrfBlockedCounter.Add(1);
                throw new SsrfBlockedException($"Blocked non-public literal IP '{literalIp}'.");
            }

            return;
        }

        var addresses = await _dnsResolver.ResolveAsync(uri.IdnHost, cancellationToken);
        if (addresses.Length == 0)
        {
            LeadRadarTelemetry.SsrfBlockedCounter.Add(1);
            throw new SsrfBlockedException($"DNS resolution returned no addresses for '{uri.IdnHost}'.");
        }

        foreach (var address in addresses)
        {
            if (!IpAddressSecurity.IsPublicRoutable(address))
            {
                LeadRadarTelemetry.SsrfBlockedCounter.Add(1);
                throw new SsrfBlockedException($"Blocked non-public resolved IP '{address}' for host '{uri.IdnHost}'.");
            }
        }
    }

    private async ValueTask<Stream> ConnectValidatedSocketAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var addresses = await _dnsResolver.ResolveAsync(context.DnsEndPoint.Host, cancellationToken);
        if (addresses.Length == 0)
        {
            LeadRadarTelemetry.SsrfBlockedCounter.Add(1);
            throw new SsrfBlockedException($"DNS resolution returned no addresses for '{context.DnsEndPoint.Host}'.");
        }

        foreach (var ip in addresses)
        {
            if (!IpAddressSecurity.IsPublicRoutable(ip))
            {
                LeadRadarTelemetry.SsrfBlockedCounter.Add(1);
                throw new SsrfBlockedException($"ConnectCallback blocked non-public IP '{ip}' for host '{context.DnsEndPoint.Host}'.");
            }
        }

        Exception? lastException = null;
        foreach (var ip in addresses)
        {
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };

            var ownershipTransferred = false;
            try
            {
                await socket.ConnectAsync(new IPEndPoint(ip, context.DnsEndPoint.Port), cancellationToken);
                var stream = new NetworkStream(socket, ownsSocket: true);
                ownershipTransferred = true;
                return stream;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                lastException = ex;
            }
            finally
            {
                if (!ownershipTransferred)
                {
                    socket.Dispose();
                }
            }
        }

        throw lastException ?? new SocketException((int)SocketError.HostUnreachable);
    }

    private async Task<string> ReadBoundedStringAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is long contentLength && contentLength > _maxResponseBytes)
        {
            throw new ResponseTooLargeException($"Content-Length {contentLength} exceeds maximum allowed {_maxResponseBytes} bytes.");
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var memory = new MemoryStream();
        var buffer = new byte[8192];
        var totalRead = 0;

        while (true)
        {
            var bytesRead = await stream.ReadAsync(buffer, cancellationToken);
            if (bytesRead == 0)
            {
                break;
            }

            totalRead += bytesRead;
            if (totalRead > _maxResponseBytes)
            {
                throw new ResponseTooLargeException($"Response exceeded maximum allowed {_maxResponseBytes} bytes.");
            }

            memory.Write(buffer, 0, bytesRead);
        }

        var charset = content.Headers.ContentType?.CharSet;
        var encoding = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                encoding = Encoding.GetEncoding(charset.Trim('"'));
            }
            catch (ArgumentException)
            {
                encoding = Encoding.UTF8;
            }
        }

        return encoding.GetString(memory.GetBuffer(), 0, (int)memory.Length);
    }

    private static bool IsRedirect(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static int? TryReadIntHeader(HttpResponseHeaders headers, string name)
    {
        if (headers.TryGetValues(name, out var values))
        {
            foreach (var v in values)
            {
                if (int.TryParse(v, out var parsed))
                {
                    return parsed;
                }
            }
        }

        return null;
    }

    /// <inheritdoc />
    public void Dispose() => _httpClient.Dispose();
}
