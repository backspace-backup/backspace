using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>The commands for scripts as typed in Command Prompt, in a console
/// of their own (U463). Started by .NET with its streams redirected, the
/// program gets them another way, and the fault did not show.</summary>
public sealed class CommandPromptTests
{
    [Fact]
    public async Task Command_Prompt_gets_the_answer_in_a_file_and_gives_the_passwords_through_a_pipe()
    {
        PlatformTest.WindowsOnly("elsewhere a program has the terminal it is started from");
        using var workspace = new TempWorkspace("command-prompt");
        var exe = Path.Combine(AppContext.BaseDirectory, "Backspace.exe");
        Assert.True(File.Exists(exe), exe);
        var destination = workspace.Sub("Backups");
        var asked = Path.Combine(workspace.Root, "d.json");
        File.WriteAllText(asked, new JsonObject { ["name"] = "Drive", ["kind"] = "LocalFolder", ["pathOrSubpath"] = destination }.ToJsonString());
        var latin = Path.Combine(workspace.Root, "latin.json");
        File.WriteAllText(latin, File.ReadAllText(asked).Replace("Drive", "Été"), System.Text.Encoding.Latin1);
        // A batch file waits for a windowed program.
        var batch = Path.Combine(workspace.Root, "commands.cmd");
        File.WriteAllText(batch, $"""
            @"{exe}" --status > "{workspace.Root}\status.json"
            @"{exe}" --status | "%SystemRoot%\System32\findstr.exe" settingsFolder > "{workspace.Root}\found.txt"
            @echo {"{\"storagePassword\":\"typed by me\"}"}| "{exe}" --add-destination "{asked}" > "{workspace.Root}\added.json"
            @echo {"{\"storagePassword\":\"Été 2026\"}"}| "{exe}" --add-destination "{asked}" > "{workspace.Root}\accent.json"
            @"{exe}" --add-destination "{latin}" < NUL > "{workspace.Root}\file.json"
            """.Replace("\n", "\r\n").Replace("\r\r", "\r"), System.Text.Encoding.Latin1); // As a console's code page: not UTF-8.
        var start = new ProcessStartInfo("cmd.exe", $"/d /c \"{batch}\"") { UseShellExecute = false, CreateNoWindow = true };
        start.Environment["BACKSPACE_CONFIG_ROOT"] = workspace.Sub("settings");
        using (var run = Process.Start(start)!)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            try { await run.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException) { run.Kill(entireProcessTree: true); throw; }
        }
        string Written(string name) => File.ReadAllText(Path.Combine(workspace.Root, name)).Trim();
        Assert.Contains("\"backups\"", Written("status.json"));
        Assert.Contains("settingsFolder", Written("found.txt"));
        var added = Written("added.json");
        Assert.Contains("\"Drive\"", added);
        // The password given is used: none was made up instead.
        Assert.DoesNotContain("generatedStoragePassword", added);
        // Nor a file saved in Windows' own code page.
        Assert.Contains("isn't UTF-8", JsonNode.Parse(Written("file.json"))!["error"]!.GetValue<string>());
        // Never saved as another password than the one typed.
        Assert.Contains("isn't UTF-8", JsonNode.Parse(Written("accent.json"))!["error"]!.GetValue<string>());
    }
}
