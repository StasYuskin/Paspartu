using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace FrameTV.App;

internal sealed class PlaybackOverlay : IDisposable
{
    private readonly OverlayState state = new();
    private readonly View root = new() { SizeWidth = 1920, SizeHeight = 1080,
        BackgroundColor = new Color(0, 0, 0, .46f) };
    private readonly View card = new() { PositionX = 500, PositionY = 380,
        SizeWidth = 920, SizeHeight = 320, BackgroundColor = Color.White, CornerRadius = 20f };
    private readonly TextLabel title, detail, no, yes;
    private readonly Tizen.NUI.Timer timer = new(150);
    private readonly Color pale = new(.90f, .90f, .90f, 1);

    public PlaybackOverlay()
    {
        Window.Default.GetDefaultLayer().Add(root);
        root.Add(card);
        title = Label(40, 34, 840, 74, 44);
        detail = Label(20, 111, 880, 56, 28);
        no = Label(168, 201, 280, 78, 32);
        yes = Label(472, 201, 280, 78, 32);
        yes.Text = "Yes";
        timer.Tick += (_, _) => { bool more = state.Tick(Environment.TickCount64); Render(); return more; };
        root.Hide();
    }

    private TextLabel Label(int x, int y, int w, int h, int size)
    {
        var label = new TextLabel { PositionX = x, PositionY = y, SizeWidth = w, SizeHeight = h,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            TextColor = Color.Black, PixelSize = size, CornerRadius = 8f };
        card.Add(label);
        return label;
    }

    public bool Confirming => state.Current == Notice.Exit;
    public void Start() { state.Start(Environment.TickCount64); Refresh(); }
    public void Reset() { state.Reset(); Refresh(); }
    public void FrameReady() { state.FrameReady(); Refresh(); }
    public void Confirm() { state.Confirm(); Refresh(); }
    public void Warn(Notice type) { state.Warn(type, Environment.TickCount64); Refresh(); }

    public KeyResult Key(string key)
    {
        var result = state.Key(key);
        if (result != KeyResult.Pass) Refresh();
        return result;
    }

    public void Refresh()
    {
        timer.Stop();
        if (state.Tick(Environment.TickCount64)) timer.Start();
        Render();
    }

    private void Render()
    {
        if (state.Current == Notice.None) { root.Hide(); return; }
        (title.Text, detail.Text) = state.Current switch
        {
            Notice.Exit => ("Exit Paspartu?", "Choose Yes to close the slideshow."),
            Notice.Loading => ("Loading photos…", "Press OK to open settings."),
            Notice.Offline => ("Network disconnected", "Check your TV connection. Included paintings work offline."),
            Notice.Updates => ("Artwork update unavailable", "You can still view the included paintings."),
            _ => ("Photo source unavailable", "Check your connection and photo server.")
        };
        if (Confirming) yes.Show(); else yes.Hide();
        if (state.Current == Notice.Loading) no.Hide(); else no.Show();
        no.PositionX = Confirming ? 168 : 320;
        no.Text = Confirming ? "No" : "OK";
        no.TextColor = state.Yes ? Color.Black : Color.White;
        no.BackgroundColor = state.Yes ? pale : Color.Black;
        yes.TextColor = state.Yes ? Color.White : Color.Black;
        yes.BackgroundColor = state.Yes ? Color.Black : pale;
        root.Show();
        root.RaiseToTop();
    }

    public void Dispose()
    {
        timer.Stop();
        timer.Dispose();
        foreach (View view in new View[] { yes, no, detail, title, card, root }) view.Dispose();
    }
}
