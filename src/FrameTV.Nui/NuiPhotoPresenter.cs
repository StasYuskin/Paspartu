using FrameTV.Core;
using FrameTV.Sources;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace FrameTV.Nui;

internal sealed class NuiPhotoPresenter : IPhotoPresenter, IDisposable
{
    private readonly UiDispatcher dispatcher;
    private readonly View preparationRoot;
    private readonly View screen;
    private readonly Action? onEmpty;
    private readonly PhotoCache frameCache;
    private readonly HashSet<Frame> frames = new();
    private readonly HashSet<Motion> motions = new();
    private Frame? current;
    private bool disposed;
    private readonly List<View> borderViews = new();
    private (BorderKind Kind, int Width)? shownBorder;
    public BorderKind Border { private get; set; }
    public int BorderPercent { private get; set; } = 3;

    public NuiPhotoPresenter(UiDispatcher dispatcher, bool fit = false, Action? onEmpty = null,
        string? cacheDirectory = null)
    {
        this.dispatcher = dispatcher;
        var layer = Window.Default.GetDefaultLayer();
        var size = Window.Default.Size;
        // Capture exclusivity ends independently of PNG decode. Keep all preparation
        // behind an opaque screen for its entire lifetime, including capture teardown.
        preparationRoot = new View { SizeWidth = size.Width, SizeHeight = size.Height };
        layer.Add(preparationRoot);
        screen = new View
        {
            SizeWidth = size.Width, SizeHeight = size.Height,
            BackgroundColor = Color.Black,
            ClippingMode = ClippingModeType.ClipChildren,
        };
        layer.Add(screen);
        Fit = fit;
        this.onEmpty = onEmpty;
        frameCache = new PhotoCache(cacheDirectory ?? System.IO.Path.Combine(System.IO.Path.GetTempPath(), "frametv-composites"));
    }

    // Configured on the UI thread before a serialized playback run starts.
    public bool Fit { private get; set; }
    public bool Mat { private get; set; }
    public bool FlattenFrames { private get; set; }

    internal static Color PhotoBackground(bool fit, BorderKind border, bool legacyMat)
    {
        if (fit && border != BorderKind.Off)
            return border == BorderKind.White ? Color.White : Color.Black;
        return legacyMat ? new Color(0.72f, 0.70f, 0.66f, 1f) : Color.Black;
    }

    internal Action? FrameShown { get; set; }

    public async Task ShowAsync(PreparedPhoto photo, CancellationToken token)
    {
        Frame next = await LoadAsync(photo.LocalPath, token).ConfigureAwait(false);
        try
        {
            await dispatcher.InvokeAsync(() =>
            {
                EnsureOpen(token);
                ShowBorder(next);
                next.Visual.Opacity = 1f;
                Frame? old = current;
                current = next;
                Release(old);
                FrameShown?.Invoke();
            }).ConfigureAwait(false);
        }
        catch
        {
            await CleanupAsync(() => { if (!ReferenceEquals(current, next)) Release(next); }).ConfigureAwait(false);
            throw;
        }
    }

    public async Task TransitionAsync(PreparedPhoto outgoing, PreparedPhoto incoming,
        TransitionKind kind, TimeSpan duration, CancellationToken token)
    {
        Frame next = await LoadAsync(incoming.LocalPath, token).ConfigureAwait(false);
        Motion? motion = null;
        try
        {
            await dispatcher.InvokeAsync(() =>
            {
                EnsureOpen(token);
                Frame old = current ?? throw new InvalidOperationException("Current image missing");
                if (kind == TransitionKind.Cut)
                {
                    ShowBorder(next);
                    next.Visual.Opacity = 1f;
                    current = next;
                    Release(old);
                    return;
                }
                if (!old.Flattened || !next.Flattened)
                    throw new InvalidOperationException("Opacity transitions require composited frames");
                RaiseBorder();
                int milliseconds = checked((int)duration.TotalMilliseconds);
                motion = new Motion(milliseconds);
                motions.Add(motion);
                if (kind == TransitionKind.Crossfade)
                    motion.Animation.AnimateTo(next.Visual, "Opacity", 1f, 0, milliseconds);
                else if (kind == TransitionKind.FadeThroughBlack)
                {
                    int midpoint = milliseconds / 2;
                    motion.Animation.AnimateTo(old.Visual, "Opacity", 0f, 0, midpoint);
                    motion.Animation.AnimateTo(next.Visual, "Opacity", 1f, midpoint, milliseconds);
                }
                else throw new ArgumentOutOfRangeException(nameof(kind));
                motion.Animation.Play();
            }).ConfigureAwait(false);
            if (motion is not null)
                await motion.Done.Task.WaitAsync(duration + TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            await dispatcher.InvokeAsync(() =>
            {
                EnsureOpen(token);
                Frame? old = current;
                current = next;
                next.Visual.Opacity = 1f;
                if (!ReferenceEquals(old, next)) Release(old);
                Release(motion);
            }).ConfigureAwait(false);
        }
        catch
        {
            await CleanupAsync(() =>
            {
                Release(motion);
                if (!ReferenceEquals(current, next)) Release(next);
                if (current is not null) current.Visual.Opacity = 1f;
            }).ConfigureAwait(false);
            throw;
        }
    }

    public Task ShowEmptyAsync(CancellationToken token) => dispatcher.InvokeAsync(() =>
    {
        EnsureOpen(token);
        onEmpty?.Invoke();
    });

    private async Task<Frame> LoadAsync(string path, CancellationToken token)
    {
        Frame? frame = null;
        try
        {
            await dispatcher.InvokeAsync(() =>
            {
                EnsureOpen(token);
                var layout = BorderLayout.Calculate((int)Window.Default.Size.Width,
                    (int)Window.Default.Size.Height, Border, BorderPercent);
                frame = new Frame(Fit, Mat, frameCache, layout, Border);
                frames.Add(frame);
                (FlattenFrames ? preparationRoot : screen).Add(frame.Visual);
                RaiseBorder();
                frame.SourceImage.ResourceUrl = path;
                frame.CheckSource();
            }).ConfigureAwait(false);
            Frame created = frame!;
            await created.Decoded.Task.WaitAsync(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
            if (FlattenFrames)
            {
                await dispatcher.InvokeAsync(() =>
                {
                    EnsureOpen(token);
                    // This firmware's in-memory capture URLs are unusable. Capture into the
                    // shared bounded cache, then use the proven NUI PNG loading path.
                    created.StartCapture();
                }).ConfigureAwait(false);
                await created.Captured.Task.WaitAsync(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                await dispatcher.InvokeAsync(() =>
                {
                    EnsureOpen(token);
                    created.CreateOutput(screen);
                    RaiseBorder();
                }).ConfigureAwait(false);
                await created.OutputReady.Task.WaitAsync(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                await dispatcher.InvokeAsync(() =>
                {
                    EnsureOpen(token);
                    created.ReleaseSource();
                }).ConfigureAwait(false);
            }
            return created;
        }
        catch
        {
            if (frame is not null) await CleanupAsync(() => Release(frame)).ConfigureAwait(false);
            throw;
        }
    }

    private void EnsureOpen(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (disposed) throw new ObjectDisposedException(nameof(NuiPhotoPresenter));
    }

    private async Task CleanupAsync(Action action)
    {
        try { await dispatcher.InvokeAsync(() => { if (!disposed) action(); }).ConfigureAwait(false); }
        catch (ObjectDisposedException) { /* Dispose already released all tracked native objects. */ }
    }

    private void Release(Frame? frame)
    {
        if (frame is not null && frames.Remove(frame)) frame.Dispose();
    }

    private void Release(Motion? motion)
    {
        if (motion is not null && motions.Remove(motion)) motion.Dispose();
    }

    public void CancelPending()
    {
        foreach (Motion motion in motions.ToArray()) Release(motion);
        foreach (Frame frame in frames.Where(frame => !ReferenceEquals(frame, current)).ToArray()) Release(frame);
        if (current is not null) current.Visual.Opacity = 1f;
    }

    private void RaiseBorder()
    {
        foreach (View view in borderViews) view.RaiseToTop();
    }

    private void ShowBorder(Frame frame)
    {
        var key = (frame.Border, frame.Layout.Inset);
        if (shownBorder == key) { RaiseBorder(); return; }
        foreach (View view in borderViews) view.Dispose();
        borderViews.Clear();
        shownBorder = key;
        int b = frame.Layout.Inset;
        if (b == 0) return;
        int w = (int)Window.Default.Size.Width, h = (int)Window.Default.Size.Height;
        foreach (var rectangle in new[] { (0, 0, w, b), (0, h - b, w, b),
            (0, b, b, h - 2 * b), (w - b, b, b, h - 2 * b) })
        {
            var view = new View
            {
                PositionX = rectangle.Item1, PositionY = rectangle.Item2,
                SizeWidth = rectangle.Item3, SizeHeight = rectangle.Item4,
                BackgroundColor = frame.Border == BorderKind.White ? Color.White : Color.Black,
            };
            borderViews.Add(view);
            screen.Add(view);
        }
        RaiseBorder();
    }

    public void Clear()
    {
        foreach (Motion motion in motions.ToArray()) Release(motion);
        foreach (Frame frame in frames.ToArray()) Release(frame);
        current = null;
        foreach (View view in borderViews) view.Dispose();
        borderViews.Clear();
        shownBorder = null;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Clear();
        preparationRoot.Dispose();
        screen.Dispose();
    }

    private sealed class Motion : IDisposable
    {
        public Animation Animation { get; }
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Motion(int milliseconds)
        {
            Animation = new Animation(milliseconds) { EndAction = Animation.EndActions.StopFinal };
            Animation.Finished += OnFinished;
        }
        private void OnFinished(object? sender, EventArgs e) => Done.TrySetResult();
        public void Dispose()
        {
            Animation.Finished -= OnFinished;
            Animation.Stop();
            Animation.Dispose();
            Done.TrySetCanceled();
        }
    }

    private sealed class Frame : IDisposable
    {
        private View? source;
        public ImageView SourceImage { get; }
        private ImageView? output;
        private Capture? capture;
        private readonly PhotoCache cache;
        private PreparedPhoto? captureFile;
        private readonly Color background;
        public BorderLayout Layout { get; }
        public BorderKind Border { get; }
        public View Visual => output ?? source ?? throw new ObjectDisposedException(nameof(Frame));
        public bool Flattened => output is not null;
        public TaskCompletionSource Decoded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Captured { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource OutputReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Frame(bool fit, bool mat, PhotoCache cache, BorderLayout layout, BorderKind border)
        {
            this.cache = cache;
            Layout = layout;
            Border = border;
            background = PhotoBackground(fit, border, mat);
            source = new View
            {
                PositionX = layout.Inset, PositionY = layout.Inset,
                SizeWidth = layout.Width, SizeHeight = layout.Height,
                ClippingMode = ClippingModeType.ClipChildren,
                BackgroundColor = background,
                Opacity = 0f,
            };
            SourceImage = new ImageView
            {
                WidthResizePolicy = ResizePolicyType.FillToParent,
                HeightResizePolicy = ResizePolicyType.FillToParent,
                FittingMode = fit ? FittingModeType.ShrinkToFit : FittingModeType.ScaleToFill,
                OrientationCorrection = true,
            };
            SourceImage.ResourceReady += OnSourceReady;
            source.Add(SourceImage);
        }

        private void OnSourceReady(object? sender, ImageView.ResourceReadyEventArgs e) => CheckSource();
        public void CheckSource() => Check(SourceImage, Decoded);

        private static void Check(ImageView image, TaskCompletionSource done)
        {
            if (image.LoadingStatus == ImageView.LoadingStatusType.Ready) done.TrySetResult();
            else if (image.LoadingStatus == ImageView.LoadingStatusType.Failed)
                done.TrySetException(new InvalidDataException("NUI image decode failed"));
        }

        public void StartCapture()
        {
            var size = new Size(Layout.Width, Layout.Height);
            long maximumBytes = checked((long)size.Width * (long)size.Height * 4 + 1024 * 1024);
            captureFile = cache.ReserveExternal(new Photo("composited-frame"), ".png", maximumBytes);
            capture = new Capture { IsExclusive = true };
            capture.Finished += OnCaptured;
            source!.PositionX = source.PositionY = 0;
            source.Opacity = 1f;
            capture.Start(source, size, captureFile.LocalPath, background);
        }

        private void OnCaptured(object? sender, CaptureFinishedEventArgs e)
        {
            // Hide synchronously, before any continuation or capture cleanup can make
            // this raw source eligible for the normal on-screen render task again.
            if (source is not null) source.Opacity = 0f;
            if (e.Success) Captured.TrySetResult();
            else Captured.TrySetException(new InvalidOperationException("Native frame compositing failed"));
        }

        public void CreateOutput(View screen)
        {
            cache.ConfirmExternalWrite(captureFile!);
            output = new ImageView
            {
                PositionX = Layout.Inset, PositionY = Layout.Inset,
                SizeWidth = Layout.Width, SizeHeight = Layout.Height,
                Opacity = 0f,
            };
            output.ResourceReady += OnOutputReady;
            screen.Add(output);
            output.ResourceUrl = captureFile!.LocalPath;
            Check(output, OutputReady);
        }

        private void OnOutputReady(object? sender, ImageView.ResourceReadyEventArgs e) => Check(output!, OutputReady);

        public void ReleaseSource()
        {
            if (source is not null) source.Opacity = 0f;
            if (capture is not null)
            {
                capture.Finished -= OnCaptured;
                capture.Dispose();
                capture = null;
            }
            if (source is not null)
            {
                SourceImage.ResourceReady -= OnSourceReady;
                SourceImage.Dispose();
                source.Dispose();
                source = null;
            }
        }

        public void Dispose()
        {
            ReleaseSource();
            if (output is not null)
            {
                output.ResourceReady -= OnOutputReady;
                output.Dispose();
                output = null;
            }
            if (captureFile is not null)
            {
                try { captureFile.DisposeAsync().GetAwaiter().GetResult(); }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                { /* Unreferenced files are reclaimed by the cache on the next write/startup. */ }
                captureFile = null;
            }
            Decoded.TrySetCanceled();
            Captured.TrySetCanceled();
            OutputReady.TrySetCanceled();
        }
    }
}
