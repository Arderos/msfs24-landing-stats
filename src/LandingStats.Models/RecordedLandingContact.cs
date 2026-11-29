using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using LandingStats.Core;

namespace LandingStats.App.Telemetry;

// Kept with the bounded recording input so recovery and final analysis reproduce
// the same landing membership without consulting earlier history files.
[DataContract]
internal sealed class RecordedLandingContact
{
    [DataMember(Order = 1)] public long Sequence { get; private set; }
    [DataMember(Order = 2)] public double Time { get; private set; }
    [DataMember(Order = 3)] public long Segment { get; private set; }
    [DataMember(Order = 4)] public Guid LandingId { get; private set; }
    [DataMember(Order = 5)] public int Number { get; private set; }

    public RecordedLandingContact(long sequence, double time, long segment, Guid landingId, int number)
    { Sequence = sequence; Time = time; Segment = segment; LandingId = landingId; Number = number; }

    public void Validate()
    {
        if (Sequence < 0 || double.IsNaN(Time) || double.IsInfinity(Time) || Segment < 0 || LandingId == Guid.Empty || Number < 1)
            throw new InvalidDataException("Invalid recorded landing contact.");
    }

    public void Write(BinaryWriter writer)
    {
        writer.Write(Sequence); writer.Write(Time); writer.Write(Segment);
        writer.Write(LandingId.ToByteArray()); writer.Write(Number);
    }

    public static RecordedLandingContact Read(BinaryReader reader)
    {
        var contact = new RecordedLandingContact(reader.ReadInt64(), reader.ReadDouble(), reader.ReadInt64(),
            new Guid(reader.ReadBytes(16)), reader.ReadInt32());
        contact.Validate();
        return contact;
    }
}

internal sealed class RecordedLandingContactIndex
{
    private readonly ILookup<long, RecordedLandingContact> _bySequence;
    private readonly ILookup<(long, double), RecordedLandingContact> _byInstant;

    public RecordedLandingContactIndex(IEnumerable<RecordedLandingContact> contacts)
    {
        _bySequence = contacts.ToLookup(contact => contact.Sequence);
        _byInstant = contacts.ToLookup(contact => (contact.Segment, contact.Time));
    }

    public RecordedLandingContact? Find(long sequence, long segment, double time)
    {
        // Same-instant numeric updates may replace the original grounded sample.
        return _bySequence[sequence].FirstOrDefault(contact => contact.Segment == segment && contact.Time == time)
            ?? _byInstant[(segment, time)].LastOrDefault(contact => contact.Sequence <= sequence);
    }
}
