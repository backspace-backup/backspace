using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
        TextAgent? started = null;
        await Guard(async () =>
        {
        Stage("starting polkit's text agent");
        using var agent = started = TextAgent.Start(Environment.ProcessId);
        try
        {
            Stage("agent started; running the root step");
            // The agent asks; the password is typed when it does.
            var typing = agent.AnswerAsync(password, Token);
            await agent.Within(UnixBackgroundService.RunElevatedAsync($"id -u > '{proof}'; chmod 644 '{proof}'", mac: false), proof);
            await typing.WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Equal("0", File.ReadAllText(proof).Trim());
            Assert.Contains("Password:", agent.Transcript);
        }
        finally
        {
            File.WriteAllText(Path.Combine(Evidence, "u332-linux-polkit-prompt.txt"),
                "The polkit text agent's prompt as Backspace's pkexec step asked for the password (password not shown):\n\n" + agent.Transcript);
        }
        }, () => started?.Transcript ?? "(not started)");
    }

    [Fact]
    public async Task Linux_a_wrong_password_changes_nothing_and_says_so()
    {
        if (!OperatingSystem.IsLinux()) Assert.Skip("Linux only.");
        if (Password is null) Assert.Skip("Set BACKSPACE_PROMPT_PASSWORD (GitHub's workflow does) to answer the real prompt.");
        using var ws = new TempWorkspace("u332-pkexec-wrong");
        var proof = Path.Combine(ws.Root, "never.txt");
        TextAgent? agent = null;
        await Guard(async () =>
        {
        Stage("starting polkit's text agent");
        agent = TextAgent.Start(Environment.ProcessId);
        try
        {
            Stage("agent started; running the root step");
            var elevated = UnixBackgroundService.RunElevatedAsync($"touch '{proof}'", mac: false);
            await agent.AnswerAsync("not-the-password", Token);
            Stage("wrong password typed");
            // polkit's agent refuses the password and asks again, as a
            // desktop prompt does; the user then closes it.
            await agent.WaitForAsync(t => t.Contains("AUTHENTICATION FAILED", StringComparison.Ordinal) || TextAgent.Prompts(t) > 1, Token);
            Stage("refused; closing the agent");
            var transcript = agent.Transcript;
            agent.Dispose();
            Stage("agent closed; waiting for the root step to end");
            var error = await Assert.ThrowsAnyAsync<Exception>(() => agent.Within(elevated, proof));
            Stage("root step ended: " + error.GetType().Name);
            Assert.True(error is IOException or OperationCanceledException, error + "\n" + transcript);
            Assert.False(File.Exists(proof));
            File.WriteAllText(Path.Combine(Evidence, "u332-linux-polkit-wrong-password.txt"),
                "A wrong password typed into polkit's prompt, then the prompt closed (password not shown):\n\n" + transcript
                + "\n\nWhat Backspace said: " + error.Message + "\nThe root step's file exists: " + File.Exists(proof) + "\n");
        }
        finally { agent.Dispose(); }
        }, () => agent?.Transcript ?? "(not started)");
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
        TextAgent? started = null;
        await Guard(async () =>
        {
        Stage("removing FUSE");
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
            Stage("not now answered; starting polkit's text agent");
            using var agent = started = TextAgent.Start(Environment.ProcessId);
            var typing = agent.AnswerAsync(password, Token);
            Stage("installing");
            var outcome = await agent.Within(registry.InstallFuseAsync("b", Token), "apt-get");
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
        }, () => started?.Transcript ?? "(not started)");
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
        // The authorization dialog reads keys through secure input, which
        // refuses keystrokes a script sends (they went to another window on
        // GitHub's Mac). Its fields are filled through the accessibility
        // interface instead, as a screen reader would. GitHub's account has
        // no known password, so the workflow made a second administrator,
        // whose name replaces the one filled in.
        try
        {
            var user = Environment.GetEnvironmentVariable("BACKSPACE_PROMPT_USER");
            var (code, output) = Dialog(!string.IsNullOrEmpty(user)
                ? $"set value of text field 1 of window 1 to \"{user}\"\nset value of text field 2 of window 1 to \"{password}\""
                : $"set value of text field 1 of window 1 to \"{password}\"");
            Assert.True(code == 0, "The dialog's fields could not be filled: " + output + "\nIts contents: " + Dialog("get entire contents of window 1").Output);
            Run("/usr/sbin/screencapture", "-x", Path.Combine(Evidence, "u332-macos-password-dialog-filled.png"));
            (code, output) = Dialog("click button \"OK\" of window 1");
            Assert.True(code == 0, "The dialog's OK could not be clicked: " + output);
            await elevated.WaitAsync(TimeSpan.FromSeconds(60), Token);
            Assert.Equal("0", File.ReadAllText(proof).Trim());
        }
        finally { Run("/usr/bin/pkill", "-f", "with administrator privileges"); }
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
        try
        {
            var (code, output) = Dialog("click button \"Cancel\" of window 1");
            Assert.True(code == 0, "The dialog's Cancel could not be clicked: " + output + "\nIts contents: " + Dialog("get entire contents of window 1").Output);
            var error = await Assert.ThrowsAsync<OperationCanceledException>(() => elevated.WaitAsync(TimeSpan.FromSeconds(60), Token));
            Assert.Contains("cancelled", error.Message);
            Assert.False(File.Exists(proof));
        }
        finally { Run("/usr/bin/pkill", "-f", "with administrator privileges"); }
    }

    /// <summary>Runs AppleScript lines against the authorization dialog
    /// (SecurityAgent's window) through System Events.</summary>
    private static (int Code, string Output) Dialog(string lines)
        => Run("/usr/bin/osascript", "-e", "tell application \"System Events\"\ntell process \"SecurityAgent\"\n" + lines + "\nend tell\nend tell");

    private static (int Code, string Output) Run(string program, params string[] args) => UnixBackgroundService.Run(program, args, TimeSpan.FromMinutes(5));

    private static readonly object StageGate = new();
    private static string StagesFile => Path.Combine(Evidence, "u332-linux-prompt-stages.txt");

    /// <summary>Each step, with the time, in a file kept with the run's results.</summary>
    private static void Stage(string what)
    {
        lock (StageGate) File.AppendAllText(StagesFile, $"{DateTime.UtcNow:HH:mm:ss.f}  {TestContext.Current.Test?.TestDisplayName}: {what}\n");
    }

    /// <summary>The test's body off the test's thread, given six minutes: a
    /// call stuck anywhere fails the test with its steps, the agent's
    /// terminal and the processes involved, instead of hanging the run
    /// (GitHub's Linux machine, twice on 7 December 2026).</summary>
    private static async Task Guard(Func<Task> body, Func<string> transcript)
    {
        var running = Task.Run(body);
        try { await running.WaitAsync(TimeSpan.FromMinutes(6)); }
        catch (TimeoutException)
        {
            var processes = Run("/bin/ps", "-eo", "pid,ppid,stat,etime,args").Output;
            Run("sudo", "-n", "pkill", "-x", "pkexec");
            // The agent too, or the next test can't register its own for this process.
            Run("pkill", "-f", "pkttyagent --process " + Environment.ProcessId);
            throw new Xunit.Sdk.XunitException("Stuck after six minutes. Steps:\n" + (File.Exists(StagesFile) ? File.ReadAllText(StagesFile) : "(none)")
                + "\npolkit's text agent showed:\n" + transcript() + "\nProcesses:\n" + string.Join("\n", processes.Split('\n').Where(l => l.Contains("pk", StringComparison.Ordinal) || l.Contains("script", StringComparison.Ordinal) || l.Contains("polkit", StringComparison.Ordinal))));
        }
    }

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
            // Its error output is read only once it has ended: reading it
            // while it runs waits for ever (this hung GitHub's Linux run).
            if (agent._process.HasExited)
                Assert.Fail("pkttyagent didn't start: " + agent.Transcript + agent._process.StandardError.ReadToEnd());
            return agent;
        }

        /// <summary>Types the password when the agent asks for it.</summary>
        public async Task AnswerAsync(string password, CancellationToken token)
        {
            await WaitForAsync(t => Prompts(t) > 0 || t.Contains("Choose identity", StringComparison.Ordinal), token);
            // Several administrators (GitHub's image has two): polkit asks
            // which one, as a desktop prompt offers a list. This account.
            if (Transcript.Contains("Choose identity", StringComparison.Ordinal) && Prompts(Transcript) == 0)
            {
                var choice = System.Text.RegularExpressions.Regex.Match(Transcript,
                    @"^\s*(\d+)\.\s+(?:.*\()?" + System.Text.RegularExpressions.Regex.Escape(Environment.UserName) + @"\)?\s*$",
                    System.Text.RegularExpressions.RegexOptions.Multiline);
                if (!choice.Success) throw new Xunit.Sdk.XunitException("This account isn't among polkit's choices:\n" + Transcript);
                await _process.StandardInput.WriteAsync(choice.Groups[1].Value + "\n");
                await _process.StandardInput.FlushAsync(token);
                await WaitForAsync(t => Prompts(t) > 0, token);
            }
            await _process.StandardInput.WriteAsync(password + "\n");
            await _process.StandardInput.FlushAsync(token);
        }

        /// <summary>Waits up to two minutes for the agent's terminal to show
        /// something; a failure quotes what it showed.</summary>
        public async Task WaitForAsync(Func<string, bool> shown, CancellationToken token)
        {
            var until = DateTime.UtcNow.AddMinutes(2);
            while (!shown(Transcript))
            {
                if (DateTime.UtcNow > until)
                    throw new Xunit.Sdk.XunitException("polkit's text agent never showed what was expected. Its terminal:\n" + Transcript);
                await Task.Delay(100, token);
            }
        }

        /// <summary>The root step, given three minutes; if it hangs the
        /// failure quotes the agent's terminal, and the step is stopped.</summary>
        public async Task Within(Task step, string marker) => await Within(Task.Run(async () => { await step; return (string?)null; }), marker);

        public async Task<T> Within<T>(Task<T> step, string marker)
        {
            try { return await step.WaitAsync(TimeSpan.FromMinutes(3)); }
            catch (TimeoutException)
            {
                RealPasswordPromptTests.Run("sudo", "-n", "pkill", "-f", marker);
                throw new Xunit.Sdk.XunitException("The root step was still waiting after three minutes. polkit's text agent showed:\n" + Transcript);
            }
        }

        public static int Prompts(string text)
        {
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
