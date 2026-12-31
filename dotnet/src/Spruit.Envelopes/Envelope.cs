using System.Diagnostics.CodeAnalysis;
using Spruit.Envelopes.Reading;

namespace Spruit.Envelopes;

/// <summary>
/// What an event says about itself in the fields of CloudEvents: a number whose check value fits, another CloudEvent, an envelope that failed
/// its check, or nothing of the kind. In the last case, the event is an ordinary one, and each of the three methods gives false.
/// </summary>
[SuppressMessage(
    "Performance",
    "CA1815:Override equals and operator equals on value types",
    Justification = "It is the answer to one question about one event. Nobody compares two of them."
)]
public readonly struct Envelope
{
    private readonly EnvelopeKind _kind;
    private readonly EnvelopeFailure _failure;
    private readonly NumberedEvent _numbered;

    internal Envelope(EnvelopeFailure failure)
    {
        _kind = EnvelopeKind.Failed;
        _failure = failure;
    }

    internal Envelope(CloudEventFields other)
    {
        _kind = EnvelopeKind.OtherCloudEvent;
        _numbered = new NumberedEvent(other, default, 0, false, default);
    }

    internal Envelope(NumberedEvent numbered)
    {
        _kind = EnvelopeKind.Numbered;
        _numbered = numbered;
    }

    /// <summary>Reads the envelope of an event. It looks at the event's properties and content type, and never at its body.</summary>
    /// <remarks>
    /// It never fails because of what the event holds. It allocates nothing for an event, and calls <paramref name="find"/> 34 times at most,
    /// however many properties the event has. For most events, those without the fields of CloudEvents, that is
    /// 21 times. If <paramref name="contentType"/> says that the CloudEvent is in the body, it asks for nothing: the event is then an ordinary one.
    /// </remarks>
    /// <typeparam name="TEvent">The type of the event.</typeparam>
    /// <param name="source">The event. It is only handed to <paramref name="find"/>.</param>
    /// <param name="contentType">The content type of the message, or null if it has none.</param>
    /// <param name="find">Looks up one application property. What it throws comes out here.</param>
    /// <returns>The envelope.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="find"/> is null.</exception>
    public static Envelope Read<TEvent>(TEvent source, string? contentType, PropertyFinder<TEvent> find)
    {
        ArgumentNullException.ThrowIfNull(find);
        return EnvelopeReader.Read(source, contentType, find);
    }

    /// <summary>Gives the numbered event, if the event has a number, its check value fits, and its fields have the form that the format asks for.</summary>
    /// <param name="numbered">The numbered event. It means nothing if the method returns false.</param>
    /// <returns>Whether it is one.</returns>
    public bool TryGetNumbered(out NumberedEvent numbered)
    {
        numbered = _kind is EnvelopeKind.Numbered ? _numbered : default;
        return _kind is EnvelopeKind.Numbered;
    }

    /// <summary>Gives the fields of a CloudEvent that has no number of this format. It has version 1.0 and the other fields that CloudEvents
    /// requires, each as text. Whether they have the form that CloudEvents asks for is not checked. For a numbered event, this returns false.</summary>
    /// <param name="other">The fields. They mean nothing if the method returns false.</param>
    /// <returns>Whether it is one.</returns>
    public bool TryGetOtherCloudEvent(out CloudEventFields other)
    {
        other = _kind is EnvelopeKind.OtherCloudEvent ? _numbered.Fields : default;
        return _kind is EnvelopeKind.OtherCloudEvent;
    }

    /// <summary>Gives the reason, if the event has a field of this format and the envelope cannot be trusted.</summary>
    /// <param name="failure">The first reason that applies. It means nothing if the method returns false.</param>
    /// <returns>Whether the envelope failed its check.</returns>
    public bool TryGetFailure(out EnvelopeFailure failure)
    {
        failure = _failure;
        return _kind is EnvelopeKind.Failed;
    }
}
