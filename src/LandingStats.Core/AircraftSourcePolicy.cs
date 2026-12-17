using System;
using System.Collections.Generic;
using System.Linq;

namespace LandingStats.Core;

/// <summary>Interpret source observations in the context of the aircraft that owns the flight.</summary>
public readonly struct AircraftSourcePolicy
{
    private readonly bool _ownsFullFreeze;

    public AircraftSourcePolicy(string? title, string? type, string? model)
    {
        _ownsFullFreeze = IsToLissA340(title, type, model);
    }

    public static bool IsToLissA340(string? title, string? type, string? model = null)
    {
        bool Contains(string token) =>
            title?.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0 ||
            type?.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0 ||
            model?.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
        return Contains("ToLiss") && (Contains("A340") || Contains("A346"));
    }

    // The ToLiss flight model moves the USER aircraft with all three simulator
    // axes frozen. Partial freezes, slew and SDK replay retain their usual meaning.
    public ReplaySourceEvidence? Apply(ReplaySourceEvidence? source) =>
        source?.WithAircraftControl(_ownsFullFreeze && source.Observation.FreezeMask == 7 &&
            TelemetryContactPhysics.HasFreshPose(source));

    public IReadOnlyList<TelemetrySample> ForAnalysis(IReadOnlyList<TelemetrySample> samples)
    {
        TelemetrySample[]? result = null;
        for (var i = 0; i < samples.Count; i++)
        {
            var sample = samples[i];
            var evidence = Apply(sample.SourceEvidence);
            if (ReferenceEquals(evidence, sample.SourceEvidence)) continue;
            result ??= samples.ToArray();
            result[i] = sample.WithSourceEvidence(evidence);
        }
        return result ?? samples;
    }
}
