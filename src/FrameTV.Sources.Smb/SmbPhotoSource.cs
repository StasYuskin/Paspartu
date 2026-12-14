using System.Reflection;
using FrameTV.Core;
using FrameTV.Sources;
using SMBLibrary;
using SMBLibrary.Client;
using FileAttributes = SMBLibrary.FileAttributes;

namespace FrameTV.Sources.Smb;

public sealed record SmbLocation(string Host, string Share, string Folder)
{
    public static SmbLocation Parse(string raw)
    {
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != "smb" || uri.Host.Length == 0 ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 ||
            !uri.IsDefaultPort)
            throw new ArgumentException("Enter smb://host/share[/folder].", nameof(raw));
        string[] parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString).ToArray();
        if (parts.Length == 0 || parts.Any(part => part.Length == 0 || part is "." or ".." ||
            part.IndexOfAny(new[] { '\\', '/', '\0', ':' }) >= 0))
            throw new ArgumentException("Invalid SMB share or folder.", nameof(raw));
        return new SmbLocation(uri.Host, parts[0], string.Join("\\", parts.Skip(1)));
    }
}

public sealed class SmbPhotoSource : IPhotoSource
{
    private const int MaxPhotoBytes = 20 * 1024 * 1024;
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly SmbLocation location;
    private readonly string username;
    private readonly string password;
    private readonly PhotoCache cache;
    private readonly bool recursive;
    public SmbCatalogDiagnostics Diagnostics { get; private set; } = new();
    private readonly object catalogGate = new();
    private Dictionary<string, long> known = new(StringComparer.Ordinal);

    public SmbPhotoSource(SmbLocation location, string username, string password, string cacheDirectory,
        string cacheScope = "default", bool recursive = false)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            throw new ArgumentException("SMB credentials missing");
        this.location = location;
        this.recursive = recursive;
        this.username = username;
        this.password = password;
        cache = new PhotoCache(cacheDirectory, cacheScope);
    }

    public Task<IReadOnlyList<Photo>> ListAsync(CancellationToken cancellationToken) =>
        Task.Run(() => WithShare((client, store) => List(store, cancellationToken), cancellationToken),
            cancellationToken);

    public Task<PreparedPhoto> PrepareAsync(Photo photo, CancellationToken cancellationToken) =>
        Task.Run(() => WithShare((client, store) => ReadPhoto(client, store, photo, cancellationToken),
            cancellationToken), cancellationToken);

    private T WithShare<T>(Func<SMB2Client, ISMBFileStore, T> operation,
        CancellationToken cancellationToken)
    {
        // SMBLibrary's public API is synchronous. Never call this method on the NUI thread.
        var client = new SMB2Client(10000, true, false); // timeout, SMB 3.1.1, DFS off
        ISMBFileStore? store = null;
        bool loggedIn = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        using var abort = deadline.Token.Register(() => { try { client.Disconnect(); } catch { } });
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!client.Connect(location.Host, SMBTransportType.DirectTCPTransport))
                throw new IOException("SMB negotiation failed");
            // Pinned-library private fields are used only for this prototype. Replace with a
            // reviewed public API/fork before production distribution.
            if (ReadPrivate(client, "m_dialect")?.ToString() != "SMB311" ||
                ReadPrivate(client, "m_signingRequired") is not true)
                throw new IOException("SMB 3.1.1 with client signing was not negotiated");
            cancellationToken.ThrowIfCancellationRequested();
            Check(client.Login(string.Empty, username, password, AuthenticationMethod.NTLMv2),
                "SMB login");
            loggedIn = true;
            if (ReadPrivate(client, "m_signingRequired") is not true ||
                ReadPrivate(client, "m_signingKey") is not byte[] { Length: > 0 })
                throw new IOException("SMB session is unsigned or guest");
            cancellationToken.ThrowIfCancellationRequested();
            store = client.TreeConnect(location.Share, out NTStatus status);
            Check(status, "SMB share connect");
            if (store is null) throw new IOException("SMB share unavailable");
            T result = operation(client, store);
            deadline.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception) when (deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("SMB operation exceeded 90 seconds.");
        }
        finally
        {
            try { store?.Disconnect(); } catch { }
            if (loggedIn) try { client.Logoff(); } catch { }
            if (client.IsConnected) try { client.Disconnect(); } catch { }
        }
    }

    private IReadOnlyList<Photo> List(ISMBFileStore store, CancellationToken cancellationToken)
    {
        var diagnostic = new SmbCatalogDiagnostics();
        Diagnostics = diagnostic;
        var entries = SmbDirectoryCatalog.Build(location.Folder, recursive,
            path => SmbDirectoryCatalog.ReadDirectory(store, path, cancellationToken),
            diagnostic, cancellationToken);
        lock (catalogGate) known = entries;
        return entries.Keys.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Select(name => new Photo(name)).ToArray();
    }

    private PreparedPhoto ReadPhoto(SMB2Client client, ISMBFileStore store, Photo photo,
        CancellationToken cancellationToken)
    {
        long listedSize;
        lock (catalogGate)
            if (!known.TryGetValue(photo.Id, out listedSize))
                throw new FileNotFoundException("Photo is no longer in the selected folder");
        if (listedSize <= 0 || listedSize > MaxPhotoBytes)
            throw new InvalidDataException("SMB image exceeds 20 MiB");
        string relativePath = location.Folder.Length == 0
            ? photo.Id : location.Folder + "\\" + photo.Id;
        Check(store.CreateFile(out object handle, out FileStatus fileStatus, relativePath,
            AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE, FileAttributes.Normal,
            ShareAccess.Read, CreateDisposition.FILE_OPEN,
            CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_ALERT,
            null), "SMB open photo");
        byte[] image;
        try
        {
            using var output = new MemoryStream();
            long offset = 0;
            int block = Math.Min((int)client.MaxReadSize, 1024 * 1024);
            if (block <= 0) throw new IOException("SMB invalid read size");
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                NTStatus status = store.ReadFile(out byte[] data, handle, offset, block);
                if (status == NTStatus.STATUS_END_OF_FILE) break;
                Check(status, "SMB read photo");
                if (data is null || data.Length == 0) break;
                if (output.Length + data.Length > MaxPhotoBytes)
                    throw new InvalidDataException("SMB photo grew beyond 20 MiB");
                output.Write(data, 0, data.Length);
                offset += data.Length;
            }
            image = output.ToArray();
        }
        finally { store.CloseFile(handle); }

        string extension = Path.GetExtension(photo.Id).ToLowerInvariant();
        try
        {
            ImageLimits.Validate(image, extension);
            return cache.StoreAsync(photo, image, extension, cancellationToken).GetAwaiter().GetResult();
        }
        finally { Array.Clear(image, 0, image.Length); }
    }

    private static object? ReadPrivate(object instance, string name) =>
        instance.GetType().GetField(name, PrivateInstance)?.GetValue(instance);

    private static void Check(NTStatus status, string stage)
    {
        if (status != NTStatus.STATUS_SUCCESS) throw new IOException(stage + ": " + status);
    }

}
