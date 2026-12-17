using System;
using System.Collections.Generic;

namespace LandingStats.Core;

internal readonly struct TelemetryContactCandidate
{
    public TelemetryContactCandidate(
        int contactIndex,
        int previousAirborneIndex,
        int episodeNumber,
        int contactNumber)
    {
        ContactIndex = contactIndex;
        PreviousAirborneIndex = previousAirborneIndex;
        EpisodeNumber = episodeNumber;
        ContactNumber = contactNumber;
    }

    public int ContactIndex { get; }
    public int PreviousAirborneIndex { get; }
    public int EpisodeNumber { get; }
    public int ContactNumber { get; }
}

internal static class TelemetryContactDetector
{
    // Look backwards only after the aircraft has left the rollout. A real
    // bounce or touch-and-go includes a descent, or lacks established ground
    // support before the first unload. Incomplete evidence keeps the contacts.
    internal static int LandingContactCount(IReadOnlyList<TelemetrySample> samples,
        IReadOnlyList<TelemetryContactCandidate> contacts, TelemetryDecisionJournal? journal)
    {
        if (contacts.Count == 0 || samples[samples.Count - 1].OnGround) return contacts.Count;
        var end = samples.Count - 1;
        var lastGround = end;
        while (lastGround >= 0 && !samples[lastGround].OnGround) lastGround--;
        if (lastGround < contacts[contacts.Count - 1].ContactIndex ||
            Elapsed(lastGround, end) < AnalysisNumericPolicy.EpisodeGapSeconds ||
            !Rises(lastGround, end)) return contacts.Count;

        // Verify uninterrupted flight after separation, then walk back through
        // the ascending recontacts to the last continuous stretch of support.
        for (var i = end; i > lastGround; i--)
            if (!Continuous(i)) return contacts.Count;
        var supportEnd = lastGround;
        for (var i = lastGround; i > 0; i--)
        {
            if (!Continuous(i)) return contacts.Count;
            if (samples[i].OnGround && samples[i - 1].OnGround)
            {
                if (Elapsed(i - 1, supportEnd) < AnalysisNumericPolicy.EpisodeGapSeconds) continue;
                // Found established support. Verify every frame of the
                // subsequent recontacts, including the intervening air gaps.
                if (supportEnd == lastGround || !Rises(supportEnd, lastGround + 1)) return contacts.Count;
                for (var j = supportEnd + 1; j <= lastGround; j++)
                    if (!AnalysisNumericPolicy.IsFinite(samples[j].VelocityWorldYFps) || samples[j].VelocityWorldYFps <= 0)
                        return contacts.Count;
                var first = contacts.Count;
                while (first > 0 && contacts[first - 1].ContactIndex > supportEnd) first--;
                if (first < contacts.Count)
                    journal?.Record(TouchdownAnalysis.TimeOf(samples[supportEnd]), "contact", "departure_recontacts",
                        "Sustained support followed by ascending recontacts and sustained flight. Retain the raw motion outside landing statistics.",
                        new Dictionary<string, double> { ["excluded"] = contacts.Count - first,
                            ["airborne_seconds"] = Elapsed(lastGround, end) });
                return first;
            }
            supportEnd = i - 1;
        }
        return contacts.Count;

        double Elapsed(int start, int finish) => TouchdownAnalysis.TimeOf(samples[finish]) - TouchdownAnalysis.TimeOf(samples[start]);
        bool Rises(int start, int finish) => samples[finish].PlaneAltitudeFeet > samples[start].PlaneAltitudeFeet &&
            samples[finish].AboveGroundLevelFeet > samples[start].AboveGroundLevelFeet;
        bool Continuous(int i) => samples[i].MotionSimulation && samples[i - 1].MotionSimulation &&
            samples[i].FlightSegment == samples[i - 1].FlightSegment && !TelemetryContactPhysics.IsBlocked(samples[i]) &&
            !TelemetryContactPhysics.IsBlocked(samples[i - 1]) && Elapsed(i - 1, i) > TelemetryDeduplicator.TimeToleranceSeconds &&
            Elapsed(i - 1, i) <= AnalysisNumericPolicy.MaximumMotionGapSeconds;
    }

    public static IReadOnlyList<TelemetryContactCandidate> Find(
        IReadOnlyList<TelemetrySample> samples,
        TelemetryDecisionJournal? journal = null,
        TelemetryContactContinuity? continuity = null,
        ISet<int>? groundMeasurementBoundaries = null,
        Func<TelemetrySample, int?>? recordedContactNumber = null)
    {
        var candidates = new List<TelemetryContactCandidate>();
        continuity ??= new TelemetryContactContinuity();
        var previousOnGround = samples.Count > 0 && samples[0].OnGround;
        var previousAirborneIndex = -1;
        var previousContactTime = double.NegativeInfinity;
        var rollout = new LandingRolloutContinuity();
        var episodeNumber = 0;
        var contactNumber = 0;

        for (var index = 0; index < samples.Count; index++)
        {
            var current = samples[index];
            var isContact = continuity.Observe(current);
            var continuesRollout = rollout.Observe(current, isContact, continuity.RolloutInterrupted);
            if (continuity.GroundMeasurementBlocked) groundMeasurementBoundaries?.Add(index);
            if (!current.MotionSimulation || (!current.OnGround && !continuity.HasAirborneWitness)) previousAirborneIndex = -1;
            else if (!current.OnGround && continuity.HasAirborneWitness)
            {
                previousAirborneIndex = index;
            }

            if (current.OnGround && !previousOnGround && !isContact)
                journal?.Record(TouchdownAnalysis.TimeOf(current), "contact", continuity.RejectionCode,
                    continuity.RejectionReason,
                    new Dictionary<string, double> { ["sample_index"] = index });

            if (isContact && previousAirborneIndex >= 0)
            {
                var contactTime = TouchdownAnalysis.TimeOf(current);
                var recorded = recordedContactNumber?.Invoke(current);
                contactNumber = recorded ?? (continuesRollout ? checked(contactNumber + 1) : 1);
                if (episodeNumber == 0 || contactNumber == 1) episodeNumber++;

                candidates.Add(new TelemetryContactCandidate(
                    index,
                    previousAirborneIndex,
                    episodeNumber,
                    contactNumber));
                journal?.Record(contactTime, "contact", "air_to_ground",
                    "Accepted an airborne-to-ground transition; ground roll and short airborne intervals retain the landing identity.",
                    new Dictionary<string, double>
                    {
                        ["episode_number"] = episodeNumber,
                        ["contact_number"] = contactNumber,
                        ["sample_index"] = index,
                        ["previous_airborne_index"] = previousAirborneIndex,
                        ["seconds_since_previous_contact"] = contactTime - previousContactTime,
                        ["episode_gap_seconds"] = AnalysisNumericPolicy.EpisodeGapSeconds
                    });
                previousContactTime = contactTime;
            }

            previousOnGround = current.OnGround;
        }

        journal?.Record(samples.Count > 0 ? TouchdownAnalysis.TimeOf(samples[samples.Count - 1]) : 0,
            "contact", candidates.Count > 0 ? "detection_complete" : "no_air_to_ground_transition",
            candidates.Count > 0 ? "Finished contact detection." : "No eligible airborne-to-ground transition in this sample sequence.",
            new Dictionary<string, double> { ["sample_count"] = samples.Count, ["contact_count"] = candidates.Count });
        return candidates;
    }
}
