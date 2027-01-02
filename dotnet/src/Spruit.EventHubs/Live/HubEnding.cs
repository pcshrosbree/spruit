using System.Runtime.InteropServices;
using Spruit.EventHubs.Storage;

namespace Spruit.EventHubs.Live;

/// <summary>Why a receiver ended, or did not open.</summary>
/// <remarks>These are things that really happen. A failure that a test makes up is one of them too, so that Spruit acts as it would then.</remarks>
internal enum HubEndingKind
{
    /// <summary>The caller's token fired before it had the receiver. Nothing says why it took so long.</summary>
    GivenUp,

    /// <summary>Another reader of the consumer group has taken the partition.</summary>
    AnotherReader,

    /// <summary>The identity has no right to read here.</summary>
    RightRefused,

    /// <summary>The hub did not accept the token.</summary>
    TokenRefused,

    /// <summary>The credential gave no token.</summary>
    NoToken,

    /// <summary>The token ran out, and no new one had come.</summary>
    TokenRanOut,

    /// <summary>The hub does not accept the place, such as a number that it has not given yet.</summary>
    PlaceRefused,

    /// <summary>There is no such hub, partition or consumer group. At the step <see cref="HubStep.Name"/>, the look-up gave no host.</summary>
    NotFound,

    /// <summary>The consumer group has as many readers as the hub allows.</summary>
    TooManyReaders,

    /// <summary>The hub is too busy.</summary>
    Busy,

    /// <summary>The connection could not be made, or it broke. The step says which.</summary>
    ConnectionFailed,

    /// <summary>
    /// Memory ran out as the connection was read from or written to, so it had to end. An opening of the connection fails with
    /// the lack of memory. For everything else it is a connection that broke.
    /// </summary>
    ConnectionLacksMemory,

    /// <summary>
    /// Memory ran out as a token was fetched or handed to the hub, for an opening or for a receiver that is open. No other try helps with that: the read ends with the lack of memory (decision 0132, point 7).
    /// </summary>
    TokenLacksMemory,

    /// <summary>The hub closed the link or the connection and gave no error.</summary>
    ClosedWithoutError,

    /// <summary>What came breaks the protocol, or one of Spruit's limits.</summary>
    BadAnswer,

    /// <summary>Something else. The condition can say more.</summary>
    Other,
}

/// <summary>How far it had got, in the order in which the steps come.</summary>
internal enum HubStep
{
    /// <summary>Finding the namespace's address.</summary>
    Name,

    /// <summary>Connecting to it.</summary>
    Tcp,

    /// <summary>Agreeing on the encryption, and checking the certificate.</summary>
    Tls,

    /// <summary>Greeting the hub, and handing over the token.</summary>
    SignIn,

    /// <summary>Opening the link to the partition.</summary>
    OpeningLink,

    /// <summary>Receiving.</summary>
    Receiving,
}

/// <summary>The condition that the hub gave, from those that Spruit knows. Nothing else of what the hub wrote is kept.</summary>
internal enum HubCondition
{
    /// <summary>The hub gave none.</summary>
    None,

    /// <summary><c>amqp:link:stolen</c></summary>
    LinkStolen,

    /// <summary><c>amqp:unauthorized-access</c></summary>
    UnauthorizedAccess,

    /// <summary><c>amqp:not-found</c></summary>
    NotFound,

    /// <summary><c>amqp:resource-limit-exceeded</c></summary>
    ResourceLimitExceeded,

    /// <summary><c>amqp:connection:forced</c></summary>
    ConnectionForced,

    /// <summary><c>amqp:link:detach-forced</c></summary>
    DetachForced,

    /// <summary><c>amqp:internal-error</c></summary>
    InternalError,

    /// <summary><c>com.microsoft:server-busy</c></summary>
    ServerBusy,

    /// <summary><c>com.microsoft:timeout</c></summary>
    Timeout,

    /// <summary><c>com.microsoft:argument-error</c></summary>
    ArgumentError,

    /// <summary><c>com.microsoft:georeplication:invalid-offset</c></summary>
    InvalidOffset,

    /// <summary><c>com.microsoft:entity-updated</c></summary>
    EntityUpdated,

    /// <summary>One that Spruit does not know.</summary>
    Unknown,
}

/// <summary>Why a receiver ended or did not open, in Spruit's own values. It has no text of the hub's or of a library's.</summary>
/// <param name="Kind">Why.</param>
/// <param name="Step">How far it had got.</param>
/// <param name="Condition">What the hub said, if it said something.</param>
/// <param name="Connection">The number of the connection, if there was one. See <see cref="IHubReceiver.Connection"/>.</param>
/// <param name="Certificate">What is known of the server's certificate, if it was refused. It only chooses the words of an error.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct HubEnding(
    HubEndingKind Kind,
    HubStep Step,
    HubCondition Condition = HubCondition.None,
    long? Connection = null,
    CertificateRefusal? Certificate = null
);
