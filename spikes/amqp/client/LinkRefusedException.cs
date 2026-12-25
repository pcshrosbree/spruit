namespace Spruit.Spikes.Amqp;

// A link that the hub refused as it was attached.
internal sealed class LinkRefusedException(string message) : Exception(message);
