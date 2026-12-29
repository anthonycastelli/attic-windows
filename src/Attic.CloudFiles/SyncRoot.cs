using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Attic.Core;
using Attic.Core.Activity;
using Attic.Core.Client;
using Attic.Core.Sync;
using Windows.Security.Cryptography;
using Windows.Storage;
using Windows.Storage.Provider;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.CloudFilters;

namespace Attic.CloudFiles;

/// <summary>Attic in Explorer's sidebar: registers the folder with Windows, and downloads a
/// file's content when something opens it.</summary>
public sealed class SyncRoot : IDisposable
{
    /// <summary>Windows takes content in 4 KB steps, except at the end of a file.</summary>
    private const int BlockSize = 4096;
    private const int BufferSize = 256 * BlockSize;
    private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(45);

    private readonly LocalTree tree;
    private readonly AtticClient client;
    private readonly ItemDatabase database;
    private readonly TransferMonitor transfers;
    private readonly ActivityLog activity;
    private readonly ConcurrentDictionary<long, CancellationTokenSource> fetching = new();
    private GCHandle self;
    private CF_CONNECTION_KEY connection;
    private bool connected;

    /// <summary>The content on the server isn't the version Windows asked for: pull first.</summary>
    public event Action? OutOfDate;

    public SyncRoot(LocalTree tree, AtticClient client, ItemDatabase database, TransferMonitor transfers, ActivityLog activity)
    {
        (this.tree, this.client, this.database, this.transfers, this.activity) = (tree, client, database, transfers, activity);
    }

    // MARK: Registration

    private static string RootID(Guid account)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return $"Attic!{identity.User!.Value}!{account:N}";
    }

    /// <summary>Puts Attic in Explorer. Safe to call at every launch.</summary>
    public static async Task RegisterAsync(string path, ServerAccount account, string icon)
    {
        Directory.CreateDirectory(path);
        var info = new StorageProviderSyncRootInfo
        {
            Id = RootID(account.User.ID),
            Path = await StorageFolder.GetFolderFromPathAsync(path),
            DisplayNameResource = "Attic",
            IconResource = icon,
            Version = AppVersion.Current,
            // A file downloads whole before an app gets it, so an app never edits half a file.
            HydrationPolicy = StorageProviderHydrationPolicy.Full,
            HydrationPolicyModifier = StorageProviderHydrationPolicyModifier.AutoDehydrationAllowed,
            // Everything is listed up front, so Explorer's search finds files never opened here.
            PopulationPolicy = StorageProviderPopulationPolicy.AlwaysFull,
            InSyncPolicy = StorageProviderInSyncPolicy.Default,
            HardlinkPolicy = StorageProviderHardlinkPolicy.None,
            ShowSiblingsAsGroup = false,
            Context = CryptographicBuffer.ConvertStringToBinary(account.User.ID.ToString("N"), BinaryStringEncoding.Utf8),
        };
        if (account.WebURL is { } web) info.RecycleBinUri = web.At("trash");
        StorageProviderSyncRootManager.Register(info);
    }

    /// <summary>Takes Attic out of Explorer. Files already downloaded stay as ordinary files;
    /// online-only ones go.</summary>
    public static void Unregister(Guid account)
    {
        try { StorageProviderSyncRootManager.Unregister(RootID(account)); }
        catch (COMException error) { Log.Error("Couldn't unregister the sync root", error); }
    }

    // MARK: Connection

    public unsafe void Connect()
    {
        self = GCHandle.Alloc(this);
        var callbacks = stackalloc CF_CALLBACK_REGISTRATION[3];
        callbacks[0] = new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_DATA, Callback = &FetchData };
        callbacks[1] = new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_CANCEL_FETCH_DATA, Callback = &CancelFetchData };
        callbacks[2] = new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NONE, Callback = null };
        CF_CONNECTION_KEY key;
        fixed (char* path = tree.Root)
        {
            PInvoke.CfConnectSyncRoot(path, callbacks, (void*)GCHandle.ToIntPtr(self),
                CF_CONNECT_FLAGS.CF_CONNECT_FLAG_BLOCK_SELF_IMPLICIT_HYDRATION, &key).ThrowOnFailure();
        }
        connection = key;
        connected = true;
    }

    public void Dispose()
    {
        if (!connected) return;
        connected = false;
        foreach (var fetch in fetching.Values) fetch.Cancel();
        PInvoke.CfDisconnectSyncRoot(connection);
        // Not freed: a callback may still be on its way in, and there's one per sign-in.
    }

    // MARK: Callbacks

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe void FetchData(CF_CALLBACK_INFO* info, CF_CALLBACK_PARAMETERS* parameters)
    {
        if (GCHandle.FromIntPtr((nint)info->CallbackContext).Target is not SyncRoot root) return;
        var request = new FetchRequest(info->ConnectionKey, info->TransferKey,
            info->FileIdentityLength == 16 ? new Guid(new ReadOnlySpan<byte>(info->FileIdentity, 16)) : Guid.Empty,
            info->FileSize, parameters->Anonymous.FetchData.RequiredFileOffset, parameters->Anonymous.FetchData.RequiredLength);
        // The callback must return soon; the content follows through CfExecute.
        _ = Task.Run(() => root.FetchAsync(request));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe void CancelFetchData(CF_CALLBACK_INFO* info, CF_CALLBACK_PARAMETERS* parameters)
    {
        if (GCHandle.FromIntPtr((nint)info->CallbackContext).Target is SyncRoot root
            && root.fetching.TryGetValue(info->TransferKey, out var fetch)) fetch.Cancel();
    }

    private sealed record FetchRequest(CF_CONNECTION_KEY Connection, long Transfer, Guid Item, long FileSize, long Offset, long Length);

    private async Task FetchAsync(FetchRequest request)
    {
        using var cancel = new CancellationTokenSource();
        fetching[request.Transfer] = cancel;
        var item = database.Get(request.Item);
        try
        {
            if (item is null) throw new IOException("Not an item Attic knows.");
            using var transfer = transfers.Begin(TransferDirection.Download, item.Name, request.Length);
            var end = Math.Min(request.Offset + request.Length, request.FileSize);
            cancel.CancelAfter(StallLimit);
            using var content = await client.OpenContentAsync(item.ID, request.Offset, end < request.FileSize ? end - request.Offset : null, cancel.Token);
            if (content.Version is { } version && version != item.ContentVersion)
            {
                OutOfDate?.Invoke();
                throw new IOException("The file just changed on the server.");
            }
            var buffer = new byte[BufferSize];
            for (var offset = request.Offset; offset < end;)
            {
                var length = (int)Math.Min(buffer.Length, end - offset);
                cancel.CancelAfter(StallLimit);
                await content.Stream.ReadExactlyAsync(buffer.AsMemory(0, length), cancel.Token);
                Send(request, buffer, offset, length);
                offset += length;
                transfer.Report(offset - request.Offset);
                PInvoke.CfReportProviderProgress(request.Connection, request.Transfer, end - request.Offset, offset - request.Offset);
            }
            activity.Record(ActivityKind.Downloaded, item.Name);
        }
        catch (Exception error)
        {
            if (error is not OperationCanceledException) Log.Error("Couldn't download a file", error);
            Fail(request, error is AtticException { Failure: AtticFailure.Offline } or HttpRequestException
                ? NTSTATUS.STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE : NTSTATUS.STATUS_CLOUD_FILE_UNSUCCESSFUL);
        }
        finally
        {
            fetching.TryRemove(request.Transfer, out _);
        }
    }

    private static unsafe void Send(FetchRequest request, byte[] buffer, long offset, int length)
    {
        fixed (byte* data = buffer) Transfer(request, NTSTATUS.STATUS_SUCCESS, data, offset, length).ThrowOnFailure();
    }

    private static unsafe void Fail(FetchRequest request, NTSTATUS status) =>
        // May fail itself if Windows gave up on the request already; there's nothing left to tell.
        Transfer(request, status, null, request.Offset, request.Length);

    private static unsafe HRESULT Transfer(FetchRequest request, NTSTATUS status, byte* data, long offset, long length)
    {
        var operation = new CF_OPERATION_INFO
        {
            StructSize = (uint)sizeof(CF_OPERATION_INFO),
            Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA,
            ConnectionKey = request.Connection,
            TransferKey = request.Transfer,
        };
        var parameters = new CF_OPERATION_PARAMETERS();
        // CF_SIZE_OF_OP_PARAM(TransferData): up to the end of this member, not the whole union.
        parameters.ParamSize = (uint)((byte*)&parameters.Anonymous - (byte*)&parameters) + (uint)sizeof(CF_OPERATION_PARAMETERS._Anonymous_e__Union._TransferData_e__Struct);
        parameters.Anonymous.TransferData.CompletionStatus = status;
        parameters.Anonymous.TransferData.Buffer = data;
        parameters.Anonymous.TransferData.Offset = offset;
        parameters.Anonymous.TransferData.Length = length;
        return PInvoke.CfExecute(&operation, &parameters);
    }
}
