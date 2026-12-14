using FrameTV.Core;
using FrameTV.Nui;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace FrameTV.App;

internal enum SettingsAction { None, Save, EraseCredential, ClearCache, ResetSource, Diagnostics, OpenMuseum, ApplyDisplayOptions, DiscardSource }

internal sealed class SettingsPanel : IDisposable
{
    private static readonly string[] Sections = { "Source", "Playback", "Appearance", "Maintenance", "About" };
    private static readonly string[] Sources = { "Nature", "Immich", "SMB" };
    private const int Left = 96;
    private const int ColumnWidth = 872;
    private const int FirstRowY = 254;
    private const int RowHeight = 86;
    private const int RowPitch = 96;
    private const int DisplayWidth = 1014;
    private const int DisplayHeight = 570;
    private static readonly int[] TabWidths = { 156, 205, 285, 308, 138 };
    private static readonly Color Ink = new(0.12f, 0.12f, 0.12f, 1);
    private static readonly Color Muted = new(0.35f, 0.35f, 0.35f, 1);
    private readonly PropertyMap activeWeight = new();
    private readonly PropertyMap normalWeight = new();
    private readonly View root;
    private readonly TextLabel[] tabs = new TextLabel[Sections.Length];
    private readonly TextLabel subtitle, note, footer;
    private readonly View[] highlights = new View[6];
    private readonly TextLabel[] labels = new TextLabel[6];
    private readonly TextLabel[] values = new TextLabel[6];
    private readonly TextField[] fields = new TextField[3];
    private readonly View display;
    private readonly ImageView artwork;
    private readonly List<View> children = new();
    private readonly IReadOnlyList<string> credits;
    private readonly Func<string> natureUpdateStatus;
    private AppSettings settings;
    private AppSettings original;
    private TextField? editing;
    // -1 moves focus to the section tabs. Otherwise arrows operate on the selected row.
    private int selected, section;
    private bool visible;
    private string message = string.Empty;
    private string updateStatus = string.Empty;
    private sealed record Row(string Key, string Label, string Value, int Field = -1, bool Disabled = false);
    private readonly List<Row> rows = new();

    private T Place<T>(View parent, T view, int x, int y, int width, int height) where T : View
    {
        view.PositionX = x;
        view.PositionY = y;
        view.SizeWidth = width;
        view.SizeHeight = height;
        parent.Add(view);
        children.Add(view);
        return view;
    }

    private TextLabel Text(View parent, int x, int y, int width, int height, float pixels) =>
        Place(parent, new TextLabel
        {
            PixelSize = pixels, TextColor = Ink, VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true,
        }, x, y, width, height);

    public SettingsPanel(AppSettings settings, IReadOnlyList<string>? credits = null,
        Func<string>? natureUpdateStatus = null, string? previewPath = null)
    {
        original = settings.Copy();
        this.settings = settings.Copy();
        this.credits = credits ?? Array.Empty<string>();
        this.natureUpdateStatus = natureUpdateStatus ?? (() => string.Empty);
        root = new View { SizeWidth = 1920, SizeHeight = 1080, BackgroundColor = Color.White,
            ClippingMode = ClippingModeType.ClipChildren };
        Window.Default.GetDefaultLayer().Add(root);
        root.Hide();
        activeWeight.Add("weight", new PropertyValue("bold"));
        normalWeight.Add("weight", new PropertyValue("normal"));
        for (int i = 0; i < tabs.Length; i++)
            tabs[i] = Text(root, Left, 86, 310, 82, 48);
        subtitle = Text(root, Left, 192, ColumnWidth, 58, 24);
        subtitle.TextColor = Muted;
        for (int i = 0; i < labels.Length; i++)
        {
            int y = FirstRowY + i * RowPitch;
            highlights[i] = Place(root, new View { BackgroundColor = Ink, CornerRadius = 8f,
                BoxShadow = new Shadow(18f, new Color(0, 0, 0, 0.18f), new Vector2(0, 6)) },
                Left, y, ColumnWidth, RowHeight);
            labels[i] = Text(root, Left + 26, y, 370, RowHeight, 28);
            values[i] = Text(root, Left + 400, y, ColumnWidth - 426, RowHeight, 28);
            values[i].HorizontalAlignment = HorizontalAlignment.End;
        }
        for (int i = 0; i < fields.Length; i++)
        {
            var input = new InputMethod
            {
                PanelLayout = i == 2 ? InputMethod.PanelLayoutType.Password : InputMethod.PanelLayoutType.Normal,
                AutoCapital = InputMethod.AutoCapitalType.None,
            };
            fields[i] = Place(root, new TextField
            {
                PixelSize = 28, Focusable = false, TextColor = Ink, BackgroundColor = Color.White,
                PlaceholderTextColor = Muted, InputMethodSettings = input.OutputMap,
            }, Left + 310, FirstRowY + 6, ColumnWidth - 328, RowHeight - 12);
            if (i == 2)
            {
                var hidden = new PropertyMap();
                hidden.Add(HiddenInputProperty.Mode, new PropertyValue((int)HiddenInputModeType.HideAll));
                hidden.Add(HiddenInputProperty.SubstituteCharacter, new PropertyValue(0x2022));
                fields[i].HiddenInputSettings = hidden;
            }
            fields[i].Hide();
        }
        note = Text(root, Left, 600, ColumnWidth, 114, 24);
        note.TextColor = Muted;
        note.MultiLine = true;
        note.VerticalAlignment = VerticalAlignment.Top;
        footer = Text(root, Left, 900, 1000, 102, 23);
        footer.MultiLine = true;
        footer.TextColor = Muted;
        var bezel = Place(root, new View { BackgroundColor = Ink,
            BoxShadow = new Shadow(36f, new Color(0, 0, 0, 0.36f), new Vector2(0, 16)) }, 1112, 248, 1030, 586);
        display = Place(bezel, new View(), 8, 8, DisplayWidth, DisplayHeight);
        artwork = Place(display, new ImageView { OrientationCorrection = true, BackgroundColor = Color.Black },
            0, 0, DisplayWidth, DisplayHeight);
        artwork.ResourceUrl = previewPath ?? System.IO.Path.Combine(
            Tizen.Applications.Application.Current.DirectoryInfo.Resource, "settings-preview.jpg");
        LoadFields();
        Refresh();
    }

    public bool Visible => visible;
    public string CandidateSecret => settings.Source == "Nature" ? string.Empty : fields[2].Text ?? string.Empty;
    public bool Editing => editing is not null;
    public void BeginEdit(AppSettings committed)
    {
        EndEditing();
        settings = committed.Copy();
        original = committed.Copy();
        selected = section = 0;
        message = string.Empty;
        updateStatus = natureUpdateStatus();
        LoadFields();
        Refresh();
    }
    public AppSettings ReadDraft() { ReadFields(); return settings.Copy(); }
    public void EndEditing()
    {
        if (editing is null) return;
        editing.GetInputMethodContext().Deactivate();
        editing.Focusable = false;
        editing.Hide();
        editing = null;
        FocusManager.Instance.ClearFocus();
        ReadFields();
        message = string.Empty;
        Refresh();
    }
    public void Show()
    {
        visible = true;
        root.Show();
        root.RaiseToTop();
        Refresh();
    }
    public void Hide()
    {
        EndEditing();
        visible = false;
        root.Hide();
    }
    public void SetStatus(string text) { message = text; Refresh(); }
    public bool SourceEdited => CandidateSecret.Length > 0 || settings.Source != original.Source ||
        settings.NatureDailyUpdates != original.NatureDailyUpdates || settings.SmbUrl != original.SmbUrl ||
        settings.SmbUsername != original.SmbUsername || settings.IncludeSubfolders != original.IncludeSubfolders ||
        settings.ImmichOrigin != original.ImmichOrigin || settings.ImmichAlbum != original.ImmichAlbum ||
        settings.HttpConsentOrigin != original.HttpConsentOrigin || settings.AllowPlainHttp != original.AllowPlainHttp;

    public SettingsAction HandleKey(string key)
    {
        SettingsAction action = SettingsAction.None;
        ReadFields();
        if (key is "Up" or "Down")
        {
            int direction = key == "Up" ? -1 : 1;
            do
            {
                selected += direction;
                if (selected < -1) selected = rows.Count - 1;
                else if (selected >= rows.Count) selected = -1;
            }
            while (selected >= 0 && rows[selected].Disabled);
        }
        else if (selected < 0 && key is "Left" or "Right" or "Return" or "KP_Enter")
        {
            if (key is "Left" or "Right")
                section = (section + (key == "Left" ? -1 : 1) + Sections.Length) % Sections.Length;
            else selected = 0;
            message = string.Empty;
        }
        else if (key is "Return" or "KP_Enter" or "Left" or "Right")
        {
            bool enter = key is "Return" or "KP_Enter";
            int direction = key == "Left" ? -1 : 1;
            Row row = rows[selected];
            if (row.Disabled) return action;
            message = string.Empty;
            if (row.Field >= 0 && enter)
            {
                editing = fields[row.Field];
                editing.PositionY = FirstRowY + (selected - Math.Max(0, selected - labels.Length + 1)) * RowPitch + 6;
                editing.Show();
                editing.RaiseToTop();
                editing.Focusable = true;
                FocusManager.Instance.SetCurrentFocusView(editing);
                editing.GetInputMethodContext().Activate();
                SetStatus("Edit with Samsung's keyboard. Press Back to return to settings.");
            }
            else if (row.Field < 0)
            {
                if (section is 1 or 2) action = SettingsAction.ApplyDisplayOptions;
                switch (row.Key)
                {
                    case "discard" when enter: return SettingsAction.DiscardSource;
                    case "source":
                        settings.Source = Sources[(Array.IndexOf(Sources, settings.Source) + direction + Sources.Length) % Sources.Length];
                        LoadFields(); break;
                    case "http":
                        if (!CredentialIdentity.TryOrigin(settings.ImmichOrigin, out string origin))
                            throw new ArgumentException("Enter the server origin first, for example https://photos.example.com (without /photos).");
                        settings.AllowPlainHttp = !settings.HttpPermitted;
                        settings.HttpConsentOrigin = settings.AllowPlainHttp ? origin : string.Empty;
                        break;
                    case "recursive": settings.IncludeSubfolders = !settings.IncludeSubfolders; break;
                    case "daily": settings.NatureDailyUpdates = !settings.NatureDailyUpdates; break;
                    case "museum" when enter: return SettingsAction.OpenMuseum;
                    case "hold": settings.HoldSeconds = Step(new[] { 10, 30, 60, 120, 300, 900, 3600 }, settings.HoldSeconds, direction); break;
                    case "transition": settings.Transition = (TransitionKind)(((int)settings.Transition + direction + 3) % 3); break;
                    case "duration": settings.TransitionMilliseconds = Step(new[] { 250, 500, 1000, 2000, 5000 }, settings.TransitionMilliseconds, direction); break;
                    case "shuffle": settings.Shuffle = !settings.Shuffle; break;
                    case "fit": settings.Fit = !settings.Fit; break;
                    case "border": settings.Border = (BorderKind)(((int)settings.Border + direction + 3) % 3); settings.Mat = false; break;
                    case "width": settings.BorderPercent = (settings.BorderPercent + direction + BorderLayout.MaximumPercent + 1) % (BorderLayout.MaximumPercent + 1); settings.Mat = false; break;
                    case "legacy": settings.Mat = false; break;
                    case "diagnostics" when enter: return SettingsAction.Diagnostics;
                    case "clear" when enter: return SettingsAction.ClearCache;
                    case "erase" when enter: return SettingsAction.EraseCredential;
                    case "remove" when enter: return SettingsAction.ResetSource;
                }
            }
        }
        Refresh();
        return action;
    }

    public void RestoreDisplayOptions(AppSettings committed)
    {
        settings.CopyDisplayOptionsFrom(committed);
        Refresh();
    }

    private void ReadFields()
    {
        if (settings.Source == "Immich")
        {
            string origin = fields[0].Text?.Trim() ?? string.Empty;
            string album = fields[1].Text?.Trim() ?? string.Empty;
            bool sameOrigin = CredentialIdentity.TryOrigin(origin, out string nextOrigin) &&
                CredentialIdentity.TryOrigin(settings.ImmichOrigin, out string previousOrigin) && nextOrigin == previousOrigin;
            if (!sameOrigin) { settings.AllowPlainHttp = false; settings.HttpConsentOrigin = string.Empty; }
            if (!sameOrigin || settings.ImmichAlbum != album) settings.ImmichAlbumId = string.Empty;
            settings.ImmichOrigin = origin;
            settings.ImmichAlbum = album;
        }
        else if (settings.Source == "SMB")
        {
            settings.SmbUrl = fields[0].Text?.Trim() ?? string.Empty;
            settings.SmbUsername = fields[1].Text?.Trim() ?? string.Empty;
        }
    }
    public void ClearCandidateSecret() { fields[2].Text = string.Empty; Refresh(); }
    private void LoadFields()
    {
        fields[0].Text = settings.Source == "Immich" ? settings.ImmichOrigin : settings.SmbUrl;
        fields[1].Text = settings.Source == "Immich" ? settings.ImmichAlbum : settings.SmbUsername;
        fields[2].Text = string.Empty;
    }
    private static int Step(int[] values, int current, int direction)
    {
        int index = Array.IndexOf(values, current);
        return values[((index < 0 ? 0 : index) + direction + values.Length) % values.Length];
    }
    private string BuildRows()
    {
        rows.Clear();
        switch (section)
        {
            case 0:
                bool nature = settings.Source == "Nature", immich = settings.Source == "Immich";
                subtitle.Text = nature ? "Choose what plays on your TV" : immich ?
                    "Connect an album from your photo library" : "Connect a folder on your network";
                rows.Add(new("source", "Photo source", (nature ? "Nature paintings" : settings.Source) + "  ‹ ›"));
                if (nature)
                {
                    rows.Add(new("daily", "Daily library update", settings.NatureDailyUpdates ? "☑  On  ‹ ›" : "☐  Off  ‹ ›"));
                    rows.Add(new("museum", "Artwork source", "National Gallery of Art  ↗"));
                }
                else
                {
                    AddField("origin", immich ? "Immich server" : "SMB folder", 0,
                        immich ? "https://photos.example.com" : "smb://nas.example.invalid/Photos");
                    AddField("account", immich ? "Album name or ID" : "SMB username", 1, immich ? "Sample album" : "photo-reader");
                    AddField("secret", immich ? "API key" : "Password", 2, immich ? "Enter an API key" : "Enter a password");
                    rows.Add(immich ? new("http", "Allow HTTP", (settings.HttpPermitted ? "Yes" : "No") + "  ‹ ›") :
                        new("recursive", "Include subfolders", (settings.IncludeSubfolders ? "On" : "Off") + "  ‹ ›"));
                    rows.Add(new("diagnostics", "Check source", "Show connection details  →"));
                }
                if (SourceEdited) rows.Add(new("discard", "Discard source edits", "Restore saved source  →"));
                return nature ? "Included paintings work offline. Daily updates contact api.nga.gov.\nPublic-domain landscapes · No account required" + (updateStatus.Length == 0 ? "" : "\n" + updateStatus) :
                    "Source changes are checked and saved when you return to the photo.";
            case 1:
                subtitle.Text = "Set the rhythm of your slideshow";
                rows.Add(new("hold", "Photo hold", settings.HoldSeconds + " seconds  ‹ ›"));
                rows.Add(new("transition", "Transition", (settings.Transition switch
                {
                    TransitionKind.FadeThroughBlack => "Fade through black",
                    TransitionKind.Crossfade => "Crossfade", _ => "Cut",
                }) + "  ‹ ›"));
                bool cut = settings.Transition == TransitionKind.Cut;
                rows.Add(new("duration", "Effect duration", (settings.TransitionMilliseconds / 1000m).ToString("0.##") +
                    (settings.TransitionMilliseconds == 1000 ? " second" : " seconds") + (cut ? " · inactive for Cut" : "  ‹ ›"), Disabled: cut));
                rows.Add(new("shuffle", "Photo order", (settings.Shuffle ? "Shuffle" : "Source order") + "  ‹ ›"));
                return settings.Shuffle ? "Each photo plays once before the order is shuffled again." : string.Empty;
            case 2:
                subtitle.Text = "Choose how each photo fits your screen";
                rows.Add(new("fit", "Framing", (settings.Fit ? "Fit" : "Fill / crop") + "  ‹ ›"));
                rows.Add(new("border", "Border", (settings.Border == BorderKind.Off ? "None" : settings.Border.ToString()) + "  ‹ ›"));
                rows.Add(new("width", "Border width", settings.BorderPercent + "% of screen height  ‹ ›"));
                if (settings.Mat) rows.Add(new("legacy", "Previous neutral background", "Use black  →"));
                return "In Fit, inner margins match the selected border color. Border width is equal on all edges (0–20%).";
            case 3:
                subtitle.Text = "Manage storage and source access";
                rows.Add(new("clear", "Photo cache", "Clear inactive photos  →"));
                if (settings.Source != "Nature")
                {
                    rows.Add(new("diagnostics", "Check source", "Show connection details  →"));
                    rows.Add(new("erase", "Saved credential", "Erase credential  →"));
                    rows.Add(new("remove", "Selected source", "Remove source  →"));
                }
                return "Removing the active source returns playback to the included paintings.";
            default:
                subtitle.Text = "Application and artwork information";
                rows.Add(new("info", "Paspartu", "0.4.1 · Tizen NUI"));
                rows.Add(new("museum", "Nature collection", "National Gallery of Art  ↗"));
                rows.Add(new("info", "Settings artwork", "Paris Street; Rainy Day"));
                rows.Add(new("info", "Software", "SMBLibrary · LGPL 3"));
                foreach (string credit in credits) rows.Add(new("credit", credit, string.Empty));
                return selected == 2 ? "Gustave Caillebotte, 1877. The Art Institute of Chicago. Public domain." :
                    "Included landscapes are public domain. Select a credit to read its full title.";
        }
    }

    private void AddField(string key, string label, int index, string hint)
    {
        var field = fields[index];
        field.PlaceholderText = hint;
        string value = field.Text ?? string.Empty;
        if (index == 2 && (value.Length > 0 || settings.HasBoundCredential())) value = "••••••••";
        rows.Add(new(key, label, value.Length == 0 ? hint : value, index));
    }

    private void Refresh()
    {
        string helper = BuildRows();
        selected = Math.Clamp(selected, -1, rows.Count - 1);
        // Tabs use their natural title widths, with equal empty space between them.
        int x = Left;
        for (int i = 0; i < tabs.Length; i++)
        {
            int index = (section + i) % tabs.Length;
            var tab = tabs[i];
            tab.PositionX = x;
            tab.SizeWidth = TabWidths[index] + 18;
            tab.Text = Sections[index];
            tab.TextColor = i == 0 && selected == -1 ? Color.White : i == 4 ? Muted : Ink;
            tab.BackgroundColor = i == 0 && selected == -1 ? Ink : Color.Transparent;
            tab.FontStyle = i == 0 ? activeWeight : normalWeight;
            x += TabWidths[index] + 158;
        }
        int start = Math.Max(0, selected - labels.Length + 1);
        for (int i = 0; i < labels.Length; i++)
        {
            int index = start + i;
            if (index >= rows.Count)
            {
                highlights[i].Hide(); labels[i].Hide(); values[i].Hide();
                continue;
            }
            Row row = rows[index];
            bool focused = index == selected;
            if (focused) highlights[i].Show(); else highlights[i].Hide();
            var color = focused ? Color.White : row.Disabled ? Muted : Ink;
            labels[i].Text = row.Label;
            labels[i].SizeWidth = row.Key == "credit" ? ColumnWidth - 52 : 370;
            labels[i].TextColor = color;
            values[i].Text = row.Value;
            bool hint = row.Field >= 0 && string.IsNullOrEmpty(fields[row.Field].Text) &&
                !(row.Field == 2 && settings.HasBoundCredential());
            values[i].TextColor = hint ? (focused ? new Color(0.8f, 0.8f, 0.8f, 1) : Muted) : color;
            labels[i].Show();
            if (row.Field >= 0 && ReferenceEquals(editing, fields[row.Field])) values[i].Hide(); else values[i].Show();
        }
        note.PositionY = FirstRowY + Math.Min(rows.Count, labels.Length) * RowPitch + 8;
        note.SizeHeight = Math.Min(118, 904 - (int)note.PositionY);
        note.Text = message.Length > 0 ? message :
            selected >= 0 && rows[selected].Key == "credit" ? rows[selected].Label : helper;
        footer.Text = selected == -1 ? "← →  Section     ↓  Select option     Back  Return to photo" :
            "↑ ↓  Select     OK  Edit     ← →  Change     Back  Return to photo";
        footer.Text += SourceEdited ? "\nBack checks and applies your source." : "\nChanges apply automatically.";
        var layout = BorderLayout.Calculate(DisplayWidth, DisplayHeight, settings.Border, settings.BorderPercent);
        display.BackgroundColor = settings.Border == BorderKind.White ? Color.White : Color.Black;
        artwork.BackgroundColor = NuiPhotoPresenter.PhotoBackground(settings.Fit, settings.Border, settings.Mat);
        artwork.PositionX = artwork.PositionY = layout.Inset;
        artwork.SizeWidth = layout.Width;
        artwork.SizeHeight = layout.Height;
        artwork.FittingMode = settings.Fit ? FittingModeType.ShrinkToFit : FittingModeType.ScaleToFill;
    }

    public void Dispose()
    {
        EndEditing();
        for (int i = children.Count - 1; i >= 0; i--) children[i].Dispose();
        root.Dispose();
        activeWeight.Dispose();
        normalWeight.Dispose();
    }
}
