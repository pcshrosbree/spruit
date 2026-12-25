namespace Spruit.Spikes.Amqp;

// The command line or the environment asks for something that the program doesn't take.
internal sealed class UsageException(string message) : Exception(message);
