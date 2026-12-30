namespace Spruit.Envelopes;

/// <summary>Looks up one application property of an event, by its exact name.</summary>
/// <typeparam name="TEvent">The type of the event.</typeparam>
/// <param name="source">The event.</param>
/// <param name="name">The property's name.</param>
/// <returns>What the event says of that property.</returns>
public delegate EnvelopeProperty PropertyFinder<in TEvent>(TEvent source, string name);
