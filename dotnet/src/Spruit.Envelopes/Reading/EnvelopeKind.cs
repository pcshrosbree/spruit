namespace Spruit.Envelopes.Reading;

/// <summary>The four results of ENV-3.</summary>
internal enum EnvelopeKind
{
    Ordinary,
    OtherCloudEvent,
    Numbered,
    Failed,
}
