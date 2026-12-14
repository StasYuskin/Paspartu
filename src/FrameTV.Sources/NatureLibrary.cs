using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using FrameTV.Core;

namespace FrameTV.Sources;

// Only the reviewed, packaged CC0 image URLs can be refreshed. No arbitrary search results.
public sealed class NatureLibrary : IPhotoSource, IDisposable
{
    private const int MaximumImageBytes = 8 * 1024 * 1024;
    private const long MaximumLibraryBytes = 48L * 1024 * 1024;
    public sealed record CachedImage(string Hash, string? ETag);
    public sealed record State(DateTimeOffset? LastAttempt, DateTimeOffset? LastSuccess,
        Dictionary<string, CachedImage> Images);
    private readonly NaturePhotoSource bundled;
    private readonly string directory;
    private readonly PhotoCache playbackCache;
    private readonly HttpClient http;
    private readonly object gate = new();
    private readonly SemaphoreSlim refreshGate = new(1, 1);
    private State state;

    public NatureLibrary(string bundledDirectory, string directory, string cacheRoot, HttpMessageHandler? handler = null)
    {
        bundled = new NaturePhotoSource(bundledDirectory);
        this.directory = directory;
        playbackCache = new PhotoCache(cacheRoot);
        http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = Timeout.InfiniteTimeSpan };
        state = ReadState(directory);
    }

    public static string Status(string directory)
    {
        var saved = ReadState(directory);
        if (saved.LastSuccess is null) return saved.LastAttempt is null ? "Not checked yet; included paintings ready offline." :
            "Last check incomplete; using available paintings. Will retry.";
        return "Last successful check: " + saved.LastSuccess.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm") +
            (saved.LastAttempt > saved.LastSuccess ? " (latest attempt incomplete)" : "");
    }

    private static State ReadState(string directory)
    {
        try
        {
            string path = Path.Combine(directory, "state.json");
            if (!File.Exists(path) || new FileInfo(path).Length > 128 * 1024) return Empty();
            var value = JsonSerializer.Deserialize<State>(File.ReadAllText(path));
            if (value?.Images is null || value.Images.Count > 100 || value.Images.Any(pair =>
                pair.Value is null || !ValidHash(pair.Value.Hash) || pair.Value.ETag?.Length > 512)) return Empty();
            return value;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return Empty(); }
    }
    private static State Empty() => new(null, null, new(StringComparer.Ordinal));
    private static bool ValidHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
    private string ImagePath(string hash) => Path.Combine(directory, hash + ".jpg");
    private void Save(State next)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "state.json"), temporary = path + ".new";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(stream, next); stream.Flush(true); }
            File.Move(temporary, path, true);
            state = next;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public Task<IReadOnlyList<Photo>> ListAsync(CancellationToken token) => bundled.ListAsync(token);

    public async Task<PreparedPhoto> PrepareAsync(Photo photo, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte[]? bytes = null;
        lock (gate)
        {
            if (state.Images.TryGetValue(photo.Id, out var image))
            {
                try { bytes = ReadImage(image.Hash); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
            }
        }
        // Copy into a leased playback file: later updates cannot replace/delete a displayed frame.
        return bytes is null ? await bundled.PrepareAsync(photo, token).ConfigureAwait(false) :
            await playbackCache.StoreAsync(photo, bytes, ".jpg", token).ConfigureAwait(false);
    }

    private byte[] ReadImage(string hash)
    {
        string path = ImagePath(hash);
        if (new FileInfo(path).Length > MaximumImageBytes) throw new InvalidDataException("Artwork cache exceeds image limit.");
        byte[] bytes = File.ReadAllBytes(path);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Artwork cache checksum failed.");
        ImageLimits.Validate(bytes, ".jpg");
        return bytes;
    }

    public async Task RunUpdatesAsync(CancellationToken token, Action? unavailable = null)
    {
        // Display the included collection immediately, without waiting for the museum.
        await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
        while (true)
        {
            try { await RefreshIfDueAsync(DateTimeOffset.UtcNow, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or OperationCanceledException or UnauthorizedAccessException) { unavailable?.Invoke(); }
            await Task.Delay(TimeSpan.FromMinutes(5), token).ConfigureAwait(false);
        }
    }

    public async Task<bool> RefreshIfDueAsync(DateTimeOffset now, CancellationToken token)
    {
        await refreshGate.WaitAsync(token).ConfigureAwait(false);
        State? beforeAttempt = null;
        try
        {
            State previous;
            lock (gate)
            {
                previous = state;
                // Future timestamps do not disable updates after a TV clock correction.
                if (previous.LastSuccess is { } success && now >= success && now - success < TimeSpan.FromDays(1) ||
                    previous.LastAttempt is { } attempt && now >= attempt && now - attempt < TimeSpan.FromHours(6)) return false;
                beforeAttempt = previous;
                Save(previous with { LastAttempt = now });
                Cleanup(previous.Images.Values.Select(image => image.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase));
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            var next = new Dictionary<string, CachedImage>(StringComparer.Ordinal);
            long downloaded = 0, retained = 0;
            foreach (var artwork in bundled.Artworks)
            {
                deadline.Token.ThrowIfCancellationRequested();
                previous.Images.TryGetValue(artwork.Id, out var old);
                bool usable = false;
                if (old is not null)
                {
                    lock (gate)
                    {
                        try { _ = ReadImage(old.Hash); usable = true; }
                        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
                    }
                }
                using var request = new HttpRequestMessage(HttpMethod.Get, artwork.ImageUrl);
                if (usable && System.Net.Http.Headers.EntityTagHeaderValue.TryParse(old!.ETag, out var etag))
                    request.Headers.IfNoneMatch.Add(etag);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    if (!usable) throw new InvalidDataException("Museum returned unchanged image without a usable cached copy.");
                    next.Add(artwork.Id, old!);
                    retained += new FileInfo(ImagePath(old!.Hash)).Length;
                    if (retained > MaximumLibraryBytes) throw new InvalidDataException("Artwork library exceeds cache limit.");
                    continue;
                }
                if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException("Museum image refresh failed.");
                if (response.Content.Headers.ContentLength > MaximumImageBytes) throw new InvalidDataException("Museum image exceeds download limit.");
                await using var input = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                using var output = new MemoryStream();
                byte[] buffer = new byte[65536];
                int count;
                while ((count = await input.ReadAsync(buffer, deadline.Token).ConfigureAwait(false)) != 0)
                {
                    downloaded += count;
                    if (output.Length + count > MaximumImageBytes || downloaded > MaximumLibraryBytes)
                        throw new InvalidDataException("Museum refresh exceeds download limit.");
                    output.Write(buffer, 0, count);
                }
                byte[] bytes = output.ToArray();
                ImageLimits.Validate(bytes, ".jpg");
                if (bytes.Length < 2 || bytes[^2] != 0xff || bytes[^1] != 0xd9) throw new InvalidDataException("Incomplete museum JPEG.");
                string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                // Keep the packaged, colour-normalized version when the upstream image is unchanged.
                if (hash.Equals(artwork.SourceHash, StringComparison.OrdinalIgnoreCase)) continue;
                retained += bytes.Length;
                if (retained > MaximumLibraryBytes) throw new InvalidDataException("Artwork library exceeds cache limit.");
                string path = ImagePath(hash), temporary = path + ".new";
                try
                {
                    await File.WriteAllBytesAsync(temporary, bytes, deadline.Token).ConfigureAwait(false);
                    deadline.Token.ThrowIfCancellationRequested();
                    File.Move(temporary, path, true);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
                string? tag = response.Headers.ETag?.ToString();
                next.Add(artwork.Id, new(hash, tag?.Length <= 512 ? tag : null));
            }
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                Save(new(now, now, next));
                Cleanup(next.Values.Select(image => image.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase));
            }
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Navigating to settings / pausing is not a museum failure. Retry on resume
            // rather than imposing the network-failure backoff for an interrupted check.
            if (beforeAttempt is not null)
                lock (gate) Save(state with { LastAttempt = beforeAttempt.LastAttempt });
            throw;
        }
        finally { refreshGate.Release(); }
    }

    private void Cleanup(HashSet<string> keep)
    {
        foreach (string path in Directory.EnumerateFiles(directory))
        {
            string name = Path.GetFileName(path);
            string hash = name.EndsWith(".jpg.new", StringComparison.Ordinal) ? name[..^8] :
                name.EndsWith(".jpg", StringComparison.Ordinal) ? name[..^4] : "";
            if (ValidHash(hash) && (!keep.Contains(hash) || name.EndsWith(".new", StringComparison.Ordinal))) File.Delete(path);
        }
    }

    // Caller first cancels/awaits RunUpdatesAsync and releases playback leases.
    public void Dispose() { http.Dispose(); refreshGate.Dispose(); }
}
