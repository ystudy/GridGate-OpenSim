using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GridGate.Search.Wire;

// Only BCL types here (and the shared wire file), like the money module's client.
namespace GridGate.Region.Search;

/// <summary>Sends a region's copy to the search service. Implementations never throw for a failed send.</summary>
public interface ISearchSender
{
    /// <summary>True only when the service took the copy (HTTP 204).</summary>
    Task<bool> SendAsync(RegionFeed feed, CancellationToken ct);
}

/// <summary>
/// <see cref="ISearchSender"/> over HTTP to the launcher's search service: <c>POST feed</c> under the service address, with
/// <c>Authorization: GridGateRegion &lt;key&gt;</c>. It logs a failure at most once an hour, and never the key or the body.
/// The key never crosses computers in clear text: plain <c>http</c> goes only to this computer, and <c>https</c> (a Region
/// Server sending to its grid's link) trusts only the certificate whose fingerprint it was given, as the money module does.
/// </summary>
public sealed class SearchFeedClient : ISearchSender, IDisposable
{
    /// <summary>The longest a send waits.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan FailureLogEvery = TimeSpan.FromHours(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly Uri _feedUri;
    private readonly string _authorization;
    private readonly Action<string>? _failed;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private DateTimeOffset? _lastFailureLog;

    /// <param name="serviceUri">The service's address, ending in a slash (<c>…/search/v1/</c>).</param>
    /// <param name="fingerprint">For <c>https</c>: the SHA-256 of the service's certificate, in hex.</param>
    /// <param name="failed">Told why a send failed (an HTTP status or an exception's type), at most once an hour.</param>
    /// <exception cref="ArgumentException">The address is one <see cref="Refusal"/> refuses.</exception>
    public SearchFeedClient(Uri serviceUri, string regionKey, string? fingerprint, Action<string>? failed = null)
        : this(serviceUri, regionKey, Handler(serviceUri, fingerprint), failed)
    {
    }

    /// <summary>
    /// Why this client won't send to <paramref name="serviceUri"/>, or null when it will: <c>https</c> needs a
    /// <paramref name="fingerprint"/> to pin, and plain <c>http</c> may only go to this computer.
    /// </summary>
    public static string? Refusal(Uri serviceUri, string? fingerprint)
    {
        if (!serviceUri.IsAbsoluteUri) return "the address is not a full address";
        if (serviceUri.Scheme == Uri.UriSchemeHttps)
            return string.IsNullOrWhiteSpace(fingerprint) ? "an https address needs ServiceFingerprint, the certificate to trust" : null;
        if (serviceUri.Scheme != Uri.UriSchemeHttp) return "the address must start with http:// or https://";
        return IsThisComputer(serviceUri) ? null : "plain http goes only to this computer; another computer needs https with ServiceFingerprint";
    }

    private static bool IsThisComputer(Uri uri) =>
        string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(uri.Host, out var address) && IPAddress.IsLoopback(address));

    private static SocketsHttpHandler Handler(Uri serviceUri, string? fingerprint)
    {
        if (Refusal(serviceUri, fingerprint) is { } why) throw new ArgumentException("The search feed won't send there: " + why + ".", nameof(serviceUri));
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = Timeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
        };
        if (serviceUri.Scheme == Uri.UriSchemeHttps)
        {
            var pin = fingerprint!.Trim();
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                // The pin is the trust: chain and name errors don't matter, a different certificate does.
                RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && Matches(cert, pin),
            };
        }
        return handler;
    }

    private static bool Matches(X509Certificate cert, string pin) =>
        pin.Length > 0 && string.Equals(Convert.ToHexString(SHA256.HashData(cert.GetRawCertData())), pin, StringComparison.OrdinalIgnoreCase);

    internal SearchFeedClient(Uri serviceUri, string regionKey, HttpMessageHandler handler, Action<string>? failed = null, TimeProvider? time = null)
    {
        _http = new HttpClient(handler) { Timeout = Timeout };
        _feedUri = new Uri(serviceUri, "feed");
        _authorization = "GridGateRegion " + regionKey;
        _failed = failed;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The bytes a feed is sent as; the module measures a copy with this before sending it.</summary>
    public static byte[] Serialize(RegionFeed feed) => JsonSerializer.SerializeToUtf8Bytes(feed, Json);

    public async Task<bool> SendAsync(RegionFeed feed, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _feedUri);
            request.Headers.TryAddWithoutValidation("Authorization", _authorization);
            request.Content = new ByteArrayContent(Serialize(feed));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NoContent) return true;
            Failed("HTTP " + (int)response.StatusCode);
            return false;
        }
        catch (Exception e)
        {
            Failed(e.GetType().Name);
            return false;
        }
    }

    private void Failed(string why)
    {
        if (_failed is null) return;
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (_lastFailureLog is { } last && now - last < FailureLogEvery) return;
            _lastFailureLog = now;
        }
        try
        {
            _failed(why);
        }
        catch
        {
            // A logger's own failure is no reason to throw from a send.
        }
    }

    public void Dispose() => _http.Dispose();
}
