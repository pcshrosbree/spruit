using Spruit.Envelopes;
using Spruit.EventHubs;

foreach (EventHubsEvent found in CaptureFile.ReadEventsFromFile(args[0]))
{
    Envelope envelope = Envelope.Read(found, found.Fields.ContentType, Find);

    if (envelope.TryGetNumbered(out NumberedEvent numbered))
    {
        Console.WriteLine($"number {numbered.Number} of run {numbered.Run}");
    }
    else if (envelope.TryGetFailure(out EnvelopeFailure failure))
    {
        Console.WriteLine($"can't tell: {failure}");
    }
    else
    {
        Console.WriteLine("no number");
    }
}

static EnvelopeProperty Find(EventHubsEvent found, string name) =>
    found.FindProperty(name, out PropertyValue value) switch
    {
        PropertyPresence.Absent => EnvelopeProperty.Absent,
        PropertyPresence.Dropped => EnvelopeProperty.NotText,
        _ when value.TryGetString(out string? text) => EnvelopeProperty.FromText(text),
        _ when value.TryGetBytes(out ReadOnlyMemory<byte> bytes) => EnvelopeProperty.FromBytes(bytes),
        _ when value.Kind is PropertyKind.Null => EnvelopeProperty.Absent,
        _ => EnvelopeProperty.NotText,
    };
