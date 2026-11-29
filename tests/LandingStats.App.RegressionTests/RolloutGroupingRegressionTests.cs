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
        VersionNineRolloutContinues(afterCapture: false);
        VersionNineRolloutContinues(afterCapture: true);
        foreach (var recover in new[] { false, true }) RolloutAndTouchAndGo(recover);
        NewSourceOrFlightStartsANewLanding(sourceInterrupted: true);
        NewSourceOrFlightStartsANewLanding(sourceInterrupted: false);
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
        Check(BitConverter.ToInt32(checkpoint, 0) == 0x4143454c,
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
