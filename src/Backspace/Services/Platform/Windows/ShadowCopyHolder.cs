using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Backspace.Services.Platform.Windows;

/// <summary>
/// A process of its own holding one shadow copy (U382):
/// <c>Backspace.exe --shadow-copy-holder C:\</c> makes it, writes one line
/// (<see cref="Answer"/>) and keeps it until its standard input closes, which
/// happens when the background service lets it go or ends. Windows removes a
/// shadow copy whose maker ended, so none is left behind by a crash.
///
/// <para>Its own process because Windows' shadow copy service calls the maker
/// back, which needs COM security set before anything else in the process
/// uses COM (<see cref="VssBackupSnapshot.AllowCallbacks"/>), as restic does
/// in its own process for <c>--use-fs-snapshot</c>.</para>
/// </summary>
internal static class ShadowCopyHolder
{
    internal const string Argument = "--shadow-copy-holder";

    /// <summary>How long making a shadow copy may take (restic's own
    /// deadline for it is <see cref="VssSnapshotGate.ResticTimeout"/>).</summary>
    internal static TimeSpan MakeTimeout = TimeSpan.FromMinutes(30);

    /// <summary>The shadow copy's root folder is there. Not Directory.Exists:
    /// .NET drops the final backslash, which turns
    /// \\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN\ into the device
    /// itself, never a folder, so every shadow copy looked gone and none was
    /// shared (the installed-service test on GitHub, 12 December 2026).</summary>
    internal static bool RootExists(string device)
    {
        var attributes = GetFileAttributesW(device.TrimEnd('\\') + "\\");
        return attributes != uint.MaxValue && (attributes & 0x10 /* FILE_ATTRIBUTE_DIRECTORY */) != 0;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string path);

    internal sealed class Answer
    {
        public string? Device { get; set; }
        public DateTime MadeUtc { get; set; }
        public string? Error { get; set; }
    }

    /// <summary>The holder process itself.</summary>
    internal static int Host(string volume)
    {
        using var output = Console.OpenStandardOutput();
        using var input = Console.OpenStandardInput();
        VssBackupSnapshot? snapshot = null;
        string? error = null;
        // One thread in the multithreaded apartment makes, holds and removes it.
        using var release = new ManualResetEventSlim();
        using var made = new ManualResetEventSlim();
        var owner = new Thread(() =>
        {
            try
            {
                VssBackupSnapshot.AllowCallbacks();
                snapshot = VssBackupSnapshot.Create(volume, MakeTimeout);
            }
            catch (Exception ex) { error = ex.Message; }
            made.Set();
            if (snapshot is null) return;
            release.Wait();
            snapshot.Dispose();
        }) { IsBackground = false, Name = "Shadow copy" };
        owner.SetApartmentState(ApartmentState.MTA);
        owner.Start();
        made.Wait();
        var answer = new Answer { Device = snapshot?.Device, MadeUtc = snapshot?.MadeUtc ?? default, Error = error };
        try
        {
            output.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(answer) + "\n"));
            output.Flush();
            // Held until whoever started this closes its input.
            if (snapshot is not null) input.CopyTo(Stream.Null);
        }
        catch (IOException) { }
        release.Set();
        owner.Join();
        return snapshot is null ? 1 : 0;
    }

    /// <summary>A holder this process started, and its shadow copy.</summary>
    internal sealed class Held : SharedShadowCopies.IShadowCopy
    {
        private readonly Process _process;
        internal Held(Process process, string volume, string device, DateTime madeUtc)
        {
            _process = process; Volume = volume; Device = device; MadeUtc = madeUtc;
        }
        public string Volume { get; }
        public string Device { get; }
        public DateTime MadeUtc { get; }

        /// <summary>Its holder still runs and Windows has not removed it (it
        /// does when the drive runs short of space for shadow copies, U374).</summary>
        public bool Usable
        {
            get
            {
                try { return !_process.HasExited && RootExists(Device); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
            }
        }

        public void Dispose()
        {
            try { _process.StandardInput.Close(); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
            try
            {
                if (!_process.WaitForExit(TimeSpan.FromMinutes(5))) _process.Kill();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            _process.Dispose();
        }
    }

    /// <summary>Starts a holder for <paramref name="volume"/> and waits for its answer.</summary>
    internal static async Task<Held> StartAsync(string executable, string volume, CancellationToken ct)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add(Argument);
        start.ArgumentList.Add(volume);
        var process = Process.Start(start) ?? throw new IOException("Windows did not start the shadow copy holder.");
        try
        {
            // Ends with the service, so its shadow copy too.
            KillOnExitJobObject.TryAssign(process);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(MakeTimeout + TimeSpan.FromMinutes(1));
            var line = await process.StandardOutput.ReadLineAsync(limit.Token).ConfigureAwait(false)
                ?? throw new IOException("The shadow copy holder ended without answering.");
            var answer = JsonSerializer.Deserialize<Answer>(line) ?? throw new IOException("The shadow copy holder's answer was empty.");
            if (answer.Device is null) throw new IOException(answer.Error ?? "The shadow copy could not be made.");
            return new Held(process, volume, answer.Device, answer.MadeUtc);
        }
        catch
        {
            try { process.Kill(); } catch (Exception) { }
            process.Dispose();
            throw;
        }
    }
}
