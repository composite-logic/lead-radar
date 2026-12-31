using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Infrastructure.Http;
using Xunit;

namespace LeadRadar.Tests;

public sealed class SafeHttpAndRobotsTests
{
    private sealed class StubDnsResolver(IReadOnlyDictionary<string, IPAddress[]> map) : IDnsResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            return Task.FromResult(map.TryGetValue(host, out var ips) ? ips : []);
        }
    }

    private sealed class StubMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(responder(request));
        }
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("172.16.0.5", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("fd12:3456::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::ffff:169.254.169.254", false)]
    [InlineData("93.184.216.34", true)]
    [InlineData("1.1.1.1", true)]
    [InlineData("2606:2800:220:1:248:1893:25c8:1946", true)]
    public void IpAddressSecurity_BlocksAllPrivateLoopbackLinkLocalAndMappedAddresses(string ipText, bool expectedAllowed)
    {
        var ip = IPAddress.Parse(ipText);
        Assert.Equal(expectedAllowed, IpAddressSecurity.IsPublicRoutable(ip));
    }

    [Fact]
    public async Task SafePublicHttpClient_BlocksNonHttpSchemes_PrivateDns_AndRedirectsToPrivateIp()
    {
        var dns = new StubDnsResolver(new Dictionary<string, IPAddress[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["public.example.com"] = [IPAddress.Parse("93.184.216.34")],
            ["evil-rebind.example.com"] = [IPAddress.Parse("169.254.169.254")],
            ["internal.local"] = [IPAddress.Parse("127.0.0.1")]
        });

        using var handler = new StubMessageHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("/redirect-evil", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("http://evil-rebind.example.com/latest/meta-data/");
                return redirect;
            }

            if (req.RequestUri.AbsoluteUri.Contains("/huge", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(new byte[1_200_000])
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("ok", Encoding.UTF8, "text/plain")
            };
        });

        using var client = new SafePublicHttpClient(handler, dns, maxResponseBytes: 1_048_576);

        await Assert.ThrowsAsync<SsrfBlockedException>(() =>
            client.GetStringAsync(new Uri("file:///etc/passwd"), cancellationToken: CancellationToken.None));

        await Assert.ThrowsAsync<SsrfBlockedException>(() =>
            client.GetStringAsync(new Uri("https://internal.local/secret"), cancellationToken: CancellationToken.None));

        await Assert.ThrowsAsync<SsrfBlockedException>(() =>
            client.GetStringAsync(new Uri("https://public.example.com/redirect-evil"), cancellationToken: CancellationToken.None));

        await Assert.ThrowsAsync<ResponseTooLargeException>(() =>
            client.GetStringAsync(new Uri("https://public.example.com/huge"), cancellationToken: CancellationToken.None));

        var ok = await client.GetStringAsync(new Uri("https://public.example.com/ok"), cancellationToken: CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("ok", ok.Body);
    }

    [Fact]
    public async Task RobotsTxtChecker_EnforcesDisallowAndLongestMatchAllow_AndCachesPerHost()
    {
        var fetchCount = 0;
        var dns = new StubDnsResolver(new Dictionary<string, IPAddress[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["acme.io"] = [IPAddress.Parse("93.184.216.34")]
        });

        using var handler = new StubMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/robots.txt")
            {
                fetchCount++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        User-agent: *
                        Disallow: /private/
                        Disallow: /blog/drafts/*
                        Allow: /blog/
                        """,
                        Encoding.UTF8,
                        "text/plain")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new SafePublicHttpClient(handler, dns);
        var checker = new RobotsTxtChecker(http, TimeProvider.System);

        Assert.False(await checker.IsAllowedAsync(new Uri("https://acme.io/private/data"), CancellationToken.None));
        Assert.False(await checker.IsAllowedAsync(new Uri("https://acme.io/blog/drafts/secret"), CancellationToken.None));
        Assert.True(await checker.IsAllowedAsync(new Uri("https://acme.io/blog/rss.xml"), CancellationToken.None));
        Assert.Equal(1, fetchCount); // Cached per host!
    }
}
