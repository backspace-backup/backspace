using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

/// <summary>
/// U195 (owner, 11 November 2026: "Is our app easy to use by an AI agent which
/// would want to set up backup on behalf of the user"): what an agent does,
/// with the real engine and only the commands. It adds a destination (its
/// password on standard input) and a backup from JSON files, the backup runs,
/// then it reads the status, history and snapshots and restores everything and
/// one file. Each refusal (a password in the file, a sign-in destination, a
/// restore into the sources or a folder in use, a backup that doesn't exist)
/// saves nothing. Every command and its JSON answer are kept in
/// agent-commands.md beside the screenshots.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class E80_AgentCommandLine : BackupE2EBase
{
    public E80_AgentCommandLine(ITestOutputHelper output) : base(output) { }
    protected override string ScenarioName => "E80-agent-command-line";
    [AvaloniaFact] public Task Run_E80() => Run();

    private readonly StringBuilder _transcript = new();

    private async Task<(int Code, JsonObject Json)> Command(string stdin, params string[] args)
    {
        var output = new StringWriter();
        var code = await Task.Run(() => AgentCommands.RunAsync(args, new StringReader(stdin), output, CancellationToken.None));
        var text = output.ToString();
        _transcript.AppendLine("```").AppendLine("$ Backspace " + string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a))
            + (stdin.Length > 0 ? "   (standard input: " + (stdin.Contains("assword") ? "{\"storagePassword\": \"…\"}" : stdin) + ")" : ""))
            .Append(text).AppendLine($"exit code {code}").AppendLine("```").AppendLine();
        return (code, (JsonObject)JsonNode.Parse(text)!);
    }

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        var source = ctx.MakeSource("documents", seed: 195, targetBytes: 600_000);
        Directory.CreateDirectory(Path.Combine(source, "letters"));
        File.WriteAllText(Path.Combine(source, "letters", "to-the-bank.txt"), "Dear bank,");
        var destPath = ctx.MakeLocalDestination("agent-dest");
        var work = Directory.CreateDirectory(Path.Combine(ctx.RootDir, "agent-files")).FullName;
        string Json(string name, JsonObject o) { var p = Path.Combine(work, name); File.WriteAllText(p, o.ToJsonString()); return p; }
        var password = "agent-" + Guid.NewGuid().ToString("N");
        var before = ServiceLocator.Config.Current.Destinations.Count;

        // Refused: a password in the file (it belongs on standard input).
        var leaked = await Command("", "--add-destination", Json("leaked.json", new JsonObject { ["name"] = "Leaked", ["kind"] = "LocalFolder", ["pathOrSubpath"] = destPath, ["storagePassword"] = "x" }));
        Assert.Equal(AgentCommands.Exit.Rejected, leaked.Code);
        // Refused: a destination that needs a browser sign-in.
        var cloud = await Command("", "--add-destination", Json("cloud.json", new JsonObject { ["name"] = "Drive", ["kind"] = "GoogleDrive", ["pathOrSubpath"] = "Backups" }));
        Assert.Equal(AgentCommands.Exit.Rejected, cloud.Code);
        Assert.Contains("browser", cloud.Json["error"]!.GetValue<string>());
        // Refused: a password that isn't text, and one Backspace doesn't know.
        var local = Json("local.json", new JsonObject { ["name"] = "Agent folder", ["kind"] = "LocalFolder", ["pathOrSubpath"] = destPath });
        Assert.Equal(AgentCommands.Exit.Rejected, (await Command("{\"storagePassword\": 5}", "--add-destination", local)).Code);
        Assert.Equal(AgentCommands.Exit.Rejected, (await Command("{\"password\": \"x\"}", "--add-destination", local)).Code);
        Assert.Equal(before, ServiceLocator.Config.Current.Destinations.Count);

        // A destination, its password on standard input.
        var added = await Command($"{{\"storagePassword\": \"{password}\"}}", "--add-destination",
            Json("destination.json", new JsonObject { ["name"] = "Agent folder", ["kind"] = "LocalFolder", ["pathOrSubpath"] = destPath }));
        Assert.Equal(0, added.Code);
        Assert.DoesNotContain(password, added.Json.ToJsonString());
        Assert.Null(added.Json["generatedStoragePassword"]);
        var destination = ServiceLocator.Config.Current.Destinations.Single(d => d.Name == "Agent folder");
        Assert.True(destination.Encrypted);
        Assert.Equal(password, ServiceLocator.Secrets.Get(destination.StoragePasswordRef!));

        // A backup naming that destination by name; no inline maintenance.
        var backupJson = new JsonObject
        {
            ["name"] = "Agent documents",
            ["sourcePaths"] = new JsonArray(source),
            ["targets"] = new JsonArray(new JsonObject { ["destinationId"] = "Agent folder" }),
            ["useVss"] = false, ["vssDisabledAcknowledged"] = true,
            ["pruneSchedule"] = new JsonObject(), ["checks"] = new JsonArray(), ["threads"] = 2,
        };
        var addedBackup = await Command("", "--add-backup", Json("backup.json", backupJson));
        Assert.Equal(0, addedBackup.Code);
        // It says what runs it on schedule, not just that it was saved.
        Assert.False(string.IsNullOrEmpty(addedBackup.Json["schedule"]!["detail"]!.GetValue<string>()));
        var again = await Command("", "--add-backup", Json("backup.json", backupJson));
        Assert.Equal(AgentCommands.Exit.Rejected, again.Code);                      // same name
        var backup = ServiceLocator.Config.Current.Backups.Single(b => b.Name == "Agent documents");
        Assert.Equal(destination.Id, Assert.Single(backup.Targets).DestinationId);

        var run = await Task.Run(() => ServiceLocator.Orchestrator.RunBackupAsync(ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id), CancellationToken.None));
        Assert.True(run.Status is BackupRunStatus.Success or BackupRunStatus.Warning, run.Summary);
        _transcript.AppendLine($"(the backup runs: {run.Status}, {run.Summary})").AppendLine();

        var status = await Command("", "--status");
        Assert.Equal(0, status.Code);
        var entry = status.Json["backups"]!.AsArray().Single(b => b!["name"]!.GetValue<string>() == "Agent documents")!;
        Assert.Equal(run.Status.ToString(), entry["lastBackup"]!["status"]!.GetValue<string>());
        Assert.NotNull(entry["schedule"]!["state"]);

        var history = await Command("", "--history", "agent documents");               // any case
        Assert.Equal(0, history.Code);
        Assert.Contains(history.Json["runs"]!.AsArray(), r => r!["id"]!.GetValue<string>() == run.Id);

        var listed = await Command("", "--backups");
        Assert.DoesNotContain("Ref\"", listed.Json["destinations"]!.ToJsonString());   // no secret references

        var snapshots = await Command("", "--snapshots", "Agent documents");
        var snapshot = Assert.Single(snapshots.Json["lists"]![0]!["snapshots"]!.AsArray())!["id"]!.GetValue<string>();

        // Refused restores: into the source, into a folder in use.
        Assert.Equal(AgentCommands.Exit.Usage, (await Command("", "--restore", "Agent documents", "--to", Path.Combine(source, "restored"))).Code);
        var used = ctx.MakeRestoreTarget("in-use"); File.WriteAllText(Path.Combine(used, "mine.txt"), "keep");
        Assert.Equal(AgentCommands.Exit.Usage, (await Command("", "--restore", "Agent documents", "--to", used)).Code);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(used, "mine.txt")));

        var everything = ctx.MakeRestoreTarget("everything");
        var all = await Command("", "--restore", "Agent documents", "--to", everything, "--snapshot", snapshot[..8]);
        Assert.Equal(0, all.Code);
        Assert.Equal(snapshot, all.Json["snapshot"]!.GetValue<string>());
        AssertBytesEqual(source, everything, ctx);

        var one = ctx.MakeRestoreTarget("one-file");
        var single = await Command("", "--restore", "Agent documents", "--to", one, "--path", "letters/to-the-bank.txt");
        Assert.Equal(0, single.Code);
        var restored = Directory.GetFiles(one, "*", SearchOption.AllDirectories).Where(f => !Path.GetFileName(f).StartsWith('.')).ToList();
        Assert.Equal("to-the-bank.txt", Path.GetFileName(Assert.Single(restored)));
        Assert.Equal("Dear bank,", File.ReadAllText(restored[0]));

        var missing = await Command("", "--history", "No such backup");
        Assert.Equal(AgentCommands.Exit.Usage, missing.Code);
        Assert.Contains("No backup named", missing.Json["error"]!.GetValue<string>());

        var report = Path.Combine(Path.GetDirectoryName(ctx.ScreenshotsDir)!, "agent-commands.md");
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        File.WriteAllText(report, "# What an AI agent does with Backspace's commands (U195)\n\nEach command as run by the E80 test, with its whole answer.\n\n"
            + _transcript.ToString().Replace(ctx.RootDir.Replace("\\", "\\\\"), "<test folder>").Replace(ctx.RootDir, "<test folder>").Replace(Path.GetTempPath().Replace("\\", "\\\\"), "<temp>\\\\"));
    }
}
