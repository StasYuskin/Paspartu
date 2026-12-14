using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using FrameTV.Core;

namespace FrameTV.App;

internal sealed class AppSettings
{
    public int Schema { get; set; } = 3;
    public string Source { get; set; } = "Nature";
    public string ImmichOrigin { get; set; } = string.Empty;
    public string ImmichAlbum { get; set; } = string.Empty;
    public string ImmichAlbumId { get; set; } = string.Empty;
    public bool AllowPlainHttp { get; set; }
    public string HttpConsentOrigin { get; set; } = string.Empty;
    public CredentialReference? ImmichCredential { get; set; }
    public CredentialReference? SmbCredential { get; set; }
    public string SmbUrl { get; set; } = string.Empty;
    public string SmbUsername { get; set; } = string.Empty;
    public int HoldSeconds { get; set; } = 60;
    public TransitionKind Transition { get; set; } = TransitionKind.Cut;
    public int TransitionMilliseconds { get; set; } = 1000;
    public bool Fit { get; set; }
    public bool Mat { get; set; }
    public bool Shuffle { get; set; } = true;
    public bool IncludeSubfolders { get; set; }
    public bool NatureDailyUpdates { get; set; } = true;
    public BorderKind Border { get; set; }
    public int BorderPercent { get; set; }

    // Only these options may be applied while a source form is still a draft.
    public void CopyDisplayOptionsFrom(AppSettings options)
    {
        HoldSeconds = options.HoldSeconds;
        Transition = options.Transition;
        TransitionMilliseconds = options.TransitionMilliseconds;
        Shuffle = options.Shuffle;
        Fit = options.Fit;
        Mat = options.Mat;
        Border = options.Border;
        BorderPercent = options.BorderPercent;
    }

    public AppSettings Copy() => (AppSettings)MemberwiseClone();

    [System.Text.Json.Serialization.JsonIgnore]
    public CredentialReference? Credential => Source == "Immich" ? ImmichCredential : Source == "SMB" ? SmbCredential : null;

    public void SetCredential(CredentialReference? value)
    {
        if (Source == "Immich") ImmichCredential = value;
        else if (Source == "SMB") SmbCredential = value;
        else throw new ArgumentException("Unknown source");
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HttpPermitted => AllowPlainHttp &&
        CredentialIdentity.TryOrigin(ImmichOrigin, out string origin) && origin == HttpConsentOrigin;

    public string CacheScope()
    {
        if (Source == "Nature") return HashScope("nature|" + NatureCollectionVersion);
        string value = CredentialIdentity.For(this) + "|" + Credential?.Alias + "|" +
            (Source == "Immich" ? ImmichAlbumId : SmbUrl + "|recursive=" + IncludeSubfolders);
        return HashScope(value);
    }

    public const string NatureCollectionVersion = "1";
    public static string HashScope(string value) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    public string ShuffleScope() => HashScope(Source + "|" + CacheScope());

    public bool HasBoundCredential()
    {
        try { return Credential is { } credential && credential.Identity == CredentialIdentity.For(this); }
        catch (ArgumentException) { return false; }
    }

    public void Validate()
    {
        if (Schema != 3 || Source is not ("Nature" or "Immich" or "SMB"))
            throw new ArgumentException("Invalid settings version or source");
        if (ImmichOrigin is null || ImmichAlbum is null || ImmichAlbumId is null ||
            SmbUrl is null || SmbUsername is null || HttpConsentOrigin is null)
            throw new ArgumentException("Invalid settings value");
        foreach (var credential in new[] { ImmichCredential, SmbCredential })
            if (credential is not null && (!CredentialReference.IsOwnedAlias(credential.Alias) ||
                string.IsNullOrEmpty(credential.Identity))) throw new ArgumentException("Invalid credential reference");
        if (!Enum.IsDefined(typeof(BorderKind), Border) || BorderPercent is < 0 or > BorderLayout.MaximumPercent)
            throw new ArgumentException("Invalid border settings");
        Playback().Validate();
    }

    public PlaybackOptions Playback() => new(TimeSpan.FromSeconds(HoldSeconds),
        Transition, Transition == TransitionKind.Cut ? TimeSpan.Zero :
            TimeSpan.FromMilliseconds(TransitionMilliseconds), Shuffle);
}

internal sealed record CredentialReference(string Alias, string Identity)
{
    public const string Prefix = "frametv_credential_v2_";
    public static bool IsOwnedAlias(string? alias) => alias is not null &&
        alias.StartsWith(Prefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(alias[Prefix.Length..], "N", out _);
}

internal static class CredentialIdentity
{
    public static bool TryOrigin(string raw, out string origin)
    {
        origin = string.Empty;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 ||
            uri.AbsolutePath != "/") return false;
        origin = uri.Scheme + "://" + uri.IdnHost.ToLowerInvariant() + ":" + uri.Port;
        return true;
    }

    public static string For(AppSettings settings)
    {
        if (settings.Source == "Immich" && TryOrigin(settings.ImmichOrigin, out string origin))
            return "immich|" + origin;
        if (settings.Source == "SMB" && Uri.TryCreate(settings.SmbUrl, UriKind.Absolute, out var uri) &&
            uri.Scheme == "smb" && uri.Host.Length > 0 && uri.IsDefaultPort &&
            uri.UserInfo.Length == 0 && !string.IsNullOrWhiteSpace(settings.SmbUsername))
            return "smb|" + uri.IdnHost.ToLowerInvariant() + "|" + settings.SmbUsername.Trim().ToUpperInvariant();
        throw new ArgumentException("Configure a valid server and account before entering credentials.");
    }
}

internal static class SettingsFile
{
    public static AppSettings Load(string dataDirectory)
    {
        string path = Path.Combine(dataDirectory, "settings-v1.json");
        if (!File.Exists(path)) return new AppSettings();
        try
        {
            if (new FileInfo(path).Length > 1024 * 1024) return new AppSettings();
            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))?.AsObject();
            if (json is null) return new AppSettings();
            // Optional v3 fields cannot invalidate valid server/credential settings.
            NormalizeOptional(json, "Border", 0, 0, 2);
            NormalizeOptional(json, "BorderPercent", 3, 0, BorderLayout.MaximumPercent);
            if (json["IncludeSubfolders"] is not System.Text.Json.Nodes.JsonValue recursive ||
                !recursive.TryGetValue<bool>(out _)) json["IncludeSubfolders"] = false;
            if (json["NatureDailyUpdates"] is not System.Text.Json.Nodes.JsonValue daily ||
                !daily.TryGetValue<bool>(out _)) json["NatureDailyUpdates"] = true;
            var settings = json.Deserialize<AppSettings>();
            if (settings is null) return new AppSettings();
            if (settings.Schema <= 2 && !json.ContainsKey("Source")) settings.Source = "Immich";
            if (settings.Schema == 1)
            {
                // v1 secrets have no server binding; never reuse them automatically.
                settings.Schema = 2;
                settings.AllowPlainHttp = false;
                settings.HttpConsentOrigin = string.Empty;
                settings.ImmichCredential = null;
                settings.SmbCredential = null;
            }
            if (settings.Schema == 2) settings.Schema = 3;
            settings.Validate();
            // Old versions defaulted to Immich even before a source was configured.
            // Preserve partial setup and configured sources, including offline ones.
            if ((settings.Source == "Immich" && settings.ImmichCredential is null &&
                    string.IsNullOrWhiteSpace(settings.ImmichOrigin) &&
                    string.IsNullOrWhiteSpace(settings.ImmichAlbum) && string.IsNullOrWhiteSpace(settings.ImmichAlbumId)) ||
                (settings.Source == "SMB" && settings.SmbCredential is null &&
                    string.IsNullOrWhiteSpace(settings.SmbUrl) && string.IsNullOrWhiteSpace(settings.SmbUsername)))
                settings.Source = "Nature";
            return settings;
        }
        catch (Exception ex) when (ex is IOException or JsonException or ArgumentException or InvalidOperationException)
        {
            return new AppSettings();
        }
    }

    private static void NormalizeOptional(System.Text.Json.Nodes.JsonObject json, string key,
        int fallback, int min, int max)
    {
        if (json[key] is not System.Text.Json.Nodes.JsonValue value ||
            !value.TryGetValue<int>(out int number) || number < min || number > max)
            json[key] = fallback;
    }

    public static void Save(string dataDirectory, AppSettings settings)
    {
        settings.Validate();
        Directory.CreateDirectory(dataDirectory);
        string path = Path.Combine(dataDirectory, "settings-v1.json");
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, settings);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
