using System.Text.Json;

namespace FrameTV.Core;

public sealed record ShuffleState(string[] Remaining, string[] Played, string? Last, long Generation);

public interface IShuffleStateStore
{
    ShuffleState? Load();
    void Save(ShuffleState state);
}

// Selection and presentation are separate: a failed/canceled decode never consumes an item.
public sealed class ShuffleCycle
{
    private readonly Random random;
    private readonly List<string> remaining = new();
    private readonly HashSet<string> played = new(StringComparer.Ordinal);
    private readonly HashSet<string> catalog = new(StringComparer.Ordinal);
    public string? Last { get; private set; }
    private long generation;

    public ShuffleCycle(Random random, ShuffleState? state = null)
    {
        this.random = random;
        if (state is null) return;
        if (state.Remaining is null || state.Played is null || state.Generation < 0 ||
            state.Remaining.Length + state.Played.Length > 100_000 ||
            state.Remaining.Concat(state.Played).Any(id => string.IsNullOrEmpty(id) || id.Length > 4096) ||
            state.Remaining.Concat(state.Played).Distinct(StringComparer.Ordinal).Count() !=
                state.Remaining.Length + state.Played.Length)
            return;
        remaining.AddRange(state.Remaining);
        played.UnionWith(state.Played);
        catalog.UnionWith(remaining.Concat(played));
        Last = state.Last;
        generation = state.Generation;
    }

    public void Reconcile(IEnumerable<Photo> photos)
    {
        var ids = photos.Select(photo => photo.Id).ToHashSet(StringComparer.Ordinal);
        if (ids.Count > 100_000) throw new InvalidDataException("Photo catalog exceeds the shuffle limit.");
        remaining.RemoveAll(id => !ids.Contains(id));
        played.RemoveWhere(id => !ids.Contains(id));
        foreach (string id in ids.Where(id => !catalog.Contains(id)))
            remaining.Insert(random.Next(remaining.Count + 1), id);
        catalog.Clear();
        catalog.UnionWith(ids);
    }

    public Photo Next(IReadOnlyList<Photo> eligible)
    {
        var allowed = eligible.Select(photo => photo.Id).ToHashSet(StringComparer.Ordinal);
        string? next = remaining.FirstOrDefault(allowed.Contains);
        if (next is null)
        {
            // Deferred failures may remain unplayed. They cannot stall all healthy images.
            generation++;
            played.Clear();
            remaining.Clear();
            remaining.AddRange(catalog);
            for (int i = remaining.Count - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                (remaining[i], remaining[j]) = (remaining[j], remaining[i]);
            }
            next = remaining.FirstOrDefault(id => allowed.Contains(id) && id != Last) ??
                remaining.FirstOrDefault(allowed.Contains);
        }
        return new Photo(next ?? throw new InvalidOperationException("No eligible photo."));
    }

    public void Presented(string id)
    {
        remaining.Remove(id);
        played.Add(id);
        Last = id;
    }

    public ShuffleState Snapshot() => new(remaining.ToArray(), played.ToArray(), Last, generation);
}

public sealed class ShuffleStateFile : IShuffleStateStore
{
    private readonly string path;
    public ShuffleStateFile(string directory, string scope)
    {
        if (scope.Length != 64 || scope.Any(c => !Uri.IsHexDigit(c)))
            throw new ArgumentException("Invalid shuffle scope.", nameof(scope));
        path = Path.Combine(directory, scope + ".json");
    }
    public ShuffleState? Load()
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 16 * 1024 * 1024) return null;
            return JsonSerializer.Deserialize<ShuffleState>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }
    public void Save(ShuffleState state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, state);
                stream.Flush(true);
            }
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public void Delete() { if (File.Exists(path)) File.Delete(path); }
}
