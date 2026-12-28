using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LandingStats.App.Models;
using LandingStats.App.Runtime;
using LandingStats.App.Telemetry;
using LandingStats.App.Storage;
using LandingStats.Core;
using LandingStats.Runtime.Contracts;

namespace LandingStats.App.RegressionTests;

internal static class RetainedAnalysisRegressionTests
{
    public static void RepeatedTimeoutsSuspendRecoverableEpisode() => Task.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "analysis-timeout-budget-" + Guid.NewGuid().ToString("N"));
        var engines = Path.Combine(root, "engines"); var scratch = Path.Combine(root, "scratch");
        var engine = ProcessingEngineLease.Capture(engines, AppDomain.CurrentDomain.BaseDirectory);
        var store = new EpisodeTransactionStore(Path.Combine(root, "episodes"), engine.Identity);
        var repository = new LandingRepository(Path.Combine(root, "history")); var gate = new object();
        var archives = new BugReportRepository(Path.Combine(root, "archives"));
        var outbox = new DurableOutbox(Path.Combine(root, "outbox"), archives.RootPath);
        var clock = new RuntimeClockEpoch(Guid.NewGuid(), Stopwatch.GetTimestamp(), Stopwatch.Frequency);
        var executor = new RetainedAnalysisExecutor(engines, scratch, store, Guid.NewGuid(), clock, _ => "hang");
        var owner = new EpisodeRuntimeOwner(store, new EpisodeWorkCoordinator(store, null, repository, gate, executor), archives, outbox, _ => { }, TimeSpan.FromSeconds(1));
        LandingEpisodeEventArgs Episode() => new LandingEpisodeEventArgs(1, new[] { new TelemetrySample { SimulationTimeSeconds = 1, MotionSimulation = true } },
            "fixture", "Timeout aircraft", "T", "M", Array.Empty<AirportFacility>(), Array.Empty<string>(), isDiagnosticOnly: true, persistentId: Guid.NewGuid());
        var slow = Episode(); var initial = store.CommitInputs(slow, DateTime.UtcNow, Array.Empty<AirportFacility>(), false, 0);
        store.CommitFacilities(new RuntimeFinalFacilities(slow.PersistentId, slow.InitialFacilities, null));
        var failures = 0; var suspended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.Failed += (id, message) => { if (id == slow.PersistentId) { Interlocked.Increment(ref failures); if (message.Contains("inputs retained")) suspended.TrySetResult(true); } };
        using var generation = new ManagedComponentGeneration(1, owner.RunAsync);
        var completed = false;
        try
        {
            await generation.StartAsync(CancellationToken.None);
            if (await Task.WhenAny(suspended.Task, Task.Delay(TimeSpan.FromSeconds(60))) != suspended.Task)
                throw new TimeoutException("Repeated analysis deadlines did not exhaust the session retry budget.");
            Check(failures == 5 && !store.HasFailed(initial.Id) && !store.Read(initial.Id).IsFailed && store.Read(initial.Id).InputHash == initial.InputHash,
                "Timeout suspension made recoverable input terminal or changed its bytes.");
            var later = Episode(); var manifest = store.CommitInputs(later, DateTime.UtcNow, Array.Empty<AirportFacility>(), false, 0);
            store.CommitAnalysis(manifest, ProcessedEpisode.Completed(Array.Empty<AirportFacility>(), Array.Empty<LandingRecord>(), new TelemetryDecisionJournal().Snapshot()));
            manifest = store.Read(manifest.Id); store.SaveHistory(manifest, repository, gate);
            store.CommitFacilities(new RuntimeFinalFacilities(later.PersistentId, later.InitialFacilities, null));
            manifest = store.Read(manifest.Id);
            store.CommitReport(manifest, store.ReadAnalysis(manifest), repository, gate);
            owner.Wake();
            var wait = Stopwatch.StartNew();
            while (store.Read(later.PersistentId).Stage != EpisodeWorkStage.Completed)
            { if (wait.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("Suspended analysis blocked a later completed report."); await Task.Delay(25); }
            // Cross the existing fifth-attempt backoff, and explicitly wake scans.
            await Task.Delay(TimeSpan.FromSeconds(17)); owner.Wake(); await Task.Delay(TimeSpan.FromSeconds(2));
            Check(failures == 5, "Exhausted analysis restarted after its ordinary backoff or an unrelated wake.");
            await generation.StopAsync(TimeSpan.FromSeconds(10));

            store = new EpisodeTransactionStore(store.Root, engine.Identity);
            Check(store.Read(initial.Id).DeadlineCount == 5, "Deadline budget was lost on reopening the episode store.");
            var hung = new RetainedAnalysisExecutor(engines, scratch, store, Guid.NewGuid(), clock, _ => "hang");
            var retry = new EpisodeRuntimeOwner(store, new EpisodeWorkCoordinator(store, null, repository, gate, hung),
                archives, outbox, _ => { }, TimeSpan.FromSeconds(1));
            var firstFailure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            retry.Failed += (id, message) => { if (id == initial.Id) firstFailure.TrySetResult(message); };
            using (var probe = new ManagedComponentGeneration(1, retry.RunAsync))
            {
                await probe.StartAsync(CancellationToken.None);
                try
                {
                    await Deadline(firstFailure.Task, "No recovery attempt after restart.");
                    Check((await firstFailure.Task).Contains("inputs retained") && store.Read(initial.Id).FailureCount == 6 &&
                        !store.HasFailed(initial.Id) && !store.Read(initial.Id).IsFailed,
                        "A failed recovery probe granted a fresh retry budget or made the episode terminal.");
                }
                finally { await probe.StopAsync(TimeSpan.FromSeconds(10)); }
            }
            var recovery = new RetainedAnalysisExecutor(engines, scratch, store, Guid.NewGuid(), clock);
            var restarted = new EpisodeRuntimeOwner(store, new EpisodeWorkCoordinator(store, null, repository, gate, recovery), archives, outbox, _ => { });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await restarted.AdvanceAsync(initial.Id, timeout.Token);
            Check(store.Read(initial.Id).Stage == EpisodeWorkStage.Completed && store.Read(initial.Id).DeadlineCount == 0 &&
                !store.HasFailed(initial.Id) && store.Read(initial.Id).InputHash == initial.InputHash,
                "The next runtime could not resume the suspended immutable episode.");
            completed = true;
        }
        finally { await generation.StopAsync(TimeSpan.FromSeconds(10)); if (completed) Directory.Delete(root, true); }
    }).GetAwaiter().GetResult();

    public static void LegacyReportRecovery() => Task.Run(async () =>
    {
        using var fixture = new ReportPipelineFixture();
        var engines = Path.Combine(fixture.Root, "engines");
        var current = ProcessingEngineLease.Capture(engines, AppDomain.CurrentDomain.BaseDirectory);
        var episode = new LandingEpisodeEventArgs(1, new[] { new TelemetrySample { SimulationTimeSeconds = 1, MotionSimulation = true } },
            "fixture", "Hover", "T", "M", Array.Empty<AirportFacility>(), Array.Empty<string>(), persistentId: Guid.NewGuid());
        var records = Enumerable.Range(1, 3).Select(number =>
        {
            var record = new LandingRecord { ContactNumber = number, ContactCount = 3,
                RecordingEpisodeId = episode.PersistentId.ToString("N"), EstimatedContactTimeSeconds = number };
            for (var i = 0; i < 300; i++)
                record.Series.Add(new LandingSeriesPoint
                {
                    TimeSeconds = i / 30d - number, LatitudeDegrees = 42 + Math.Sin(i) * 8e-9,
                    LongitudeDegrees = 23 + Math.Cos(i) * 8e-9, HeadingTrueDegrees = 0,
                    PlaneAltitudeFeet = 1010, GroundAltitudeFeet = 1000, OnGround = i >= 30 && i % 30 < 20,
                    RawControllerYAxisValid = Array.Empty<bool>(), RawControllerYAxisPercent = Array.Empty<double>(),
                    RawControllerYAxisAgeSeconds = Array.Empty<double>()
                });
            return record;
        }).ToArray();
        var saved = fixture.Accept(episode, ProcessedEpisode.Completed(Array.Empty<AirportFacility>(), records, new TelemetryDecisionJournal().Snapshot()));
        fixture.Finalize(episode);
        fixture.Store.SaveHistory(saved, fixture.Repository, fixture.RepositoryGate);
        var directory = Path.Combine(fixture.Store.Root, saved.Id.ToString("N"));
        var path = Path.Combine(directory, "manifest.json");
        // Old manifests have no structured deadline counter. Storage failures
        // alone must not change the pinned engine or consume the deadline budget.
        saved.DeadlineCount = null; saved.FailureCount = 10; saved.LastFailure = "IOException: disk full";
        DurableFile.WriteJson(path, saved);
        var store = new EpisodeTransactionStore(fixture.Store.Root, current.Identity);
        var unrelated = store.Read(saved.Id);
        Check(store.PrepareReport(unrelated, fixture.Repository, fixture.RepositoryGate) == null &&
            unrelated.ReportEngine == null && unrelated.DeadlineCount == 0, "Storage failures were treated as analysis deadlines.");
        saved.LastFailure = "TaskCanceledException: legacy deadline";
        DurableFile.WriteJson(path, saved);
        var pending = store.Read(saved.Id);
        Check(pending.DeadlineCount == 5, "A legacy deadline reset the exhausted budget.");
        var clock = new RuntimeClockEpoch(Guid.NewGuid(), Stopwatch.GetTimestamp(), Stopwatch.Frequency);
        var executor = new RetainedAnalysisExecutor(engines, Path.Combine(fixture.Root, "jobs"), store, Guid.NewGuid(), clock);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var report = await executor.FinalizeReportAsync(pending, fixture.Repository, fixture.RepositoryGate, deadline.Token);
        var final = store.Read(saved.Id);
        var summaries = report.Decisions!.Entries.Where(e => e.Code == "contact_summary").ToArray();
        Check(final.Stage == EpisodeWorkStage.ReportReady && final.Engine == saved.Engine && final.ReportEngine == current.Identity &&
            final.DeadlineCount == 0 && summaries.Length == records.Length &&
            summaries.All(e => e.Details["gear_registered"] == 1 && e.Details["failed"] == 0) &&
            report.Decisions.Entries.Any(e => e.Code == "surface_created" && e.Details["terrain_triangles"] == 0),
            "Updated report engine did not finish replay diagnostics for the legacy contacts.");
        Check(final.InputHash == saved.InputHash && final.AnalysisHash == saved.AnalysisHash && final.FacilityHash == saved.FacilityHash &&
            store.ReadAnalysis(final).Records.Select(r => r.Id).SequenceEqual(records.Select(r => r.Id)) &&
            fixture.Repository.LoadAll().Count == records.Length, "Recovering a report changed analysis or duplicated history.");

        // Crash after publishing the report, then start yet another version.
        // Published bytes must be adopted without launching a different worker.
        final.Stage = EpisodeWorkStage.HistorySaved; final.DeadlineCount = 5;
        var published = final.ReportHash; final.ReportHash = "";
        DurableFile.WriteJson(path, final);
        var updated = new EpisodeTransactionStore(store.Root, new string('b', 64));
        var orphan = updated.Read(final.Id);
        Check(updated.PrepareReport(orphan, fixture.Repository, fixture.RepositoryGate) != null &&
            orphan.ReportHash == published && orphan.ReportEngine == current.Identity && orphan.Stage == EpisodeWorkStage.ReportReady,
            "Recovery reassigned an already published report.");
    }).GetAwaiter().GetResult();

    public static void RunAll() => Task.Run(Run).GetAwaiter().GetResult();
    private static async Task Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "ra-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        var engines = Path.Combine(root, "e"); var scratch = Path.Combine(root, "j"); var inputRoot = Path.Combine(root, "p");
        Directory.CreateDirectory(root);
        var completed = false;
        try
        {
            var lease = ProcessingEngineLease.Capture(engines, AppDomain.CurrentDomain.BaseDirectory);
            var original = new EpisodeTransactionStore(inputRoot, lease.Identity);
            // The running parent's engine differs from the pending episode's.
            // Only the verified retained helper is allowed to produce its result.
            var parent = new EpisodeTransactionStore(inputRoot, new string('b', 64));
            var clock = new RuntimeClockEpoch(Guid.NewGuid(), Stopwatch.GetTimestamp(), Stopwatch.Frequency);
            var executor = new RetainedAnalysisExecutor(engines, scratch, parent, Guid.NewGuid(), clock, generation => generation == 1 ? "hang" : null);
            var id = Guid.NewGuid(); var episode = new LandingEpisodeEventArgs(1,
                new[] { new TelemetrySample { Sequence = 1, SimulationTimeSeconds = 1, MotionSimulation = true } },
                "fixture", "Retained aircraft", "T", "M", Array.Empty<AirportFacility>(), Array.Empty<string>(), isDiagnosticOnly: true, persistentId: id);
            var timestamp = new DateTime(2026, 10, 17, 10, 11, 12, DateTimeKind.Utc);
            var manifest = original.CommitInputs(episode, timestamp, Array.Empty<AirportFacility>(), false, 0);
            var originalHash = manifest.InputHash;
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            executor.WorkerStarted += _ => ready.TrySetResult(true);
            using (var cancel = new CancellationTokenSource())
            {
                var blocked = executor.AnalyzeAsync(manifest, cancel.Token);
                try { await Deadline(ready.Task, "Analysis fixture failed to start."); }
                finally { cancel.Cancel(); }
                try { await Deadline(blocked, "Cancelled analysis did not retire its process."); throw new InvalidOperationException("Hung analysis ignored cancellation."); }
                catch (OperationCanceledException) { }
            }
            Check(parent.Read(id).Stage == EpisodeWorkStage.InputsCommitted && parent.Read(id).InputHash == originalHash,
                "Failed analysis changed its source inputs or committed an incomplete result.");
            ProcessedEpisode result;
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20))) result = await executor.AnalyzeAsync(manifest, timeout.Token);
            var saved = parent.Read(id);
            Check(saved.Stage == EpisodeWorkStage.Analysed && saved.Engine == lease.Identity && saved.TimestampUtc == timestamp && saved.InputHash == originalHash &&
                result.Records.Count == 0 && result.Decisions!.Entries.Any(entry => entry.Code == "diagnostic_only"),
                "Retained worker used the parent's engine/context or failed to preserve the diagnostic capture.");
            Check(Directory.GetFiles(root, "*.landing.json.gz", SearchOption.AllDirectories).Length == 0 && !Directory.Exists(Path.Combine(inputRoot, id.ToString("N"), "unused-history")),
                "Analysis helper wrote landing history instead of its private result.");
            var jobs = Directory.GetDirectories(scratch).Length;
            await executor.AnalyzeAsync(manifest, CancellationToken.None);
            Check(Directory.GetDirectories(scratch).Length == jobs && parent.Read(id).AnalysisHash == saved.AnalysisHash,
                "Retry recomputed an already accepted result or launched another worker.");
            var repository = new LandingRepository(Path.Combine(root, "h")); var repositoryGate = new object();
            parent.SaveHistory(saved, repository, repositoryGate);
            parent.CommitFacilities(new RuntimeFinalFacilities(id, episode.InitialFacilities, null));
            ProcessedEpisode report;
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                report = await executor.FinalizeReportAsync(saved, repository, repositoryGate, timeout.Token);
            var finalized = parent.Read(id);
            Check(finalized.Stage == EpisodeWorkStage.ReportReady && finalized.Engine == lease.Identity && finalized.ReportHash.Length == 64 &&
                report.Decisions!.Entries.Any(entry => entry.Code == "lookup_not_required"),
                "Final report did not run through the retained engine or lost its terminal facility context.");
            jobs = Directory.GetDirectories(scratch).Length;
            await executor.FinalizeReportAsync(saved, repository, repositoryGate, CancellationToken.None);
            Check(Directory.GetDirectories(scratch).Length == jobs && parent.Read(id).ReportHash == finalized.ReportHash,
                "A frozen final report was recomputed on retry.");
            completed = true;
        }
        finally
        {
            // Executor returns only after its job tree exits; these are exclusively
            // owned fixture copies, never the original deployment or user history.
            if (completed && Path.GetFullPath(root).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)) Directory.Delete(root, true);
        }
    }
    private static async Task Deadline(Task operation, string message)
    { if (await Task.WhenAny(operation, Task.Delay(20000)) != operation) throw new TimeoutException(message); await operation; }
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
