namespace FrameTV.App;

internal enum Notice { None, Loading, Offline, Server, Updates, Exit }
internal enum KeyResult { Pass, Handled, Exit }

internal sealed class OverlayState
{
    public Notice Current { get; private set; }
    public bool Yes { get; private set; }
    private bool loading;
    private long loadingAt;
    private long hideAt;
    private long nextWarning;

    public void Start(long now)
    {
        Reset();
        loading = true;
        loadingAt = now + 450;
        nextWarning = now;
    }

    public void Reset()
    {
        loading = Yes = false;
        Current = Notice.None;
    }

    public void FrameReady()
    {
        loading = false;
        if (Current == Notice.Loading) Current = Notice.None;
    }

    public void Warn(Notice type, long now)
    {
        if (Current == Notice.Exit || (type != Notice.Offline && now < nextWarning)) return;
        Current = type;
        hideAt = now + 8000;
        nextWarning = now + 60000;
    }

    public bool Tick(long now)
    {
        if (Current is Notice.Offline or Notice.Server or Notice.Updates && now >= hideAt)
            Current = Notice.None;
        if (Current == Notice.None && loading && now >= loadingAt) Current = Notice.Loading;
        return (loading && Current == Notice.None) || Current is Notice.Offline or Notice.Server or Notice.Updates;
    }

    public void Confirm()
    {
        Current = Notice.Exit;
        Yes = false;
    }

    public KeyResult Key(string key)
    {
        if (Current is Notice.None or Notice.Loading) return KeyResult.Pass;
        if (Current == Notice.Exit)
        {
            if (key is "Left" or "Right") Yes = key == "Right";
            if (Yes && key is "Return" or "KP_Enter") return KeyResult.Exit;
        }
        if (key is "Return" or "KP_Enter" or "XF86Back" or "Escape")
        {
            Current = Notice.None;
            Yes = false;
        }
        return KeyResult.Handled;
    }
}
