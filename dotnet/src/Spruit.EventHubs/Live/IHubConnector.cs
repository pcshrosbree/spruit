using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Live;

/// <summary>
/// How much one receiver may hold for a caller that does not take it. What the hub has been allowed to send and has not sent yet counts
/// too: it can come at any time.
/// </summary>
/// <param name="Messages">How many messages may wait, at least 1.</param>
/// <param name="Bytes">
/// How many bytes the messages that wait may have together, at least 1. Only a message that comes while fewer wait can go over it, so that
/// one larger than the limit gets through too.
/// </param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct WaitingLimits(int Messages, long Bytes);

/// <summary>What a receiver is to read.</summary>
/// <param name="Namespace">The host name of the namespace.</param>
/// <param name="Hub">The event hub.</param>
/// <param name="ConsumerGroup">The consumer group.</param>
/// <param name="Partition">The partition's id.</param>
/// <param name="Place">Where it begins.</param>
/// <param name="Limits">How much may wait.</param>
/// <param name="Epoch">The rank among the group's readers of the partition, or null for none. A greater or an equal one puts another reader out.</param>
/// <param name="AvoidConnection">
/// The number of a connection that the caller takes for dead, or null. A dead one can go unnoticed for minutes, and an opening on it would
/// only wait. The receiver opens on another one. As soon as that one is chosen, no receiver opens on this one any more, whoever asks, also
/// if the opening then fails. All who avoid the same connection share the one that takes its place, also if they ask at the same time. To
/// name one that has been left already changes nothing. Receivers that are on it stay.
/// </param>
internal sealed record ReceiverRequest(
    string Namespace,
    string Hub,
    string ConsumerGroup,
    string Partition,
    HubPlace Place,
    WaitingLimits Limits,
    long? Epoch = null,
    long? AvoidConnection = null
);

/// <summary>What came of an opening: a receiver, or the reason why there is none.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct HubOpening
{
    /// <summary>It is open.</summary>
    public HubOpening(IHubReceiver receiver) => Receiver = receiver;

    /// <summary>It is not.</summary>
    /// <param name="ending">Why.</param>
    /// <param name="thrown">How the fetch of the token ended, if the program's strategy has thrown there.</param>
    public HubOpening(HubEnding ending, RequestEnd? thrown = null) => (Ending, Thrown) = (ending, thrown);

    /// <summary>The receiver, which the caller closes.</summary>
    public IHubReceiver? Receiver { get; }

    /// <summary>Why there is none, or null.</summary>
    public HubEnding? Ending { get; }

    /// <summary>
    /// An exception of the program's strategy has ended the fetch of the token, and this holds it. The read ends with that, and there is no other try (decision 0132, points 1 and 7). Null if none has.
    /// </summary>
    public RequestEnd? Thrown { get; }

    /// <summary>Whether there is a receiver.</summary>
    [MemberNotNullWhen(true, nameof(Receiver))]
    public bool IsOpen => Receiver is not null;
}

/// <summary>What came of one wait for messages: some messages, the ending, or nothing because the caller gave the wait up.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct HubDelivery
{
    /// <summary>Messages have come.</summary>
    public HubDelivery(IReadOnlyList<ReadOnlyMemory<byte>> messages) => Messages = messages;

    /// <summary>The receiver has ended.</summary>
    public HubDelivery(HubEnding ending) => Ending = ending;

    /// <summary>
    /// At least one message, or null. Each is a whole message as the hub sent it, all its sections together. The memory is the caller's from
    /// now on: nobody writes to it again, also after further calls and after a close.
    /// </summary>
    public IReadOnlyList<ReadOnlyMemory<byte>>? Messages { get; }

    /// <summary>Why the receiver ended, or null.</summary>
    public HubEnding? Ending { get; }

    /// <summary>The caller gave the wait up, which loses nothing, or closed the receiver.</summary>
    public bool IsGivenUp => Messages is null && Ending is null;
}

/// <summary>
/// Opens receivers. This is the one way from the reader to the hub's live events, so that a test can put something else in its place, or
/// something around it that delays, refuses, cuts off or loses an answer.
/// </summary>
/// <remarks>
/// It never tries again by itself. It says what happened, and the reader decides what follows. No task here fails: each failure is a value.
/// </remarks>
internal interface IHubConnector
{
    /// <summary>Opens a receiver.</summary>
    /// <param name="request">What it is to read.</param>
    /// <param name="stop">
    /// Fires when the caller gives the opening up, at the end of its own time for example. The task then ends soon, as a rule with
    /// <see cref="HubEndingKind.GivenUp"/> and the step that it had got to. A call of the program's strategy that is under way has to return first, and
    /// if it throws, that can count (see <see cref="HubOpening.Thrown"/>). If the receiver was open first, the caller gets it, and closes it.
    /// If it opens later, the connector closes it. <b>The hub can have let it in all the same,</b> and put another reader out for it: that is
    /// so if only the hub's answer was lost.
    /// </param>
    public Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop);
}

/// <summary>An open receiver of one partition. One caller uses it, and waits for one thing at a time.</summary>
internal interface IHubReceiver
{
    /// <summary>
    /// The number of the connection that it is on. Receivers on one connection have the same one, and fall silent or end together with it.
    /// Each of them then gets an ending of its own. So an ending says nothing about the other receivers.
    /// The process counts its connections, and never uses a number again. It says nothing about the hub, so it can go into a log.
    /// </summary>
    public long Connection { get; }

    /// <summary>Waits for the next messages, or for the ending.</summary>
    /// <remarks>
    /// <para>
    /// <b>All deliveries together are what the hub sent to this receiver,</b> in that order: nothing is left out, and nothing comes twice. That
    /// holds after a silence too. If something has been lost on the way, the receiver ends before it would go on behind that. Whether the
    /// hub itself has passed over an event, such as one that it no longer holds, only the events' numbers show. The reader looks at them.
    /// </para>
    /// <para>What had arrived before an ending comes first, and the ending after it. From then on every call gives that ending.</para>
    /// <para>
    /// <b>A wait can be given up without a loss.</b> What comes after that is there for the next call. If something is there already, the
    /// call gives it, also if <paramref name="stop"/> has fired. So a call with a token that has fired takes what has arrived, and waits for
    /// nothing.
    /// </para>
    /// <para>Room for further messages is made here, and nowhere else. A caller that does not ask holds the hub back.</para>
    /// </remarks>
    /// <param name="stop">Fires when the caller gives this wait up.</param>
    public ValueTask<HubDelivery> ReceiveAsync(CancellationToken stop);

    /// <summary>
    /// Closes it. For the caller that is over at once, also in the middle of a silence. A wait that is still open is given up, and what has
    /// not been taken is dropped.
    /// </summary>
    public void Close();
}
