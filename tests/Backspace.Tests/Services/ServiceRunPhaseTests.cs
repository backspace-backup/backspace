using System;
using System.Collections.Generic;
using System.Linq;
using Backspace.Models;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U431: the background service's runs move through one explicit
/// lifecycle, on Windows and on the macOS and Linux host, and every reader
/// asks it instead of listing names.</summary>
public sealed class ServiceRunPhaseTests
{
    private static readonly ServiceRunPhase[] All = Enum.GetValues<ServiceRunPhase>();

    // Every move the lifecycle allows, besides staying where it is. Anything
    // else is refused.
    private static readonly HashSet<(ServiceRunPhase, ServiceRunPhase)> Allowed =
    [
        (ServiceRunPhase.Idle, ServiceRunPhase.Starting),
        (ServiceRunPhase.Idle, ServiceRunPhase.Running),
        (ServiceRunPhase.Idle, ServiceRunPhase.Completed),
        (ServiceRunPhase.Idle, ServiceRunPhase.Interrupted),
        (ServiceRunPhase.Starting, ServiceRunPhase.Running),
        (ServiceRunPhase.Starting, ServiceRunPhase.FailedToStart),
        (ServiceRunPhase.Starting, ServiceRunPhase.Unknown),
        (ServiceRunPhase.Running, ServiceRunPhase.Stopping),
        (ServiceRunPhase.Running, ServiceRunPhase.Unknown),
        (ServiceRunPhase.Running, ServiceRunPhase.Completed),
        (ServiceRunPhase.Running, ServiceRunPhase.Failed),
        (ServiceRunPhase.Running, ServiceRunPhase.Interrupted),
        (ServiceRunPhase.Stopping, ServiceRunPhase.Completed),
        (ServiceRunPhase.Stopping, ServiceRunPhase.Failed),
        (ServiceRunPhase.Stopping, ServiceRunPhase.Interrupted),
        (ServiceRunPhase.Unknown, ServiceRunPhase.Stopping),
        (ServiceRunPhase.Unknown, ServiceRunPhase.Completed),
        (ServiceRunPhase.Unknown, ServiceRunPhase.Failed),
    ];

    [Fact]
    public void Every_phase_keeps_the_name_older_versions_send_and_reads_back()
    {
        var names = new Dictionary<ServiceRunPhase, string>
        {
            [ServiceRunPhase.Idle] = "idle", [ServiceRunPhase.Starting] = "starting", [ServiceRunPhase.Running] = "running",
            [ServiceRunPhase.Stopping] = "stopping", [ServiceRunPhase.Unknown] = "unknown", [ServiceRunPhase.Completed] = "completed",
            [ServiceRunPhase.Failed] = "failed", [ServiceRunPhase.FailedToStart] = "failed-to-start", [ServiceRunPhase.Interrupted] = "interrupted",
        };
        Assert.Equal(All.Length, names.Count);
        foreach (var (phase, name) in names)
        {
            Assert.Equal(name, ServiceRunPhases.Name(phase));
            Assert.Equal(phase, ServiceRunPhases.Parse(name));
        }
        Assert.Null(ServiceRunPhases.Parse(null));
        Assert.Null(ServiceRunPhases.Parse("Running"));
        Assert.Null(ServiceRunPhases.Parse("paused"));
        Assert.False(ServiceRunPhases.IsGoing("paused"));
        Assert.False(ServiceRunPhases.HasEnded((string?)null));
    }

    [Fact]
    public void Each_phase_is_exactly_one_of_going_unconfirmed_ended_or_idle()
    {
        foreach (var phase in All)
        {
            var kinds = new[] { ServiceRunPhases.IsGoing(phase), phase == ServiceRunPhase.Unknown, ServiceRunPhases.HasEnded(phase), phase == ServiceRunPhase.Idle };
            Assert.Equal(1, kinds.Count(k => k));
            Assert.Equal(ServiceRunPhases.IsGoing(phase) || phase == ServiceRunPhase.Unknown, ServiceRunPhases.MayBeGoing(phase));
            if (ServiceRunPhases.EndedWithoutResult(phase)) Assert.True(ServiceRunPhases.HasEnded(phase));
        }
        Assert.False(ServiceRunPhases.EndedWithoutResult(ServiceRunPhase.Completed));
    }

    [Fact]
    public void Only_the_lifecycles_moves_are_allowed_and_an_ended_run_never_moves()
    {
        foreach (var from in All)
            foreach (var to in All)
            {
                var refusal = ServiceRunPhases.Refusal(from, to);
                if (from == to || Allowed.Contains((from, to))) Assert.Null(refusal);
                else Assert.False(refusal is null, $"{from} -> {to} should be refused");
                if (ServiceRunPhases.HasEnded(from) && from != to)
                    Assert.Contains("already ended", refusal);
            }
        // Nothing leads back to Idle or Starting once a run has begun.
        foreach (var from in All.Where(p => p is not ServiceRunPhase.Idle))
        {
            if (from != ServiceRunPhase.Starting) Assert.NotNull(ServiceRunPhases.Refusal(from, ServiceRunPhase.Starting));
            Assert.NotNull(ServiceRunPhases.Refusal(from, ServiceRunPhase.Idle));
        }
    }

    [Fact]
    public void Every_phase_but_an_ended_one_has_a_way_to_end()
    {
        foreach (var from in All.Where(p => !ServiceRunPhases.HasEnded(p)))
        {
            // Breadth-first over the allowed moves: no run can be stuck.
            var seen = new HashSet<ServiceRunPhase> { from };
            var queue = new Queue<ServiceRunPhase>([from]);
            while (queue.TryDequeue(out var at))
                foreach (var to in All.Where(to => to != at && ServiceRunPhases.Refusal(at, to) is null && seen.Add(to))) queue.Enqueue(to);
            Assert.Contains(seen, ServiceRunPhases.HasEnded);
        }
    }

    [Fact]
    public void A_workers_exit_and_a_runs_record_end_it_the_same_way_on_every_system()
    {
        Assert.Equal(ServiceRunPhase.Completed, ServiceRunPhases.EndOf(0));
        Assert.Equal(ServiceRunPhase.Failed, ServiceRunPhases.EndOf(4));
        foreach (var status in Enum.GetValues<BackupRunStatus>())
            Assert.Equal(status == BackupRunStatus.Failed ? ServiceRunPhase.Failed : ServiceRunPhase.Completed,
                ServiceRunPhases.EndOf(new RunRecord { Status = status }));
    }

    [Fact]
    public void The_activity_report_finds_runs_by_their_phase()
    {
        static Backspace.Services.ServiceActivity.Snapshot Run(string backup, ServiceRunPhase phase, int minutesAgo) =>
            new(1, Guid.NewGuid().ToString("N"), ServiceRunPhases.Name(phase), backup, "backup", DateTime.UtcNow.AddMinutes(-minutesAgo), null);
        var ended = Run("a", ServiceRunPhase.Failed, 1);
        var unconfirmed = Run("a", ServiceRunPhase.Unknown, 5);
        var stopping = Run("b", ServiceRunPhase.Stopping, 2);
        var report = Run("c", ServiceRunPhase.Completed, 0) with { Runs = [ended, unconfirmed, stopping] };
        // A run not known to have ended wins over a later one that ended.
        Assert.Equal(unconfirmed.RunId, Backspace.Services.ServiceActivity.ForBackup(report, "a")!.RunId);
        Assert.Equal(["b"], Backspace.Services.ServiceActivity.RunningBackups(report));
        Assert.True(Backspace.Services.ServiceActivity.AnyRunning(report));
        Assert.False(Backspace.Services.ServiceActivity.AnyRunning(report with { Runs = [ended] }));
    }
}
