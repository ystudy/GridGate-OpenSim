using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using GridGate.Region.Search;
using GridGate.Search.Wire;
using Nini.Config;
using Xunit;

namespace GridGate.Search.Tests;

/// <summary>
/// A Region Server's feed crosses computers only over HTTPS pinned to the grid's published certificate; plain HTTP is for this
/// computer only (search plan 2).
/// </summary>
public sealed class SearchFeedPinTests
{
    private static readonly RegionFeed Feed = new(Guid.NewGuid(), "r", 0, false, true, Array.Empty<ParcelFeed>(), Array.Empty<ObjectFeed>());

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static X509Certificate2 NewCertificate(string name)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        // SChannel serves only a certificate whose key it can open, so it goes through a PFX like the launcher's own.
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
    }

    private static string Fingerprint(X509Certificate2 cert) => Convert.ToHexString(SHA256.HashData(cert.RawData));

    /// <summary>A TLS listener on loopback that answers one HTTP request with 204 and keeps what it was asked.</summary>
    private sealed class TlsListener : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2 _cert;
        private readonly Task _loop;
        private readonly CancellationTokenSource _stop = new();

        public TlsListener(X509Certificate2 cert)
        {
            _cert = cert;
            _listener.Start();
            _loop = Task.Run(AcceptAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public List<string> Requests { get; } = new();

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception)
                {
                    return;
                }
                using (client)
                {
                    try
                    {
                        await using var tls = new SslStream(client.GetStream());
                        await tls.AuthenticateAsServerAsync(_cert);
                        // On Linux the server side of the handshake can finish before the client checks the certificate;
                        // the client then closes without a byte. That is no request.
                        if (await ReadHeadAsync(tls) is not { } head) continue;
                        var length = head.Split("\r\n").Select(l => l.Split(':', 2)).Where(p => p.Length == 2
                            && p[0].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase)).Select(p => int.Parse(p[1].Trim())).FirstOrDefault();
                        var body = new byte[length];
                        await tls.ReadExactlyAsync(body);
                        lock (Requests) Requests.Add(head);
                        await tls.WriteAsync("HTTP/1.1 204 No Content\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray());
                        await tls.FlushAsync();
                    }
                    catch (Exception)
                    {
                        // The client refused the certificate: no request arrives.
                    }
                }
            }
        }

        /// <summary>The request line and headers, or null when the connection closes before they are complete.</summary>
        private static async Task<string?> ReadHeadAsync(Stream s)
        {
            var bytes = new List<byte>();
            var one = new byte[1];
            while (await s.ReadAsync(one) == 1)
            {
                bytes.Add(one[0]);
                if (bytes.Count >= 4 && bytes[^4] == '\r' && bytes[^3] == '\n' && bytes[^2] == '\r' && bytes[^1] == '\n')
                    return Encoding.ASCII.GetString(bytes.ToArray());
            }
            return null;
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            await _loop;
            _stop.Dispose();
        }
    }

    [Fact]
    public async Task Feed_sends_over_pinned_https()
    {
        using var cert = NewCertificate("grid");
        await using var listener = new TlsListener(cert);
        var failures = new List<string>();
        // Lower case: the pin is compared without regard to case. The name is "localhost", not the certificate's: the pin is the trust.
        using var client = new SearchFeedClient(new Uri($"https://localhost:{listener.Port}/search/v1/"), "pairing-key",
            Fingerprint(cert).ToLowerInvariant(), failures.Add);

        Assert.True(await client.SendAsync(Feed, Ct));

        var head = Assert.Single(listener.Requests);
        Assert.StartsWith("POST /search/v1/feed HTTP/1.1", head);
        Assert.Contains("Authorization: GridGateRegion pairing-key", head);
        Assert.Empty(failures);
    }

    [Fact]
    public async Task Feed_refuses_a_certificate_that_isnt_pinned()
    {
        using var served = NewCertificate("someone else");
        using var pinned = NewCertificate("grid");
        await using var listener = new TlsListener(served);
        var failures = new List<string>();
        using var client = new SearchFeedClient(new Uri($"https://127.0.0.1:{listener.Port}/search/v1/"), "pairing-key",
            Fingerprint(pinned), failures.Add);

        Assert.False(await client.SendAsync(Feed, Ct));

        Assert.Empty(listener.Requests);
        // One wake makes one send, and its failure is told once; never the key.
        var why = Assert.Single(failures);
        Assert.DoesNotContain("pairing-key", why);
    }

    [Theory]
    [InlineData("http://192.168.1.5:8001/search/v1/", null)]
    [InlineData("http://192.168.1.5:8001/search/v1/", "ABCDEF")]
    [InlineData("http://grid.example.org:8001/search/v1/", null)]
    [InlineData("https://192.168.1.5:8000/search/v1/", null)]
    [InlineData("https://192.168.1.5:8000/search/v1/", " ")]
    [InlineData("ftp://127.0.0.1/search/v1/", null)]
    public void Plain_http_to_another_computer_is_refused(string uri, string? fingerprint)
    {
        Assert.NotNull(SearchFeedClient.Refusal(new Uri(uri), fingerprint));
        Assert.Throws<ArgumentException>(() => new SearchFeedClient(new Uri(uri), "k", fingerprint));

        var source = new IniConfigSource();
        var section = source.AddConfig("GridGateSearch");
        section.Set("ServiceURI", uri);
        section.Set("RegionKey", "k");
        if (fingerprint is not null) section.Set("ServiceFingerprint", fingerprint);
        var module = new GridGateSearchModule();

        module.Initialise(source);

        Assert.False(module.Enabled);
        Assert.Null(module.Sender);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8001/search/v1/", null)]
    [InlineData("http://127.0.0.5:8001/search/v1/", null)]
    [InlineData("http://[::1]:8001/search/v1/", null)]
    [InlineData("http://localhost:8001/search/v1/", null)]
    [InlineData("http://LOCALHOST:8001/search/v1/", null)]
    [InlineData("https://192.168.1.5:8000/search/v1/", "ABCDEF")]
    public void Plain_http_on_this_computer_and_pinned_https_are_taken(string uri, string? fingerprint)
    {
        Assert.Null(SearchFeedClient.Refusal(new Uri(uri), fingerprint));

        var source = new IniConfigSource();
        var section = source.AddConfig("GridGateSearch");
        section.Set("ServiceURI", uri);
        section.Set("RegionKey", "k");
        if (fingerprint is not null) section.Set("ServiceFingerprint", fingerprint);
        var module = new GridGateSearchModule();

        module.Initialise(source);

        Assert.True(module.Enabled);
        Assert.IsType<SearchFeedClient>(module.Sender);
        ((IDisposable)module.Sender!).Dispose();
    }
}
