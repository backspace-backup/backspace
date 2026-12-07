using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Services.Platform.Unix;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U332 (owner, 7 December 2026: "the real password prompts weren't
/// clicked through on GitHub (sudo stands in) => This is not feature
/// parity!"): administrator access on macOS and Linux asks for the password
/// with the system's own prompt, and these tests answer that real prompt.
/// Nothing stands in for it: <see cref="UnixBackgroundService.RunElevatedAsync"/>
/// runs pkexec (Linux) or osascript "with administrator privileges" (macOS)
/// exactly as the Allow button does, and the step it runs must come back as
/// root. GitHub's workflow gives its account a password for this run only
/// (BACKSPACE_PROMPT_PASSWORD); without it they skip and say so.
///
/// Linux: polkit asks its authentication agent. A desktop has a graphical
/// one; GitHub's machine has no desktop, so polkit's own text agent
/// (pkttyagent) is the one that asks, on a terminal this test types into.
/// macOS: the system's authorization dialog appears on the runner's screen;
/// the test screenshots it and types the password into it.</summary>
[Collection("UnixFileSnapshots")]
public sealed class RealPasswordPromptTests
{
    private static string? Password => Environment.GetEnvironmentVariable("BACKSPACE_PROMPT_PASSWORD") is { Length: > 0 } p ? p : null;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Evidence => Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "artifacts", "screenshots")).FullName;

    [Fact]
    public async Task Linux_the_polkit_password_prompt_is_answered_and_the_step_runs_as_root()
    {
        if (!OperatingSystem.IsLinux()) Assert.Skip("Linux only; macOS has its own test.");
        if (Password is null) Assert.Skip("Set BACKSPACE_PROMPT_PASSWORD (GitHub's workflow does) to answer the real prompt.");
        var password = Password!;
        using var ws = new TempWorkspace("u332-pkexec");
        var proof = Path.Combine(ws.Root, "whoami.txt");
        using var agent = TextAgent.Start(Environment.ProcessId);
        try
        {
            // The agent asks; the password is typed when it does.
            var typing = agent.AnswerAsync(password, Token);
            await UnixBackgroundService.RunElevatedAsync($"id -u > '{proof}'; chmod 644 '{proof}'", mac: false);
            await typing.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Equal("0", File.ReadAllText(proof).Trim());
            Assert.Contains("Password:", agent.Transcript);
        }
        finally
        {
            File.WriteAllText(Path.Combine(Evidence, "u332-linux-polkit-prompt.txt"),
                "The polkit text agent's prompt as Backspace's pkexec step asked for the password (password not shown):\n\n" + agent.Transcript);
        }
    }

    [Fact]
    public async Task Linux_a_wrong_password_changes_nothing_and_says_so()
    {
        if (!OperatingSystem.IsLinux()) Assert.Skip("Linux only.");
        if (Password is null) Assert.Skip("Set BACKSPACE_PROMPT_PASSWORD (GitHub's workflow does) to answer the real prompt.");
        using var ws = new TempWorkspace("u332-pkexec-wrong");
        var proof = Path.Combine(ws.Root, "never.txt");
        using var agent = TextAgent.Start(Environment.ProcessId);
        // polkit asks three times; each answer is wrong.
        var typing = agent.AnswerAsync("not-the-password", Token, times: 3);
        var error = await Assert.ThrowsAnyAsync<Exception>(() => UnixBackgroundService.RunElevatedAsync($"touch '{proof}'", mac: false));
        Assert.True(error is IOException or OperationCanceledException, error.ToString());
        Assert.False(File.Exists(proof));
        _ = typing;
    }

    /// <summary>U333 (owner: "Backspace should take care of everything like on
    /// Windows"): with FUSE removed, the first Mount asks, then installs it
    /// with the package manager after the real password prompt, and mounting
    /// works. "Not now" installs nothing.</summary>
    [Fact]
    public async Task Linux_FUSE_is_installed_on_the_first_Mount_after_asking_and_the_password_prompt()
    {
        if (!OperatingSystem.IsLinux()) Assert.Skip("Linux only: macOS mounts with its own WebDAV client.");
        if (Password is null) Assert.Skip("Set BACKSPACE_PROMPT_PASSWORD (GitHub's workflow does) to answer the real prompt.");
        if (Run("sudo", "-n", "true").Code != 0) Assert.Skip("Removing FUSE first needs passwordless sudo (GitHub's runners).");
        var password = Password!;
        var removed = Run("sudo", "-n", "sh", "-c", "DEBIAN_FRONTEND=noninteractive apt-get remove -y fuse3");
        try
        {
            Assert.True(removed.Code == 0, removed.Output);
            Assert.NotNull(UnixSnapshotMountRegistry.Missing());
            var registry = new UnixSnapshotMountRegistry { OpenFileManager = false };

            // Not now: nothing installed.
            registry.RequestInstallConsent = () => Task.FromResult(false);
            Assert.Contains("Click Mount again", await registry.InstallFuseAsync("b", Token));
            Assert.NotNull(UnixSnapshotMountRegistry.Missing());

            // Install: the question, then the system's password prompt.
            var asked = 0;
            registry.RequestInstallConsent = () => { asked++; return Task.FromResult(true); };
            using var agent = TextAgent.Start(Environment.ProcessId);
            var typing = agent.AnswerAsync(password, Token);
            var outcome = await registry.InstallFuseAsync("b", Token);
            File.WriteAllText(Path.Combine(Evidence, "u333-linux-fuse-install-prompt.txt"),
                "FUSE removed, then installed by Backspace's first Mount: the polkit prompt it answered (password not shown):\n\n" + agent.Transcript);
            Assert.Null(outcome);
            Assert.Equal(1, asked);
            Assert.Null(UnixSnapshotMountRegistry.Missing());
            Assert.Contains("Password:", agent.Transcript);
            await typing.WaitAsync(TimeSpan.FromSeconds(10), Token);
        }
        finally
        {
            // Whatever happened, the machine keeps FUSE for the other tests.
            if (UnixSnapshotMountRegistry.Missing() is not null)
                Run("sudo", "-n", "sh", "-c", "DEBIAN_FRONTEND=noninteractive apt-get install -y fuse3");
        }
    }

    [Fact]
    public async Task Mac_the_authorization_dialog_is_answered_and_the_step_runs_as_root()
    {
        if (!OperatingSystem.IsMacOS()) Assert.Skip("macOS only; Linux has its own test.");
        if (Password is null) Assert.Skip("Set BACKSPACE_PROMPT_PASSWORD (GitHub's workflow does) to answer the real prompt.");
        var password = Password!;
        using var ws = new TempWorkspace("u332-osascript");
        var proof = Path.Combine(ws.Root, "whoami.txt");
        var elevated = UnixBackgroundService.RunElevatedAsync($"id -u > '{proof}'; chmod 644 '{proof}'", mac: true);
        var shot = Path.Combine(Evidence, "u332-macos-password-dialog.png");
        // The dialog takes a moment to appear; then it is on the screen.
        await Task.Delay(TimeSpan.FromSeconds(4), Token);
        Run("/usr/sbin/screencapture", "-x", shot);
        Assert.False(elevated.IsCompleted, "The step ended before the password was given: " + (elevated.Exception?.GetBaseException().Message ?? "no prompt?"));
        // Typed into the focused password field, then Return (System Events
        // needs the accessibility access GitHub's macOS images grant).
        var typed = Run("/usr/bin/osascript", "-e",
            $"tell application \"System Events\" to keystroke \"{password}\"", "-e", "tell application \"System Events\" to keystroke return");
        if (typed.Code != 0)
        {
            Run("/usr/bin/pkill", "-f", "with administrator privileges");
            Assert.Skip("The dialog appeared (screenshot " + shot + ") but this machine doesn't let a test type into it: " + typed.Output.Trim());
        }
        await elevated.WaitAsync(TimeSpan.FromSeconds(60), Token);
        Assert.Equal("0", File.ReadAllText(proof).Trim());
    }

    [Fact]
    public async Task Mac_cancelling_the_dialog_changes_nothing_and_says_so()
    {
        if (!OperatingSystem.IsMacOS()) Assert.Skip("macOS only.");
        if (Password is null) Assert.Skip("Set BACKSPACE_PROMPT_PASSWORD (GitHub's workflow does) to answer the real prompt.");
        using var ws = new TempWorkspace("u332-osascript-cancel");
        var proof = Path.Combine(ws.Root, "never.txt");
        var elevated = UnixBackgroundService.RunElevatedAsync($"touch '{proof}'", mac: true);
        await Task.Delay(TimeSpan.FromSeconds(4), Token);
        // Escape is the dialog's Cancel.
        var typed = Run("/usr/bin/osascript", "-e", "tell application \"System Events\" to key code 53");
        if (typed.Code != 0)
        {
            Run("/usr/bin/pkill", "-f", "with administrator privileges");
            Assert.Skip("This machine doesn't let a test press keys in the dialog: " + typed.Output.Trim());
        }
        await Assert.ThrowsAsync<OperationCanceledException>(() => elevated.WaitAsync(TimeSpan.FromSeconds(60), Token));
        Assert.False(File.Exists(proof));
    }

    private static (int Code, string Output) Run(string program, params string[] args) => UnixBackgroundService.Run(program, args, TimeSpan.FromMinutes(5));

    /// <summary>polkit's text agent for one process, on a terminal of its own
    /// (script(1)), which this test reads and types into.</summary>
    private sealed class TextAgent : IDisposable
    {
        private readonly Process _process;
        private readonly StringBuilder _seen = new();
        private readonly object _gate = new();
        public string Transcript { get { lock (_gate) return _seen.ToString(); } }

        private TextAgent(Process process)
        {
            _process = process;
            _ = Task.Run(async () =>
            {
                var buffer = new char[1024];
                int read;
                while ((read = await _process.StandardOutput.ReadAsync(buffer, 0, buffer.Length)) > 0)
                    lock (_gate) _seen.Append(buffer, 0, read);
            });
        }

        public static TextAgent Start(int pid)
        {
            var start = new ProcessStartInfo("script") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "-q", "-f", "-e", "-c", $"pkttyagent --process {pid}", "/dev/null" }) start.ArgumentList.Add(a);
            var agent = new TextAgent(Process.Start(start)!);
            // Registered with polkit before anything asks.
            Thread.Sleep(3000);
            Assert.False(agent._process.HasExited, "pkttyagent didn't start: " + agent.Transcript + agent._process.StandardError.ReadToEnd());
            return agent;
        }

        /// <summary>Types the password each time the agent asks for it.</summary>
        public async Task AnswerAsync(string password, CancellationToken token, int times = 1)
        {
            var answered = 0;
            var asked = 0;
            while (answered < times)
            {
                var count = CountPrompts();
                if (count > asked)
                {
                    asked = count;
                    await _process.StandardInput.WriteAsync(password + "\n");
                    await _process.StandardInput.FlushAsync(token);
                    answered++;
                }
                await Task.Delay(100, token);
            }
        }

        private int CountPrompts()
        {
            var text = Transcript;
            var count = 0;
            for (var i = text.IndexOf("Password:", StringComparison.Ordinal); i >= 0; i = text.IndexOf("Password:", i + 1, StringComparison.Ordinal)) count++;
            return count;
        }

        public void Dispose()
        {
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            _process.Dispose();
        }
    }
}
