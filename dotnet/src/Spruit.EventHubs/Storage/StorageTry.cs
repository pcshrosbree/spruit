using System.Runtime.CompilerServices;
using Azure.Core;
using Azure.Core.Pipeline;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Storage;

/// <summary>One try of a request: what <see cref="TryPolicy"/> and <see cref="ConnectionStream"/> have to know, and what they have seen.</summary>
/// <param name="kind">What the request is for.</param>
/// <param name="report">Is told when bytes of the answer come.</param>
internal sealed class StorageTry(RequestKind kind, ITryReport report)
{
    private const string Key = "Spruit.EventHubs.StorageTry";
    private const int SignIn = 401;

    /// <summary>For the connection, which hears nothing of the library's messages.</summary>
    private static readonly AsyncLocal<(StorageTry Try, StrongBox<CertificateRefusal?> Note)?> s_onItsWay = new();

    /// <summary>Of the present request alone. A check for an earlier one can end late, and still has that one's.</summary>
    private StrongBox<CertificateRefusal?> _note = new();

    /// <summary>Null when the try is over. A kept connection remembers its last try, and must not hold the whole request with it.</summary>
    private volatile ITryReport? _report = report;

    /// <summary>The same. The caller's memory hangs on it.</summary>
    private volatile PartBody? _part;

    private ConnectionStream? _connection;
    private int _requests;

    /// <summary>Storage has demanded another token, and it is there.</summary>
    private bool _hasNewToken;

    /// <summary>What the request is for.</summary>
    public RequestKind Kind => kind;

    /// <summary>Takes the answer if it is a part of a file. Null for every other request, and when the try is over.</summary>
    public PartBody? Part
    {
        get => _part;
        init => _part = value;
    }

    /// <summary>
    /// The request asks whether an entry is a folder. That it takes no part of a file doesn't show this: <see cref="Part"/> is null too when the try for one is over.
    /// </summary>
    public bool AsksForKind { get; init; }

    /// <summary>What storage has said about the entry, after a good answer to that question.</summary>
    public EntryProperties Properties { get; set; }

    /// <summary>What is wrong with the answer, although storage says that all went well. Null if nothing is, or nobody has looked.</summary>
    public AnswerFault? Fault { get; set; }

    /// <summary>The beginning of the last answer. Null as long as none has come.</summary>
    public AnswerHead? Head { get; private set; }

    /// <summary>How long storage asks to wait. Null if it does not.</summary>
    public TimeSpan? RequestedWait { get; private set; }

    /// <summary>What went wrong while the request was sent or the answer came. Null if nothing did, or storage has answered with a failure.</summary>
    public Exception? Failure { get; private set; }

    /// <summary>Somebody has seen that memory was lacking for the try. Nothing takes that back.</summary>
    public bool LacksMemory { get; private set; }

    /// <summary>What is known of the server's certificate if it was refused. Null if it was not, or if another try has opened the connection.</summary>
    public CertificateRefusal? Certificate
    {
        get => _note.Value;
        set => _note.Value = value;
    }

    /// <summary>Storage has demanded another token, and none has come.</summary>
    public bool HasNoToken { get; private set; }

    /// <summary>Somebody has tried to send a further request.</summary>
    public bool WasAskedAgain { get; private set; }

    /// <summary>One request has brought a good answer, and nobody has tried to send another one after it.</summary>
    public bool IsGood => Head is { IsSuccess: true } && Failure is null && !LacksMemory && !WasAskedAgain;

    /// <summary>The try whose request is being sent here. Null if there is none.</summary>
    public static StorageTry? OnItsWay => s_onItsWay.Value?.Try;

    /// <summary>Keeps what the check of a certificate has found, for the request that has opened the connection.</summary>
    public static void Notes(CertificateRefusal? found)
    {
        if (s_onItsWay.Value is { } way)
        {
            way.Note.Value = found;
        }
    }

    /// <summary>The try to which a message of the library belongs.</summary>
    /// <returns>Null if the library has made the message outside of a try.</returns>
    public static StorageTry? Of(HttpMessage message) =>
        message.TryGetProperty(Key, out object? value) ? value as StorageTry : null;

    /// <summary>All messages that the library makes until the end of this scope belong to this try.</summary>
    public IDisposable Begin() =>
        HttpPipeline.CreateHttpMessagePropertiesScope(
            new Dictionary<string, object?>(StringComparer.Ordinal) { [Key] = this }
        );

    /// <summary>
    /// Asks for leave to send. A try has one request, and a second one only if storage has demanded another token and it has come (decision
    /// 0072, point 5). What the try has seen stays as it is if the answer is no.
    /// </summary>
    public bool MaySend()
    {
        bool may = _requests == 0 || (_requests == 1 && _hasNewToken);
        WasAskedAgain |= !may;
        return may;
    }

    /// <summary>A request goes out now, once. It is on its way until the caller's method returns.</summary>
    public void GoesOut()
    {
        _requests++;
        _connection = null;
        Head = null;
        RequestedWait = null;
        _note = new();
        s_onItsWay.Value = (this, _note);
        _report?.BeginAnew();
    }

    /// <summary>Whether the request may be written to this connection. It may not if it has begun to go out over another one.</summary>
    public bool MayUse(ConnectionStream connection)
    {
        _connection ??= connection;
        return ReferenceEquals(_connection, connection);
    }

    /// <summary>The headers of an answer are there.</summary>
    public void Begins(AnswerHead head, TimeSpan? requestedWait)
    {
        Head = head;
        RequestedWait = requestedWait;
    }

    /// <summary>Keeps what went wrong with the request. The last one counts, but nothing takes the place of a lack of memory.</summary>
    /// <returns>Always false, so that a filter can call it and the exception goes on.</returns>
    public bool Fails(Exception exception)
    {
        if (!LacksMemory)
        {
            Failure = exception;
        }
        return KeepsLack(exception);
    }

    /// <summary>
    /// Keeps only whether memory was lacking, for a failure that says nothing else of the request. A step of the program could hide it, or closing something could
    /// throw in its place.
    /// </summary>
    /// <returns>Always false, as above.</returns>
    public bool KeepsLack(Exception exception)
    {
        LacksMemory = LacksMemory || StorageFailure.IsLackOfMemory(exception);
        return false;
    }

    /// <summary>The credential is asked for the token that storage has demanded. The time of the silence stands still until the next request.</summary>
    /// <returns>False if storage has not demanded one.</returns>
    public bool AsksForToken()
    {
        if (Head?.Status != SignIn)
        {
            return false;
        }
        _report?.StandStill();
        return true;
    }

    /// <summary>The token that storage has demanded is there.</summary>
    public void HasNewToken() => _hasNewToken = true;

    /// <summary>Keeps that the token did not come.</summary>
    /// <param name="exception">What the credential has thrown. Nothing of it is kept.</param>
    public void LacksToken(Exception exception)
    {
        if (StorageFailure.IsLackOfMemory(exception))
        {
            Fault = AnswerFault.NoMemory;
        }
        else
        {
            HasNoToken = true;
        }
    }

    /// <summary>Bytes of the answer have come.</summary>
    public void Hears() => _report?.BeginAnew();

    /// <summary>The try is over, and tells nobody of anything any more.</summary>
    public void Ends()
    {
        _report = null;
        _part = null;
    }
}
