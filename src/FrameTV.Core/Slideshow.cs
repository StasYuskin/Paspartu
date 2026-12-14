using System.Diagnostics;

namespace FrameTV.Core;

public enum TransitionKind { Cut, FadeThroughBlack, Crossfade }

public sealed record PlaybackOptions(TimeSpan Hold, TransitionKind Transition, TimeSpan TransitionDuration,
    bool Shuffle = true, TimeSpan? CatalogRefresh = null)
{
    public TimeSpan RefreshInterval => CatalogRefresh ?? TimeSpan.FromMinutes(5);

    public void Validate()
    {
        if (!Enum.IsDefined(typeof(TransitionKind), Transition))
            throw new ArgumentOutOfRangeException(nameof(Transition));
        if (Hold < TimeSpan.FromSeconds(1) || Hold > TimeSpan.FromHours(24))
            throw new ArgumentOutOfRangeException(nameof(Hold));
        if (TransitionDuration < TimeSpan.Zero || TransitionDuration > TimeSpan.FromSeconds(10))
            throw new ArgumentOutOfRangeException(nameof(TransitionDuration));
        if (Transition != TransitionKind.Cut && TransitionDuration == TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(TransitionDuration));
        if (RefreshInterval < TimeSpan.FromSeconds(10))
            throw new ArgumentOutOfRangeException(nameof(CatalogRefresh));
    }
}

public sealed record Photo(string Id);

// A source owns the temporary file and deletes it when this lease is disposed.
public sealed class PreparedPhoto : IAsyncDisposable
{
    private readonly Func<ValueTask> release;
    private int disposed;

    public PreparedPhoto(Photo photo, string localPath, Func<ValueTask>? release = null)
    {
        Photo = photo;
        LocalPath = localPath;
        this.release = release ?? (() => ValueTask.CompletedTask);
    }

    public Photo Photo { get; }
    public string LocalPath { get; }

    public ValueTask DisposeAsync() => Interlocked.Exchange(ref disposed, 1) == 0
        ? release() : ValueTask.CompletedTask;
}

public interface IPhotoSource
{
    Task<IReadOnlyList<Photo>> ListAsync(CancellationToken cancellationToken);
    Task<PreparedPhoto> PrepareAsync(Photo photo, CancellationToken cancellationToken);
}

public interface IPhotoPresenter
{
    Task ShowAsync(PreparedPhoto photo, CancellationToken cancellationToken);
    // Completes only after the outgoing visual can safely release its local file.
    Task TransitionAsync(PreparedPhoto outgoing, PreparedPhoto incoming,
        TransitionKind kind, TimeSpan duration, CancellationToken cancellationToken);
    Task ShowEmptyAsync(CancellationToken cancellationToken);
}

public sealed class Slideshow
{
    private readonly IPhotoSource source;
    private readonly IPhotoPresenter presenter;
    private readonly Random random;
    private readonly Action<Exception>? onRecoverableError;
    private readonly IPlaybackClock clock;
    private readonly TimeSpan failureRetry;
    private readonly IShuffleStateStore? shuffleStore;

    public Slideshow(IPhotoSource source, IPhotoPresenter presenter, Random? random = null,
        Action<Exception>? onRecoverableError = null, IPlaybackClock? clock = null,
        TimeSpan? failureRetry = null, IShuffleStateStore? shuffleStore = null)
    {
        this.source = source;
        this.shuffleStore = shuffleStore;
        this.presenter = presenter;
        this.random = random ?? Random.Shared;
        this.onRecoverableError = onRecoverableError;
        this.clock = clock ?? new PlaybackClock();
        this.failureRetry = failureRetry ?? TimeSpan.FromSeconds(30);
        if (this.failureRetry <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(failureRetry));
    }

    public async Task RunAsync(PlaybackOptions options, CancellationToken cancellationToken)
    {
        options.Validate();
        PreparedPhoto? current = null;
        IReadOnlyList<Photo> photos = Array.Empty<Photo>();
        string? currentId = null;
        string? cursor = null;
        ShuffleState? saved = null;
        try { if (options.Shuffle) saved = shuffleStore?.Load(); }
        catch (Exception ex) { onRecoverableError?.Invoke(ex); }
        var cycle = new ShuffleCycle(random, saved);
        var rejected = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
        TimeSpan nextRefresh = clock.Now;
        TimeSpan holdUntil = clock.Now;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (clock.Now >= nextRefresh)
                {
                    try
                    {
                        photos = (await source.ListAsync(cancellationToken).ConfigureAwait(false))
                            .GroupBy(photo => photo.Id, StringComparer.Ordinal).Select(group => group.First()).ToArray();
                        cycle.Reconcile(photos);
                        cancellationToken.ThrowIfCancellationRequested();
                        nextRefresh = clock.Now + options.RefreshInterval;
                        var ids = photos.Select(photo => photo.Id).ToHashSet(StringComparer.Ordinal);
                        foreach (string id in rejected.Keys.Where(id => !ids.Contains(id)).ToArray())
                            rejected.Remove(id);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        onRecoverableError?.Invoke(ex);
                        if (current is null)
                            await presenter.ShowEmptyAsync(cancellationToken).ConfigureAwait(false);
                        nextRefresh = clock.Now + TimeSpan.FromSeconds(10);
                    }
                }

                if (photos.Count == 0)
                {
                    if (current is null) await presenter.ShowEmptyAsync(cancellationToken).ConfigureAwait(false);
                    await DelayUntilAsync(nextRefresh, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (clock.Now < holdUntil)
                {
                    await DelayUntilAsync(holdUntil < nextRefresh ? holdUntil : nextRefresh,
                        cancellationToken).ConfigureAwait(false);
                    continue;
                }

                foreach (string id in rejected.Where(pair => pair.Value <= clock.Now)
                    .Select(pair => pair.Key).ToArray()) rejected.Remove(id);
                var eligible = photos.Where(photo => !rejected.ContainsKey(photo.Id)).ToArray();
                if (eligible.Length == 0 || (current is not null &&
                    eligible.All(photo => photo.Id == currentId)))
                {
                    if (current is null) await presenter.ShowEmptyAsync(cancellationToken).ConfigureAwait(false);
                    TimeSpan wake = rejected.Count == 0 ? nextRefresh : rejected.Values.Min();
                    await DelayUntilAsync(wake < nextRefresh ? wake : nextRefresh, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                // Keep the attempted cursor separate from the photo that remains visible.
                Photo next = options.Shuffle ? cycle.Next(eligible) :
                    ChooseSequential(photos, cursor, rejected);
                cursor = next.Id;
                PreparedPhoto? prepared = null;
                try
                {
                    prepared = await source.PrepareAsync(next, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (current is null)
                        await presenter.ShowAsync(prepared, cancellationToken).ConfigureAwait(false);
                    else
                        await presenter.TransitionAsync(current, prepared, options.Transition,
                            options.TransitionDuration, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    await ReleaseAsync(prepared).ConfigureAwait(false);
                    throw;
                }
                catch (Exception ex)
                {
                    await ReleaseAsync(prepared).ConfigureAwait(false);
                    onRecoverableError?.Invoke(ex);
                    rejected[next.Id] = clock.Now + failureRetry;
                    continue;
                }

                var outgoing = current;
                current = prepared;
                currentId = next.Id;
                if (options.Shuffle)
                {
                    cycle.Presented(next.Id);
                    try { shuffleStore?.Save(cycle.Snapshot()); }
                    catch (Exception ex) { onRecoverableError?.Invoke(ex); }
                }
                holdUntil = clock.Now + options.Hold;
                await ReleaseAsync(outgoing).ConfigureAwait(false);
            }
        }
        finally
        {
            await ReleaseAsync(current).ConfigureAwait(false);
        }
    }

    private Task DelayUntilAsync(TimeSpan until, CancellationToken token) =>
        clock.DelayAsync(until > clock.Now ? until - clock.Now : TimeSpan.FromMilliseconds(10), token);

    private async ValueTask ReleaseAsync(PreparedPhoto? photo)
    {
        if (photo is null) return;
        try { await photo.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { onRecoverableError?.Invoke(ex); }
    }

    private static Photo ChooseSequential(IReadOnlyList<Photo> photos, string? cursor,
        Dictionary<string, TimeSpan> rejected)
    {
        int start = -1;
        for (int i = 0; i < photos.Count; i++) if (photos[i].Id == cursor) { start = i; break; }
        for (int offset = 1; offset <= photos.Count; offset++)
        {
            Photo next = photos[(start + offset) % photos.Count];
            if (!rejected.ContainsKey(next.Id)) return next;
        }
        throw new InvalidOperationException("No eligible photo");
    }

    public static Photo Choose(IReadOnlyList<Photo> photos, string? currentId,
        bool shuffle, Random random)
    {
        if (photos.Count == 0) throw new ArgumentException("Catalog is empty", nameof(photos));
        if (!shuffle)
        {
            int index = -1;
            for (int i = 0; i < photos.Count; i++)
                if (photos[i].Id == currentId) { index = i; break; }
            return photos[(index + 1) % photos.Count];
        }

        // Select uniformly among every eligible entry, including after a catalog refresh.
        int choices = 0;
        foreach (var photo in photos) if (photo.Id != currentId) choices++;
        if (choices == 0) return photos[0];
        int chosen = random.Next(choices);
        foreach (var photo in photos)
            if (photo.Id != currentId && chosen-- == 0) return photo;
        throw new InvalidOperationException("Photo selection failed");
    }
}

public interface IPlaybackClock
{
    TimeSpan Now { get; }
    Task DelayAsync(TimeSpan duration, CancellationToken cancellationToken);
}

internal sealed class PlaybackClock : IPlaybackClock
{
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    public TimeSpan Now => elapsed.Elapsed;
    public Task DelayAsync(TimeSpan duration, CancellationToken cancellationToken) =>
        Task.Delay(duration, cancellationToken);
}
