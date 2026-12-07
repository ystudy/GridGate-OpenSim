using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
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
    /// <param name="failed">Told why a send failed (an HTTP status or an exception's type), at most once an hour.</param>
    public SearchFeedClient(Uri serviceUri, string regionKey, Action<string>? failed = null)
        : this(serviceUri, regionKey, new SocketsHttpHandler
        {
            ConnectTimeout = Timeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
        }, failed)
    {
    }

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
