using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Backspace.Services.Platform.Windows;

/// <summary>
/// A Windows shadow copy of one volume, made the way restic makes its own for
/// <c>--use-fs-snapshot</c> (engine/restic, internal/fs/vss_windows.go): a
/// "copy" backup, with the programs that register for it (VSS writers) asked
/// to put their files in order first. It lasts until <see cref="Dispose"/>, or
/// until this process ends: Windows removes a backup shadow copy whose maker
/// is gone. Backups that start together read one of these (U382) instead of
/// each making its own; see <see cref="SharedShadowCopies"/>.
///
/// <para>Every call is made on the thread that created it, which must be in
/// the multithreaded apartment (<see cref="ShadowCopyHolder"/> keeps one).</para>
/// </summary>
internal sealed class VssBackupSnapshot : IDisposable
{
    private IntPtr _components;
    private readonly Guid _snapshotId;

    internal string Volume { get; }
    /// <summary>Where the shadow copy's files are: <c>\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN</c>.</summary>
    internal string Device { get; }
    internal DateTime MadeUtc { get; }

    private VssBackupSnapshot(IntPtr components, Guid snapshotId, string volume, string device, DateTime madeUtc)
    {
        _components = components; _snapshotId = snapshotId; Volume = volume; Device = device; MadeUtc = madeUtc;
    }

    // HRESULTs restic and Windows' documentation name.
    private const int VssSnapshotSetInProgress = unchecked((int)0x80042316);
    private const int VssAsyncPending = 0x00042309, VssAsyncFinished = 0x0004230A, VssAsyncCancelled = 0x0004230B;
    private const int RpcChangedMode = unchecked((int)0x80010106), RpcTooLate = unchecked((int)0x80010119);
    private const int ContextBackup = 0, BackupTypeCopy = 5, ObjectSnapshot = 3;

    /// <summary>Makes the shadow copy of <paramref name="volume"/> ("C:\" or a
    /// mounted folder, with its final backslash), within <paramref name="timeout"/>.
    /// Throws <see cref="VssException"/> with what Windows answered.</summary>
    internal static VssBackupSnapshot Create(string volume, TimeSpan timeout)
    {
        if (!volume.EndsWith('\\')) volume += "\\";
        var deadline = DateTime.UtcNow + timeout;
        var hr = CoInitializeEx(IntPtr.Zero, 0 /* COINIT_MULTITHREADED */);
        if (hr < 0 && hr != RpcChangedMode) throw new VssException("COM could not start", hr);
        var components = CreateComponents();
        var prepared = false;
        try
        {
            Check(Call<WithPointer>(components, 5)(components, IntPtr.Zero), "InitializeForBackup");
            Check(Call<WithInt>(components, 35)(components, ContextBackup), "SetContext");
            Check(Call<SetBackupStateFn>(components, 6)(components, 0, 0, BackupTypeCopy, 0), "SetBackupState");
            WaitFor(components, 9, "GatherWriterMetadata", deadline);
            Guid set;
            while (true)
            {
                hr = Call<WithGuidOut>(components, 36)(components, out set);
                // Another shadow copy is being made (another program): restic
                // waits for it in 5 s steps until its deadline, and so does this.
                if (hr == VssSnapshotSetInProgress && DateTime.UtcNow.AddSeconds(5) < deadline) { Thread.Sleep(5000); continue; }
                Check(hr, "StartSnapshotSet");
                break;
            }
            Check(Call<AddToSnapshotSetFn>(components, 37)(components, volume, Guid.Empty, out var snapshotId), "AddToSnapshotSet");
            prepared = true;
            WaitFor(components, 14, "PrepareForBackup", deadline);
            WaitFor(components, 38, "DoSnapshotSet", deadline);
            var device = DeviceOf(components, snapshotId);
            return new VssBackupSnapshot(components, snapshotId, volume, device, DateTime.UtcNow);
        }
        catch
        {
            if (prepared) Call<WithNothing>(components, 15)(components); // AbortBackup
            Marshal.Release(components);
            throw;
        }
    }

    /// <summary>Lets the writers know the copy is done and removes it.</summary>
    public void Dispose()
    {
        var components = Interlocked.Exchange(ref _components, IntPtr.Zero);
        if (components == IntPtr.Zero) return;
        try
        {
            try { WaitFor(components, 27, "BackupComplete", DateTime.UtcNow.AddMinutes(5)); }
            catch (VssException) { /* Removed below all the same. */ }
            var hr = Call<DeleteSnapshotsFn>(components, 39)(components, _snapshotId, ObjectSnapshot, 1, out _, out _);
            if (hr < 0) Call<WithNothing>(components, 15)(components);
        }
        finally { Marshal.Release(components); }
    }

    private static string DeviceOf(IntPtr components, Guid snapshotId)
    {
        // VSS_SNAPSHOT_PROP: two GUIDs and a LONG, then the device's name.
        var properties = Marshal.AllocCoTaskMem(256);
        try
        {
            for (var i = 0; i < 256; i++) Marshal.WriteByte(properties, i, 0);
            Check(Call<GetSnapshotPropertiesFn>(components, 42)(components, snapshotId, properties), "GetSnapshotProperties");
            var offset = IntPtr.Size == 8 ? 40 : 36;
            var device = Marshal.PtrToStringUni(Marshal.ReadIntPtr(properties, offset));
            FreeProperties(properties);
            if (string.IsNullOrEmpty(device)) throw new VssException("Windows made the shadow copy but did not say where it is", 0);
            return device;
        }
        finally { Marshal.FreeCoTaskMem(properties); }
    }

    /// <summary>Calls one of the methods that answer later (IVssAsync) and
    /// waits for its answer, as restic's WaitUntilAsyncFinished.</summary>
    private static void WaitFor(IntPtr components, int slot, string name, DateTime deadline)
    {
        Check(Call<WithPointerOut>(components, slot)(components, out var async), name);
        if (async == IntPtr.Zero) throw new VssException(name + " gave nothing to wait for", 0);
        try
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) throw new VssException(name + " did not finish in time", 0);
            var hr = Call<WaitFn>(async, 4)(async, (uint)Math.Min(left.TotalMilliseconds, int.MaxValue));
            if (hr < 0) { Call<WithNothing>(async, 3)(async); Check(hr, name + " (waiting)"); }
            Check(Call<QueryStatusFn>(async, 5)(async, out var state, IntPtr.Zero), name + " (status)");
            if (state == VssAsyncCancelled) throw new VssException(name + " was cancelled", 0);
            if (state == VssAsyncPending) { Call<WithNothing>(async, 3)(async); throw new VssException(name + " did not finish in time", 0); }
            if (state != VssAsyncFinished) Check(state, name);
        }
        finally { Marshal.Release(async); }
    }

    private static void Check(int hr, string step)
    {
        if (hr < 0) throw new VssException(step, hr);
    }

    /// <summary>Lets Windows' shadow copy service call this process back (its
    /// writers' answers), as restic does. Only possible before the process
    /// uses COM otherwise: the holder calls it first.</summary>
    internal static void AllowCallbacks()
    {
        var hr = CoInitializeEx(IntPtr.Zero, 0);
        if (hr < 0 && hr != RpcChangedMode) throw new VssException("COM could not start", hr);
        hr = CoInitializeSecurity(IntPtr.Zero, -1, IntPtr.Zero, IntPtr.Zero, 6 /* packet privacy */, 3 /* impersonate */,
            IntPtr.Zero, 0x20 /* static cloaking */, IntPtr.Zero);
        if (hr < 0 && hr != RpcTooLate) throw new VssException("COM security could not be set", hr);
    }

    private static IntPtr CreateComponents()
    {
        var library = NativeLibrary.Load("VssApi.dll", typeof(VssBackupSnapshot).Assembly, DllImportSearchPath.System32);
        if (!NativeLibrary.TryGetExport(library, "CreateVssBackupComponentsInternal", out var create)
            && !NativeLibrary.TryGetExport(library, IntPtr.Size == 8
                ? "?CreateVssBackupComponents@@YAJPEAPEAVIVssBackupComponents@@@Z"
                : "?CreateVssBackupComponents@@YGJPAPAVIVssBackupComponents@@@Z", out create))
            throw new VssException("Windows' shadow copy library has no CreateVssBackupComponents", 0);
        var hr = Marshal.GetDelegateForFunctionPointer<WithPointerOutStatic>(create)(out var components);
        if (hr == unchecked((int)0x80070005)) throw new VssException("Making a shadow copy needs administrator rights", hr);
        Check(hr, "CreateVssBackupComponents");
        if (components == IntPtr.Zero) throw new VssException("CreateVssBackupComponents gave nothing", 0);
        return components;
    }

    private static void FreeProperties(IntPtr properties)
    {
        var library = NativeLibrary.Load("VssApi.dll", typeof(VssBackupSnapshot).Assembly, DllImportSearchPath.System32);
        if (NativeLibrary.TryGetExport(library, "VssFreeSnapshotPropertiesInternal", out var free))
            Marshal.GetDelegateForFunctionPointer<FreeFn>(free)(properties);
    }

    private static T Call<T>(IntPtr instance, int slot) where T : Delegate
        => Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int WithNothing(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int WithPointer(IntPtr self, IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int WithInt(IntPtr self, int value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int WithPointerOut(IntPtr self, out IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int WithPointerOutStatic(out IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int WithGuidOut(IntPtr self, out Guid value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetBackupStateFn(IntPtr self, byte selectComponents, byte bootableSystemState, int backupType, byte partialFiles);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AddToSnapshotSetFn(IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string volume, Guid provider, out Guid snapshot);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetSnapshotPropertiesFn(IntPtr self, Guid snapshot, IntPtr properties);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int DeleteSnapshotsFn(IntPtr self, Guid id, int type, int force, out int deleted, out Guid notDeleted);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int WaitFn(IntPtr self, uint milliseconds);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueryStatusFn(IntPtr self, out int state, IntPtr reserved);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FreeFn(IntPtr properties);

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, int model);
    [DllImport("ole32.dll")] private static extern int CoInitializeSecurity(IntPtr descriptor, int authServices, IntPtr services, IntPtr reserved1,
        int authLevel, int impersonationLevel, IntPtr authList, int capabilities, IntPtr reserved3);
}

/// <summary>What Windows answered when a shadow copy could not be made.</summary>
internal sealed class VssException(string step, int hr)
    : Exception(hr == 0 ? step : $"{step} failed ({Describe(hr)})")
{
    internal int HResult32 { get; } = hr;

    internal static string Describe(int hr) => unchecked((uint)hr) switch
    {
        0x80042316 => "another shadow copy is being made",
        0x8004230C => "this drive does not support shadow copies",
        0x80042317 => "the drive has as many shadow copies as Windows allows",
        0x8004231F => "not enough space for shadow copies on the drive",
        0x80042306 => "the shadow copy provider failed",
        0x80070005 => "access denied: administrator rights are needed",
        _ => "0x" + unchecked((uint)hr).ToString("X8", System.Globalization.CultureInfo.InvariantCulture),
    };
}
