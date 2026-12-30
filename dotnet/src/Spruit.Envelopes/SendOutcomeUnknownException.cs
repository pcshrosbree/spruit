namespace Spruit.Envelopes;

/// <summary>
/// Your function was called to send a batch or a closing event, and nobody knows whether the hub has it. The run has ended, and the first event
/// of the next one says so.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Exception.InnerException"/> is the very exception that came out of your function. It is null if there was none: the batch
/// was disposed of before the send had ended, or the function gave no task. If memory runs out, it can be .NET's own exception.
/// </para>
/// <para>
/// Your send can still be running. So don't take back what you lent to it, such as your client's batch, before it has ended.
/// </para>
/// <para>
/// .NET prints the inner exception with this one. So whoever logs this exception logs the text of yours too. Spruit's own message holds nothing of it, and
/// nothing of the events.
/// </para>
/// </remarks>
public sealed class SendOutcomeUnknownException : Exception
{
    internal SendOutcomeUnknownException(Exception? thrown)
        : base("Nobody knows whether the hub has these events. If you send them again, it can have them twice.", thrown)
    { }
}
