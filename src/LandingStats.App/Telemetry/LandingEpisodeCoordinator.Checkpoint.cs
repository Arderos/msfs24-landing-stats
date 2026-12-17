using System;
using System.Collections.Generic;
using System.IO;
using LandingStats.App.Runtime;

namespace LandingStats.App.Telemetry;

internal sealed partial class LandingEpisodeCoordinator
{
    // Checkpoints predating the parent-owned counter still carry sequence values
    // in their retained samples. A rotated journal cursor is not their maximum.
    internal long MaximumRetainedSequence
    {
        get
        {
            var maximum = Math.Max(_lastKinematicFrame?.Sequence ?? 0, _lastActiveSdkFrame?.Sequence ?? 0);
            foreach (var sample in _preRoll) maximum = Math.Max(maximum, sample.Sequence);
            if (_episodeSamples != null) foreach (var sample in _episodeSamples) maximum = Math.Max(maximum, sample.Sequence);
            foreach (var sample in _pendingReplayFrames) maximum = Math.Max(maximum, sample.Sequence);
            return Math.Max(maximum, _rejectedContactBatcher.MaximumRetainedSequence);
        }
    }
    // This is state only. Ports, clocks, observers and outstanding native tasks
    // are attached by the runtime after it has retired the previous owner.
    internal byte[] CaptureCheckpoint()
    {
        using var stream = new MemoryStream(); using var writer = new BinaryWriter(stream);
        writer.Write(0x4243454c); writer.Write(_captureSessionId.ToByteArray()); writer.Write(_stopped);
        writer.Write(_nextEpisodeId); writer.Write(_activeEpisodeId); writer.Write(_activePersistentId.ToByteArray());
        writer.Write(_episodeSamples != null); if (_episodeSamples != null) RuntimeCheckpointCodec.WriteSamples(writer, _episodeSamples);
        RuntimeCheckpointCodec.WriteJournal(writer, _episodeDecisionJournal);
        writer.Write(_episodeCoalescedFrameCount); writer.Write(_episodeNonMotionFrameCount); writer.Write(_rawDebugEnabled);
        writer.Write(_lastSimulationTime); writer.Write(_episodeStartTime); writer.Write(_lastContactTime.HasValue); if (_lastContactTime.HasValue) writer.Write(_lastContactTime.Value);
        writer.Write(_contactContinuity.HasAirborneWitness); writer.Write(_previousOnGround); writer.Write(_armed); writer.Write(_replayActive);
        RuntimeCheckpointCodec.WriteNullableBool(writer, _aircraftOnGround);
        foreach (var value in new[] { _simulator, _aircraftTitle, _aircraftType, _aircraftModel, _episodeSimulator, _episodeAircraftTitle, _episodeAircraftType, _episodeAircraftModel })
            RuntimeCheckpointCodec.WriteText(writer, value);
        writer.Write(_episodeControlSources.Count); foreach (var value in _episodeControlSources) RuntimeCheckpointCodec.WriteText(writer, value);
        RuntimeCheckpointCodec.WriteSample(writer, _lastKinematicFrame); _preRoll.WriteCheckpoint(writer); _rejectedContactBatcher.WriteCheckpoint(writer);
        writer.Write(_sdkStateKnown); RuntimeCheckpointCodec.WriteNullableBool(writer, _sdkSimRunning); writer.Write(_sdkPauseFlags);
        writer.Write((int)_flightBlock); writer.Write((int)_cancelledFlightBlocks); writer.Write(_sdkFlightSeen); writer.Write(_sdkSuspended);
        writer.Write(_pauseFramesObserved); writer.Write(_pauseClockAdvanced); writer.Write(_firstPausedRawTime); writer.Write(_lastPausedRawTime);
        writer.Write(_multiplePausedFrames); writer.Write(_pausedClockOffset); RuntimeCheckpointCodec.WriteSample(writer, _lastActiveSdkFrame);
        writer.Write(_flightSegment); RuntimeCheckpointCodec.WriteJournal(writer, _pendingLifecycleJournal);
        writer.Write(_axisElevatorResetHostSeconds);
        writer.Write(_externalReplayActive); writer.Write(_resumeCaptureBelowGate);
        writer.Write(_lastReplayEvidence != null);
        if (_lastReplayEvidence != null) Core.ReplaySourceEvidenceCodec.Write(writer, _lastReplayEvidence);
        RuntimeCheckpointCodec.WriteSamples(writer, _pendingReplayFrames, PreRollMaximumSamples);
        writer.Write(_pendingReplayCoalesced);
        writer.Write(_replayApproachDiscarded); writer.Write(_requireReplayHandoffHistory);
        _contactContinuity.WriteSourceCheckpoint(writer);
        _contactContinuity.WriteGroundCheckpoint(writer);
        _contactContinuity.WriteCumulativeCheckpoint(writer);
        _contactContinuity.WriteGroundRevisionCheckpoint(writer);
        _contactContinuity.WritePauseCheckpoint(writer);
        writer.Write(_rollout.FlightSegment); writer.Write(_rollout.LastGroundTime);
        writer.Write(_landingId.ToByteArray()); writer.Write(_landingContactNumber);
        writer.Write(_recordedContacts.Count);
        foreach (var contact in _recordedContacts) contact.Write(writer);
        writer.Write(_awaitingRecoveryFlight);
        return stream.ToArray();
    }
    internal static LandingEpisodeCoordinator RestoreCheckpoint(byte[] bytes, IEpisodeFacilityPort facilities, Func<double> hostSeconds,
        Func<IReadOnlyList<string>> controlSources, Func<DateTime>? utcNow = null)
    {
        try { return RestoreCheckpointCore(bytes, facilities, hostSeconds, controlSources, utcNow); }
        catch (Exception error) when (error is EndOfStreamException || error is ArgumentException || error is System.Runtime.Serialization.SerializationException)
        { throw new InvalidDataException("Malformed recording coordinator checkpoint.", error); }
    }
    private static LandingEpisodeCoordinator RestoreCheckpointCore(byte[] bytes, IEpisodeFacilityPort facilities, Func<double> hostSeconds,
        Func<IReadOnlyList<string>> controlSources, Func<DateTime>? utcNow)
    {
        if (bytes == null || bytes.Length > 192 * 1024 * 1024) throw new InvalidDataException("Coordinator checkpoint exceeds its bound.");
        using var stream = new MemoryStream(bytes, false); using var reader = new BinaryReader(stream);
        var version = reader.ReadInt32();
        if (version != 0x3143454c && version != 0x3243454c && version != 0x3343454c && version != 0x3443454c && version != 0x3543454c && version != 0x3643454c && version != 0x3743454c && version != 0x3843454c && version != 0x3943454c && version != 0x4143454c && version != 0x4243454c) throw new InvalidDataException("Unsupported coordinator checkpoint.");
        var capture = new Guid(RuntimeCheckpointCodec.ReadBytes(reader, 16));
        if (capture == Guid.Empty) throw new InvalidDataException("Coordinator checkpoint has no capture session.");
        var value = new LandingEpisodeCoordinator(facilities, hostSeconds, controlSources, utcNow, capture)
        {
            _stopped = RuntimeCheckpointCodec.ReadBoolean(reader), _nextEpisodeId = reader.ReadInt64(), _activeEpisodeId = reader.ReadInt64(),
            _activePersistentId = new Guid(RuntimeCheckpointCodec.ReadBytes(reader, 16))
        };
        if (RuntimeCheckpointCodec.ReadBoolean(reader)) value._episodeSamples = new List<Core.TelemetrySample>(RuntimeCheckpointCodec.ReadSamples(reader));
        value._episodeDecisionJournal = RuntimeCheckpointCodec.ReadJournal(reader);
        value._episodeCoalescedFrameCount = RuntimeCheckpointCodec.ReadCount(reader, int.MaxValue); value._episodeNonMotionFrameCount = RuntimeCheckpointCodec.ReadCount(reader, int.MaxValue);
        value._rawDebugEnabled = RuntimeCheckpointCodec.ReadBoolean(reader); value._lastSimulationTime = reader.ReadDouble(); value._episodeStartTime = reader.ReadDouble();
        value._lastContactTime = RuntimeCheckpointCodec.ReadBoolean(reader) ? reader.ReadDouble() : (double?)null;
        value._contactContinuity.RestoreAirborneWitness(RuntimeCheckpointCodec.ReadBoolean(reader)); value._previousOnGround = RuntimeCheckpointCodec.ReadBoolean(reader);
        value._armed = RuntimeCheckpointCodec.ReadBoolean(reader); value._replayActive = RuntimeCheckpointCodec.ReadBoolean(reader);
        value._aircraftOnGround = RuntimeCheckpointCodec.ReadNullableBool(reader);
        value._simulator = RuntimeCheckpointCodec.ReadText(reader); value._aircraftTitle = RuntimeCheckpointCodec.ReadText(reader);
        value._aircraftType = RuntimeCheckpointCodec.ReadText(reader); value._aircraftModel = RuntimeCheckpointCodec.ReadText(reader);
        value._sourcePolicy = new Core.AircraftSourcePolicy(value._aircraftTitle, value._aircraftType, value._aircraftModel);
        value._episodeSimulator = RuntimeCheckpointCodec.ReadText(reader); value._episodeAircraftTitle = RuntimeCheckpointCodec.ReadText(reader);
        value._episodeAircraftType = RuntimeCheckpointCodec.ReadText(reader); value._episodeAircraftModel = RuntimeCheckpointCodec.ReadText(reader);
        var sources = new string[RuntimeCheckpointCodec.ReadCount(reader, 64)]; for (var i = 0; i < sources.Length; i++) sources[i] = RuntimeCheckpointCodec.ReadText(reader);
        value._episodeControlSources = sources;
        value._lastKinematicFrame = RuntimeCheckpointCodec.ReadSample(reader); value._preRoll.RestoreCheckpoint(reader); value._rejectedContactBatcher.RestoreCheckpoint(reader);
        foreach (var frame in value._preRoll) frame.SourceEvidence = value._sourcePolicy.Apply(frame.SourceEvidence);
        if (value._episodeSamples != null)
        {
            var policy = new Core.AircraftSourcePolicy(value._episodeAircraftTitle, value._episodeAircraftType, value._episodeAircraftModel);
            foreach (var frame in value._episodeSamples) frame.SourceEvidence = policy.Apply(frame.SourceEvidence);
        }
        value._sdkStateKnown = RuntimeCheckpointCodec.ReadBoolean(reader); value._sdkSimRunning = RuntimeCheckpointCodec.ReadNullableBool(reader); value._sdkPauseFlags = reader.ReadInt32();
        value._flightBlock = (FlightBlock)RuntimeCheckpointCodec.ReadCount(reader, 127); value._cancelledFlightBlocks = (FlightBlock)RuntimeCheckpointCodec.ReadCount(reader, 127);
        value._sdkFlightSeen = RuntimeCheckpointCodec.ReadBoolean(reader); value._sdkSuspended = RuntimeCheckpointCodec.ReadBoolean(reader);
        value._pauseFramesObserved = RuntimeCheckpointCodec.ReadBoolean(reader); value._pauseClockAdvanced = RuntimeCheckpointCodec.ReadBoolean(reader);
        value._firstPausedRawTime = reader.ReadDouble(); value._lastPausedRawTime = reader.ReadDouble(); value._multiplePausedFrames = RuntimeCheckpointCodec.ReadBoolean(reader);
        value._pausedClockOffset = reader.ReadDouble(); value._lastActiveSdkFrame = RuntimeCheckpointCodec.ReadSample(reader); value._flightSegment = reader.ReadInt64();
        value._pendingLifecycleJournal = RuntimeCheckpointCodec.ReadJournal(reader) ?? throw new InvalidDataException("Missing lifecycle journal.");
        if (version >= 0x3243454c) value._axisElevatorResetHostSeconds = reader.ReadDouble();
        if (version >= 0x3343454c)
        {
            value._externalReplayActive = RuntimeCheckpointCodec.ReadBoolean(reader);
            value._resumeCaptureBelowGate = RuntimeCheckpointCodec.ReadBoolean(reader);
            if (RuntimeCheckpointCodec.ReadBoolean(reader))
            {
                value._lastReplayEvidence = value._sourcePolicy.Apply(Core.ReplaySourceEvidenceCodec.Read(reader));
                value._replaySourceAssessor.ObserveForRecording(value._lastReplayEvidence);
            }
            value._pendingReplayFrames.AddRange(RuntimeCheckpointCodec.ReadSamples(reader, PreRollMaximumSamples));
            value._pendingReplayCoalesced = RuntimeCheckpointCodec.ReadCount(reader, int.MaxValue);
            if (value._replayActive != (value._externalReplayActive || (value._flightBlock & FlightBlock.Replay) != 0) ||
                (value._replayActive && value._pendingReplayFrames.Count != 0))
                throw new InvalidDataException("Invalid replay capture checkpoint state.");
        }
        if (version >= 0x3443454c)
        {
            value._replayApproachDiscarded = RuntimeCheckpointCodec.ReadBoolean(reader);
            value._requireReplayHandoffHistory = RuntimeCheckpointCodec.ReadBoolean(reader);
        }
        if (version >= 0x3543454c) value._contactContinuity.RestoreSourceCheckpoint(reader, value._sourcePolicy);
        if (version >= 0x3643454c) value._contactContinuity.RestoreGroundCheckpoint(reader);
        if (version >= 0x3743454c) value._contactContinuity.RestoreCumulativeCheckpoint(reader);
        if (version >= 0x3843454c) value._contactContinuity.RestoreGroundRevisionCheckpoint(reader, value._sourcePolicy);
        if (version >= 0x3943454c) value._contactContinuity.RestorePauseCheckpoint(reader);
        if (version >= 0x4143454c)
        {
            value._rollout.Restore(reader.ReadInt64(), reader.ReadDouble());
            value._landingId = new Guid(RuntimeCheckpointCodec.ReadBytes(reader, 16));
            value._landingContactNumber = RuntimeCheckpointCodec.ReadCount(reader, int.MaxValue);
            if ((value._landingId == Guid.Empty) != (value._landingContactNumber == 0))
                throw new InvalidDataException("Invalid landing group checkpoint.");
            var count = RuntimeCheckpointCodec.ReadCount(reader, value._episodeSamples?.Count ?? 0);
            for (var i = 0; i < count; i++) value._recordedContacts.Add(RecordedLandingContact.Read(reader));
        }
        if (version >= 0x4243454c) value._awaitingRecoveryFlight = RuntimeCheckpointCodec.ReadBoolean(reader);
        if (double.IsInfinity(value._axisElevatorResetHostSeconds) || value._axisElevatorResetHostSeconds < 0)
            throw new InvalidDataException("Invalid simulator control reset boundary.");
        if (stream.Position != stream.Length || value._nextEpisodeId < 0 || value._activeEpisodeId < 0 || value._activeEpisodeId > value._nextEpisodeId || value._flightSegment < 0 ||
            (value._activeEpisodeId == 0) != (value._episodeSamples == null) || (value._activeEpisodeId == 0) != (value._activePersistentId == Guid.Empty) ||
            (value._activeEpisodeId == 0) != (value._episodeDecisionJournal == null) || (value._lastContactTime.HasValue && value._episodeSamples == null))
            throw new InvalidDataException("Invalid coordinator checkpoint state.");
        if (version < 0x4143454c && value._episodeSamples != null && value._lastContactTime.HasValue)
            value.RestoreActiveRollout();
        if (facilities.EpisodeId == value._activeEpisodeId && value._activeEpisodeId != 0)
            facilities.SetDecisionContext(value._episodeDecisionJournal, facilities.DecisionTime);
        return value;
    }

    // Older checkpoints contain the active capture but no inter-capture landing
    // identity. Rebuild only from retained physics, without firing recorder events.
    private void RestoreActiveRollout()
    {
        var continuity = new Core.TelemetryContactContinuity();
        foreach (var sample in Core.TelemetryDeduplicator.Deduplicate(Core.TelemetryAnalysisFrames.Prepare(_episodeSamples!)))
        {
            var accepted = continuity.Observe(sample);
            var continuesRollout = _rollout.Observe(sample, accepted, continuity.RolloutInterrupted);
            if (accepted) RecordContactMembership(sample, continuesRollout);
        }
    }
}
