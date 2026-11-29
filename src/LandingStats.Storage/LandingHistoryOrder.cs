using System;
using System.Collections.Generic;
using System.Linq;
using LandingStats.App.Models;

namespace LandingStats.App.Storage;

// A capture timestamp is shared by every contact, including distinct
// touch-and-go episodes. Keep those episodes together, using their recorded
// contact time for chronology rather than treating an identity as a clock.
internal static class LandingHistoryOrder
{
    internal static LandingRecord[] Sort(IEnumerable<LandingRecord> records)
    {
        var episodes = records.GroupBy(record => new
        {
            ExplicitEpisode = !string.IsNullOrWhiteSpace(record.RecordingEpisodeId),
            Identity = string.IsNullOrWhiteSpace(record.RecordingEpisodeId) ? record.Id : record.RecordingEpisodeId,
            record.IsImported,
        });
        var sorted = new List<LandingRecord>();
        foreach (var episode in episodes.OrderByDescending(group => group.Max(record => record.TimestampUtc))
            .ThenByDescending(group => group.Max(ContactTime))
            .ThenByDescending(group => group.Max(record => record.ContactNumber))
            .ThenBy(group => group.OrderBy(record => record.Id, StringComparer.Ordinal).First().Id, StringComparer.Ordinal))
        {
            var count = episode.Max(record => record.ContactCount);
            foreach (var record in episode.OrderByDescending(contact => contact.ContactNumber)
                .ThenByDescending(ContactTime).ThenBy(contact => contact.Id, StringComparer.Ordinal))
            {
                record.KnownContactCount = count;
                sorted.Add(record);
            }
        }
        return sorted.ToArray();
    }

    private static double ContactTime(LandingRecord record) =>
        record.EstimatedContactTimeSeconds is double time && !double.IsNaN(time) && !double.IsInfinity(time)
            ? time : double.NegativeInfinity;
}
