using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace ShadowBackup.Windows.Tests;

/// <summary>
/// A temporary cloud sync root through the Cloud Filter API (cldapi.dll), the API OneDrive and Dropbox use: it creates
/// real cloud placeholders, hydrated or not, and serves their content when something reads a placeholder that is not
/// hydrated (the provider's FETCH_DATA callback). Disposing disconnects and unregisters the sync root.
/// </summary>
internal sealed unsafe partial class CloudSyncRoot : IDisposable
{
    private const uint CfHydrationPolicyFull = 2;
    private const uint CfPopulationPolicyAlwaysFull = 3;
    private const uint CfPlaceholderCreateFlagMarkInSync = 0x2;
    private const uint CfConvertFlagMarkInSync = 0x1;
    private const int CfCallbackTypeFetchData = 0;
    private const int CfCallbackTypeNone = -1;
    private const int CfOperationTypeTransferData = 0;

    private readonly ConcurrentDictionary<string, byte[]> _contents = new(StringComparer.Ordinal);
    private readonly GCHandle _self;
    private long _connectionKey;
    private bool _registered;

    private CloudSyncRoot(string path)
    {
        Path = path;
        _self = GCHandle.Alloc(this);
    }

    /// <summary>The sync root folder.</summary>
    public string Path { get; }

    /// <summary>How many times a placeholder's content was downloaded (fetched from this provider).</summary>
    public int Downloads;

    /// <summary>
    /// Registers and connects <paramref name="path"/> (an empty folder) as a sync root, or skips the test where the Cloud
    /// Filter API is unavailable (no cldapi.dll, the filter not running, or a file system without placeholder support).
    /// </summary>
    public static CloudSyncRoot Create(string path)
    {
        Directory.CreateDirectory(path);
        Assert.SkipUnless(NativeLibrary.TryLoad("cldapi.dll", out _), "The Cloud Filter API (cldapi.dll) is not available.");
        var root = new CloudSyncRoot(path);
        try
        {
            var registered = root.Register();
            Assert.SkipWhen(registered is { } error, $"The Cloud Filter API cannot register a sync root here: {registered?.Message}");
            root.Connect();
            return root;
        }
        catch
        {
            root.Dispose();
            throw;
        }
    }

    /// <summary>Creates a placeholder whose <paramref name="content"/> stays in the cloud: reading it downloads it.</summary>
    public string AddCloudOnlyFile(string name, byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        _contents[name] = content;
        var identity = Encoding.Unicode.GetBytes(name);
        var now = DateTime.UtcNow.ToFileTimeUtc();
        fixed (char* relativeName = name)
        fixed (byte* identityBytes = identity)
        {
            var info = new PlaceholderCreateInfo
            {
                RelativeFileName = relativeName,
                CreationTime = now,
                LastAccessTime = now,
                LastWriteTime = now,
                ChangeTime = now,
                FileAttributes = (uint)FileAttributes.Normal,
                FileSize = content.Length,
                FileIdentity = identityBytes,
                FileIdentityLength = (uint)identity.Length,
                Flags = CfPlaceholderCreateFlagMarkInSync,
            };
            ThrowIfFailed(CfCreatePlaceholders(Path, &info, 1, 0, out _), $"create the placeholder '{name}'");
            ThrowIfFailed(info.Result, $"create the placeholder '{name}'");
        }

        return System.IO.Path.Combine(Path, name);
    }

    /// <summary>Creates a placeholder whose <paramref name="content"/> is fully available locally (hydrated).</summary>
    public string AddHydratedFile(string name, byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        _contents[name] = content;
        var path = System.IO.Path.Combine(Path, name);
        File.WriteAllBytes(path, content);
        var identity = Encoding.Unicode.GetBytes(name);
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        fixed (byte* identityBytes = identity)
        {
            ThrowIfFailed(
                CfConvertToPlaceholder(file.SafeFileHandle.DangerousGetHandle(), identityBytes, (uint)identity.Length, CfConvertFlagMarkInSync, out _, IntPtr.Zero),
                $"convert '{name}' to a placeholder");
        }

        return path;
    }

    /// <summary>The placeholder's pin and in-sync state as the Cloud Filter API reports them (without reading its data).</summary>
    public static (int PinState, int InSyncState) PlaceholderState(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = stackalloc byte[1024];
        ThrowIfFailed(CfGetPlaceholderInfo(handle.DangerousGetHandle(), 0, buffer, 1024, out _), $"read the placeholder state of '{path}'");
        return (((int*)buffer)[0], ((int*)buffer)[1]);
    }

    public void Dispose()
    {
        if (_connectionKey != 0)
        {
            _ = CfDisconnectSyncRoot(_connectionKey);
            _connectionKey = 0;
        }

        if (_registered)
        {
            _ = CfUnregisterSyncRoot(Path);
            _registered = false;
        }

        if (_self.IsAllocated)
        {
            _self.Free();
        }
    }

    private Exception? Register()
    {
        var providerId = Guid.NewGuid();
        fixed (char* name = "ShadowBackup.Tests")
        fixed (char* version = "1.0")
        {
            var registration = new SyncRegistration
            {
                StructSize = (uint)sizeof(SyncRegistration),
                ProviderName = name,
                ProviderVersion = version,
                ProviderId = providerId,
            };
            var policies = new SyncPolicies
            {
                StructSize = (uint)sizeof(SyncPolicies),
                HydrationPrimary = (ushort)CfHydrationPolicyFull,
                PopulationPrimary = (ushort)CfPopulationPolicyAlwaysFull,
            };
            var result = CfRegisterSyncRoot(Path, &registration, &policies, 0);
            if (result < 0)
            {
                return Marshal.GetExceptionForHR(result);
            }
        }

        _registered = true;
        return null;
    }

    private void Connect()
    {
        var callbacks = stackalloc CallbackRegistration[2];
        callbacks[0] = new CallbackRegistration { Type = CfCallbackTypeFetchData, Callback = &OnFetchData };
        callbacks[1] = new CallbackRegistration { Type = CfCallbackTypeNone, Callback = null };
        ThrowIfFailed(CfConnectSyncRoot(Path, callbacks, GCHandle.ToIntPtr(_self), 0, out _connectionKey), "connect the sync root");
    }

    /// <summary>Serves a read of a placeholder that is not hydrated: transfers the whole file at once.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void OnFetchData(CallbackInfo* info, CallbackParameters* parameters)
    {
        var root = (CloudSyncRoot)GCHandle.FromIntPtr(info->CallbackContext).Target!;
        var name = new string((char*)info->FileIdentity, 0, (int)info->FileIdentityLength / sizeof(char));
        var content = root._contents[name];
        Interlocked.Increment(ref root.Downloads);
        fixed (byte* buffer = content)
        {
            var operation = new OperationInfo
            {
                StructSize = (uint)sizeof(OperationInfo),
                Type = CfOperationTypeTransferData,
                ConnectionKey = info->ConnectionKey,
                TransferKey = info->TransferKey,
                CorrelationVector = info->CorrelationVector,
                RequestKey = info->RequestKey,
            };
            var transfer = new TransferDataParameters
            {
                ParamSize = (uint)sizeof(TransferDataParameters),
                CompletionStatus = 0,
                Buffer = buffer,
                Offset = 0,
                Length = content.Length,
            };
            _ = CfExecute(&operation, &transfer);
        }
    }

    private static void ThrowIfFailed(int hresult, string what)
    {
        if (hresult < 0)
        {
            throw new IOException($"Cannot {what}.", new Win32Exception(hresult));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SyncRegistration
    {
        public uint StructSize;
        public char* ProviderName;
        public char* ProviderVersion;
        public void* SyncRootIdentity;
        public uint SyncRootIdentityLength;
        public void* FileIdentity;
        public uint FileIdentityLength;
        public Guid ProviderId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SyncPolicies
    {
        public uint StructSize;
        public ushort HydrationPrimary;
        public ushort HydrationModifier;
        public ushort PopulationPrimary;
        public ushort PopulationModifier;
        public uint InSync;
        public uint HardLink;
        public uint PlaceholderManagement;
    }

    /// <summary>CF_PLACEHOLDER_CREATE_INFO with its CF_FS_METADATA (FILE_BASIC_INFO + size) inlined.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PlaceholderCreateInfo
    {
        public char* RelativeFileName;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
        public long FileSize;
        public byte* FileIdentity;
        public uint FileIdentityLength;
        public uint Flags;
        public int Result;
        public long CreateUsn;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CallbackRegistration
    {
        public int Type;
        public delegate* unmanaged[Stdcall]<CallbackInfo*, CallbackParameters*, void> Callback;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CallbackInfo
    {
        public uint StructSize;
        public long ConnectionKey;
        public IntPtr CallbackContext;
        public char* VolumeGuidName;
        public char* VolumeDosName;
        public uint VolumeSerialNumber;
        public long SyncRootFileId;
        public void* SyncRootIdentity;
        public uint SyncRootIdentityLength;
        public long FileId;
        public long FileSize;
        public void* FileIdentity;
        public uint FileIdentityLength;
        public char* NormalizedPath;
        public long TransferKey;
        public byte PriorityHint;
        public void* CorrelationVector;
        public void* ProcessInfo;
        public long RequestKey;
    }

    /// <summary>The fixed part of CF_CALLBACK_PARAMETERS; only the FETCH_DATA callback is registered and it needs none of it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct CallbackParameters
    {
        public uint ParamSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OperationInfo
    {
        public uint StructSize;
        public int Type;
        public long ConnectionKey;
        public long TransferKey;
        public void* CorrelationVector;
        public void* SyncStatus;
        public long RequestKey;
    }

    /// <summary>CF_OPERATION_PARAMETERS for TRANSFER_DATA (the union starts at offset 8).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct TransferDataParameters
    {
        public uint ParamSize;
        public uint Padding;
        public uint Flags;
        public int CompletionStatus;
        public byte* Buffer;
        public long Offset;
        public long Length;
    }

    [LibraryImport("cldapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CfRegisterSyncRoot(string syncRootPath, SyncRegistration* registration, SyncPolicies* policies, uint flags);

    [LibraryImport("cldapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CfUnregisterSyncRoot(string syncRootPath);

    [LibraryImport("cldapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CfConnectSyncRoot(string syncRootPath, CallbackRegistration* callbackTable, IntPtr callbackContext, uint connectFlags, out long connectionKey);

    [LibraryImport("cldapi.dll")]
    private static partial int CfDisconnectSyncRoot(long connectionKey);

    [LibraryImport("cldapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CfCreatePlaceholders(string baseDirectoryPath, PlaceholderCreateInfo* placeholders, uint count, uint flags, out uint entriesProcessed);

    [LibraryImport("cldapi.dll")]
    private static partial int CfConvertToPlaceholder(IntPtr fileHandle, byte* fileIdentity, uint fileIdentityLength, uint flags, out long convertUsn, IntPtr overlapped);

    [LibraryImport("cldapi.dll")]
    private static partial int CfGetPlaceholderInfo(IntPtr fileHandle, int infoClass, byte* infoBuffer, uint infoBufferLength, out uint returnedLength);

    [LibraryImport("cldapi.dll")]
    private static partial int CfExecute(OperationInfo* operationInfo, TransferDataParameters* operationParameters);
}
