using FrameTV.Core;

namespace FrameTV.Sources;

public sealed class PhotoCache
{
    public const long DefaultBudget = 128L * 1024 * 1024;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, long> Active = new(StringComparer.Ordinal);
    private readonly string root;
    private readonly string directory;
    private readonly long budget;

    public PhotoCache(string root, string scope = "default", long byteBudget = DefaultBudget)
    {
        if (scope != "default" && (scope.Length != 64 || !scope.All(Uri.IsHexDigit)))
            throw new ArgumentException("Invalid cache scope", nameof(scope));
        if (byteBudget <= 0) throw new ArgumentOutOfRangeException(nameof(byteBudget));
        this.root = Path.GetFullPath(root);
        directory = Path.Combine(this.root, scope);
        budget = byteBudget;
    }

    public async Task<PreparedPhoto> StoreAsync(Photo photo, byte[] bytes, string extension,
        CancellationToken token)
    {
        if (extension is not (".jpg" or ".jpeg" or ".png")) throw new ArgumentException("Invalid cache format");
        string path = Path.Combine(directory, "photo-" + Guid.NewGuid().ToString("N") + extension);
        string partial = path + ".part";
        lock (Gate)
        {
            Directory.CreateDirectory(directory);
            Reclaim(root, budget - bytes.LongLength, clear: false);
            Active.Add(partial, bytes.LongLength);
        }
        try
        {
            await File.WriteAllBytesAsync(partial, bytes, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            lock (Gate)
            {
                File.Move(partial, path);
                Active.Remove(partial);
                Active.Add(path, bytes.LongLength);
            }
            return new PreparedPhoto(photo, path, () =>
            {
                lock (Gate)
                {
                    Active.Remove(path);
                    File.Delete(path);
                }
                return ValueTask.CompletedTask;
            });
        }
        catch
        {
            lock (Gate)
            {
                Active.Remove(partial);
                Active.Remove(path);
                TryDelete(partial);
                TryDelete(path);
            }
            throw;
        }
    }

    // A native encoder writes this file. Reserve its worst-case size before starting it.
    public PreparedPhoto ReserveExternal(Photo photo, string extension, long maximumBytes)
    {
        if (extension != ".png" || maximumBytes <= 0) throw new ArgumentException("Invalid capture reservation");
        string path = Path.Combine(directory, "photo-" + Guid.NewGuid().ToString("N") + extension);
        lock (Gate)
        {
            Directory.CreateDirectory(directory);
            Reclaim(root, budget - maximumBytes, clear: false);
            Active.Add(path, maximumBytes);
        }
        return new PreparedPhoto(photo, path, () =>
        {
            lock (Gate) { Active.Remove(path); File.Delete(path); }
            return ValueTask.CompletedTask;
        });
    }

    public void ConfirmExternalWrite(PreparedPhoto reservation)
    {
        lock (Gate)
        {
            if (!Active.TryGetValue(reservation.LocalPath, out long maximum))
                throw new IOException("Capture reservation is no longer active");
            var file = new FileInfo(reservation.LocalPath);
            if (!file.Exists || file.Length <= 0 || file.Length > maximum)
                throw new IOException("Native capture did not produce a bounded image");
            Active[reservation.LocalPath] = file.Length;
        }
    }

    // Only recognisable files under the application's own cache root are touched.
    public static void ClearInactive(string root)
    {
        lock (Gate) Reclaim(Path.GetFullPath(root), DefaultBudget, clear: true);
    }

    public static void ClearScope(string root, string scope)
    {
        if (scope.Length != 64 || !scope.All(Uri.IsHexDigit)) throw new ArgumentException("Invalid scope");
        ClearInactive(Path.Combine(root, scope));
    }

    private static void Reclaim(string root, long allowedBytes, bool clear)
    {
        if (allowedBytes < 0) throw new IOException("Photo exceeds the cache budget");
        if (!Directory.Exists(root)) return;
        var files = Directory.EnumerateFiles(root, "photo-*", SearchOption.AllDirectories)
            .Where(OwnedFile).Select(path => new FileInfo(path)).OrderBy(file => file.LastWriteTimeUtc).ToArray();
        long used = files.Where(file => !Active.ContainsKey(file.FullName)).Sum(file => file.Length) +
            Active.Where(pair => IsUnder(pair.Key, root)).Sum(pair => pair.Value);
        bool failed = false;
        foreach (var file in files)
        {
            if (Active.ContainsKey(file.FullName) || (!clear && used <= allowedBytes)) continue;
            long length = file.Length;
            if (TryDelete(file.FullName)) used -= length;
            else failed = true;
        }
        if (clear && failed) throw new IOException("Some inactive cached photos could not be deleted");
        if (used > allowedBytes) throw new IOException("Photo cache is full; active images are protected");
    }

    private static bool IsUnder(string path, string root) =>
        path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static bool OwnedFile(string path)
    {
        string name = Path.GetFileName(path);
        if (name.EndsWith(".part", StringComparison.Ordinal)) name = name[..^5];
        string extension = Path.GetExtension(name);
        return extension is ".jpg" or ".jpeg" or ".png" && name.StartsWith("photo-", StringComparison.Ordinal) &&
            Guid.TryParseExact(Path.GetFileNameWithoutExtension(name)[6..], "N", out _);
    }

    private static bool TryDelete(string path)
    {
        try { File.Delete(path); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
