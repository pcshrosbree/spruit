namespace Spruit.Envelopes.Writing;

/// <summary>Why an event is refused, and what it is about. It never holds a value, since a key can name a person (ENV-8).</summary>
/// <param name="Reason">The first reason that applies.</param>
/// <param name="Name">The name of the field, the attribute or the property, or <c>contentType</c>.</param>
internal readonly record struct Refusal(RefusalReason Reason, string Name);
