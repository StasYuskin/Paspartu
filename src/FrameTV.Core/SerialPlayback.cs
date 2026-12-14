namespace FrameTV.Core;

// A request owns its token before it can start. Replacements wait for prior cleanup.
public sealed class SerialPlayback : IDisposable
{
    private readonly object gate = new();
    private CancellationTokenSource? current;
    private Task completion = Task.CompletedTask;
    private bool disposed;

    public Task Completion { get { lock (gate) return completion; } }

    public Task Replace(Func<CancellationToken, Task> run)
    {
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(SerialPlayback));
            current?.Cancel();
            var stop = new CancellationTokenSource();
            Task previous = completion;
            current = stop;
            completion = Task.Run(async () =>
            {
                try
                {
                    try { await previous.ConfigureAwait(false); } catch { /* Previous owner reported its failure. */ }
                    stop.Token.ThrowIfCancellationRequested();
                    await run(stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                finally
                {
                    lock (gate)
                    {
                        if (ReferenceEquals(current, stop)) current = null;
                        stop.Dispose();
                    }
                }
            });
            return completion;
        }
    }

    public void Stop() { lock (gate) current?.Cancel(); }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            current?.Cancel();
        }
    }
}
