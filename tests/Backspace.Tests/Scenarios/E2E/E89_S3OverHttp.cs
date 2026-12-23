using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

/// <summary>
/// S3 storage without https, such as MinIO on a home network (U438, owner, 23
/// December 2026: allow http:// with a warning). A real S3 server that only
/// speaks http (the bundled rclone's own) on this computer: an address typed
/// without http:// is refused with what to do, http:// shows the warning, and
/// the backup, the settings copy and a restore then work over it. An address
/// saved with http:// by an earlier version keeps https.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class E89_S3OverHttp : BackupE2EBase
{
    public E89_S3OverHttp(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E89-s3-over-http";
    [AvaloniaFact] public async Task Run_E89() => await Run();

    private const string AccessKey = "BACKSPACETEST", SecretKey = "backspace-test-secret";

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        using var deadline = TestTime.Deadline(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        var storage = ctx.MakeLocalDestination("s3-server");
        Directory.CreateDirectory(Path.Combine(storage, "backups"));
        using var server = await S3Server.StartAsync(storage, ct);

        var source = Path.Combine(ctx.SourcesDir, "Documents");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "letter.txt"), "over http");

        // 1. The address as people type it first: no http://. No warning, and
        // the run says what to do.
        var editor = new DestinationEditorViewModel(new Destination { Name = "NAS", Kind = DestinationKind.S3Compatible, PathOrSubpath = "pc" }, isNew: true)
        {
            S3Endpoint = server.Address, S3Bucket = "backups", S3AccessKeyInput = AccessKey, S3SecretKeyInput = SecretKey,
            Encrypted = true, StoragePasswordInput = "e89 storage password",
        };
        Assert.Null(editor.S3HttpWarning);
        var destination = Assert.IsType<Destination>(await editor.SaveAsync());
        Assert.False(destination.S3PlainHttp);
        var backup = new Backup { Name = "Papers", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true, KeepPolicy = "", CheckSchedule = new BackupSchedule(),
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(destination); c.Backups.Add(backup); });
        var refused = await Task.Run(() => ServiceLocator.Orchestrator.RunBackupAsync(backup, ct), ct);
        Assert.Equal(BackupRunStatus.Failed, refused.Status);
        var said = string.Join("\n", refused.Errors.Append(refused.Summary ?? ""));
        Assert.Contains("type http:// before its address", said);
        ctx.Report.RecordNote("Typed without http://", said);

        // 2. http:// typed: allowed, with what it means, by whether the storage has a password.
        var again = new DestinationEditorViewModel(ServiceLocator.Config.Current.Destinations.Single(d => d.Id == destination.Id), isNew: false);
        var window = new DestinationEditorWindow { DataContext = again, Width = 760, Height = 820 };
        ctx.Driver.Show(window);
        again.S3Endpoint = "http://" + server.Address;
        await ctx.Driver.PumpAsync(100);
        Assert.True(window.FindControl<Border>("S3HttpWarning")!.IsVisible);
        Assert.Contains("They can't read your files, which the storage password protects", again.S3HttpWarning);
        ctx.Snapshot(window, "http-warning", "S3 address starting with http://: a warning under it says the connection isn't encrypted, that the storage password still protects the files, and to use http only for a server on your own network.");
        again.Encrypted = false;
        Assert.Contains("others on the network can read your files", again.S3HttpWarning);
        await ctx.Driver.PumpAsync(50);
        ctx.Snapshot(window, "http-warning-no-password", "The same without a storage password: the warning says others on the network can read the files.");
        again.Encrypted = true;
        again.S3Endpoint = "https://" + server.Address;
        Assert.Null(again.S3HttpWarning);
        again.S3Endpoint = "http://" + server.Address;
        var saved = Assert.IsType<Destination>(await again.SaveAsync());
        window.Close();
        Assert.True(saved.S3PlainHttp);
        ServiceLocator.Config.Update(c => c.Destinations[c.Destinations.FindIndex(d => d.Id == saved.Id)] = saved);

        // 3. Backup, settings copy and restore over it.
        backup = ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id);
        var run = await Task.Run(() => ServiceLocator.Orchestrator.RunBackupAsync(backup, ct), ct);
        Assert.True(run.Status == BackupRunStatus.Success, string.Join(" | ", run.Errors.Append(run.Summary ?? "")));
        Assert.True(File.Exists(Path.Combine(storage, "backups", "pc", "config")));
        var place = SettingsRecoveryStorage.For(saved, ServiceLocator.Secrets, null);
        Assert.NotEmpty(await SettingsRecovery.FindAsync(place, ct));
        var revision = Assert.Single(await ServiceLocator.Revisions.ListRevisionsAsync(backup, source, saved, "default", ct));
        var target = ctx.MakeRestoreTarget("back");
        var restored = await ServiceLocator.Restore.RunAsync(new RestoreRequest { Backup = backup, SourcePath = source, Destination = saved, StorageName = "default",
            Revision = revision.Number, SnapshotId = revision.SnapshotId, Files = ["letter.txt"], IncludePatterns = ["letter.txt"], TargetPath = target }, ct);
        Assert.Equal(RestoreTerminalStatus.Success, restored.TerminalStatus);
        Assert.Equal("over http", File.ReadAllText(Path.Combine(target, "letter.txt")));
        ctx.Report.RecordNote("Typed with http://", $"Backup {run.Status}, the settings copy found beside it, letter.txt restored, all through http://{server.Address}.");

        // 4. Saved with http:// by 1.25 or earlier, which used https whatever
        // was typed: still https, and the editor shows the truth.
        var earlier = new Destination { Name = "Old NAS", Kind = DestinationKind.S3Compatible, S3Endpoint = "http://" + server.Address, S3Bucket = "backups" };
        Assert.DoesNotContain("http://", ResticUriResolver.Resolve(earlier, ServiceLocator.Secrets, "").Uri);
        var opened = new DestinationEditorViewModel(earlier, isNew: false);
        Assert.Equal("https://" + server.Address, opened.S3Endpoint);
        Assert.Null(opened.S3HttpWarning);

        // 5. The command line asks for it by name.
        var file = Path.Combine(ctx.SourcesDir, "nas.json");
        File.WriteAllText(file, new System.Text.Json.Nodes.JsonObject { ["name"] = "By command", ["kind"] = "S3Compatible", ["s3Endpoint"] = "http://" + server.Address, ["s3Bucket"] = "backups" }.ToJsonString());
        var answer = new StringWriter();
        var keys = $"{{\"s3AccessKey\": \"{AccessKey}\", \"s3SecretKey\": \"{SecretKey}\", \"storagePassword\": \"x\"}}";
        Assert.Equal(AgentCommands.Exit.Rejected, await AgentCommands.RunAsync(["--add-destination", file], new StringReader(keys), answer, ct, new StringWriter()));
        Assert.Contains("s3PlainHttp", answer.ToString());
    }

    /// <summary>The bundled rclone serving a folder as S3, on http only.</summary>
    private sealed class S3Server : IDisposable
    {
        private readonly Process _process;
        internal string Address { get; }
        private S3Server(Process process, string address) { _process = process; Address = address; }

        internal static async Task<S3Server> StartAsync(string folder, CancellationToken ct)
        {
            for (var attempt = 1; ; attempt++)
            {
                int port;
                using (var free = new TcpListener(IPAddress.Loopback, 0)) { free.Start(); port = ((IPEndPoint)free.LocalEndpoint).Port; }
                var start = new ProcessStartInfo(AppPaths.RcloneBinary) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
                foreach (var a in new[] { "serve", "s3", "--addr", $"127.0.0.1:{port}", "--auth-key", $"{AccessKey},{SecretKey}", "--config", "", folder }) start.ArgumentList.Add(a);
                var process = Process.Start(start)!;
                _ = process.StandardError.ReadToEndAsync(ct); _ = process.StandardOutput.ReadToEndAsync(ct);
                for (var n = 0; n < 200 && !process.HasExited; n++)
                {
                    try { using var client = new TcpClient(); await client.ConnectAsync(IPAddress.Loopback, port, ct); return new(process, $"127.0.0.1:{port}"); }
                    catch (SocketException) { await Task.Delay(50, ct); }
                }
                try { process.Kill(); } catch (InvalidOperationException) { }
                process.Dispose();
                if (attempt == 3) throw new InvalidOperationException("The S3 test server did not start.");
            }
        }

        public void Dispose()
        {
            try { _process.Kill(); _process.WaitForExit(5000); } catch (InvalidOperationException) { }
            _process.Dispose();
        }
    }
}
