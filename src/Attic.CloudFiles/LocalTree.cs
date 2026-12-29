using Attic.Core;
using Attic.Core.Api;
using Attic.Core.Sync;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.CloudFilters;
using Windows.Win32.Storage.FileSystem;

namespace Attic.CloudFiles;

/// <summary>The Attic folder on disk, through the Cloud Files API. Every synced file and folder
/// is a placeholder whose file identity is its item's ID.</summary>
public sealed class LocalTree(string root) : ILocalTree
{
    private const int IdentityLength = 16;
    private const long WholeFile = -1; // CF_EOF

    private readonly SemaphoreSlim hydrating = new(3);

    public string Root { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

    public bool RootExists => Directory.Exists(Root);

    public string FullPath(string path) => path.Length == 0 ? Root : Path.Combine(Root, path.Replace('/', '\\'));

    /// <summary>The path inside the Attic folder, or null when it's elsewhere.</summary>
    public string? Relative(string fullPath)
    {
        if (fullPath.Equals(Root, StringComparison.OrdinalIgnoreCase)) return "";
        return fullPath.StartsWith(Root + "\\", StringComparison.OrdinalIgnoreCase) ? fullPath[(Root.Length + 1)..].Replace('\\', '/') : null;
    }

    public LocalEntry? Find(string path)
    {
        if (path.Length == 0) return RootExists ? new LocalEntry("", true, 0, null, true, true, PinState.Unspecified) : null;
        var folder = new DirectoryInfo(FullPath(RelativePath.Parent(path)));
        if (!folder.Exists) return null;
        // Listed rather than opened, for the name's real casing.
        var name = RelativePath.Name(path);
        var info = folder.EnumerateFileSystemInfos(name).FirstOrDefault(info => info.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return info is null ? null : Entry(RelativePath.Join(RelativePath.Parent(path), info.Name), info);
    }

    public IReadOnlyList<LocalEntry> Children(string path)
    {
        var entries = new List<LocalEntry>();
        foreach (var info in new DirectoryInfo(FullPath(path)).EnumerateFileSystemInfos())
        {
            if (Entry(RelativePath.Join(path, info.Name), info) is { } entry) entries.Add(entry);
        }
        return entries;
    }

    private LocalEntry? Entry(string path, FileSystemInfo info)
    {
        try
        {
            var isFolder = info is DirectoryInfo;
            var size = info is FileInfo file ? file.Length : 0;
            // Null for a cloud placeholder, though it's a reparse point too.
            var isLink = info.LinkTarget is not null;
            var placeholder = isLink ? null : Inspect(FullPath(path));
            return new LocalEntry(path, isFolder, size, placeholder?.ID, placeholder?.InSync ?? false,
                IsHydrated: isFolder || placeholder is null || placeholder.OnDisk >= size, placeholder?.Pin ?? PinState.Unspecified, isLink);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private sealed record Placeholder(Guid ID, bool InSync, long OnDisk, PinState Pin);

    private static unsafe Placeholder? Inspect(string fullPath)
    {
        // Attributes only: this never downloads the file, and works while an app has it open.
        HANDLE handle;
        fixed (char* name = LongPath(fullPath))
        {
            handle = PInvoke.CreateFile(name, (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES,
                FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
                null, FILE_CREATION_DISPOSITION.OPEN_EXISTING, FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS, HANDLE.Null);
        }
        if (handle == HANDLE.INVALID_HANDLE_VALUE) throw Failure(System.Runtime.InteropServices.Marshal.GetHRForLastWin32Error(), fullPath);
        try
        {
            var size = (uint)(sizeof(CF_PLACEHOLDER_STANDARD_INFO) + IdentityLength);
            var buffer = stackalloc byte[(int)size];
            uint returned;
            var result = PInvoke.CfGetPlaceholderInfo(handle, CF_PLACEHOLDER_INFO_CLASS.CF_PLACEHOLDER_INFO_STANDARD, buffer, size, &returned);
            // Not a placeholder, or another provider's.
            if (result.Failed) return null;
            var info = (CF_PLACEHOLDER_STANDARD_INFO*)buffer;
            if (info->FileIdentityLength != IdentityLength) return null;
            var id = new Guid(new ReadOnlySpan<byte>(&info->FileIdentity, IdentityLength));
            var pin = info->PinState switch
            {
                CF_PIN_STATE.CF_PIN_STATE_PINNED => PinState.Pinned,
                CF_PIN_STATE.CF_PIN_STATE_UNPINNED => PinState.Unpinned,
                _ => PinState.Unspecified,
            };
            return new Placeholder(id, info->InSyncState == CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC, info->OnDiskDataSize, pin);
        }
        finally
        {
            PInvoke.CloseHandle(handle);
        }
    }

    public FileStamp Stamp(string path)
    {
        var info = new FileInfo(FullPath(path));
        return new FileStamp(info.Length, info.LastWriteTimeUtc.Ticks);
    }

    public Stream OpenRead(string path) => new FileStream(FullPath(path), new FileStreamOptions
    {
        Mode = FileMode.Open,
        Access = FileAccess.Read,
        Share = FileShare.ReadWrite | FileShare.Delete,
        Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
    });

    // MARK: Placeholders

    public unsafe void CreatePlaceholder(string path, ItemDTO item)
    {
        var folder = FullPath(RelativePath.Parent(path));
        var identity = item.ID;
        var info = new CF_PLACEHOLDER_CREATE_INFO
        {
            FsMetadata = Metadata(item),
            FileIdentity = &identity,
            FileIdentityLength = IdentityLength,
            Flags = CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC,
        };
        // The whole tree is listed up front, so Windows never asks for a folder's contents.
        if (item.Kind == ItemKind.Folder) info.Flags |= CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_DISABLE_ON_DEMAND_POPULATION;
        fixed (char* parent = folder)
        fixed (char* name = RelativePath.Name(path))
        {
            info.RelativeFileName = name;
            uint processed;
            Check(PInvoke.CfCreatePlaceholders(parent, &info, 1, CF_CREATE_FLAGS.CF_CREATE_FLAG_NONE, &processed), path);
        }
        // It takes "Always keep on this device" from its folder; downloading it is up to us.
        if (item.Kind == ItemKind.File && Find(path) is { Pin: PinState.Pinned, IsHydrated: false }) Hydrate(path);
    }

    public unsafe bool Adopt(string path, ItemDTO item, FileStamp? ifUnchangedSince)
    {
        var known = Inspect(FullPath(path));
        using var file = Open(path, CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_WRITE_ACCESS);
        if (ifUnchangedSince is { } stamp && Stamp(path) != stamp) return false;
        var identity = item.ID;
        Check(known is null
            ? PInvoke.CfConvertToPlaceholder(file.Handle, &identity, IdentityLength, CF_CONVERT_FLAGS.CF_CONVERT_FLAG_MARK_IN_SYNC, null, null)
            : PInvoke.CfUpdatePlaceholder(file.Handle, null, &identity, IdentityLength, null, 0, CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC, null, null), path);
        return true;
    }

    public unsafe void SetRemoteContent(string path, ItemDTO item)
    {
        var pinned = Find(path)?.Pin == PinState.Pinned;
        // Exclusive: an app that has it open would see the content change under it. If one does,
        // this throws and the engine tries again later.
        using (var file = Open(path, CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_EXCLUSIVE | CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_WRITE_ACCESS))
        {
            // Windows won't free a kept file, or one it thinks has unsent changes.
            if (pinned) Check(PInvoke.CfSetPinState(file.Handle, CF_PIN_STATE.CF_PIN_STATE_UNSPECIFIED, CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_NONE, null), path);
            try
            {
                Check(PInvoke.CfSetInSyncState(file.Handle, CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC, CF_SET_IN_SYNC_FLAGS.CF_SET_IN_SYNC_FLAG_NONE, null), path);
                var identity = item.ID;
                var metadata = Metadata(item);
                Check(PInvoke.CfUpdatePlaceholder(file.Handle, &metadata, &identity, IdentityLength, null, 0,
                    CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC | CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DEHYDRATE, null, null), path);
            }
            finally
            {
                if (pinned) PInvoke.CfSetPinState(file.Handle, CF_PIN_STATE.CF_PIN_STATE_PINNED, CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_NONE, null);
            }
        }
        if (pinned) Hydrate(path);
    }

    public unsafe void MarkInSync(string path)
    {
        using var file = Open(path, CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_WRITE_ACCESS);
        Check(PInvoke.CfSetInSyncState(file.Handle, CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC, CF_SET_IN_SYNC_FLAGS.CF_SET_IN_SYNC_FLAG_NONE, null), path);
    }

    public unsafe void Detach(string path)
    {
        using var file = Open(path, CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_EXCLUSIVE | CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_WRITE_ACCESS);
        Check(PInvoke.CfRevertPlaceholder(file.Handle, CF_REVERT_FLAGS.CF_REVERT_FLAG_NONE, null), path);
    }

    public async void Hydrate(string path)
    {
        await hydrating.WaitAsync();
        try
        {
            await Task.Run(() => HydrateNow(path));
        }
        catch (IOException error)
        {
            // Offline or in use: the hourly full look starts it again.
            Log.Error("Couldn't download a kept file", error);
        }
        finally
        {
            hydrating.Release();
        }
    }

    private unsafe void HydrateNow(string path)
    {
        using var file = Open(path, CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_NONE);
        Check(PInvoke.CfHydratePlaceholder(file.Handle, 0, WholeFile, CF_HYDRATE_FLAGS.CF_HYDRATE_FLAG_NONE, null), path);
    }

    public unsafe void Dehydrate(string path)
    {
        using var file = Open(path, CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_EXCLUSIVE | CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_WRITE_ACCESS);
        Check(PInvoke.CfDehydratePlaceholder(file.Handle, 0, WholeFile, CF_DEHYDRATE_FLAGS.CF_DEHYDRATE_FLAG_NONE, null), path);
    }

    // MARK: Files

    public void Move(string from, string to)
    {
        var (source, target) = (FullPath(from), FullPath(to));
        if (Directory.Exists(source)) Directory.Move(source, target);
        else File.Move(source, target);
    }

    public void Delete(string path)
    {
        var target = FullPath(path);
        if (Directory.Exists(target))
        {
            // Never recursive: the engine empties a folder first, so something new in it stops this.
            Directory.Delete(target);
            return;
        }
        if (!File.Exists(target)) return;
        var attributes = File.GetAttributes(target);
        if (attributes.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(target, attributes & ~FileAttributes.ReadOnly);
        File.Delete(target);
    }

    // MARK: Helpers

    private static CF_FS_METADATA Metadata(ItemDTO item)
    {
        var modified = item.ModifiedAt.ToFileTime();
        return new CF_FS_METADATA
        {
            FileSize = item.Kind == ItemKind.File ? item.Size : 0,
            BasicInfo = new FILE_BASIC_INFO
            {
                CreationTime = item.CreatedAt.ToFileTime(),
                LastAccessTime = modified,
                LastWriteTime = modified,
                ChangeTime = modified,
                FileAttributes = (uint)(item.Kind == ItemKind.Folder
                    ? FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_DIRECTORY : FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL),
            },
        };
    }

    private unsafe OpenFile Open(string path, CF_OPEN_FILE_FLAGS flags)
    {
        HANDLE handle;
        fixed (char* name = LongPath(FullPath(path))) Check(PInvoke.CfOpenFileWithOplock(name, flags, &handle), path);
        return new OpenFile(handle);
    }

    private readonly struct OpenFile(HANDLE handle) : IDisposable
    {
        public HANDLE Handle { get; } = handle;
        public void Dispose() => PInvoke.CfCloseHandle(Handle);
    }

    private static string LongPath(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    private static void Check(HRESULT result, string path)
    {
        if (result.Failed) throw Failure(result.Value, path);
    }

    /// <summary>Always an IOException, which is what the engine expects of a file it can't use.</summary>
    private static IOException Failure(int result, string path) => (result & 0xFFFF) switch
    {
        2 => new FileNotFoundException("Not there.", path) { HResult = result },
        3 => new DirectoryNotFoundException("Not there: " + path) { HResult = result },
        _ => new IOException($"Windows refused ({result:X8}): {path}", result),
    };
}
