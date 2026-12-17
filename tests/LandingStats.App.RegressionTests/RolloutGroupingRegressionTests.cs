using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using LandingStats.App.Models;
using LandingStats.App.Runtime;
using LandingStats.App.Telemetry;
using LandingStats.Core;

namespace LandingStats.App.RegressionTests;

internal static class RolloutGroupingRegressionTests
{
    public static void RunAll()
    {
        ContactOnFirstFrameOfNextCapture();
        DepartureRecontacts();
        RecoveryRequiresFlightEvidence();
        RecoveryDoesNotRequireADenseTouchdownFit();
        VersionNineRolloutContinues(afterCapture: false);
        VersionNineRolloutContinues(afterCapture: true);
        foreach (var recover in new[] { false, true }) RolloutAndTouchAndGo(recover);
        NewSourceOrFlightStartsANewLanding(sourceInterrupted: true);
        NewSourceOrFlightStartsANewLanding(sourceInterrupted: false);
    }

    private static void ContactOnFirstFrameOfNextCapture()
    {
        using var pipeline = new ReportPipelineFixture();
        var flight = new ReplayRecordingRegressionTests.Harness();
        for (var tick = 0; tick <= 170; tick++)
        {
            var time = tick / 10.0;
            flight.Feed(Frame(time, time < 2 ? (2 - time) * 5 : Arc(time, 12, 17.1, 4),
                time < 2 ? -5 : time < 14.5 ? 4 : -4));
        }
        Check(flight.Captures.Count == 1 && !flight.Captures[0].Samples.Last().OnGround, "Fixture must end airborne.");
        flight.Restore(flight.Coordinator.CaptureCheckpoint());
        for (var tick = 171; tick <= 325; tick++) flight.Feed(Frame(tick / 10.0, 0, 0));
        flight.Coordinator.Stop();
        var records = flight.Captures.SelectMany(c => AnalyzeDurable(pipeline, c)).ToArray();
        Check(records.Length == 2 && records[1].ContactNumber == 2 && records[0].RecordingEpisodeId == records[1].RecordingEpisodeId,
            "The first frame of the second file must retain its airborne witness and landing identity.");
        Check(flight.Captures[1].Samples.TakeWhile(s => !s.OnGround).Count() > 2 && pipeline.Repository.LoadAll().Count == 2,
            "Lost the fit history or replayed a contact from the previous capture.");
    }

    private static void RecoveryRequiresFlightEvidence()
    {
        var flight = new ReplayRecordingRegressionTests.Harness();
        flight.Coordinator.HandleFlowEvent(SimulatorFlowEvent.BACK_ON_TRACK_DONE);
        flight.Restore(flight.Coordinator.CaptureCheckpoint());
        for (var tick = 0; tick < 4; tick++) flight.Feed(Frame(tick * .02, tick % 2 == 0 ? .1 : 0, -2));
        for (var tick = 4; tick < 100; tick++) flight.Feed(Frame(tick * .02, Math.Max(0, 1 - tick * .02), -1));
        flight.Coordinator.Stop();
        Check(flight.Captures.Count(c => !c.IsDiagnosticOnly) == 1 &&
            flight.Captures.Single(c => !c.IsDiagnosticOnly).RecordedContacts.Single().Number == 1 &&
            flight.Captures.Any(c => c.IsDiagnosticOnly), "Recovery settling was counted or a fresh low approach was lost.");
    }

    private static void RecoveryDoesNotRequireADenseTouchdownFit()
    {
        foreach (var startsGrounded in new[] { true, false })
        {
            var flight = new ReplayRecordingRegressionTests.Harness();
            flight.Coordinator.HandleFlowEvent(SimulatorFlowEvent.BACK_ON_TRACK_START);
            flight.Coordinator.HandleFlowEvent(SimulatorFlowEvent.BACK_ON_TRACK_DONE);
            for (var tick = 0; tick <= 20; tick++)
                flight.Feed(Frame(tick * .1, startsGrounded ? 0 : (22 - tick) * .1, -1));
            flight.Feed(Frame(2.1, .1, -1));
            flight.Feed(Frame(2.2, 0, 0));
            flight.Coordinator.Stop();
            Check(flight.Captures.Count(c => !c.IsDiagnosticOnly) == 1,
                "A sustained flight or established ground roll must end the recovery guard at 10 Hz.");
        }
    }

    private static void DepartureRecontacts()
    {
        var frames = new List<TelemetrySample>();
        for (var tick = 0; tick <= 280; tick++)
        {
            var height = tick < 10 ? (10 - tick) * .1 : tick < 140 ? 0 : (tick - 139) * .1;
            var frame = Frame(tick * .1, height, tick < 10 ? -1 : 1);
            if (tick == 141 || tick == 143) frame.OnGround = true;
            frames.Add(frame);
        }
        var journal = new TelemetryDecisionJournal();
        var results = TouchdownAnalysis.Analyze(frames, new TouchdownAnalysisOptions { DecisionJournal = journal });
        Check(results.Count == 1 && results[0].ContactNumber == 1 &&
            journal.Snapshot().Entries.Any(e => e.Code == "departure_recontacts" && e.Details["excluded"] == 2),
            "Ascending recontacts changed the preceding landing.");
        Check(TouchdownAnalysis.Analyze(frames.Skip(10).ToArray()).Count == 0, "A departure alone produced a landing.");
        Check(TouchdownAnalysis.Analyze(frames.Take(180).ToArray()).Count == 3, "A short airborne tail proved departure.");
        frames[140].VelocityWorldYFps = -1;
        Check(TouchdownAnalysis.Analyze(frames).Count == 3, "An actual descending recontact was excluded.");
    }

    private static void VersionNineRolloutContinues(bool afterCapture)
    {
        // Produced by the v9 writer on 23 synthetic 10 Hz frames (0..2.2 s).
        // The first touchdown was at 2.0 s. No v10 contact identities exist in these bytes.
        using var resource = typeof(RolloutGroupingRegressionTests).Assembly.GetManifestResourceStream(
            "LandingStats.App.RegressionTests.Fixtures.rollout-v9-after-contact.gz")!;
        using var gzip = new GZipStream(resource, CompressionMode.Decompress);
        using var buffer = new MemoryStream();
        gzip.CopyTo(buffer);
        var bytes = buffer.ToArray();
        Check(BitConverter.ToInt32(bytes, 0) == 0x3943454c, "Expected the historical v9 checkpoint.");
        using var pipeline = new ReportPipelineFixture();
        var flight = new ReplayRecordingRegressionTests.Harness { LastSequence = 23 };
        flight.Restore(bytes);
        Check(flight.Coordinator.HasContact, "Lost the in-flight v9 capture with its first contact.");
        var departure = afterCapture ? 23.0 : 3.0;
        for (var tick = 23; tick <= 395; tick++)
        {
            var time = tick / 10.0;
            var height = Arc(time, departure, departure + .4, 5);
            flight.Feed(Frame(time, height, time < departure + .2 ? 5 : -5));
        }
        flight.Coordinator.Stop();
        Check(flight.Captures.Count == (afterCapture ? 2 : 1),
            "The v9 fixture must cover both in-capture and later-capture continuation.");
        var records = flight.Captures.SelectMany(c => AnalyzeDurable(pipeline, c)).ToArray();
        Check(records.Select(r => r.ContactNumber).SequenceEqual(new[] { 1, 2 }) &&
            !string.IsNullOrEmpty(records[0].RecordingEpisodeId) &&
            records[0].RecordingEpisodeId == records[1].RecordingEpisodeId,
            "Restoring a v9 capture must recover the earlier touchdown and continue its landing.");
    }

    // The v8-and-earlier fixtures remove each appended wire-format extension in order.
    internal static byte[] RemoveRolloutTail(byte[] checkpoint)
    {
        Check(BitConverter.ToInt32(checkpoint, 0) == 0x4243454c,
            "Update the legacy fixture conversion for the coordinator checkpoint version.");
        var flight = new ReplayRecordingRegressionTests.Harness();
        flight.Restore(checkpoint);
        var coordinator = flight.Coordinator;
        var rollout = (LandingRolloutContinuity)RecorderTestAccess.Get(coordinator, "_rollout")!;
        var contacts = (List<RecordedLandingContact>)RecorderTestAccess.Get(coordinator, "_recordedContacts")!;
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true))
        {
            writer.Write(rollout.FlightSegment);
            writer.Write(rollout.LastGroundTime);
            writer.Write(((Guid)RecorderTestAccess.Get(coordinator, "_landingId")!).ToByteArray());
            writer.Write((int)RecorderTestAccess.Get(coordinator, "_landingContactNumber")!);
            writer.Write(contacts.Count);
            foreach (var contact in contacts) contact.Write(writer);
            writer.Write((bool)RecorderTestAccess.Get(coordinator, "_awaitingRecoveryFlight")!);
        }
        var prefixLength = checked(checkpoint.Length - (int)stream.Length);
        Check(prefixLength >= sizeof(int) && checkpoint.Skip(prefixLength).SequenceEqual(stream.ToArray()),
            "The rollout fields do not match the end of the current checkpoint.");
        var legacy = checkpoint.Take(prefixLength).ToArray();
        Array.Copy(BitConverter.GetBytes(0x3943454c), legacy, sizeof(int));
        return legacy;
    }

    private static void RolloutAndTouchAndGo(bool recover)
    {
        using var pipeline = new ReportPipelineFixture();
        var flight = new ReplayRecordingRegressionTests.Harness();
        // First touchdown at 2.0 s, ordinary bounce at 2.5 s, then continuous rollout.
        var previousHeight = 10.5;
        for (var tick = 0; tick <= 175; tick++)
        {
            var time = tick / 10.0;
            var height = time < 2 ? (2 - time) * 5 : Arc(time, 2.1, 2.5, 5);
            flight.Feed(Frame(time, height, (height - previousHeight) / .1));
            previousHeight = height;
            if (tick == 174) Check(flight.Captures.Count == 0, "The recording tail ended before 15 seconds.");
        }
        Check(flight.Captures.Count == 1, "The first landing was not delivered after its 15-second recording tail.");
        var records = AnalyzeDurable(pipeline, flight.Captures[0]);
        Check(records.Select(r => r.ContactNumber).SequenceEqual(new[] { 1, 2 }),
            "The ordinary bounce must be available in the first delivered landing.");

        // Two later wheel unloadings, 11.2 s apart on the same rollout. A subsequent
        // touch-and-go stays airborne 13 s and reaches only 78 ft before its new approach.
        for (var tick = 176; tick <= 635; tick++)
        {
            var time = tick / 10.0;
            var height = Arc(time, 23, 23.3, 4) + Arc(time, 34.2, 34.5, 4) + Arc(time, 35, 48, 12);
            flight.Feed(Frame(time, height, (height - previousHeight) / .1));
            previousHeight = height;
            if (recover && (tick == 205 || tick == 232 || tick == 372))
                flight.Restore(flight.Coordinator.CaptureCheckpoint());
        }
        flight.Coordinator.Stop();
        foreach (var capture in flight.Captures.Skip(1)) records.AddRange(AnalyzeDurable(pipeline, capture));

        Check(records.Select(r => r.ContactNumber).SequenceEqual(new[] { 1, 2, 3, 4, 1 }),
            "Rollout contacts must continue their numbering; the returning touch-and-go must start at one.");
        var first = records[0].RecordingEpisodeId;
        Check(!string.IsNullOrEmpty(first) && records.Take(4).All(r => r.RecordingEpisodeId == first) &&
            !string.IsNullOrEmpty(records[4].RecordingEpisodeId) && records[4].RecordingEpisodeId != first,
            "The recovered landing history must separate the new approach and retain every physical bounce.");
        var history = pipeline.Repository.LoadAll();
        Check(history.Count == 5 && history.Select(r => r.Id).Distinct().Count() == 5,
            "Durable processing must save each physical contact exactly once.");
        foreach (var summary in history)
        {
            var expected = summary.RecordingEpisodeId == first ? 4 : 1;
            Check(summary.KnownContactCount == expected && pipeline.Repository.LoadDetail(summary)!.KnownContactCount == expected,
                "Reopened history and detail must agree on the final number of contacts.");
        }
    }

    private static void NewSourceOrFlightStartsANewLanding(bool sourceInterrupted)
    {
        using var pipeline = new ReportPipelineFixture();
        var flight = new ReplayRecordingRegressionTests.Harness();
        for (var tick = 0; tick <= 170; tick++)
        {
            var time = tick / 10.0;
            flight.Feed(Frame(time, Math.Max(0, (2 - time) * 5), -5));
        }
        Check(flight.Captures.Count == 1, "Missing first landing in the source-boundary fixture.");
        if (sourceInterrupted)
        {
            flight.Coordinator.SourceInterrupted("source_stalled");
            flight.Coordinator.SetSdkSimRunning(true);
            flight.Coordinator.SetSdkPauseFlags(0);
        }
        else
        {
            flight.Coordinator.HandleFlowEvent(SimulatorFlowEvent.FLT_LOAD);
            flight.Coordinator.HandleFlowEvent(SimulatorFlowEvent.FLT_LOADED);
        }
        // New source starts in the air. Its contact occurs within the bounce interval
        // of the preceding source's last ground frame, at a geographically continuous position.
        for (var tick = 171; tick <= 350; tick++)
        {
            var time = tick / 10.0;
            flight.Feed(Frame(time, Math.Max(0, (19 - time) * 5), -5));
        }
        flight.Coordinator.Stop();
        var records = flight.Captures.SelectMany(c => AnalyzeDurable(pipeline, c)).ToArray();
        Check(records.Length == 2 && records.All(r => r.ContactNumber == 1) &&
            records.Select(r => r.RecordingEpisodeId).Distinct().Count() == 2,
            "A source or flight boundary must clear the old rollout identity.");
    }

    private static List<LandingRecord> AnalyzeDurable(ReportPipelineFixture pipeline, LandingEpisodeEventArgs capture)
    {
        var stamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(capture.Samples.Last().SimulationTimeSeconds);
        var manifest = pipeline.Accept(capture, timestamp: stamp);
        var durable = pipeline.Store.ReadInputs(manifest).Episode;
        var airports = Array.Empty<AirportFacility>();
        var live = ReportPipelineFixture.Complete(pipeline.Processor.ProcessAsync(capture, airports, stamp, persistHistory: false));
        var saved = ReportPipelineFixture.Complete(pipeline.Processor.ProcessAsync(durable, airports, stamp));
        Check(live.Records.Select(r => (r.Id, r.RecordingEpisodeId, r.ContactNumber, r.ContactCount)).SequenceEqual(
            saved.Records.Select(r => (r.Id, r.RecordingEpisodeId, r.ContactNumber, r.ContactCount))),
            "The durable input round trip changed the contact identity, order or count.");
        return saved.Records.ToList();
    }

    private static double Arc(double time, double start, double end, double rate) =>
        Math.Max(0, Math.Min(time - start, end - time)) * rate;

    private static TelemetrySample Frame(double time, double height, double rate) => new TelemetrySample
    {
        SimulationTimeSeconds = time, HostElapsedSeconds = time, SimulationDeltaSeconds = .1,
        MotionSimulation = true, OnGround = height == 0, GroundSpeedKnots = 100, IndicatedAirspeedKnots = 100,
        LatitudeDegrees = 45 + time * 100 * .514444 / 111195, LongitudeDegrees = 10,
        PlaneAltitudeFeet = 603 + height, AboveGroundLevelFeet = 3 + height, GroundAltitudeFeet = 600,
        VelocityWorldYFps = height > 0 ? rate : 0, GForce = height > 0 ? 1 : 1.2
    };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
