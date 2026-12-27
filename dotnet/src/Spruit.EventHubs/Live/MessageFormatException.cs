using System.Diagnostics.CodeAnalysis;

namespace Spruit.EventHubs.Live;

/// <summary>The bytes of a message are not what AMQP 1.0 allows. It never holds any of the message's contents.</summary>
#pragma warning disable CA1064 // It never leaves the library: whoever splits a message catches it, and says in the read's own error what is wrong.
internal sealed class MessageFormatException : Exception
#pragma warning restore CA1064
{
    private MessageFormatException(MessageError error, int position, FormattableString message)
        : base(FormattableString.Invariant(message))
    {
        Error = error;
        Position = position;
    }

    /// <summary>What is wrong.</summary>
    public MessageError Error { get; }

    /// <summary>Where the faulty value starts, counted from the message's first byte.</summary>
    public int Position { get; }

    /// <summary>Throws the exception. It is made here and not by the callers, which keeps their own code small and fast.</summary>
    /// <exception cref="MessageFormatException">Always.</exception>
    [DoesNotReturn]
    public static void Throw(MessageError error, int position, string what) =>
        throw new MessageFormatException(error, position, $"The message is refused at byte {position}: {what}.");
}
