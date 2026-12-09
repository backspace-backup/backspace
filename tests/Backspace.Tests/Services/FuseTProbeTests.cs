using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Backspace.Services.Platform.Unix;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U333, GitHub's Mac only: does FUSE-T itself serve a folder there?
/// A minimal C file system built with clang against FUSE-T's libfuse 3, run
/// as its own process the same way Backspace calls it (fuse_new, fuse_mount,
/// fuse_loop_mt) and the simplest way (fuse_main). Tells a FUSE-T problem on
/// these machines apart from one in Backspace's own use of it. Every step has
/// a time limit, and what each printed is saved with the run's artifacts.</summary>
public sealed class FuseTProbeTests
{
    private const string Source = """
        #define FUSE_USE_VERSION 312
        #include <fuse.h>
        // FUSE-T exports it, as Backspace binds it, but its header leaves it undeclared.
        int fuse_loop_mt_312(struct fuse *f, struct fuse_loop_config *config);
        #include <string.h>
        #include <errno.h>
        #include <stdio.h>
        #include <stdlib.h>
        static const char *text = "hello\n";
        static int ga(const char *p, struct stat *st, struct fuse_file_info *fi) {
            (void)fi; memset(st, 0, sizeof(*st));
            if (!strcmp(p, "/")) { st->st_mode = S_IFDIR | 0755; st->st_nlink = 2; return 0; }
            if (!strcmp(p, "/hello.txt")) { st->st_mode = S_IFREG | 0444; st->st_nlink = 1; st->st_size = strlen(text); return 0; }
            return -ENOENT; }
        static int rd(const char *p, void *buf, fuse_fill_dir_t fill, off_t o, struct fuse_file_info *fi, enum fuse_readdir_flags f) {
            (void)o; (void)fi; (void)f; if (strcmp(p, "/")) return -ENOENT;
            fill(buf, ".", NULL, 0, 0); fill(buf, "..", NULL, 0, 0); fill(buf, "hello.txt", NULL, 0, 0); return 0; }
        static int op(const char *p, struct fuse_file_info *fi) { (void)fi; return strcmp(p, "/hello.txt") ? -ENOENT : 0; }
        static int re(const char *p, char *b, size_t s, off_t o, struct fuse_file_info *fi) {
            (void)fi; size_t l = strlen(text); if (strcmp(p, "/hello.txt")) return -ENOENT;
            if ((size_t)o >= l) return 0; if (o + s > l) s = l - o; memcpy(b, text + o, s); return s; }
        static const struct fuse_operations ops = { .getattr = ga, .readdir = rd, .open = op, .read = re };
        int main(int argc, char **argv) {
            if (argc > 2 && !strcmp(argv[1], "--like-backspace")) {
                char *a[] = { argv[0], "-o", "ro,fsname=backspace,volname=Probe,kernel_cache,entry_timeout=86400,attr_timeout=86400,negative_timeout=86400", NULL };
                struct fuse_args args = FUSE_ARGS_INIT(3, a);
                struct fuse *f = fuse_new(&args, &ops, sizeof(ops), NULL);
                if (!f) { fprintf(stderr, "fuse_new failed\n"); return 2; }
                if (fuse_mount(f, argv[2])) { fprintf(stderr, "fuse_mount failed\n"); return 3; }
                fprintf(stderr, "mounted, looping\n");
                struct fuse_loop_config *c = fuse_loop_cfg_create();
                fuse_loop_cfg_set_max_threads(c, 64);
                int r = fuse_loop_mt(f, c);
                fprintf(stderr, "loop ended %d\n", r);
                fuse_unmount(f); fuse_destroy(f); return r;
            }
            return fuse_main(argc, argv, &ops, NULL);
        }
        """;

    [Fact]
    public async Task Fuse_t_serves_a_minimal_c_file_system_on_this_mac()
    {
        if (!OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") Assert.Skip("GitHub's Mac only.");
        await FuseSnapshotFsTests.InstallFuseTOnGitHubAsync();
        using var ws = new TempWorkspace("fuse-t-probe");
        var dir = Path.Combine(Backspace.Tests.Scenarios.ScenarioContext.ResolveArtifactsRoot(), "fuse-diagnostics", "c-probe");
        Directory.CreateDirectory(dir);
        var report = new StringBuilder();
        void Note(string s) { report.AppendLine(s); File.WriteAllText(Path.Combine(dir, "report.txt"), report.ToString()); }
        (int, string) Run(string program, params string[] args)
        {
            var r = UnixBackgroundService.Run(program, args, TimeSpan.FromSeconds(30));
            Note($"$ {program} {string.Join(' ', args)}\n[{r.Code}] {r.Output.Trim()}");
            return r;
        }
        const string Fuse = "/Library/Application Support/fuse-t";
        var c = Path.Combine(ws.Root, "probe.c");
        File.WriteAllText(c, Source);
        var exe = Path.Combine(ws.Root, "probe");
        Run("/usr/bin/sw_vers");
        Run("/bin/ls", "-la", Fuse + "/bin", Fuse + "/lib");
        Run("/usr/bin/nm", "-gU", Fuse + "/lib/libfuse3.4.dylib");
        var built = Run("/usr/bin/clang", "-o", exe, c, "-I" + Fuse + "/include/fuse3", "-L" + Fuse + "/lib", "-lfuse3", "-Wl,-rpath," + Fuse + "/lib");
        Assert.True(built.Item1 == 0, report.ToString());
        var results = new StringBuilder();
        foreach (var mode in new[] { "fuse_main", "like-backspace" })
        {
            var mnt = Directory.CreateDirectory(Path.Combine(ws.Root, "mnt-" + mode)).FullName;
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            if (mode == "fuse_main") { start.ArgumentList.Add("-f"); start.ArgumentList.Add(mnt); }
            else { start.ArgumentList.Add("--like-backspace"); start.ArgumentList.Add(mnt); }
            var errors = new StringBuilder();
            using var p = Process.Start(start)!;
            p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (errors) errors.AppendLine(e.Data); };
            p.BeginErrorReadLine();
            var sw = Stopwatch.StartNew();
            var listed = false;
            while (sw.Elapsed < TimeSpan.FromSeconds(40) && !p.HasExited)
            {
                if (UnixSnapshotMountRegistry.MacMountPoints().Exists(m => m.EndsWith("/mnt-" + mode, StringComparison.Ordinal))) { listed = true; break; }
                await Task.Delay(250);
            }
            Note($"[{mode}] mount listed: {listed} after {sw.Elapsed.TotalSeconds:F1} s; exited: {p.HasExited}");
            // A separate process, limited to 20 s: a stuck mount must not hold this one.
            var ls = Run("/usr/bin/perl", "-e", "alarm 20; exec @ARGV", "/bin/cat", Path.Combine(mnt, "hello.txt"));
            results.Append($"{mode}: listed={listed} cat={ls.Item1}:{ls.Item2.Trim()}; ");
            try { p.Kill(); } catch (InvalidOperationException) { }
            p.WaitForExit(10_000);
            Run("/usr/bin/perl", "-e", "alarm 20; exec @ARGV", "/sbin/umount", "-f", mnt);
            lock (errors) Note($"[{mode}] stderr:\n{errors}");
        }
        Run("/bin/sh", "-c", "for f in \"$HOME/Library/Logs/fuse-t\"/*; do echo \"== $f\"; tail -c 20000 \"$f\"; done");
        Run("/usr/bin/log", "show", "--last", "3m", "--style", "compact", "--predicate", "process CONTAINS \"nfs\" OR eventMessage CONTAINS[c] \"nfs\"");
        Assert.True(results.ToString().Contains("fuse_main: listed=True cat=0:hello", StringComparison.Ordinal)
            && results.ToString().Contains("like-backspace: listed=True cat=0:hello", StringComparison.Ordinal), results + "\n" + report);
    }
}
