using System.Security.Cryptography;
using System.Text.Json;
using FrameTV.Core;

namespace FrameTV.Sources;

// Read-only package resources do not participate in the temporary photo cache.
public sealed class NaturePhotoSource : IPhotoSource
{
    public sealed record Artwork(string Id, string ImageUrl, string SourceHash);
    private sealed record Entry(string Id, string Path, string Hash, string Credit);
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly List<Artwork> artworks = new();
    public IReadOnlyList<Artwork> Artworks => artworks.AsReadOnly();
    public IReadOnlyList<string> Credits => entries.Values.Select(entry => entry.Credit).ToArray();

    public NaturePhotoSource(string directory)
    {
        string manifest = Path.Combine(directory, "manifest.json");
        if (new FileInfo(manifest).Length > 256 * 1024) throw new InvalidDataException("Artwork manifest is too large.");
        using var json = JsonDocument.Parse(File.ReadAllText(manifest));
        foreach (var item in json.RootElement.GetProperty("items").EnumerateArray())
        {
            string id = item.GetProperty("id").GetString()!;
            string filename = item.GetProperty("filename").GetString()!;
            string hash = item.GetProperty("sha256").GetString()!;
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrEmpty(filename) ||
                filename != Path.GetFileName(filename) || filename.IndexOfAny(new[] { '/', '\\', ':' }) >= 0 ||
                Path.GetExtension(filename) != ".jpg" || hash.Length != 64 || hash.Any(c => !Uri.IsHexDigit(c)) ||
                item.GetProperty("rights").GetString() != "CC0" || item.GetProperty("openaccess").GetString() != "1")
                throw new InvalidDataException("Invalid packaged artwork record.");
            string credit = item.GetProperty("artist").GetString() + " — " + item.GetProperty("title").GetString();
            if (!entries.TryAdd(id, new Entry(id, Path.Combine(directory, filename), hash, credit)))
                throw new InvalidDataException("Repeated artwork ID.");
            string url = item.GetProperty("imageUrl").GetString()!;
            string sourceHash = item.GetProperty("sourceSha256").GetString()!;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                uri.Host != "api.nga.gov" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                !uri.AbsolutePath.StartsWith("/iiif/", StringComparison.Ordinal) ||
                sourceHash.Length != 64 || sourceHash.Any(c => !Uri.IsHexDigit(c)))
                throw new InvalidDataException("Invalid artwork update origin.");
            artworks.Add(new Artwork(id, url, sourceHash));
            if (entries.Count > 100) throw new InvalidDataException("Artwork collection exceeds its package limit.");
        }
        if (entries.Count == 0) throw new InvalidDataException("Artwork collection is empty.");
    }

    public Task<IReadOnlyList<Photo>> ListAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<Photo>>(entries.Keys.Select(id => new Photo(id)).ToArray());
    }

    public async Task<PreparedPhoto> PrepareAsync(Photo photo, CancellationToken token)
    {
        if (!entries.TryGetValue(photo.Id, out var entry)) throw new FileNotFoundException("Unknown artwork.");
        if (new FileInfo(entry.Path).Length > 20 * 1024 * 1024) throw new InvalidDataException("Packaged artwork exceeds the image limit.");
        byte[] data = await File.ReadAllBytesAsync(entry.Path, token).ConfigureAwait(false);
        if (!Convert.ToHexString(SHA256.HashData(data)).Equals(entry.Hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Packaged artwork checksum failed.");
        ImageLimits.Validate(data, ".jpg");
        token.ThrowIfCancellationRequested();
        return new PreparedPhoto(photo, entry.Path); // Disposing this lease MUST NOT delete package data.
    }
}
