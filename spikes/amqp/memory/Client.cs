using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Spruit.Spikes.Amqp.Memory;

// Where a link reads: the partition's path, the filter that says from where, and the epoch, if any.
internal sealed record LinkPlan(string Path, string Filter, long? Epoch = null)
{
    // The events after a sequence number. The hub refuses ">=" with a number that the partition hasn't
    // reached yet, and waits with ">".
    public static string After(long sequence) =>
        "amqp.annotation.x-opt-sequence-number > '" + sequence.ToString(CultureInfo.InvariantCulture) + "'";
}

// What an ending says, by the library's public interface: a condition, an exception, or neither.
internal delegate void Closed(string? condition, Exception? exception);

// What becomes of a link's messages. A client calls these for each message, in this order: Arriving,
// before it reads anything of the message; what that returns is called with the sequence number, if the
// sink wants one; then Copy and Copied for the message's bytes; and Released when the library has the
// message back. Released may come from another thread, after later messages have arrived.
internal abstract class Sink
{
    private byte[] _copy = new byte[128 * 1024];

    public virtual Action<long>? Arriving() => null;

    // One buffer, used again for every message.
    public Span<byte> Copy(int length)
    {
        if (_copy.Length < length)
        {
            _copy = new byte[length];
        }

        return _copy.AsSpan(0, length);
    }

    // The message, as it was received, is in the buffer that Copy gave.
    public virtual void Copied(ReadOnlySpan<byte> message) { }

    public virtual void Released() { }
}

// One connection of one library, with its token exchange and its links. Every link's credit is only
// what the caller grants.
internal interface IClient : IAsyncDisposable
{
    // Everything up to the first link's attach: connection, sign-in and a session.
    Task ConnectAsync(Target target, Closed closed, CancellationToken cancellationToken);

    // Whether the library holds its connection and every link attached so far for open.
    bool Open { get; }

    // When the last token that was put on the connection ends.
    DateTimeOffset TokenExpires { get; }

    // Puts a new token on the open connection.
    Task RenewAsync(CancellationToken cancellationToken);

    // Attaches a link, and returns what grants it credit. closed is called at the link's ending.
    Task<Action<int>> AttachAsync(LinkPlan plan, Sink sink, Closed closed, CancellationToken cancellationToken);
}

internal static class Clients
{
    public static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(60);

    // The library under test, as the command line names it.
    public static string Library(Arguments o) =>
        o.Need("--library") is "azure" or "lite"
            ? o.Need("--library")
            : throw new UsageException("--library is azure or lite");

    public static IClient Make(string library) => library == "azure" ? new AzureClient() : new LiteClient();

    // The reader that isn't under test: the other library.
    public static string Other(string library) => library == "azure" ? "lite" : "azure";

    public const string Sequence = "x-opt-sequence-number";

    // A condition for the log: one that the tool knows as it is, and any other as a short digest, so
    // that two unknown ones can still be told apart. A peer's text is never written.
    public static string? Condition(string? condition) =>
        Sanitize.Condition(condition) is not "other"
            ? condition
            : "unknown-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(condition!)))[..12]; // not null here
}

// The hub that a run reads, and how it signs in.
internal sealed record Target(Endpoint Endpoint, string Hub, string Group, ITokenSource Tokens)
{
    public string Audience => "amqp://" + Endpoint.Namespace + "/" + Hub;

    public string Path(string partition) => Hub + "/ConsumerGroups/" + Group + "/Partitions/" + partition;

    public Task<SpikeToken> TokenAsync(CancellationToken cancellationToken) =>
        Tokens.GetAsync(Audience, cancellationToken);
}
