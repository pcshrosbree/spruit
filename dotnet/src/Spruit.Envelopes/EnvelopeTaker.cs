namespace Spruit.Envelopes;

/// <summary>Sets the properties on an event, and adds the event to your own batch.</summary>
/// <typeparam name="TState">The type of what the function needs.</typeparam>
/// <param name="state">What the function needs, so that it can be static.</param>
/// <param name="envelope">The properties to set.</param>
/// <returns>Whether there was room. If not, the event must not be in the batch, and must not be used again: another one gets its number.</returns>
public delegate bool EnvelopeTaker<in TState>(TState state, WrittenEnvelope envelope);
