using Tizen.NUI;

namespace FrameTV.Nui;

// All NUI objects are touched only by the timer's UI-thread callback.
internal sealed class UiDispatcher : IDisposable
{
    private readonly object gate = new();
    private readonly Queue<(Action Action, TaskCompletionSource Done)> queue = new();
    private readonly Tizen.NUI.Timer timer;
    private bool disposed;
    private readonly int uiThread = Environment.CurrentManagedThreadId;

    public UiDispatcher()
    {
        timer = new Tizen.NUI.Timer(20);
        timer.Tick += OnTick;
        timer.Start();
    }

    public Task InvokeAsync(Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            if (disposed) return Task.FromException(new ObjectDisposedException(nameof(UiDispatcher)));
            if (Environment.CurrentManagedThreadId != uiThread)
            {
                queue.Enqueue((action, done));
                return done.Task;
            }
        }
        try { action(); done.TrySetResult(); }
        catch (Exception ex) { done.TrySetException(ex); }
        return done.Task;
    }

    private bool OnTick(object sender, Tizen.NUI.Timer.TickEventArgs e)
    {
        for (int count = 0; count < 64; count++)
        {
            (Action Action, TaskCompletionSource Done) work;
            lock (gate)
            {
                if (queue.Count == 0) break;
                work = queue.Dequeue();
            }
            try { work.Action(); work.Done.TrySetResult(); }
            catch (Exception ex) { work.Done.TrySetException(ex); }
        }
        return true;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            while (queue.Count > 0)
                queue.Dequeue().Done.TrySetException(new ObjectDisposedException(nameof(UiDispatcher)));
        }
        timer.Tick -= OnTick;
        timer.Stop();
        timer.Dispose();
    }
}
