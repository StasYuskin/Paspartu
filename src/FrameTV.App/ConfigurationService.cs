namespace FrameTV.App;

internal interface ISecretStore
{
    string? Read(string alias);
    string Create(string secret);
    void Delete(string alias);
}

// The settings file is the commit point. Old aliases survive all pre-commit failures.
internal sealed class ConfigurationService
{
    private readonly ISecretStore secrets;
    private readonly Action<AppSettings> persist;
    private readonly Action<Exception>? cleanupError;

    public ConfigurationService(ISecretStore secrets, Action<AppSettings> persist,
        Action<Exception>? cleanupError = null)
    {
        this.secrets = secrets;
        this.persist = persist;
        this.cleanupError = cleanupError;
    }

    public string ResolveSecret(AppSettings settings, string candidate = "")
    {
        if (settings.Source == "Nature") return string.Empty;
        string identity = CredentialIdentity.For(settings);
        if (candidate.Length > 0) return candidate;
        if (settings.Credential is not { } reference || reference.Identity != identity)
            throw new ArgumentException("Enter a credential for this server/account in the masked field.");
        return secrets.Read(reference.Alias) is { Length: > 0 } secret ? secret :
            throw new ArgumentException("The saved credential is unavailable. Enter a replacement.");
    }

    public AppSettings ApplyDisplayOptions(AppSettings committed, AppSettings draft)
    {
        var next = committed.Copy();
        next.CopyDisplayOptionsFrom(draft);
        next.Validate();
        persist(next);
        return next;
    }

    public AppSettings Commit(AppSettings draft, string candidate, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        AppSettings next = draft.Copy();
        next.Validate();
        if (next.Source == "Nature")
        {
            persist(next);
            return next;
        }
        string identity = CredentialIdentity.For(next);
        CredentialReference? previous = next.Credential;
        string? created = null;
        try
        {
            if (candidate.Length > 0)
            {
                created = secrets.Create(candidate);
                next.SetCredential(new CredentialReference(created, identity));
            }
            else _ = ResolveSecret(next);
            token.ThrowIfCancellationRequested();
            persist(next);
        }
        catch
        {
            if (created is not null) TryDelete(created);
            throw;
        }
        if (previous is not null && previous.Alias != next.Credential?.Alias) TryDelete(previous.Alias);
        return next;
    }

    public AppSettings Forget(AppSettings committed, string source, bool removeSource = false)
    {
        if (source is not ("Immich" or "SMB")) return committed.Copy();
        AppSettings next = committed.Copy();
        string active = next.Source;
        next.Source = source;
        CredentialReference? previous = next.Credential;
        next.SetCredential(null);
        if (removeSource && source == "Immich")
        {
            next.ImmichOrigin = next.ImmichAlbum = next.ImmichAlbumId = next.HttpConsentOrigin = string.Empty;
            next.AllowPlainHttp = false;
        }
        else if (removeSource)
        {
            next.SmbUrl = next.SmbUsername = string.Empty;
        }
        next.Source = removeSource && active == source ? "Nature" : active;
        persist(next);
        if (previous is not null) TryDelete(previous.Alias);
        return next;
    }

    private void TryDelete(string alias)
    {
        try { secrets.Delete(alias); }
        catch (Exception ex) { cleanupError?.Invoke(ex); }
    }
}
