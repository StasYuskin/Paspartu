using System.Net.NetworkInformation;
using FrameTV.Core;
using FrameTV.Sources;
using FrameTV.Sources.Smb;
using FrameTV.Nui;
using Tizen.NUI;
using Path = System.IO.Path;

namespace FrameTV.App;

internal sealed class Program : NUIApplication
{
    private AppSettings settings = new();
    private PlaybackOverlay? overlay;
    private bool watchingNetwork;
    private SettingsPanel? panel;
    private UiDispatcher? dispatcher;
    private NuiPhotoPresenter? presenter;
    private ConfigurationService? configuration;
    private readonly Secrets secrets = new();
    private readonly SerialPlayback playback = new();
    private string cacheRoot = string.Empty;
    private string shuffleRoot = string.Empty;
    private string natureRoot = string.Empty;
    private string natureUpdatesRoot = string.Empty;
    private CancellationTokenSource? saveStop;
    private int saveGeneration;
    private bool saving;
    private bool foreground;
    private bool terminating;
    private string lastError = string.Empty;

    protected override void OnCreate()
    {
        base.OnCreate();
        string data = Tizen.Applications.Application.Current.DirectoryInfo.Data;
        string cache = Tizen.Applications.Application.Current.DirectoryInfo.Cache;
        cacheRoot = Path.Combine(cache, "frame-cache-v2");
        shuffleRoot = Path.Combine(data, "shuffle-v1");
        natureRoot = Path.Combine(Tizen.Applications.Application.Current.DirectoryInfo.Resource, "nature");
        natureUpdatesRoot = Path.Combine(data, "nature-updates-v1");
        settings = SettingsFile.Load(data);
        configuration = new ConfigurationService(secrets, next => SettingsFile.Save(data, next),
            ex => lastError = "Credential cleanup: " + ex.GetType().Name);
        Window.Default.BackgroundColor = Color.Black;
        dispatcher = new UiDispatcher();
        presenter = new NuiPhotoPresenter(dispatcher, onEmpty: () =>
            OpenSettings("Source unavailable or no usable photos. " +
                (lastError.Length == 0 ? "Check the source and press Back to retry." : lastError)), cacheDirectory: cacheRoot);
        IReadOnlyList<string> credits = Array.Empty<string>();
        try { credits = new NaturePhotoSource(natureRoot).Credits; }
        catch (Exception ex) { lastError = "Artwork collection: " + Describe(ex); }
        panel = new SettingsPanel(settings, credits, () => NatureLibrary.Status(natureUpdatesRoot));
        overlay = new PlaybackOverlay();
        presenter.FrameShown = overlay.FrameReady;
        try
        {
            NetworkChange.NetworkAvailabilityChanged += AvailabilityChanged;
            watchingNetwork = true;
        }
        catch (Exception) { /* Source operations also report failures on unsupported runtimes. */ }
        Window.Default.KeyEvent += OnKeyEvent;
        foreground = true;
        try
        {
            PhotoCache.ClearInactive(cacheRoot);
            RemoveLegacyCache(cache);
        }
        catch (Exception ex) { lastError = "Cache cleanup: " + ex.GetType().Name; }
        if (ReadyForPlayback()) RequestPlayback();
        else OpenSettings("Configure a source and enter its credential. Press Back to connect.");
    }

    private static void ValidateConnection(AppSettings value, bool requireAlbum)
    {
        value.Validate();
        if (value.Source == "Immich")
        {
            ImmichPhotoSource.ValidateOrigin(new Uri(value.ImmichOrigin), value.HttpPermitted);
            if (requireAlbum && !Guid.TryParse(value.ImmichAlbumId, out _))
                throw new ArgumentException("Select an Immich album.");
        }
        else if (value.Source == "SMB") _ = SmbLocation.Parse(value.SmbUrl);
        if (value.Source != "Nature") _ = CredentialIdentity.For(value);
    }

    private bool ReadyForPlayback()
    {
        try
        {
            ValidateConnection(settings, requireAlbum: true);
            _ = configuration!.ResolveSecret(settings);
            return true;
        }
        catch { return false; }
    }

    private void AvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args)
    {
        if (!args.IsAvailable) _ = PostUiAsync(() =>
        {
            if (foreground && panel?.Editing == false) overlay?.Warn(Notice.Offline);
        });
    }

    private void OpenSettings(string message)
    {
        if (terminating || !foreground || panel is null) return;
        playback.Stop();
        if (!panel.Visible) panel.BeginEdit(settings);
        panel.SetStatus(message);
        panel.Show();
        overlay?.FrameReady();
    }

    private void OnKeyEvent(object? sender, Window.KeyEventArgs e)
    {
        if (terminating || e.Key.State != Tizen.NUI.Key.StateType.Down || panel is null) return;
        string key = e.Key.KeyPressedName;
        // System keys (including mute/volume) never enter app navigation or field processing.
        if (key is not ("Up" or "Down" or "Left" or "Right" or "Return" or "KP_Enter" or "XF86Back" or "Escape")) return;
        try
        {
            var result = overlay!.Key(key);
            if (result == KeyResult.Exit) { Exit(); return; }
            if (result == KeyResult.Handled) return;
            if (panel.Visible)
            {
                if (panel.Editing)
                {
                    if (key is "XF86Back" or "Escape") panel.EndEditing();
                    return; // The native text field/keyboard owns its navigation keys.
                }
                if (key is "XF86Back" or "Escape")
                {
                    if (!saving && panel.SourceEdited)
                    {
                        _ = RunSettingsActionAsync(SettingsAction.Save);
                        return;
                    }
                    CancelSave();
                    panel.BeginEdit(settings);
                    if (ReadyForPlayback()) { panel.Hide(); RequestPlayback(); }
                    else overlay.Confirm();
                    return;
                }
                if (saving) return;
                SettingsAction action = panel.HandleKey(key);
                if (action == SettingsAction.DiscardSource)
                {
                    panel.BeginEdit(settings);
                    panel.SetStatus("Saved source restored.");
                    return;
                }
                if (action == SettingsAction.ApplyDisplayOptions)
                {
                    try { settings = configuration!.ApplyDisplayOptions(settings, panel.ReadDraft()); }
                    catch
                    {
                        panel.RestoreDisplayOptions(settings);
                        throw;
                    }
                    panel.SetStatus(string.Empty);
                    return;
                }
                if (action == SettingsAction.OpenMuseum)
                {
                    var control = new Tizen.Applications.AppControl
                    {
                        Operation = "http://tizen.org/appcontrol/operation/view",
                        Uri = "https://www.nga.gov/",
                    };
                    try { Tizen.Applications.AppControl.SendLaunchRequest(control); }
                    catch { panel.SetStatus("Open https://www.nga.gov/ on your phone or computer. This TV could not open the link."); }
                    return;
                }
                if (action != SettingsAction.None) _ = RunSettingsActionAsync(action);
            }
            else if (key is "Return" or "KP_Enter")
                OpenSettings(lastError.Length == 0 ? string.Empty :
                    "Last source error: " + lastError);
            else if (key is "XF86Back" or "Escape") overlay.Confirm();
        }
        catch (Exception ex) { panel.SetStatus("Settings error: " + Describe(ex)); }
    }

    private async Task RunSettingsActionAsync(SettingsAction action)
    {
        if (saving || terminating || !foreground || panel is null || configuration is null || dispatcher is null) return;
        var stop = new CancellationTokenSource();
        CancellationToken token = stop.Token;
        int generation = ++saveGeneration;
        saveStop = stop;
        saving = true;
        try
        {
            AppSettings draft = panel.ReadDraft();
            string candidate = panel.CandidateSecret;
            panel.SetStatus(action == SettingsAction.Save ? "Checking source and saving settings..." : "Working...");
            if (action is SettingsAction.Save or SettingsAction.Diagnostics)
            {
                ValidateConnection(draft, requireAlbum: false);
                string secret = configuration.ResolveSecret(draft, candidate);
                string details = await VerifySourceAsync(draft, secret, token,
                    action == SettingsAction.Diagnostics).ConfigureAwait(false);
                if (action == SettingsAction.Diagnostics)
                {
                    await PostUiAsync(() =>
                    {
                        if (generation == saveGeneration && !token.IsCancellationRequested) panel.SetStatus(details);
                    }).ConfigureAwait(false);
                    return;
                }
            }
            await playback.Completion.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (action != SettingsAction.Save)
            {
                await dispatcher.InvokeAsync(() =>
                {
                    token.ThrowIfCancellationRequested();
                    if (!terminating && foreground && generation == saveGeneration &&
                        settings.Source == draft.Source &&
                        action is SettingsAction.EraseCredential or SettingsAction.ResetSource)
                        presenter?.Clear();
                }).ConfigureAwait(false);
                await Task.Run(() => PhotoCache.ClearInactive(cacheRoot), token).ConfigureAwait(false);
            }
            await dispatcher.InvokeAsync(() =>
            {
                // This check belongs inside the queued callback, before the commit point.
                token.ThrowIfCancellationRequested();
                if (terminating || !foreground || generation != saveGeneration || !ReferenceEquals(saveStop, stop)) return;
                if (action == SettingsAction.ClearCache)
                {
                    panel.SetStatus("Inactive cached photos cleared.");
                    return;
                }
                if (action == SettingsAction.Save)
                {
                    settings = configuration.Commit(draft, candidate, token);
                    panel.ClearCandidateSecret();
                    panel.Hide();
                    lastError = string.Empty;
                    TryPruneSecrets();
                    RequestPlayback();
                }
                else
                {
                    DeleteSourceShuffle(settings, draft.Source);
                    settings = configuration.Forget(settings, draft.Source, action == SettingsAction.ResetSource);
                    if (action == SettingsAction.ResetSource && settings.Source == "Nature")
                    {
                        panel.ClearCandidateSecret();
                        panel.Hide();
                        lastError = string.Empty;
                        TryPruneSecrets();
                        RequestPlayback();
                        return;
                    }
                    AppSettings view = settings.Copy();
                    view.Source = draft.Source;
                    panel.BeginEdit(view);
                    panel.Show();
                    panel.SetStatus(action == SettingsAction.ResetSource ? "Source removed." :
                        "Credential erased. Enter a replacement to play.");
                    TryPruneSecrets();
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            await PostUiAsync(() =>
            {
                if (generation == saveGeneration && !token.IsCancellationRequested)
                    panel.SetStatus("Settings: " + Describe(ex));
            }).ConfigureAwait(false);
        }
        finally
        {
            await PostUiAsync(() =>
            {
                if (ReferenceEquals(saveStop, stop)) { saveStop = null; saving = false; }
            }).ConfigureAwait(false);
            stop.Dispose();
        }
    }

    private async Task<string> VerifySourceAsync(AppSettings draft, string secret, CancellationToken token, bool diagnostics = false)
    {
        if (draft.Source == "Nature")
        {
            var nature = new NaturePhotoSource(natureRoot);
            var photos = await nature.ListAsync(token).ConfigureAwait(false);
            await using var first = await nature.PrepareAsync(photos[0], token).ConfigureAwait(false);
            return $"Included nature collection: {photos.Count} paintings, ready offline.";
        }
        if (draft.Source == "Immich")
        {
            var origin = new Uri(draft.ImmichOrigin);
            if (Guid.TryParse(draft.ImmichAlbum, out var albumId)) draft.ImmichAlbumId = albumId.ToString();
            else
            {
                using var lookup = new ImmichPhotoSource(origin, secret, Guid.Empty.ToString(), cacheRoot, draft.HttpPermitted);
                var albums = await lookup.ListAlbumsAsync(token).ConfigureAwait(false);
                var matches = albums.Where(album => string.Equals(album.Name, draft.ImmichAlbum,
                    StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1) throw new InvalidDataException(matches.Length == 0 ?
                    "Album is not accessible." : "Album name is duplicated; enter its ID.");
                draft.ImmichAlbumId = matches[0].Id;
            }
            using var verification = new ImmichPhotoSource(origin, secret, draft.ImmichAlbumId, cacheRoot, draft.HttpPermitted);
            int count = (await verification.ListAsync(token).ConfigureAwait(false)).Count;
            if (count == 0 && !diagnostics) throw new InvalidDataException("Selected Immich album contains no still images.");
            return $"Immich: {count} still photos in the selected album.";
        }
        else
        {
            var verification = new SmbPhotoSource(SmbLocation.Parse(draft.SmbUrl), draft.SmbUsername, secret,
                cacheRoot, recursive: draft.IncludeSubfolders);
            int count = (await verification.ListAsync(token).ConfigureAwait(false)).Count;
            if (count == 0 && !diagnostics) throw new InvalidDataException(verification.Diagnostics.EmptyMessage);
            return "Paspartu 0.4.2 • SMB • " + verification.Diagnostics.Summary;
        }
    }

    private void RequestPlayback()
    {
        playback.Stop();
        if (terminating || !foreground || panel?.Visible != false || presenter is null || dispatcher is null || configuration is null) return;
        try
        {
            overlay!.Start();
            AppSettings snapshot = settings.Copy();
            ValidateConnection(snapshot, requireAlbum: true);
            string secret = configuration.ResolveSecret(snapshot);
            _ = ObservePlaybackAsync(playback.Replace(async token =>
            {
                IPhotoSource? source = null;
                using var updateStop = CancellationTokenSource.CreateLinkedTokenSource(token);
                Task updates = Task.CompletedTask;
                try
                {
                    token.ThrowIfCancellationRequested();
                    source = snapshot.Source == "Nature" ? new NatureLibrary(natureRoot, natureUpdatesRoot, cacheRoot) : snapshot.Source == "Immich" ?
                        new ImmichPhotoSource(new Uri(snapshot.ImmichOrigin), secret, snapshot.ImmichAlbumId,
                            cacheRoot, snapshot.HttpPermitted, snapshot.CacheScope()) :
                        new SmbPhotoSource(SmbLocation.Parse(snapshot.SmbUrl), snapshot.SmbUsername, secret,
                            cacheRoot, snapshot.CacheScope(), snapshot.IncludeSubfolders);
                    if (source is NatureLibrary library && snapshot.NatureDailyUpdates)
                        updates = library.RunUpdatesAsync(updateStop.Token, () =>
                        {
                            _ = PostUiAsync(() =>
                            {
                                if (foreground && !token.IsCancellationRequested && panel?.Visible == false)
                                    overlay.Warn(Notice.Updates);
                            });
                        });
                    await dispatcher.InvokeAsync(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        presenter.Fit = snapshot.Fit;
                        presenter.Mat = snapshot.Mat;
                        presenter.Border = snapshot.Border;
                        presenter.BorderPercent = snapshot.BorderPercent;
                        presenter.FlattenFrames = snapshot.Transition != TransitionKind.Cut;
                    }).ConfigureAwait(false);
                    var slideshow = new Slideshow(source, presenter,
                        onRecoverableError: ex => _ = PostUiAsync(() =>
                        {
                            if (token.IsCancellationRequested) return;
                            lastError = Describe(ex);
                            if (snapshot.Source != "Nature" && ex is IOException or HttpRequestException
                                or TimeoutException or System.Net.Sockets.SocketException or OperationCanceledException)
                                overlay.Warn(Notice.Server);
                        }), shuffleStore: new ShuffleStateFile(
                            Path.Combine(shuffleRoot, snapshot.Source), snapshot.ShuffleScope()));
                    await slideshow.RunAsync(snapshot.Playback(), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    await PostUiAsync(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        if (snapshot.Source != "Nature") overlay.Warn(Notice.Server);
                        OpenSettings("Playback error: " + Describe(ex));
                    }).ConfigureAwait(false);
                }
                finally
                {
                    updateStop.Cancel();
                    try { await updates.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (updateStop.IsCancellationRequested) { }
                    catch (Exception ex) { await PostUiAsync(() => lastError = "Artwork update: " + ex.GetType().Name).ConfigureAwait(false); }
                    try { (source as IDisposable)?.Dispose(); }
                    catch (Exception ex) { await PostUiAsync(() => lastError = "Source cleanup: " + ex.GetType().Name).ConfigureAwait(false); }
                }
            }));
        }
        catch (Exception ex) { OpenSettings("Player setup: " + Describe(ex)); }
    }

    private async Task ObservePlaybackAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception ex) { await PostUiAsync(() => OpenSettings("Playback stopped: " + Describe(ex))).ConfigureAwait(false); }
    }

    private async Task PostUiAsync(Action action)
    {
        if (dispatcher is null) return;
        try { await dispatcher.InvokeAsync(() => { if (!terminating) action(); }).ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
    }

    private void CancelSave()
    {
        ++saveGeneration;
        CancellationTokenSource? old = saveStop;
        saveStop = null;
        saving = false;
        old?.Cancel(); // The operation owns disposal after its final continuation.
    }

    private void TryPruneSecrets()
    {
        try { secrets.Prune(settings); }
        catch (Exception ex) { lastError = "Credential cleanup: " + ex.GetType().Name; }
    }

    private void DeleteSourceShuffle(AppSettings committed, string source)
    {
        if (source is not ("Immich" or "SMB")) return;
        string directory = Path.Combine(shuffleRoot, source);
        // Source erase removes history for that source, including previously selected folders/albums.
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private static string Describe(Exception ex) => ex is ArgumentException or InvalidDataException or
        IOException or HttpRequestException or TimeoutException ? ex.Message : ex.GetType().Name;

    private static void RemoveLegacyCache(string directory)
    {
        foreach (string path in Directory.EnumerateFiles(directory))
        {
            string stem = Path.GetFileNameWithoutExtension(path);
            string extension = Path.GetExtension(path);
            int prefix = stem.StartsWith("immich-", StringComparison.Ordinal) ? 7 :
                stem.StartsWith("smb-", StringComparison.Ordinal) ? 4 : 0;
            if (prefix > 0 && extension is ".jpg" or ".jpeg" or ".png" &&
                Guid.TryParseExact(stem[prefix..], "N", out _)) File.Delete(path);
        }
    }

    protected override void OnPause()
    {
        foreground = false;
        overlay?.Reset();
        CancelSave();
        playback.Stop();
        panel?.EndEditing();
        panel?.ClearCandidateSecret();
        presenter?.CancelPending();
        base.OnPause();
    }

    protected override void OnResume()
    {
        base.OnResume();
        if (terminating || foreground) return;
        foreground = true;
        if (panel?.Visible == false) RequestPlayback();
    }

    protected override void OnTerminate()
    {
        terminating = true;
        foreground = false;
        if (watchingNetwork) NetworkChange.NetworkAvailabilityChanged -= AvailabilityChanged;
        overlay?.Dispose();
        Window.Default.KeyEvent -= OnKeyEvent;
        CancelSave();
        playback.Dispose();
        presenter?.Dispose();
        panel?.Dispose();
        dispatcher?.Dispose();
        base.OnTerminate();
    }

    private static void Main(string[] args)
    {
        using var app = new Program();
        app.Run(args);
    }
}
