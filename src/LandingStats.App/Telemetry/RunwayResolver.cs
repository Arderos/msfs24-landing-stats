using System;
using System.Collections.Generic;
using System.Linq;
using LandingStats.App.Models;
using LandingStats.Core;

namespace LandingStats.App.Telemetry;

internal static class RunwayResolver
{
    private const double MinimumTrackDistanceMeters = 5;

    internal static bool TryApply(LandingRecord record, IReadOnlyList<RunwayFacility> facilities, TelemetryDecisionJournal? journal = null)
    {
        if (record.RunwayGeometry != null || record.IsSummaryOnly)
        {
            journal?.Record(0, "runway", "resolution_skipped", record.IsSummaryOnly ? "Record contains summary only." : "Runway already assigned.");
            return false;
        }
        var runway = Select(record, facilities, journal);
        if (runway == null) return false;
        record.RunwayGeometry = runway;
        record.Runway = NameForDirection(record, runway);
        if (!string.Equals(record.Airport, runway.AirportIdent, StringComparison.OrdinalIgnoreCase))
            record.AirportDistanceNauticalMiles = null;
        record.Airport = runway.AirportIdent;
        journal?.Record(0, "runway", "runway_selected", runway.AirportIdent + " / " + record.Runway,
            new Dictionary<string, double> { ["length_m"] = runway.LengthMeters, ["width_m"] = runway.WidthMeters,
                ["heading_true_deg"] = runway.HeadingTrueDegrees, ["contact_number"] = record.ContactNumber });
        return true;
    }

    // This is a conservative visual association, not a runway-incursion detector.
    public static RunwayFacility? Select(LandingRecord record, IEnumerable<RunwayFacility> runways, TelemetryDecisionJournal? journal = null)
    {
        return Select(record, runways, journal, out _);
    }

    internal static RunwayFacility? Select(LandingRecord record, IEnumerable<RunwayFacility> runways,
        TelemetryDecisionJournal? journal, out bool ambiguous, bool allowTolerance = true)
    {
        ambiguous = false;
        if (!TryTrackHeading(record, out var trackHeading) ||
            !record.TouchdownLatitudeDegrees.HasValue || !record.TouchdownLongitudeDegrees.HasValue)
        {
            journal?.Record(0, "runway", "track_heading_unavailable", "No reliable recorded track heading or touchdown position.");
            return null;
        }
        var latitude = record.TouchdownLatitudeDegrees.Value;
        var longitude = record.TouchdownLongitudeDegrees.Value;
        if (!ValidPosition(latitude, longitude))
        {
            journal?.Record(0, "runway", "touchdown_position_invalid", "Touchdown coordinates are invalid.");
            return null;
        }

        RunwayFacility? match = null;
        foreach (var runway in runways)
        {
            if (runway == null || !runway.HasValidGeometry || runway.IsWater)
            {
                journal?.Record(0, "runway", "candidate_ineligible", "Missing/invalid geometry or water runway.");
                continue;
            }
            var headingDifference = Math.Abs(NormalizeAngle(trackHeading - runway.HeadingTrueDegrees));
            if (Math.Min(headingDifference, 180 - headingDifference) > 20)
            {
                journal?.Record(0, "runway", "candidate_heading_rejected", runway.AirportIdent + " / " + runway.PrimaryName,
                    new Dictionary<string, double> { ["axis_difference_deg"] = Math.Min(headingDifference, 180 - headingDifference) });
                continue;
            }
            if (!WithinBounds(runway, latitude, longitude, journal, allowTolerance)) continue;
            // Parallel or crossing runways can genuinely be ambiguous. Do not pick one by ARP distance.
            if (match != null)
            {
                ambiguous = true;
                journal?.Record(0, "runway", "ambiguous_runways", "Multiple candidates satisfy heading and bounds; no runway is selected.");
                return null;
            }
            match = runway;
        }
        if (match == null) journal?.Record(0, "runway", "no_matching_runway", "No facility candidate satisfies the recorded track and position.");
        return match;
    }

    internal static bool OutsideStrip(LandingRecord record, RunwayFacility runway) =>
        record.TouchdownLatitudeDegrees is double latitude && record.TouchdownLongitudeDegrees is double longitude &&
        ValidPosition(latitude, longitude) && !WithinBounds(runway, latitude, longitude, null);

    private static bool WithinBounds(RunwayFacility runway, double latitude, double longitude, TelemetryDecisionJournal? journal,
        bool allowTolerance = true)
    {
        OffsetMeters(runway.LatitudeDegrees, runway.LongitudeDegrees, latitude, longitude, out var east, out var north);
        var heading = runway.HeadingTrueDegrees * Math.PI / 180;
        var along = east * Math.Sin(heading) + north * Math.Cos(heading);
        var across = east * Math.Cos(heading) - north * Math.Sin(heading);
        var withinBounds = Math.Abs(along) <= runway.LengthMeters / 2 + (allowTolerance ? 30 : 0) &&
            Math.Abs(across) <= runway.WidthMeters / 2 + (allowTolerance ? 10 : 0);
        journal?.Record(0, "runway", withinBounds ? "candidate_within_bounds" : "candidate_position_rejected",
            runway.AirportIdent + " / " + runway.PrimaryName,
            new Dictionary<string, double> { ["along_m"] = along, ["across_m"] = across });
        return withinBounds;
    }

    public static string NameForDirection(LandingRecord record, RunwayFacility runway) =>
        TryTrackHeading(record, out var heading) && Math.Abs(NormalizeAngle(heading - runway.HeadingTrueDegrees)) > 90
            ? runway.SecondaryName : runway.PrimaryName;

    private static bool TryTrackHeading(LandingRecord record, out double heading)
    {
        heading = 0;
        LandingSeriesPoint? first = null, last = null;
        var trimmed = false;
        foreach (var point in record.Series.Where(p => p.TimeSeconds >= -2 && p.TimeSeconds <= .5))
        {
            if (!point.LatitudeDegrees.HasValue || !point.LongitudeDegrees.HasValue ||
                !ValidPosition(point.LatitudeDegrees.Value, point.LongitudeDegrees.Value)) return false;

            if (last != null)
            {
                var interval = point.TimeSeconds - last.TimeSeconds;
                if (interval < 0) return false;
                if (interval > .5)
                {
                    // Ignore a disconnected lead-in only when the new track still
                    // includes touchdown. Never measure across missing motion.
                    if (point.TimeSeconds >= 0) return false;
                    trimmed = true;
                    first = point;
                }
                if (interval == 0)
                {
                    // AIR and GROUND can share an instant. Keep the first position for heading,
                    // unless the two positions imply a resolvable track displacement in zero time.
                    OffsetMeters(last.LatitudeDegrees!.Value, last.LongitudeDegrees!.Value,
                        point.LatitudeDegrees.Value, point.LongitudeDegrees.Value, out var dx, out var dy);
                    if (dx * dx + dy * dy >= MinimumTrackDistanceMeters * MinimumTrackDistanceMeters) return false;
                    continue;
                }
            }
            first ??= point;
            last = point;
        }
        if (first == null || last == null || (trimmed && last.TimeSeconds < 0)) return false;
        var elapsed = last.TimeSeconds - first.TimeSeconds;
        if (elapsed < .2) return false;
        OffsetMeters(first.LatitudeDegrees!.Value, first.LongitudeDegrees!.Value,
            last.LatitudeDegrees!.Value, last.LongitudeDegrees!.Value, out var east, out var north);
        var distance = Math.Sqrt(east * east + north * north);
        if (distance < MinimumTrackDistanceMeters || distance / elapsed > 200) return false;
        heading = (Math.Atan2(east, north) * 180 / Math.PI + 360) % 360;
        return true;
    }

    internal static void OffsetMeters(double latitude, double longitude, double otherLatitude, double otherLongitude,
        out double east, out double north)
    {
        const double radiusMeters = 6371008.8;
        north = (otherLatitude - latitude) * Math.PI / 180 * radiusMeters;
        east = NormalizeAngle(otherLongitude - longitude) * Math.PI / 180 * radiusMeters *
               Math.Cos((latitude + otherLatitude) * Math.PI / 360);
    }

    private static bool ValidPosition(double latitude, double longitude) =>
        RunwayNumber.IsFinite(latitude) && Math.Abs(latitude) <= 90 &&
        RunwayNumber.IsFinite(longitude) && Math.Abs(longitude) <= 180;

    private static double NormalizeAngle(double degrees) => ((degrees + 180) % 360 + 360) % 360 - 180;
}
