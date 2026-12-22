using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Backspace.Models;

namespace Backspace.Services.Platform.Windows;

/// <summary>
/// Backups to a network share run in the background service when the share's
/// user name and password are saved with the destination (U071, 1 November
/// 2026). The service runs under its own Windows account: it cannot see the
/// owner's mapped drive letters, nor use the password Windows remembers for
/// the owner, and a home NAS refuses the computer's own identity. Before each
/// run the worker connects to the share's network path with the saved
/// credentials, in the service's private logon session, and disconnects after.
/// With the service set up it runs every backup (U171): without saved
/// credentials that destination's part fails with a message saying what to
/// enter, and the destination editor and Run now ask for them first.
/// </summary>
internal static class ServiceNetworkShares
{
    /// <summary>A worker's user-facing reason for stopping before its engine
    /// started, read by the service host to explain the failed run.</summary>
    internal const string ReasonFile = "worker-reason.txt";

    /// <summary>The reason file of one worker: several run at once (U156).</summary>
    internal static string ReasonFileFor(string? runId) =>
        runId is not null && Guid.TryParseExact(runId, "N", out _) ? "worker-reason-" + runId + ".txt" : ReasonFile;

    /// <summary>
    /// Connects to every network share this backup uses, or only to that of
    /// one destination, with the credentials saved in the service's vault.
    /// Disposing disconnects those no other run still uses. A share that
    /// refuses the credentials or cannot be reached never keeps the backup's
    /// other destinations from their copy (U438: it failed the whole run, and
    /// a NAS that was off left the disk or cloud beside it without a backup):
    /// <see cref="Connections.ProblemOf"/> says what is wrong when its turn comes.
    /// </summary>
    internal static Connections Connect(Backup backup, AppConfig config, SecretsStore vault, INetworkConnector? connector = null, string? destinationId = null)
    {
        var connections = new Connections(connector ?? new WindowsNetworkConnector(), vault);
        foreach (var target in backup.Targets)
            if ((destinationId is null || target.DestinationId == destinationId)
                && config.Destinations.FirstOrDefault(d => d.Id == target.DestinationId) is { } destination)
                connections.Add(destination);
        return connections;
    }

    internal const int ErrorSessionCredentialConflict = 1219;

    internal static string Explain(int code, Destination destination, string root) => code switch
    {
        5 or 86 or 1326 or 1327 or 1330 or 1331 or 1909 =>
            $"The network share «{destination.Name}» ({root}) refused the user name or password saved for it. Edit the destination to update them.",
        67 => $"The network share «{destination.Name}» ({root}) cannot be reached. Check that the device sharing it is on and connected to this network.",
        _ when Offline(code) =>
            $"The network share «{destination.Name}» ({root}) cannot be reached. Check that the device sharing it is on and connected to this network.",
        ErrorSessionCredentialConflict =>
            $"The network share «{destination.Name}» ({root}) is on a device another backup is using with a different user name, and Windows allows one at a time. Give both destinations the same user name.",
        _ => $"Windows could not connect to the network share «{destination.Name}» ({root}): error {code}.",
    };

    /// <summary>The device doesn't answer: its part waits, as for a drive not
    /// plugged in. Any other failure is one (a share that doesn't exist, 67).</summary>
    private static bool Offline(int code) => code is 53 or 64 or 121 or 1203 or 1222 or 1231 or 1232 or 1311;

    /// <summary>What keeps a share from being used, for the person.</summary>
    internal sealed record Problem(string Message, bool Offline);

    /// <summary>The shares one run is connected to.</summary>
    internal sealed class Connections(INetworkConnector connector, SecretsStore vault) : IDisposable
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, EventWaitHandle?> _connected = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Problem> _problems = new(StringComparer.Ordinal);

        internal void Add(Destination destination)
        {
            lock (_gate)
            {
                _problems.Remove(destination.Id);
                if (Reach(destination) is { } problem) _problems[destination.Id] = problem;
            }
        }

        /// <summary>What keeps this destination's share from being used, asked
        /// again first (the device may be back since), or null.</summary>
        internal Problem? ProblemOf(Destination destination)
        {
            lock (_gate)
            {
                if (!_problems.ContainsKey(destination.Id)) return null;
                Add(destination);
                return _problems.GetValueOrDefault(destination.Id);
            }
        }

        /// <summary>For an operation that needs the share: throws what is wrong.</summary>
        internal void Require()
        {
            lock (_gate) if (_problems.Count > 0) throw new ShareConnectionException(_problems.Values.First().Message);
        }

        private Problem? Reach(Destination destination)
        {
            if (destination.Kind != DestinationKind.NetworkShare) return null;
            // A drive letter exists only in the owner's sign-in: the service
            // can't see it (U171). Never left for the engine to fail on.
            if (NetworkSharePath.ShareRoot(destination.PathOrSubpath) is not { } root)
                return new($"The background service can't find the network share «{destination.Name}» at {destination.PathOrSubpath}: a drive letter exists only while you're signed in. Edit the destination and enter its network path, like \\\\server\\share\\folder.", Offline: false);
            if (_connected.ContainsKey(root)) return null;
            if (!NetworkSharePath.ServiceCanReach(destination) || !vault.TryGet(destination.NetworkPasswordRef!, out var password) || password.Length == 0)
                return new($"The background service signs in to the network share «{destination.Name}» with its own user name and password, and none are saved. Edit the destination and enter them.", Offline: false);
            EventWaitHandle? user = null;
            var code = OneAtATime(root, () =>
            {
                user = Using(root, out var alone);
                var result = connector.Connect(root, destination.NetworkUsername!.Trim(), password);
                if (result != ErrorSessionCredentialConflict) return result;
                // Connected with another user name. By a run still using it: it
                // answers that run, so it is used as it is. Otherwise left over
                // from earlier: replaced.
                if (!alone) return 0;
                connector.Disconnect(root);
                return connector.Connect(root, destination.NetworkUsername!.Trim(), password);
            });
            if (code != 0) { user?.Dispose(); return new(Explain(code, destination, root), ServiceNetworkShares.Offline(code)); }
            _connected.Add(root, user);
            return null;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                foreach (var (root, user) in _connected)
                    OneAtATime(root, () =>
                    {
                        user?.Dispose();
                        using var last = Using(root, out var alone);
                        if (alone) connector.Disconnect(root);
                        return 0;
                    });
                _connected.Clear();
            }
        }

        // The service's runs are separate processes in one Windows session,
        // where a share is connected once for all of them: the run that ended
        // first disconnected it under the others, whose backups then failed
        // (U438). Each run holds a named event while it uses a share; Windows
        // drops the event with the last process holding it.
        private static string Name(string root) => @"Global\Backspace-share-" + Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(root.ToUpperInvariant())))[..32];

        private static EventWaitHandle? Using(string root, out bool alone)
        {
            try { return new EventWaitHandle(false, EventResetMode.ManualReset, Name(root), out alone); }
            catch (UnauthorizedAccessException) { alone = false; return null; }
        }

        private static int OneAtATime(string root, Func<int> action)
        {
            Mutex? gate = null;
            var held = false;
            try
            {
                try { gate = new Mutex(false, Name(root) + "-gate"); held = gate.WaitOne(TimeSpan.FromMinutes(2)); }
                catch (AbandonedMutexException) { held = true; }
                catch (UnauthorizedAccessException) { }
                return action();
            }
            finally { if (held) gate!.ReleaseMutex(); gate?.Dispose(); }
        }
    }

    /// <summary>Windows' connection calls, replaced by a fake in tests.</summary>
    internal interface INetworkConnector
    {
        int Connect(string root, string user, string password);
        void Disconnect(string root);
    }

    private sealed class WindowsNetworkConnector : INetworkConnector
    {
        public int Connect(string root, string user, string password)
        {
            var resource = new NetResource { Type = 1 /* RESOURCETYPE_DISK */, RemoteName = root };
            return WNetAddConnection2(ref resource, password, user, 4 /* CONNECT_TEMPORARY */);
        }

        public void Disconnect(string root) => _ = WNetCancelConnection2(root, 0, true);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NetResource
        {
            public int Scope, Type, DisplayType, Usage;
            public string? LocalName, RemoteName, Comment, Provider;
        }

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        private static extern int WNetAddConnection2(ref NetResource resource, string password, string user, int flags);

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        private static extern int WNetCancelConnection2(string name, int flags, bool force);
    }

    /// <summary>The network path behind a mapped drive letter in this signed-in
    /// session (Z:\Backups → \\nas\share\Backups), or the path unchanged.</summary>
    internal static string ToNetworkPath(string path)
    {
        if (path.Length < 2 || path[1] != ':' || !char.IsAsciiLetter(path[0])) return path;
        var size = 1024;
        var buffer = new System.Text.StringBuilder(size);
        if (WNetGetConnection(path[..2], buffer, ref size) != 0 || buffer.Length == 0) return path;
        var rest = path.Length > 2 ? path[2..].TrimStart('\\') : "";
        return rest.Length == 0 ? buffer.ToString() : buffer.ToString().TrimEnd('\\') + @"\" + rest;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnection(string localName, System.Text.StringBuilder remoteName, ref int length);
}

/// <summary>A network share the worker could not connect to, with the reason
/// for the person.</summary>
internal sealed class ShareConnectionException(string message) : IOException(message);
