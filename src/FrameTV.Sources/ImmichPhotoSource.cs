using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FrameTV.Core;

namespace FrameTV.Sources;

public sealed record ImmichAlbum(string Id, string Name);

public sealed class ImmichPhotoSource : IPhotoSource, IDisposable
{
    private const int JsonLimit = 8 * 1024 * 1024;
    private const int ImageLimit = 20 * 1024 * 1024;
    private readonly HttpClient http;
    private readonly string albumId;
    private readonly PhotoCache cache;
    private readonly bool ownsClient;
    private readonly TimeSpan operationTimeout;

    public ImmichPhotoSource(Uri origin, string apiKey, string albumId, string cacheDirectory,
        bool allowPlainHttp = false, string cacheScope = "default", TimeSpan? operationTimeout = null)
        : this(CreateClient(origin, apiKey, allowPlainHttp, albumId), albumId, cacheDirectory, true,
            cacheScope, operationTimeout) { }

    // The injected client lets deterministic tests exercise response handling without a server.
    public ImmichPhotoSource(HttpClient http, string albumId, string cacheDirectory,
        TimeSpan? operationTimeout = null, string cacheScope = "default")
        : this(http, albumId, cacheDirectory, false, cacheScope, operationTimeout) { }

    private ImmichPhotoSource(HttpClient http, string albumId, string cacheDirectory, bool ownsClient,
        string cacheScope, TimeSpan? operationTimeout)
    {
        if (!Guid.TryParse(albumId, out var id)) throw new ArgumentException("invalid album ID", nameof(albumId));
        this.http = http ?? throw new ArgumentNullException(nameof(http));
        try
        {
            this.albumId = id.ToString();
            cache = new PhotoCache(cacheDirectory, cacheScope);
            this.ownsClient = ownsClient;
            this.operationTimeout = operationTimeout ?? TimeSpan.FromSeconds(30);
            if (this.operationTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(operationTimeout));
        }
        catch { if (ownsClient) http.Dispose(); throw; }
    }

    public static Uri ValidateOrigin(Uri origin, bool allowPlainHttp)
    {
        if (!origin.IsAbsoluteUri || origin.UserInfo.Length > 0 ||
            origin.Query.Length > 0 || origin.Fragment.Length > 0 ||
            origin.AbsolutePath != "/" ||
            (origin.Scheme != Uri.UriSchemeHttps &&
             !(allowPlainHttp && origin.Scheme == Uri.UriSchemeHttp)))
            throw new ArgumentException("Enter the Immich API origin; HTTP needs explicit opt-in.", nameof(origin));
        return origin;
    }

    private static HttpClient CreateClient(Uri origin, string apiKey, bool allowPlainHttp, string albumId)
    {
        if (!Guid.TryParse(albumId, out _)) throw new ArgumentException("invalid album ID", nameof(albumId));
        ValidateOrigin(origin, allowPlainHttp);
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Contains('\r') || apiKey.Contains('\n'))
            throw new ArgumentException("API key missing or invalid", nameof(apiKey));
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        var client = new HttpClient(handler) { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.Add("x-api-key", apiKey);
        return client;
    }

    public async Task<IReadOnlyList<ImmichAlbum>> ListAlbumsAsync(CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync("api/albums", cancellationToken).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Invalid Immich album list");
        var albums = new List<ImmichAlbum>();
        foreach (JsonElement item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var id) ||
                id.ValueKind != JsonValueKind.String ||
                !Guid.TryParse(id.GetString(), out var parsed) ||
                !item.TryGetProperty("albumName", out var name) ||
                name.ValueKind != JsonValueKind.String) continue;
            albums.Add(new ImmichAlbum(parsed.ToString(), name.GetString() ?? string.Empty));
        }
        return albums;
    }

    public async Task<IReadOnlyList<Photo>> ListAsync(CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync("api/albums/" + albumId, cancellationToken)
            .ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("assets", out var assets) ||
            assets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Invalid Immich album response");
        var photos = new List<Photo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object ||
                !asset.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                type.GetString() != "IMAGE" ||
                !asset.TryGetProperty("id", out var id) ||
                id.ValueKind != JsonValueKind.String ||
                !Guid.TryParse(id.GetString(), out var parsed)) continue;
            string canonicalId = parsed.ToString();
            if (seen.Add(canonicalId)) photos.Add(new Photo(canonicalId));
        }
        return photos;
    }

    public Task<PreparedPhoto> PrepareAsync(Photo photo, CancellationToken cancellationToken) =>
        WithDeadlineAsync(token => PrepareCoreAsync(photo, token), cancellationToken);

    private async Task<PreparedPhoto> PrepareCoreAsync(Photo photo, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(photo.Id, out var parsed))
            throw new ArgumentException("invalid asset ID", nameof(photo));
        string endpoint = "api/assets/" + parsed + "/thumbnail?size=preview";
        using var response = await http.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        RequireSuccess(response);
        string extension = response.Content.Headers.ContentType?.MediaType switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            _ => throw new InvalidDataException("Immich preview is not JPEG or PNG"),
        };
        if (response.Content.Headers.ContentLength is > ImageLimit)
            throw new InvalidDataException("Immich preview exceeds 20 MiB");

        byte[] bytes = await ReadBoundedAsync(response.Content, ImageLimit, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            ImageLimits.Validate(bytes, extension);
            return await cache.StoreAsync(photo, bytes, extension, cancellationToken).ConfigureAwait(false);
        }
        finally { Array.Clear(bytes, 0, bytes.Length); }
    }

    private Task<JsonDocument> GetJsonAsync(string endpoint, CancellationToken cancellationToken) =>
        WithDeadlineAsync(token => GetJsonCoreAsync(endpoint, token), cancellationToken);

    private async Task<JsonDocument> GetJsonCoreAsync(string endpoint, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        RequireSuccess(response);
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidDataException("Immich did not return JSON");
        byte[] body = await ReadBoundedAsync(response.Content, JsonLimit, cancellationToken)
            .ConfigureAwait(false);
        // JsonDocument retains this memory until Dispose; clearing it here corrupts the DOM.
        return JsonDocument.Parse((ReadOnlyMemory<byte>)body);
    }

    private async Task<T> WithDeadlineAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken caller)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
        deadline.CancelAfter(operationTimeout);
        try { return await action(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException ex) when (!caller.IsCancellationRequested)
        {
            throw new TimeoutException("Immich operation timed out while reading the response.", ex);
        }
    }

    private static void RequireSuccess(HttpResponseMessage response)
    {
        // A redirect must never forward the key to a different origin.
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException("Immich returned HTTP " + (int)response.StatusCode);
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is long length && length > limit)
            throw new InvalidDataException("Immich response too large");
        await using var input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        byte[] buffer = new byte[64 * 1024];
        while (true)
        {
            int count = await input.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (count == 0) break;
            if (output.Length + count > limit) throw new InvalidDataException("Immich response too large");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    public void Dispose()
    {
        if (ownsClient) http.Dispose();
    }
}
