namespace LandingStats.Core;

/// <summary>Tracks whether observed ground movement still belongs to the preceding landing.
/// The existing inter-episode interval applies to time away from observed ground.
/// Ground roll can last longer than the recording tail.</summary>
public sealed class LandingRolloutContinuity
{
    public double LastGroundTime { get; private set; } = double.NaN;
    public long FlightSegment { get; private set; }

    public void Reset() => LastGroundTime = double.NaN;

    public bool Observe(TelemetrySample sample, bool acceptedContact, bool rolloutInterrupted)
    {
        if (rolloutInterrupted) Reset();
        if (sample.SimulatorState == TelemetrySimulatorState.Paused && !TelemetryContactPhysics.IsBlocked(sample))
            return false;
        var time = TelemetryAnalysisFrames.TimeOf(sample);
        if (!sample.MotionSimulation || sample.SimulatorState == TelemetrySimulatorState.Inactive ||
            TelemetryContactPhysics.IsBlocked(sample) || !AnalysisNumericPolicy.IsFinite(time))
        {
            Reset();
            return false;
        }

        var elapsed = time - LastGroundTime;
        var sameRollout = sample.FlightSegment == FlightSegment && elapsed >= -TelemetryDeduplicator.TimeToleranceSeconds &&
            elapsed <= AnalysisNumericPolicy.EpisodeGapSeconds;
        if (!sameRollout) Reset();
        if (sample.OnGround && (acceptedContact || sameRollout))
        {
            FlightSegment = sample.FlightSegment;
            LastGroundTime = time;
        }
        return sameRollout;
    }

    public void Restore(long flightSegment, double lastGroundTime)
    {
        if (flightSegment < 0 || double.IsInfinity(lastGroundTime))
            throw new System.IO.InvalidDataException("Invalid rollout checkpoint.");
        FlightSegment = flightSegment;
        LastGroundTime = lastGroundTime;
    }
}
