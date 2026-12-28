using System;
using System.Collections.Generic;
using System.Linq;

namespace LandingStats.Core;

public static partial class TouchdownAnalysis
{
    private const double GWindowAfterSeconds = 2.0;
    private const double LatchUpdateWindowSeconds = 2.0;
    private const double InertialFitWindowSeconds = 0.2;
    private const double MinimumAirborneFitSeconds = 0.15;
    private const double FitTimeToleranceSeconds = 1e-9;
    private const double GroundFitWindowSeconds = 0.2;

    public static IReadOnlyList<TouchdownResult> Analyze(IReadOnlyList<TelemetrySample> samples) =>
        Analyze(samples, null);

    public static IReadOnlyList<TouchdownResult> Analyze(
        IReadOnlyList<TelemetrySample> samples,
        TouchdownAnalysisOptions? options) => Analyze(samples, options, new TelemetryContactContinuity());

    /// <summary>Analyze one physical segment while retaining source-control evidence from preceding segments.</summary>
    public static IReadOnlyList<TouchdownResult> Analyze(
        IReadOnlyList<TelemetrySample> samples,
        TouchdownAnalysisOptions? options,
        TelemetryContactContinuity continuity)
    {
        if (continuity == null) throw new ArgumentNullException(nameof(continuity));
        // Geometry and airborne witnesses are segment-local. A known source
        // interruption remains unresolved until released physics proves recovery.
        continuity.Reset();
        if (options != null && !Enum.IsDefined(typeof(TelemetryDatumCalibrationVersion), options.DatumCalibrationVersion))
            throw new ArgumentOutOfRangeException(nameof(options), "Unsupported datum calibration revision.");
        // Contact barriers and measurements must consume the same final numeric
        // observation at each instant as recording and episode processing.
        samples = TelemetryDeduplicator.Deduplicate(TelemetryAnalysisFrames.Prepare(samples, options?.DecisionJournal));
        var starts = TelemetryKinematicDiscontinuity.FindSegmentStarts(samples);
        if (starts.Count == 1) return AnalyzeSegment(samples, options, continuity);

        // A raw-debug archive may span several flights and even reset clocks.
        // Calibrate each independently, not merely its contact transitions.
        starts.Add(samples.Count);
        var combined = new List<TouchdownResult>();
        var episodeOffset = 0;
        for (var segment = 0; segment + 1 < starts.Count; segment++)
        {
            var part = new AnalysisFrameList(starts[segment + 1] - starts[segment]) { Prepared = true };
            for (var index = starts[segment]; index < starts[segment + 1]; index++) part.Add(samples[index]);
            options?.DecisionJournal?.Record(TimeOf(part[0]), "analysis", "flight_segment_isolated",
                "Analyze and calibrate this physical segment without borrowing telemetry across SDK flight changes, unexplained physics stops or clock/position replacements.",
                new Dictionary<string, double>
                {
                    ["flight_segment"] = part[0].FlightSegment,
                    ["episode_number_offset"] = episodeOffset,
                    ["sample_count"] = part.Count,
                });
            if (segment > 0)
            {
                foreach (var entry in part)
                {
                    if (!entry.MotionSimulation || entry.SimulatorState == TelemetrySimulatorState.Inactive) continue;
                    if (entry.OnGround)
                        options?.DecisionJournal?.Record(TimeOf(entry), "contact", "physics_discontinuity_rejected",
                            "The replacement physical segment starts on the ground without an airborne witness; do not create a contact from the preceding segment.",
                            new Dictionary<string, double> { ["sample_index"] = starts[segment] });
                    break;
                }
            }
            continuity.Reset();
            var results = AnalyzeSegment(part, options, continuity);
            var maximumEpisode = episodeOffset;
            foreach (var result in results)
            {
                result.EpisodeNumber += episodeOffset;
                maximumEpisode = Math.Max(maximumEpisode, result.EpisodeNumber);
                combined.Add(result);
            }
            episodeOffset = maximumEpisode;
        }
        return combined;
    }

    private static IReadOnlyList<TouchdownResult> AnalyzeSegment(
        IReadOnlyList<TelemetrySample> samples,
        TouchdownAnalysisOptions? options,
        TelemetryContactContinuity continuity)
    {
        var journal = options?.DecisionJournal;
        var groundMeasurementBoundaries = new HashSet<int>();
        var candidates = TelemetryContactDetector.Find(samples, journal, continuity, groundMeasurementBoundaries, options?.RecordedContactNumber);
        samples = PrepareMeasurementFrames(samples, journal, groundMeasurementBoundaries);
        var analysisTime = samples.Count > 0 ? TimeOf(samples[samples.Count - 1]) : 0;

        var longitudinalArmFeet = double.NaN;
        var geometryQuality = double.NaN;
        var armRecoveredFromTelemetry = false;
        var spatialArmRecovered = false;
        var geometrySource = TouchdownGeometrySource.Unavailable;
        TelemetryGearTopology? gearTopology = null;
        IReadOnlyList<TouchdownMainGearContactPoint>? configuredMainPoints = null;
        if (candidates.Count > 0 && options != null &&
            TelemetryGeometryCalibration.TryCreateConfiguredTopology(
                options.MainGearContactPoints,
                options.NoseGearContactPointIndices,
                out var configuredTopology))
        {
            // Most aircraft expose CONTACT POINT compression with the final
            // flight_model.cfg indices. Some complex add-ons, however, publish
            // extra visual-bogie channels whose numbering no longer maps one to
            // one to the readable wheel definitions. Trust configured roles only
            // when they actually explain a sustained touchdown transition; the
            // configured median arm remains useful with telemetry-inferred roles.
            for (var index = 0; index < candidates.Count; index++)
            {
                var candidate = candidates[index];
                if (!TelemetryGeometryCalibration.IsSustainedMainContact(
                        samples,
                        candidate.ContactIndex,
                        candidate.PreviousAirborneIndex,
                        configuredTopology) &&
                    !TelemetryTopologyInference.HasEarlyMainLoad(samples, candidate.ContactIndex, candidate.PreviousAirborneIndex, configuredTopology))
                {
                    continue;
                }

                gearTopology = configuredTopology;
                configuredMainPoints = options.MainGearContactPoints;
                break;
            }

            journal?.Record(analysisTime, "geometry",
                gearTopology != null ? "configured_topology_accepted" : "configured_topology_rejected",
                gearTopology != null
                    ? "Configured main and nose roles explain a sustained main-gear contact."
                    : "Configured contact-point roles do not explain a sustained main-gear contact; trying telemetry inference.");
        }

        if (gearTopology == null && candidates.Count > 0)
        {
            if (TelemetryGeometryCalibration.TryDetectConventionalTopology(samples, out var detectedTopology, out var failure))
            {
                gearTopology = detectedTopology;
                var details = new Dictionary<string, double>
                {
                    ["main_contact_point_count"] = gearTopology.MainContactPointCount,
                    ["clustered_wheel_inference"] = gearTopology.UsesClusteredWheelInference ? 1 : 0,
                    ["spatial_role_inference"] = gearTopology.UsesSpatialInference ? 1 : 0
                };
                for (var index = 0; index < gearTopology.MainContactPointIndices.Length; index++)
                    details["main_contact_point_" + index] = gearTopology.MainContactPointIndices[index];
                for (var index = 0; index < gearTopology.NoseContactPointIndices.Length; index++)
                    details["nose_contact_point_" + index] = gearTopology.NoseContactPointIndices[index];
                journal?.Record(analysisTime, "geometry", "telemetry_topology_accepted",
                    "Recovered conventional gear roles from contact-point telemetry.", details);
            }
            else
            {
                RecordGeometryFailure(journal, analysisTime, failure);
            }
        }

        if (gearTopology != null &&
            options?.LongitudinalMainGearArmFeet is double suppliedArm &&
            IsFinite(suppliedArm))
        {
            longitudinalArmFeet = suppliedArm;
            geometrySource = options.LongitudinalMainGearArmSource;
            if (options.LongitudinalMainGearArmQuality is double suppliedQuality &&
                IsFinite(suppliedQuality))
            {
                geometryQuality = suppliedQuality;
            }
        }
        else if (configuredMainPoints != null && configuredMainPoints.Count > 0)
        {
            // Configured point arms already use the velocity-reference frame.
            // Do not infer a second, contradictory geometry/provenance merely
            // because the caller omitted the optional median fallback arm.
            var configuredArms = configuredMainPoints.Select(point => point.LongitudinalArmFeet).OrderBy(value => value).ToArray();
            var middle = configuredArms.Length / 2;
            longitudinalArmFeet = configuredArms.Length % 2 == 0 ? .5 * (configuredArms[middle - 1] + configuredArms[middle]) : configuredArms[middle];
            geometrySource = options!.LongitudinalMainGearArmSource;
            if (options.LongitudinalMainGearArmQuality is double quality && IsFinite(quality)) geometryQuality = quality;
        }
        else if (gearTopology != null &&
                 (options == null || options.RecoverLongitudinalMainGearArmFromTelemetry))
        {
            if (TelemetryGeometryCalibration.TryCalibrate(samples, out var calibration, out var failure, gearTopology,
                options?.DatumCalibrationVersion ?? TelemetryDatumCalibrationVersion.BankedRotation))
            {
                longitudinalArmFeet = calibration.LongitudinalArmFeet;
                geometryQuality = calibration.Quality;
                armRecoveredFromTelemetry = true;
                spatialArmRecovered = calibration.UsesSpatialArmInference;
                geometrySource = TouchdownGeometrySource.Telemetry;
                if (spatialArmRecovered)
                    journal?.Record(analysisTime, "geometry", "spatial_arm_calibrated",
                        "Recovered a stable main axis from loaded-wheel height, attitude and compression, then corrected the airborne datum offset.",
                        new Dictionary<string, double>
                        {
                            ["loaded_wheel_sample_count"] = calibration.LoadedWheelSampleCount,
                            ["pitch_arm_feet"] = calibration.PitchArmFeet,
                            ["datum_offset_feet"] = calibration.DatumOffsetFeet,
                        });
            }
            else
            {
                RecordGeometryFailure(journal, analysisTime, failure, gearTopology.SpatialEvidence);
            }
        }

        journal?.Record(analysisTime, "geometry", candidates.Count == 0 ? "no_contact_candidates" : IsFinite(longitudinalArmFeet) ? "arm_selected" : "arm_unavailable",
            candidates.Count == 0 ? "No physical contact candidates require a gear geometry decision." : IsFinite(longitudinalArmFeet) ? "Selected longitudinal arm source: " + geometrySource + "." :
                gearTopology == null ? "No supported gear topology; reconstruction has no validated contact geometry." :
                options != null && !options.RecoverLongitudinalMainGearArmFromTelemetry
                    ? "No finite supplied arm and recovery from telemetry is disabled."
                    : "No finite supplied arm and telemetry calibration did not produce a validated arm.",
            new Dictionary<string, double>
            {
                ["longitudinal_arm_feet"] = longitudinalArmFeet,
                ["quality"] = geometryQuality,
                ["source"] = (int)geometrySource
            });

        // Preserve all physical contacts for replay, geometry and measurement
        // boundaries. Only a proven departure tail is excluded from statistics.
        var landingCount = TelemetryContactDetector.LandingContactCount(samples, candidates, journal);
        var results = new List<TouchdownResult>(landingCount);
        TelemetryContactPointReconstruction? pointModel = null;
        for (var index = 0; index < landingCount; index++)
        {
            var candidate = candidates[index];
            var exclusiveEndTime = double.PositiveInfinity;
            if (index + 1 < candidates.Count && candidates[index + 1].EpisodeNumber == candidate.EpisodeNumber)
            {
                exclusiveEndTime = TimeOf(samples[candidates[index + 1].ContactIndex]);
            }

            var result = CreateResult(
                samples,
                candidate.ContactIndex,
                candidate.PreviousAirborneIndex,
                candidate.EpisodeNumber,
                candidate.ContactNumber,
                exclusiveEndTime,
                longitudinalArmFeet,
                geometryQuality,
                armRecoveredFromTelemetry,
                spatialArmRecovered,
                geometrySource,
                gearTopology,
                configuredMainPoints,
                journal);
            // Prefer the observed point at contact time when its geometry and
            // motion pass validation. Retain the longitudinal reconstruction if
            // that evidence is insufficient, and never replace supplied geometry.
            if ((options == null || options.RecoverLongitudinalMainGearArmFromTelemetry) &&
                configuredMainPoints == null &&
                !(options?.LongitudinalMainGearArmFeet is double externalArm && IsFinite(externalArm)))
            {
                pointModel ??= new TelemetryContactPointReconstruction(samples,
                    TimeOf(samples[candidates[0].ContactIndex]));
                var accepted = pointModel.TryEstimate(result.SimulationTimeSeconds, result.EstimatedContactTimeSeconds,
                    out var pointEstimate, out var pointDecision);
                var details = new Dictionary<string, double>
                {
                    ["episode_number"] = result.EpisodeNumber, ["contact_number"] = result.ContactNumber,
                    ["calibration_duration_seconds"] = pointModel.CalibrationDurationSeconds,
                    ["calibration_loaded_rows"] = pointModel.CalibrationRowCounts.Values.Sum()
                };
                if (pointEstimate != null)
                {
                    details["candidate_closure_fpm"] = pointEstimate.Closure;
                    details["candidate_uncertainty_fpm"] = pointEstimate.Uncertainty;
                }
                if (accepted && pointEstimate != null)
                {
                    result.ClosureReconstructionAvailable = true;
                    result.ClosureReconstructionModel = pointEstimate.KinematicMotion ? TelemetryContactPointReconstruction.KinematicModelName :
                        pointEstimate.BoundedGeometry ? TelemetryContactPointReconstruction.BoundedModelName : TelemetryContactPointReconstruction.ModelName;
                    result.ReconstructedClosureFpm = pointEstimate.Closure;
                    result.ReconstructedInertialFpm = pointEstimate.Inertial;
                    result.ReconstructedTerrainFpm = pointEstimate.Terrain;
                    result.ReconstructedPitchFpm = double.NaN;
                    result.ReconstructedRotationFpm = pointEstimate.Rotation;
                    result.ClosureReconstructionContactPointIndices = pointEstimate.Points;
                    result.ClosureReconstructionUncertaintyFpm = pointEstimate.Uncertainty;
                    result.ClosureReconstructionLongitudinalArmFeet = pointEstimate.Arm;
                    result.ClosureReconstructionGeometryQuality = pointEstimate.Quality;
                    result.ClosureReconstructionFitPointCount = pointEstimate.FitPointCount;
                    result.ClosureReconstructionGeometrySource = TouchdownGeometrySource.Telemetry;
                    result.ClosureReconstructionArmRecoveredFromTelemetry = true;
                    result.ClosureReconstructionResidualFpm = result.LatchUpdateDetected
                        ? result.LatchedNormalFpm - pointEstimate.Closure : double.NaN;
                    details["closure_fpm"] = pointEstimate.Closure;
                    details["uncertainty_fpm"] = pointEstimate.Uncertainty;
                    details["geometry_sensitivity_fpm"] = pointEstimate.GeometryUncertainty;
                    details["precontact_sensitivity_fpm"] = pointEstimate.TemporalUncertainty;
                    details["altitude_velocity_disagreement_fpm"] = pointEstimate.AltitudeDisagreement;
                    for (var p = 0; p < pointEstimate.Points.Length; p++) details["contact_point_" + p] = pointEstimate.Points[p];
                }
                journal?.Record(result.SimulationTimeSeconds, "reconstruction", pointDecision,
                    accepted ? "Recovered surface-relative vertical closure at the observed contact points; the reporting band includes geometry, pre-contact fit and contact-time sensitivity."
                        : "The contact-point model does not have sufficient stable evidence; calibration boundary: " + pointModel.CalibrationStopReason + ".", details);
                if (!accepted && result.ClosureReconstructionAvailable)
                    journal?.Record(result.SimulationTimeSeconds, "reconstruction", "longitudinal_fallback_selected",
                        "The observed-point model was unavailable; retained the validated longitudinal reconstruction at contact time minus 75 ms.",
                        new Dictionary<string, double>
                        {
                            ["episode_number"] = result.EpisodeNumber, ["contact_number"] = result.ContactNumber,
                            ["closure_fpm"] = result.ReconstructedClosureFpm,
                            ["uncertainty_fpm"] = result.ClosureReconstructionUncertaintyFpm
                        });
            }
            results.Add(result);
        }

        return results;
    }

    private static IReadOnlyList<TelemetrySample> PrepareMeasurementFrames(IReadOnlyList<TelemetrySample> samples,
        TelemetryDecisionJournal? journal, ISet<int> groundMeasurementBoundaries)
    {
        // Contact eligibility consumes the original source timeline first. Only
        // measurement windows receive these same-index barriers: feeding them
        // back through segment/contact detection would erase the source-release
        // state that prevents a frozen ground transition becoming a landing.
        AnalysisFrameList? measurements = null;
        var previousBlocked = false;
        for (var index = 0; index < samples.Count; index++)
        {
            var sample = samples[index];
            var groundReplacement = groundMeasurementBoundaries.Contains(index);
            var blocked = groundReplacement || TelemetryContactPhysics.IsBlocked(sample);
            if (blocked && sample.MotionSimulation)
            {
                measurements ??= new AnalysisFrameList(samples) { Prepared = true };
                var boundary = sample.CopyForAnalysis();
                boundary.MotionSimulation = false;
                measurements[index] = boundary;
                if (!previousBlocked)
                    journal?.Record(TimeOf(sample), "analysis", groundReplacement
                            ? "ground_reposition_measurement_boundary" : "source_physics_measurement_boundary",
                        groundReplacement
                            ? "An unsupported ground departure ends measurement support; later settling cannot change the preceding contact's measured impact, compression or latch."
                            : "Observed freeze, slew or SDK replay ends measurement support; raw telemetry and previously accepted contacts remain unchanged.",
                        new Dictionary<string, double> { ["sample_index"] = index });
            }
            previousBlocked = blocked;
        }
        return measurements ?? samples;
    }

    private static void RecordGeometryFailure(
        TelemetryDecisionJournal? journal,
        double time,
        TelemetryGeometryFailure failure,
        TelemetrySpatialGearTopology.Evidence? spatial = null)
    {
        if (journal == null) return;
        var (code, reason) = failure switch
        {
            TelemetryGeometryFailure.InsufficientSamples => ("insufficient_geometry_samples", "Too few usable telemetry samples to recover geometry."),
            TelemetryGeometryFailure.IncompleteSettledGear => ("incomplete_settled_gear", "The recording does not end with all required gear points in sustained contact."),
            TelemetryGeometryFailure.InsufficientDerotation => ("insufficient_derotation_evidence", "No continuous nose-free loading phase shows sufficient positive derotation before sustained nose contact."),
            TelemetryGeometryFailure.InsufficientMainOnlyEvidence => ("insufficient_main_only_evidence", "Sustained main-only observations are too short, too few or cannot identify a pitch/compression fit."),
            TelemetryGeometryFailure.AmbiguousContactRoles => ("ambiguous_contact_roles", "Different loading phases support different nose points; telemetry does not identify unique gear roles."),
            TelemetryGeometryFailure.ConflictingSpatialRoles => ("conflicting_spatial_roles", "Contact timing and loaded-wheel spatial evidence disagree; temporal spatial refits do not yet establish stable replacement roles."),
            TelemetryGeometryFailure.UnstableSpatialArm => ("unstable_spatial_arm", "Spatial roles are stable, but the main-only fit is unavailable or unstable and loaded-wheel refits do not support a stable, physically signed common main axis."),
            TelemetryGeometryFailure.UnstablePitchArm => ("unstable_pitch_arm", "The additional topology hypothesis does not produce an identifiable, stable arm across temporal subsets."),
            TelemetryGeometryFailure.DatumOffsetUnavailable => ("datum_offset_unavailable", "Airborne kinematics do not identify the altitude-datum to velocity-reference offset."),
            TelemetryGeometryFailure.InvalidArm => ("invalid_longitudinal_arm", "The recovered longitudinal arm is non-finite or outside the accepted range."),
            TelemetryGeometryFailure.LowCalibrationQuality => ("insufficient_geometry_quality", "The geometry fit does not meet the identifiability and datum-agreement limits."),
            _ => ("unsupported_gear_topology", "Sustained contact timing does not establish a supported gear topology."),
        };
        journal.Record(time, "geometry", code, reason, spatial == null ? null : new Dictionary<string, double>
        {
            ["arm_refit_deviation_feet"] = spatial.ArmRefitDeviationFeet,
            ["main_axis_difference_feet"] = spatial.MainAxisDifferenceFeet,
            ["nonphysical_main_compression"] = spatial.NonPhysicalMainCompression ? 1 : 0,
        });
    }

    private static TouchdownResult CreateResult(
        IReadOnlyList<TelemetrySample> samples,
        int contactIndex,
        int previousAirborneIndex,
        int episodeNumber,
        int contactNumber,
        double exclusiveEndTime,
        double longitudinalArmFeet,
        double geometryQuality,
        bool armRecoveredFromTelemetry,
        bool spatialArmRecovered,
        TouchdownGeometrySource geometrySource,
        TelemetryGearTopology? gearTopology,
        IReadOnlyList<TouchdownMainGearContactPoint>? configuredMainPoints,
        TelemetryDecisionJournal? journal)
    {
        var contact = samples[contactIndex];
        var lastAirborne = samples[previousAirborneIndex];
        var contactTime = TimeOf(contact);
        var contactArmFeet = SelectContactArm(
            lastAirborne,
            contact,
            configuredMainPoints,
            longitudinalArmFeet);
        var estimatedContactTime = EstimateContactTime(
            samples,
            contactIndex,
            previousAirborneIndex,
            out var contactTimeEstimatedFromCompression,
            out var contactTimeEstimatePointCount,
            out var contactTimeEstimateSpreadSeconds);
        var inertialVerticalFpm = EstimateInertialVerticalFpm(
            samples,
            previousAirborneIndex,
            estimatedContactTime,
            contactTimeEstimatedFromCompression,
            out var inertialVerticalExtrapolated,
            out var inertialFitDurationSeconds,
            out var inertialDecision);
        var latchedVelocity = FindUpdatedLatch(
            samples,
            contactIndex,
            lastAirborne.TouchdownNormalVelocityFps,
            exclusiveEndTime,
            out var latchTime,
            out var latchUpdateDetected);
        var latchedNormalFpm = latchUpdateDetected ? ToNormalDescentFpm(latchedVelocity) : double.NaN;
        var surfaceRelativeDeltaFpm = latchUpdateDetected
            ? latchedNormalFpm - inertialVerticalFpm
            : double.NaN;
        var terrainContributionFpm = EstimateTerrainContributionFpm(samples, previousAirborneIndex);
        var peakG = FindPeakG(samples, contactIndex, GWindowAfterSeconds, exclusiveEndTime, out var peakGTime);
        var reconstruction = new TouchdownClosureEstimate();
        var reconstructed = false;
        string reconstructionDecision;
        if (gearTopology == null)
            reconstructionDecision = "unsupported_gear_topology";
        else if (gearTopology.NoseContactPointIndices.Any(point => TelemetryGeometryCalibration.HasContactEvidence(samples[contactIndex], point)))
            reconstructionDecision = "nose_contact_present";
        else
        {
            var fitEnd = previousAirborneIndex;
            var fitContactTime = estimatedContactTime;
            var sustained = TelemetryGeometryCalibration.IsSustainedMainContact(samples, contactIndex, previousAirborneIndex, gearTopology);
            if (!sustained && TelemetryTopologyInference.HasEarlyMainLoad(samples, contactIndex, previousAirborneIndex, gearTopology))
            {
                // Wheel load constrains closure only. The recorded transition
                // still owns the inertial estimate, latch and impact windows.
                sustained = true;
                fitEnd--;
                fitContactTime = EstimateContactTime(samples, previousAirborneIndex, fitEnd, out _, out _, out _);
                contactArmFeet = SelectContactArm(samples[fitEnd], lastAirborne, configuredMainPoints, longitudinalArmFeet);
                journal?.Record(contactTime, "reconstruction", "early_main_load",
                    "Sustained wheel load precedes the global ground flag. End the fit at the last unloaded frame.",
                    new Dictionary<string, double> { ["fit_end_seconds"] = TimeOf(samples[fitEnd]), ["load_time_seconds"] = fitContactTime });
            }
            if (!sustained) reconstructionDecision = "main_contact_not_sustained";
            else if (!IsFinite(contactArmFeet)) reconstructionDecision = "longitudinal_arm_unavailable";
            else reconstructed = TouchdownClosureReconstruction.TryEstimate(
                samples, fitEnd, fitContactTime, contactArmFeet, out reconstruction, out reconstructionDecision);
        }

        var impact = TouchdownImpactAnalysis.Analyze(samples, contactIndex);
        if (journal != null)
        {
            Record("contact_time", contactTimeEstimatedFromCompression ? "compression_interpolation" : "last_airborne_sample",
                contactTimeEstimatedFromCompression
                    ? "Estimated contact time from the median of bounded compression-onset estimates."
                    : "No usable compression-onset estimate; using the last airborne sample time.",
                new Dictionary<string, double>
                {
                    ["estimated_time_seconds"] = estimatedContactTime,
                    ["offset_seconds"] = estimatedContactTime - contactTime,
                    ["point_count"] = contactTimeEstimatePointCount,
                    ["spread_seconds"] = contactTimeEstimateSpreadSeconds
                });
            Record("inertial_velocity", inertialDecision,
                inertialVerticalExtrapolated ? "Extrapolated the pre-contact velocity fit to the estimated contact time."
                    : "Using the last airborne world-vertical velocity; contact detection itself is unchanged.",
                new Dictionary<string, double> { ["vertical_fpm"] = inertialVerticalFpm, ["fit_duration_seconds"] = inertialFitDurationSeconds });
            Record("touchdown_latch", latchUpdateDetected ? "fresh_update" : "no_fresh_update",
                latchUpdateDetected ? "Found a changed simulator touchdown latch before the next contact boundary."
                    : "No fresh touchdown latch in this contact's ownership window; the earlier value is not reused.",
                new Dictionary<string, double> { ["normal_fpm"] = latchedNormalFpm, ["update_offset_seconds"] = latchTime - contactTime });
            Record("reconstruction", reconstructionDecision,
                reconstructed ? "Accepted the pre-contact quadratic closure reconstruction."
                    : "Closure reconstruction is unavailable for the stated reason; no reconstructed value is substituted.",
                new Dictionary<string, double>
                {
                    ["longitudinal_arm_feet"] = contactArmFeet,
                    ["fit_point_count"] = reconstructed ? reconstruction.FitPointCount : 0,
                    ["precontact_refit_count"] = reconstructed ? reconstruction.RefitCount : double.NaN,
                    ["precontact_sensitivity_fpm"] = reconstruction.PrecontactSensitivityFpm ?? double.NaN,
                    ["closure_fpm"] = reconstructed ? reconstruction.ClosureFpm : double.NaN
                });
            Record("impact_window", impact.Status.ToString(),
                "Adaptive initial-contact response: " + impact.Status + "; classification: " + impact.Category + ".",
                new Dictionary<string, double>
                {
                    ["peak_g"] = impact.PeakG, ["peak_offset_seconds"] = impact.PeakOffsetSeconds,
                    ["end_offset_seconds"] = impact.EndOffsetSeconds, ["complete"] = impact.IsComplete ? 1 : 0
                });
        }

        var result = new TouchdownResult
        {
            Impact = impact,
            ClosureReconstructionModel = TouchdownClosureReconstruction.ModelName,
            EpisodeNumber = episodeNumber,
            ContactNumber = contactNumber,
            Sequence = contact.Sequence,
            SimulationTimeSeconds = TimeOf(contact),
            EstimatedContactTimeSeconds = estimatedContactTime,
            EstimatedContactOffsetSeconds = estimatedContactTime - contactTime,
            ContactTimeEstimatedFromCompression = contactTimeEstimatedFromCompression,
            ContactTimeEstimatePointCount = contactTimeEstimatePointCount,
            ContactTimeEstimateSpreadSeconds = contactTimeEstimateSpreadSeconds,
            InertialVerticalFpm = inertialVerticalFpm,
            InertialVerticalExtrapolated = inertialVerticalExtrapolated,
            InertialFitDurationSeconds = inertialFitDurationSeconds,
            LatchUpdateDetected = latchUpdateDetected,
            LatchedNormalFpm = latchedNormalFpm,
            LatchedUpdateOffsetSeconds = latchUpdateDetected ? latchTime - contactTime : double.NaN,
            SurfaceRelativeDeltaFpm = surfaceRelativeDeltaFpm,
            TerrainContributionFpm = terrainContributionFpm,
            UnresolvedSurfaceDeltaFpm = double.IsNaN(terrainContributionFpm)
                ? double.NaN
                : surfaceRelativeDeltaFpm - terrainContributionFpm,
            ClosureReconstructionAvailable = reconstructed,
            ReconstructedClosureFpm = reconstructed ? reconstruction.ClosureFpm : double.NaN,
            ReconstructedInertialFpm = reconstructed ? reconstruction.InertialFpm : double.NaN,
            ReconstructedTerrainFpm = reconstructed ? reconstruction.TerrainFpm : double.NaN,
            ReconstructedPitchFpm = reconstructed ? reconstruction.PitchFpm : double.NaN,
            ClosureReconstructionResidualFpm = reconstructed && latchUpdateDetected
                ? latchedNormalFpm - reconstruction.ClosureFpm
                : double.NaN,
            LastAirToFirstGroundSeconds = contactTime - TimeOf(lastAirborne),
            FirstGroundToNextFrameSeconds = FindNextFrameDuration(samples, contactIndex),
            LastAirborneIndicatedFpm = ToDescentFpm(lastAirborne.VerticalSpeedFps),
            FirstGroundIndicatedFpm = ToDescentFpm(contact.VerticalSpeedFps),
            LastAirborneWorldFpm = ToDescentFpm(lastAirborne.VelocityWorldYFps),
            FirstGroundWorldFpm = ToDescentFpm(contact.VelocityWorldYFps),
            AglAverage100MsFpm = CalculateAglRate(samples, previousAirborneIndex, contactTime, 0.1),
            AglAverage150MsFpm = CalculateAglRate(samples, previousAirborneIndex, contactTime, 0.15),
            GAtFirstGroundSample = contact.GForce,
            PeakG = peakG,
            PeakGOffsetSeconds = peakGTime - contactTime,
            PeakG50Milliseconds = FindPeakG(samples, contactIndex, 0.05, exclusiveEndTime, out _),
            PeakG100Milliseconds = FindPeakG(samples, contactIndex, 0.1, exclusiveEndTime, out _),
            PeakG150Milliseconds = FindPeakG(samples, contactIndex, 0.15, exclusiveEndTime, out _),
            PeakG250Milliseconds = FindPeakG(samples, contactIndex, 0.25, exclusiveEndTime, out _),
            PeakG500Milliseconds = FindPeakG(samples, contactIndex, 0.5, exclusiveEndTime, out _),
            PitchDegrees = contact.PitchDegrees,
            BankDegrees = contact.BankDegrees,
            IndicatedAirspeedKnots = contact.IndicatedAirspeedKnots,
            GroundSpeedKnots = contact.GroundSpeedKnots,
        };

        ClosureReconstructionProvenance.Apply(result, reconstructed, reconstruction, contactArmFeet, geometryQuality,
            armRecoveredFromTelemetry, spatialArmRecovered, geometrySource, gearTopology, contactTimeEstimatedFromCompression,
            contactNumber, exclusiveEndTime);
        return result;

        void Record(string component, string code, string reason, Dictionary<string, double> details)
        {
            if (journal == null) return;
            details["episode_number"] = episodeNumber;
            details["contact_number"] = contactNumber;
            journal.Record(contactTime, component, code, reason, details);
        }
    }

    private static double EstimateContactTime(
        IReadOnlyList<TelemetrySample> samples,
        int contactIndex,
        int previousAirborneIndex,
        out bool estimatedFromCompression,
        out int estimatePointCount,
        out double estimateSpreadSeconds)
    {
        var firstGround = samples[contactIndex];
        var firstGroundTime = TimeOf(firstGround);
        var lastAirborneTime = TimeOf(samples[previousAirborneIndex]);
        var estimates = new List<double>();

        for (var point = 0; point < TelemetrySample.CapturedContactPointCount; point++)
        {
            if (!firstGround.ContactPointOnGround[point] || firstGround.ContactPointCompression[point] <= 0)
            {
                continue;
            }

            for (var index = contactIndex + 1; index < samples.Count; index++)
            {
                var next = samples[index];
                if (!next.MotionSimulation) break;
                var nextTime = TimeOf(next);
                var duration = nextTime - firstGroundTime;
                if (duration <= 0)
                {
                    continue;
                }

                if (duration > 0.1 || !next.ContactPointOnGround[point])
                {
                    break;
                }

                var compressionRate =
                    (next.ContactPointCompression[point] - firstGround.ContactPointCompression[point]) / duration;
                if (compressionRate > 0.000001)
                {
                    var estimate = firstGroundTime - firstGround.ContactPointCompression[point] / compressionRate;
                    if (estimate >= lastAirborneTime && estimate <= firstGroundTime)
                    {
                        estimates.Add(estimate);
                    }
                }

                break;
            }
        }

        if (estimates.Count == 0)
        {
            estimatedFromCompression = false;
            estimatePointCount = 0;
            estimateSpreadSeconds = double.NaN;
            return lastAirborneTime;
        }

        estimates.Sort();
        estimatedFromCompression = true;
        estimatePointCount = estimates.Count;
        estimateSpreadSeconds = estimates[estimates.Count - 1] - estimates[0];
        var middle = estimates.Count / 2;
        return estimates.Count % 2 == 0
            ? (estimates[middle - 1] + estimates[middle]) / 2.0
            : estimates[middle];
    }

    /// <summary>Recovery ends after one continuous active interval on the ground or in flight.
    /// A valid interval anywhere after the state replacement suffices, even at low frame rates.</summary>
    public static bool HasSettledAfterRecovery(IReadOnlyList<TelemetrySample> samples)
    {
        var start = double.NaN;
        var previous = double.NaN;
        var grounded = false;
        long segment = 0;
        foreach (var sample in samples)
        {
            var time = TimeOf(sample);
            if (!sample.MotionSimulation || !IsFinite(time) || TelemetryContactPhysics.IsBlocked(sample))
            {
                start = double.NaN;
                continue;
            }
            if (!IsFinite(start) || sample.OnGround != grounded || sample.FlightSegment != segment ||
                time < previous || time - previous > AnalysisNumericPolicy.MaximumMotionGapSeconds)
            {
                start = time;
                grounded = sample.OnGround;
                segment = sample.FlightSegment;
            }
            if (time - start >= AnalysisNumericPolicy.HandoffHistorySeconds - FitTimeToleranceSeconds) return true;
            previous = time;
        }
        return false;
    }

    /// <summary>Checks the first live contact after replay handoff, using prepared active-time frames.</summary>
    public static bool HasPreContactHistory(IReadOnlyList<TelemetrySample> samples, int contactIndex)
    {
        if (contactIndex < 1 || contactIndex >= samples.Count) return false;
        var contact = samples[contactIndex];
        var contactTime = TimeOf(contact);
        var nextTime = contactTime;
        var firstTime = double.NaN;
        var fitFirst = double.NaN;
        var fitLast = double.NaN;
        var count = 0;
        for (var i = contactIndex - 1; i >= 0; i--)
        {
            var sample = samples[i];
            var time = TimeOf(sample);
            if (!sample.MotionSimulation || sample.OnGround || sample.FlightSegment != contact.FlightSegment ||
                !IsFinite(time) || time >= nextTime || nextTime - time > AnalysisNumericPolicy.MaximumMotionGapSeconds ||
                !IsFinite(sample.VelocityWorldYFps) || !IsFinite(sample.PlaneAltitudeFeet) ||
                !IsFinite(sample.GroundAltitudeFeet) || !IsFinite(sample.PitchDegrees) || !IsFinite(sample.BankDegrees)) break;
            firstTime = time; nextTime = time;
            if (time <= contactTime - .075 && time >= contactTime - AnalysisNumericPolicy.HandoffHistorySeconds - FitTimeToleranceSeconds)
            {
                if (count == 0) fitLast = time;
                fitFirst = time; count++;
            }
            if (contactTime - time >= AnalysisNumericPolicy.HandoffHistorySeconds - FitTimeToleranceSeconds) break;
        }
        return IsFinite(firstTime) && contactTime - firstTime >= AnalysisNumericPolicy.HandoffHistorySeconds - FitTimeToleranceSeconds && count >= 5 && fitLast - fitFirst >= MinimumAirborneFitSeconds - 1e-9;
    }

    private static double EstimateInertialVerticalFpm(
        IReadOnlyList<TelemetrySample> samples,
        int lastAirborneIndex,
        double estimatedContactTime,
        bool extrapolateToContact,
        out bool extrapolated,
        out double fitDurationSeconds,
        out string decision)
    {
        var last = samples[lastAirborneIndex];
        extrapolated = false;
        fitDurationSeconds = 0;
        decision = "no_compression_time_estimate";
        if (!extrapolateToContact)
        {
            return ToDescentFpm(last.VelocityWorldYFps);
        }

        var lastTime = TimeOf(last);
        if (!InertialFitSampleAvailable(last) || !IsFinite(estimatedContactTime) || estimatedContactTime < lastTime)
        {
            decision = "precontact_fit_sample_unavailable";
            return ToDescentFpm(last.VelocityWorldYFps);
        }

        // Only observations actually participating in the fit can support it.
        // An older airborne prefix must not turn the same sparse/noisy window
        // into an accepted extrapolation.
        var fitStartTime = lastTime - InertialFitWindowSeconds;
        var fitStartIndex = lastAirborneIndex;
        var nextTime = lastTime;
        for (var index = lastAirborneIndex - 1; index >= 0; index--)
        {
            var sample = samples[index];
            var time = TimeOf(sample);
            if (time < fitStartTime - FitTimeToleranceSeconds || !InertialFitSampleAvailable(sample) ||
                sample.FlightSegment != last.FlightSegment || time >= nextTime)
                break;
            fitStartIndex = index;
            nextTime = time;
        }

        fitDurationSeconds = lastTime - TimeOf(samples[fitStartIndex]);
        if (fitDurationSeconds < MinimumAirborneFitSeconds - FitTimeToleranceSeconds)
        {
            decision = "insufficient_precontact_fit_support";
            return ToDescentFpm(last.VelocityWorldYFps);
        }

        if (!TryLinearFit(
                samples,
                fitStartIndex,
                lastAirborneIndex,
                index => samples[index].VelocityWorldYFps,
                out var interceptAtLast,
                out var slope,
                out fitDurationSeconds))
        {
            decision = "precontact_linear_fit_unavailable";
            return ToDescentFpm(last.VelocityWorldYFps);
        }

        var horizon = estimatedContactTime - lastTime;
        // A locally linear velocity model has no measured support for a
        // projection longer than the interval over which it was observed.
        if (horizon > fitDurationSeconds + FitTimeToleranceSeconds)
        {
            decision = "precontact_fit_horizon_unsupported";
            return ToDescentFpm(last.VelocityWorldYFps);
        }
        if (!InertialPredictionSupported(samples, fitStartIndex, lastAirborneIndex, horizon, interceptAtLast, slope))
        {
            decision = "precontact_fit_prediction_unreliable";
            return ToDescentFpm(last.VelocityWorldYFps);
        }

        var estimatedVelocity = interceptAtLast + slope * horizon;
        if (!IsFinite(estimatedVelocity) || !IsFinite(ToDescentFpm(estimatedVelocity)))
        {
            decision = "precontact_fit_prediction_unavailable";
            return ToDescentFpm(last.VelocityWorldYFps);
        }
        // Admission remains the existing linear-model contract. Selection may
        // replace only an already accepted prediction, using the same window.
        estimatedVelocity = SelectInertialVelocity(samples, fitStartIndex, lastAirborneIndex,
            horizon, estimatedVelocity, out var selectedModel);
        extrapolated = selectedModel != InertialVelocityModel.LastObservation;
        decision = selectedModel == InertialVelocityModel.Quadratic
            ? "precontact_quadratic_fit_extrapolated"
            : selectedModel == InertialVelocityModel.LastObservation
                ? "precontact_adaptive_last_observation"
                : "precontact_linear_fit_extrapolated";
        return ToDescentFpm(estimatedVelocity);
    }

    private static bool InertialFitSampleAvailable(TelemetrySample sample) =>
        sample.MotionSimulation && !sample.OnGround &&
        sample.SimulatorState != TelemetrySimulatorState.Paused && sample.SimulatorState != TelemetrySimulatorState.Inactive &&
        !TelemetryContactPhysics.IsBlocked(sample) &&
        IsFinite(TimeOf(sample)) && IsFinite(sample.VelocityWorldYFps);

    private static bool InertialPredictionSupported(IReadOnlyList<TelemetrySample> samples,
        int first, int last, double horizon, double intercept, double slope)
    {
        var count = last - first + 1;
        var endTime = TimeOf(samples[last]);
        var meanTime = 0.0;
        var meanVelocity = 0.0;
        for (var index = first; index <= last; index++)
        {
            meanTime += (TimeOf(samples[index]) - endTime) / count;
            meanVelocity += samples[index].VelocityWorldYFps / count;
        }

        var timeSpread = 0.0;
        var linearResidual = 0.0;
        var constantResidual = 0.0;
        for (var index = first; index <= last; index++)
        {
            var time = TimeOf(samples[index]) - endTime;
            var velocity = samples[index].VelocityWorldYFps;
            timeSpread += (time - meanTime) * (time - meanTime);
            var residual = velocity - (intercept + slope * time);
            linearResidual += residual * residual;
            residual = velocity - meanVelocity;
            constantResidual += residual * residual;
        }
        if (count < 3 || !IsFinite(timeSpread) || timeSpread <= 0 ||
            !IsFinite(linearResidual) || !IsFinite(constantResidual)) return false;

        // Compare a two-parameter velocity trend with a zero-slope model at
        // the requested prediction time. Residual variance, parameter count
        // and leverage penalize noisy trends and weak time support without
        // an arbitrary FPM/R-squared cutoff. This model selection is not a
        // physical uncertainty bound or a statistical confidence claim.
        var constantLeverage = 1.0 + 1.0 / count;
        var offset = horizon - meanTime;
        var linearError = linearResidual / (count - 2) * (constantLeverage + offset * offset / timeSpread);
        var constantError = constantResidual / (count - 1) * constantLeverage;
        // A single endpoint can reduce in-sample residuals while driving the
        // entire trend. Leave-one-out prediction exposes that dependence:
        // each observed velocity must be predictable without fitting itself.
        var linearValidationError = 0.0;
        for (var index = first; index <= last; index++)
        {
            var time = TimeOf(samples[index]) - endTime;
            var centered = time - meanTime;
            var remainingWeight = 1.0 - 1.0 / count - centered * centered / timeSpread;
            if (remainingWeight <= 0) return false;
            var residual = (samples[index].VelocityWorldYFps - intercept - slope * time) / remainingWeight;
            linearValidationError += residual * residual;
        }
        var constantRemainingWeight = 1.0 - 1.0 / count;
        var constantValidationError = constantResidual / (constantRemainingWeight * constantRemainingWeight);
        // Preserve exact constant/linear controls despite arithmetic roundoff.
        var scale = Math.Max(Math.Abs(meanVelocity), Math.Abs(intercept) + Math.Abs(slope) * InertialFitWindowSeconds);
        var roundingError = 32 * 2.2204460492503131e-16 * scale;
        return IsFinite(linearError) && IsFinite(constantError) &&
            IsFinite(linearValidationError) && IsFinite(constantValidationError) &&
            linearValidationError <= constantValidationError + roundingError * roundingError &&
            linearError <= constantError + roundingError * roundingError;
    }

    private static double EstimateTerrainContributionFpm(
        IReadOnlyList<TelemetrySample> samples,
        int lastAirborneIndex)
    {
        var last = samples[lastAirborneIndex];
        if (Math.Abs(last.PlaneAltitudeFeet) < 0.000001 && Math.Abs(last.GroundAltitudeFeet) < 0.000001)
        {
            return double.NaN;
        }

        var fitStartTime = TimeOf(last) - GroundFitWindowSeconds;
        var fitStartIndex = lastAirborneIndex;
        for (var index = lastAirborneIndex - 1; index >= 0; index--)
        {
            if (!samples[index].MotionSimulation || samples[index].OnGround || TimeOf(samples[index]) < fitStartTime)
            {
                break;
            }

            fitStartIndex = index;
        }

        if (!TryLinearFit(
                samples,
                fitStartIndex,
                lastAirborneIndex,
                index => GroundAltitudeFilters.AtContact(samples, index),
                out _,
                out var slope,
                out _))
        {
            return double.NaN;
        }

        return slope * 60.0;
    }



    private static bool TryLinearFit(
        IReadOnlyList<TelemetrySample> samples,
        int startIndex,
        int endIndex,
        Func<int, double> selectValue,
        out double interceptAtEnd,
        out double slope,
        out double durationSeconds)
    {
        var endTime = TimeOf(samples[endIndex]);
        var count = 0;
        var sumX = 0.0;
        var sumY = 0.0;
        var sumXX = 0.0;
        var sumXY = 0.0;
        var earliestTime = endTime;

        for (var index = startIndex; index <= endIndex; index++)
        {
            var x = TimeOf(samples[index]) - endTime;
            var y = selectValue(index);
            sumX += x;
            sumY += y;
            sumXX += x * x;
            sumXY += x * y;
            earliestTime = Math.Min(earliestTime, TimeOf(samples[index]));
            count++;
        }

        durationSeconds = endTime - earliestTime;
        var denominator = count * sumXX - sumX * sumX;
        if (count < 3 || Math.Abs(denominator) <= 0.000000000001)
        {
            interceptAtEnd = double.NaN;
            slope = double.NaN;
            return false;
        }

        slope = (count * sumXY - sumX * sumY) / denominator;
        interceptAtEnd = (sumY - slope * sumX) / count;
        return true;
    }

    private static double FindNextFrameDuration(IReadOnlyList<TelemetrySample> samples, int contactIndex)
    {
        var contactTime = TimeOf(samples[contactIndex]);
        for (var index = contactIndex + 1; index < samples.Count; index++)
        {
            if (!samples[index].MotionSimulation) break;
            var duration = TimeOf(samples[index]) - contactTime;
            if (duration > 0.000001)
            {
                return duration;
            }
        }

        return double.NaN;
    }

    private static double FindUpdatedLatch(
        IReadOnlyList<TelemetrySample> samples,
        int contactIndex,
        double previousValue,
        double exclusiveEndTime,
        out double latchTime,
        out bool updateDetected)
    {
        var contactTime = TimeOf(samples[contactIndex]);
        updateDetected = false;

        for (var index = contactIndex; index < samples.Count; index++)
        {
            var sample = samples[index];
            var sampleTime = TimeOf(sample);
            if (!sample.MotionSimulation || sampleTime >= exclusiveEndTime || sampleTime - contactTime > LatchUpdateWindowSeconds)
            {
                break;
            }

            if (Math.Abs(sample.TouchdownNormalVelocityFps - previousValue) > 0.000001)
            {
                latchTime = sampleTime;
                updateDetected = true;
                return sample.TouchdownNormalVelocityFps;
            }
        }

        latchTime = double.NaN;
        return double.NaN;
    }

    private static double FindPeakG(
        IReadOnlyList<TelemetrySample> samples,
        int contactIndex,
        double windowAfterSeconds,
        double exclusiveEndTime,
        out double peakGTime)
    {
        var contactTime = TimeOf(samples[contactIndex]);
        var peakG = double.NegativeInfinity;
        peakGTime = contactTime;

        for (var index = contactIndex; index < samples.Count; index++)
        {
            var sample = samples[index];
            var sampleTime = TimeOf(sample);
            if (!sample.MotionSimulation || sampleTime >= exclusiveEndTime || sampleTime - contactTime > windowAfterSeconds)
            {
                break;
            }

            UpdatePeak(sample, ref peakG, ref peakGTime);
        }

        return double.IsNegativeInfinity(peakG) ? samples[contactIndex].GForce : peakG;
    }

    private static double CalculateAglRate(
        IReadOnlyList<TelemetrySample> samples,
        int lastAirborneIndex,
        double contactTime,
        double windowSeconds)
    {
        var targetTime = contactTime - windowSeconds;
        var startIndex = lastAirborneIndex;
        var bestDistance = Math.Abs(TimeOf(samples[startIndex]) - targetTime);

        for (var index = lastAirborneIndex - 1; index >= 0; index--)
        {
            var sample = samples[index];
            if (!sample.MotionSimulation || sample.OnGround || contactTime - TimeOf(sample) > 0.25)
            {
                break;
            }

            var distance = Math.Abs(TimeOf(sample) - targetTime);
            if (distance < bestDistance)
            {
                startIndex = index;
                bestDistance = distance;
            }
        }

        var start = samples[startIndex];
        var end = samples[lastAirborneIndex];
        var duration = TimeOf(end) - TimeOf(start);
        if (duration <= 0.000001)
        {
            return double.NaN;
        }

        return (start.AboveGroundLevelFeet - end.AboveGroundLevelFeet) / duration * 60.0;
    }

    private static void UpdatePeak(TelemetrySample sample, ref double peakG, ref double peakGTime)
    {
        if (sample.GForce > peakG)
        {
            peakG = sample.GForce;
            peakGTime = TimeOf(sample);
        }
    }

    private static double ToDescentFpm(double velocityFeetPerSecond)
    {
        return -60.0 * velocityFeetPerSecond;
    }

    private static double ToNormalDescentFpm(double velocityFeetPerSecond)
    {
        return Math.Abs(60.0 * velocityFeetPerSecond);
    }

    internal static double TimeOf(TelemetrySample sample)
    {
        return TelemetryAnalysisFrames.TimeOf(sample);
    }

    private static double SelectContactArm(
        TelemetrySample previous,
        TelemetrySample contact,
        IReadOnlyList<TouchdownMainGearContactPoint>? configuredMainPoints,
        double fallbackArmFeet)
    {
        if (configuredMainPoints is null || configuredMainPoints.Count == 0)
        {
            return fallbackArmFeet;
        }

        var arms = new List<double>(configuredMainPoints.Count);
        foreach (var point in configuredMainPoints)
        {
            if (point != null &&
                IsFinite(point.LongitudinalArmFeet) &&
                TelemetryGeometryCalibration.HasContactTransition(
                    previous,
                    contact,
                    point.ContactPointIndex))
            {
                arms.Add(point.LongitudinalArmFeet);
            }
        }

        if (arms.Count == 0)
        {
            foreach (var point in configuredMainPoints)
            {
                if (point != null &&
                    IsFinite(point.LongitudinalArmFeet) &&
                    TelemetryGeometryCalibration.HasContactEvidence(contact, point.ContactPointIndex))
                {
                    arms.Add(point.LongitudinalArmFeet);
                }
            }
        }

        if (arms.Count == 0)
        {
            return fallbackArmFeet;
        }

        arms.Sort();
        return arms.Count % 2 == 1
            ? arms[arms.Count / 2]
            : 0.5 * (arms[arms.Count / 2 - 1] + arms[arms.Count / 2]);
    }

    private static bool IsFinite(double value) => AnalysisNumericPolicy.IsFinite(value);
}
