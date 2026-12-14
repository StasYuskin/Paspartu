using System.Diagnostics;
using SMBLibrary;
using SMBLibrary.Client;
using FileAttributes = SMBLibrary.FileAttributes;

namespace FrameTV.Sources.Smb;

public sealed class SmbCatalogDiagnostics
{
    public int Entries { get; internal set; }
    public int Directories { get; internal set; }
    public int Hidden { get; internal set; }
    public int InvalidNames { get; internal set; }
    public int Unsupported { get; internal set; }
    public int ZeroSize { get; internal set; }
    public int Oversize { get; internal set; }
    public int Supported { get; internal set; }
    public int Accepted { get; internal set; }
    public int ReparsePoints { get; internal set; }
    public string Summary => $"SMB: {Entries} entries, {Accepted} images, {Directories} folders; " +
        $"excluded {Oversize} over 20 MiB, {ZeroSize} empty, {Hidden} hidden, " +
        $"{Unsupported} other types, {InvalidNames} invalid names, {ReparsePoints} links.";
    public string EmptyMessage => Entries == 0 ? "The selected SMB folder is empty." :
        Accepted > 0 ? Summary : Directories > 0 && Supported == 0 ?
        "No images in this folder. Try Include subfolders or select a photo subfolder. " + Summary :
        "No JPEG/PNG files passed the folder checks. " + Summary;
}

public static class SmbDirectoryCatalog
{
    public const int MaxPhotoBytes = 20 * 1024 * 1024;
    public const int MaxImages = 20_000;
    public const int MaxEntries = 50_000;
    public const int MaxDepth = 16;

    // SMBLibrary 1.5.8.1 gathers ALL pages internally and normally returns
    // STATUS_NO_MORE_FILES together with the completed result, not an empty page.
    public static IReadOnlyList<FileDirectoryInformation> ReadDirectory(ISMBFileStore store,
        string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Check(store.CreateFile(out object handle, out _, path, AccessMask.GENERIC_READ,
            FileAttributes.Directory, ShareAccess.Read | ShareAccess.Write | ShareAccess.Delete,
            CreateDisposition.FILE_OPEN, CreateOptions.FILE_DIRECTORY_FILE, null), "SMB open folder");
        try
        {
            NTStatus status = store.QueryDirectory(out var entries, handle, "*",
                FileInformationClass.FileDirectoryInformation);
            token.ThrowIfCancellationRequested();
            if (status is not (NTStatus.STATUS_SUCCESS or NTStatus.STATUS_NO_MORE_FILES))
                Check(status, "SMB list folder");
            if (entries is null) throw new IOException("SMB directory returned no result object.");
            if (entries.Count > MaxEntries) throw new InvalidDataException("SMB directory exceeds 50,000 entries.");
            var result = new List<FileDirectoryInformation>(entries.Count);
            foreach (var entry in entries)
            {
                if (entry is not FileDirectoryInformation file)
                    throw new InvalidDataException("Unexpected SMB directory entry type; listing cannot be trusted.");
                result.Add(file);
            }
            return result;
        }
        finally { store.CloseFile(handle); }
    }

    public static Dictionary<string, long> Build(string root, bool recursive,
        Func<string, IReadOnlyList<FileDirectoryInformation>> read,
        SmbCatalogDiagnostics diagnostic, CancellationToken token)
    {
        var files = new Dictionary<string, long>(StringComparer.Ordinal);
        var directories = new Queue<(string Relative, int Depth)>();
        directories.Enqueue((string.Empty, 0));
        var elapsed = Stopwatch.StartNew();
        while (directories.TryDequeue(out var directory))
        {
            token.ThrowIfCancellationRequested();
            if (elapsed.Elapsed > TimeSpan.FromSeconds(90))
                throw new TimeoutException("SMB catalog exceeded 90 seconds. Select a smaller folder.");
            string path = Join(root, directory.Relative);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in read(path))
            {
                token.ThrowIfCancellationRequested();
                if (++diagnostic.Entries > MaxEntries)
                    throw new InvalidDataException("SMB catalog exceeds 50,000 entries. Select a smaller folder.");
                string name = file.FileName;
                if (name is "." or "..") continue;
                if (!SafeName(name)) { diagnostic.InvalidNames++; continue; }
                if (!seen.Add(name)) throw new IOException("SMB directory contains a repeated entry.");
                if (name.StartsWith('.')) { diagnostic.Hidden++; continue; }
                if ((file.FileAttributes & FileAttributes.ReparsePoint) != 0)
                { diagnostic.ReparsePoints++; continue; }
                if ((file.FileAttributes & FileAttributes.Directory) != 0)
                {
                    diagnostic.Directories++;
                    if (recursive)
                    {
                        if (directory.Depth >= MaxDepth)
                            throw new InvalidDataException("SMB folder exceeds 16 nesting levels. Select a smaller folder.");
                        directories.Enqueue((Join(directory.Relative, name), directory.Depth + 1));
                    }
                    continue;
                }
                if (!Supported(name)) { diagnostic.Unsupported++; continue; }
                diagnostic.Supported++;
                if (file.EndOfFile <= 0) { diagnostic.ZeroSize++; continue; }
                if (file.EndOfFile > MaxPhotoBytes) { diagnostic.Oversize++; continue; }
                files.Add(Join(directory.Relative, name), file.EndOfFile);
                diagnostic.Accepted++;
                if (files.Count > MaxImages)
                    throw new InvalidDataException("SMB catalog exceeds 20,000 images. Select a smaller folder.");
            }
        }
        return files;
    }

    private static bool SafeName(string name) => !string.IsNullOrEmpty(name) &&
        name.IndexOfAny(new[] { '\\', '/', '\0', ':' }) < 0;
    private static bool Supported(string name) => Path.GetExtension(name).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png";
    private static string Join(string folder, string name) => folder.Length == 0 ? name :
        name.Length == 0 ? folder : folder + "\\" + name;
    private static void Check(NTStatus status, string stage)
    {
        if (status != NTStatus.STATUS_SUCCESS) throw new IOException(stage + ": " + status);
    }
}
