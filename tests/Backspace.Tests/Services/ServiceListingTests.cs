using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U405: a revision the window has not opened is listed by the
/// background service, which has the cache its backups filled. The service
/// only reads what its own settings name, and the window uses its list only
/// when it arrived whole; otherwise it lists the revision itself.</summary>
public sealed class ServiceListingTests
{
    private static RevisionTreeNode[] Many(int count) => Enumerable.Range(0, count).Select(i =>
        new RevisionTreeNode($"Dossier {i / 100:000}/Fichier « été » n°{i:000000} {new string('x', i % 97)}.txt", i % 100 == 0, i * 7L,
            new DateTime(2026, 12, 17, 6, 0, 0, DateTimeKind.Utc).AddSeconds(-i), i % 1000 == 0 ? "symlink" : null)).ToArray();

    private static Func<CancellationToken, Task<byte[]>> Feed(IEnumerable<byte[]> frames)
    {
        var queue = new Queue<byte[]>(frames);
        return _ => Task.FromResult(queue.Dequeue());
    }

    [Fact]
    public async Task A_large_list_crosses_in_frames_and_arrives_whole()
    {
        var nodes = Many(30_000);
        var frames = ServiceListing.Files(nodes).ToList();
        Assert.True(frames.Count > 1, "30,000 long names fill more than one frame.");
        Assert.All(frames, f => Assert.True(f.Length <= ServiceListing.MaximumFrameBytes));
        var shown = new List<IReadOnlyList<RevisionTreeNode>>();
        var counted = 0;
        var received = await ServiceListing.ReceiveAsync(Feed([ServiceListing.Progress(12), .. frames, ServiceListing.End(nodes.Length)]),
            new Count(n => counted = n), shown.Add, TestContext.Current.CancellationToken);
        Assert.NotNull(received);
        Assert.Equal(nodes, received);
        // Shown once, whole.
        Assert.Equal(nodes.Length, Assert.Single(shown).Count);
        Assert.Equal(nodes.Length, counted);
    }

    [Fact]
    public async Task A_list_cut_short_or_refused_is_not_used_or_shown()
    {
        var nodes = Many(5_000);
        var frames = ServiceListing.Files(nodes).ToList();
        var shown = 0;
        // One file fewer than the service counted: not used.
        var cut = await ServiceListing.ReceiveAsync(Feed([.. frames, ServiceListing.End(nodes.Length + 1)]), null, _ => shown++, TestContext.Current.CancellationToken);
        Assert.Null(cut);
        var refused = await ServiceListing.ReceiveAsync(Feed([ServiceListing.Failed("This backup is not in the background service's settings.")]),
            null, _ => shown++, TestContext.Current.CancellationToken);
        Assert.Null(refused);
        Assert.Equal(0, shown);
        Assert.Throws<InvalidDataException>(() => ServiceListing.Parse("{\"n\":[[\"a\",0]]}"u8));
    }

    [Fact]
    public async Task The_service_lists_a_revision_as_the_window_would_and_refuses_what_its_settings_do_not_name()
    {
        await using var rig = new ResticRig("service-listing", source =>
        {
            Directory.CreateDirectory(Path.Combine(source, "Photos", "2026"));
            File.WriteAllText(Path.Combine(source, "Photos", "2026", "été.jpg"), "jpg");
            File.WriteAllText(Path.Combine(source, "notes.txt"), "notes");
        });
        var snapshot = await rig.BackUpAsync(TestContext.Current.CancellationToken);
        var config = new AppConfig { Backups = { rig.Backup }, Destinations = { rig.Destination } };
        var window = new ResticEngine(rig.Secrets);
        var direct = await window.ListSnapshotTreeAsync(rig.Backup, rig.Source, rig.Destination, "default", 1,
            TestContext.Current.CancellationToken, expectedSnapshotId: snapshot);
        Assert.NotNull(direct);

        async Task<IReadOnlyList<RevisionTreeNode>?> Ask(ServiceListing.Request request)
        {
            var frames = new List<byte[]>();
            await ServiceListing.ServeAsync(request, config, rig.Engine, (frame, _) => { frames.Add(frame); return Task.CompletedTask; },
                TestContext.Current.CancellationToken);
            var last = ServiceListing.Parse(frames[^1]);
            Assert.True(last.End);
            return await ServiceListing.ReceiveAsync(Feed(frames), null, null, TestContext.Current.CancellationToken);
        }

        var good = new ServiceListing.Request(rig.Backup.Id, rig.Source, rig.Destination.Id, "default", snapshot);
        var listed = await Ask(good);
        Assert.NotNull(listed);
        Assert.Equal(direct!.OrderBy(n => n.Path, StringComparer.Ordinal), listed!.OrderBy(n => n.Path, StringComparer.Ordinal));
        Assert.Contains(listed, n => n.Path == "Photos/2026/été.jpg" && !n.IsDirectory);

        // Nothing its settings don't name is read: no listing starts for these.
        var started = 0;
        rig.Engine.TreeListingStarted += _ => started++;
        var otherFolder = Path.Combine(Path.GetDirectoryName(rig.Source)!, "elsewhere");
        foreach (var refused in new[]
        {
            good with { BackupId = "another-backup" },
            good with { SourcePath = otherFolder },
            good with { DestinationId = "another-destination" },
            good with { StorageName = "other" },
            good with { SnapshotId = "latest" },
            good with { SnapshotId = snapshot.ToUpperInvariant() },
        })
            Assert.Null(await Ask(refused));
        Assert.Equal(0, started);
        // A revision that isn't this backup's: refused by the engine, not listed.
        Assert.Null(await Ask(good with { SnapshotId = new string('a', 64) }));
        Assert.Equal(0, started);
    }

    [Fact]
    public async Task The_window_uses_the_service_list_and_lists_itself_when_the_service_has_none()
    {
        await using var rig = new ResticRig("service-route");
        var snapshot = await rig.BackUpAsync(TestContext.Current.CancellationToken);
        var expected = (await new ResticEngine(rig.Secrets).ListSnapshotTreeAsync(rig.Backup, rig.Source, rig.Destination, "default", 1,
            TestContext.Current.CancellationToken, expectedSnapshotId: snapshot))!;
        var fromService = Many(3);
        var answers = new Queue<Func<IReadOnlyList<RevisionTreeNode>?>>();
        var asked = new List<ServiceListing.Request>();
        ServiceListing.Route = (request, _, onNodes, _) =>
        {
            asked.Add(request);
            var answer = answers.Dequeue()();
            if (answer is not null) onNodes?.Invoke(answer);
            return Task.FromResult(answer);
        };
        try
        {
            async Task<(IReadOnlyList<RevisionTreeNode>? Nodes, int Started, int Shown)> List()
            {
                var window = new ResticEngine(rig.Secrets);
                var started = 0; var shown = 0;
                window.TreeListingStarted += _ => started++;
                var nodes = await window.ListSnapshotTreeAsync(rig.Backup, rig.Source, rig.Destination, "default", 1,
                    TestContext.Current.CancellationToken, expectedSnapshotId: snapshot, onNodes: part => shown += part.Count);
                return (nodes, started, shown);
            }
            answers.Enqueue(() => fromService);
            var served = await List();
            Assert.Equal(fromService, served.Nodes);
            Assert.Equal(0, served.Started);
            Assert.Equal(3, served.Shown);
            Assert.Equal(new ServiceListing.Request(rig.Backup.Id, rig.Source, rig.Destination.Id, "default", snapshot), asked[^1]);

            // No service list, or the service failing: the window lists it, once.
            answers.Enqueue(() => null);
            answers.Enqueue(() => throw new IOException("The background service couldn't be reached."));
            foreach (var _ in new[] { 1, 2 })
            {
                var itself = await List();
                Assert.Equal(1, itself.Started);
                Assert.Equal(expected.Count, itself.Nodes!.Count);
                Assert.True(itself.Shown >= expected.Count, "The window's own listing is shown as it comes.");
            }
        }
        finally { ServiceListing.Route = null; }
    }

    private sealed class Count(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }
}
