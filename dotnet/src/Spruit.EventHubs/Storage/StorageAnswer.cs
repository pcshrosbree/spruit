using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Azure.Core;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Storage;

/// <summary>Why Spruit does not go on with an answer, and does not ask again either.</summary>
internal enum AnswerFault
{
    /// <summary>Storage has answered with a status that is no success and allows no other try.</summary>
    Refused,

    /// <summary>It says that all went well, but is no listing, or a broken one (decision 0104, point 8).</summary>
    NoListing,

    /// <summary>It has more bytes, entries or parts than a page may have.</summary>
    TooLarge,

    /// <summary>The file is no longer the one that was listed (decision 0070, point 4).</summary>
    Changed,

    /// <summary>The file is no longer there (decision 0070). After a request for a part, only the code BlobNotFound says so: a 404 without it can come from a proxy or a wrong address. After the question whether an entry is a folder, every 404 does (decision 0122, point 5).</summary>
    Gone,

    /// <summary>The file was moved to the archive tier since it was listed. Nothing can be read from there (decision 0122, point 7).</summary>
    InArchiveTier,

    /// <summary>It says that all went well, but is not the part of the file that was asked for (decision 0111, point 1), or is no answer to the question whether an entry is a folder.</summary>
    NotWhatWasAsked,

    /// <summary>
    /// Storage has answered well, but then a step that the program has added to all of Azure's clients wanted to send the request again.
    /// Only the program can change that, and another try would end in the same way.
    /// </summary>
    SentAgain,

    /// <summary>
    /// There was not enough memory. Storage need not be at fault. Whoever takes this throws an <see cref="OutOfMemoryException"/>, as every
    /// other read does (decisions 0043 and 0074). A try does not: the retry strategy has to hear that it is over.
    /// </summary>
    NoMemory,

    /// <summary>Something that no rule foresees. To try again could go on for ever.</summary>
    Unexpected,
}

/// <summary>The error codes of storage that Spruit knows. Any other is left out, since it is foreign text (decision 0072, point 11).</summary>
internal enum ServiceError
{
    AccountIsDisabled,
    AuthenticationFailed,
    AuthorizationFailure,
    AuthorizationPermissionMismatch,
    BlobArchived,
    BlobBeingRehydrated,
    BlobNotFound,
    ContainerBeingDeleted,
    ContainerDisabled,
    ContainerNotFound,
    InsufficientAccountPermissions,
    InternalError,
    InvalidAuthenticationInfo,
    NoAuthenticationInformation,
    OperationTimedOut,
    ResourceNotFound,
    ServerBusy,
}

/// <summary>What Spruit keeps of the beginning of an answer. None of it is text of the service.</summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="Error">Storage's error code. Null if there is none, or one that Spruit does not know.</param>
/// <param name="RequestId">The id that storage gave the request. Null if it is none.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct AnswerHead(int Status, ServiceError? Error, Guid? RequestId)
{
    private static readonly ServiceError[] s_errors = Enum.GetValues<ServiceError>();

    /// <summary>Whether the status says that all went well.</summary>
    public bool IsSuccess => Status is >= 200 and < 300;

    /// <summary>Reads the headers.</summary>
    public static AnswerHead Of(int status, ResponseHeaders headers) =>
        new(
            status,
            headers.TryGetValue("x-ms-error-code", out string? code) ? Known(code) : null,
            headers.TryGetValue("x-ms-request-id", out string? id) ? IdOf(id) : null
        );

    /// <summary>
    /// The id, if it has the form that storage writes: 32 hexadecimal digits and four hyphens. <see cref="Guid.TryParseExact(string, string, out Guid)"/> takes more, such as spaces around it or a sign in it.
    /// </summary>
    private static Guid? IdOf(string id) =>
        Guid.TryParseExact(id, "D", out Guid read)
        && string.Equals(read.ToString(), id, StringComparison.OrdinalIgnoreCase)
            ? read
            : null;

    private static ServiceError? Known(string code)
    {
        foreach (ServiceError error in s_errors)
        {
            if (string.Equals(error.ToString(), code, StringComparison.Ordinal))
            {
                return error;
            }
        }
        return null;
    }
}

/// <summary>
/// What came of a try, apart from whether there is another one. Whoever wants what was asked for has to ask whether it is there: a missing
/// one could look like a good one, such as "no" to a question.
/// </summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct StorageAnswer<T>
{
    private readonly T? _value;
    private readonly bool _hasValue;

    /// <summary>What was asked for.</summary>
    /// <param name="value">It.</param>
    /// <param name="head">The beginning of the answer. Null if nobody has kept it.</param>
    public StorageAnswer(T value, AnswerHead? head = null)
    {
        _value = value;
        _hasValue = true;
        Head = head;
    }

    /// <summary>An answer without what was asked for.</summary>
    /// <param name="fault">Why there is none, if another try would not help. Null if one can.</param>
    /// <param name="head">The beginning of the answer. Null if none came.</param>
    /// <param name="certificate">Why there was no connection, if the server's certificate was refused and this try knows of it.</param>
    public StorageAnswer(AnswerFault? fault, AnswerHead? head, CertificateRefusal? certificate = null)
    {
        Fault = fault;
        Head = head;
        Certificate = certificate;
    }

    /// <summary>Why there is nothing, if another try would not help.</summary>
    public AnswerFault? Fault { get; }

    /// <summary>The beginning of the answer. Null if none came.</summary>
    public AnswerHead? Head { get; init; }

    /// <summary>Why there was no connection, if the server's certificate was refused and this try knows of it.</summary>
    public CertificateRefusal? Certificate { get; }

    /// <summary>Whether what was asked for is there.</summary>
    /// <param name="value">It, if so.</param>
    public bool HasValue([MaybeNullWhen(false)] out T value)
    {
        value = _value;
        return _hasValue;
    }
}

/// <summary>One request to storage. <see cref="StorageContainer"/> makes them, so whoever stands around this one meets every try of it.</summary>
/// <param name="kind">What it is for.</param>
/// <param name="resource">The address of the container or the entry that it asks about.</param>
/// <param name="signIn">Gets the token before a try.</param>
/// <param name="send">Sends the request once.</param>
internal sealed class StorageWork<T>(
    RequestKind kind,
    Uri resource,
    StorageSignIn signIn,
    Func<ITryReport, CancellationToken, Task<TryAnswer<StorageAnswer<T>>>> send
) : IRequestWork<StorageAnswer<T>>
{
    /// <summary>
    /// A token was looked for, and no try has gone out since. Until then, a token is good as long as it has not run out and storage has not
    /// refused it: a new one was fetched just now, or could not be had. One that has run out may go only if the look brought no better one, and if
    /// the token that is held now had already run out when it came and has not been refused.
    /// </summary>
    private bool _isPrepared;

    /// <summary>What it is for.</summary>
    public RequestKind Kind => kind;

    /// <summary>
    /// The address of the container or the entry that it asks about. If that fails, it fails for everybody who asks for it. It has nothing
    /// behind the path and no user name, since a secret could stand there.
    /// </summary>
    public Uri Resource { get; } = Bare(resource);

    /// <summary>What came of the last look for a token. If the request has ended without one, this says why.</summary>
    public TokenResult Token { get; private set; }

    /// <inheritdoc/>
    public bool HasToken =>
        signIn.IsFresh || (_isPrepared && (signIn.IsValid || (Token.HasRunOut && signIn.Holds(Token.RunOut))));

    /// <inheritdoc/>
    public bool KeepsTime => true;

    /// <inheritdoc/>
    public RequestEnd? NotPrepared =>
        Token is { Fault: AnswerFault.NoMemory, End: { } lack } ? lack with { Reason = RequestEndReason.LacksMemory }
        : Token.End
            is {
                Reason: RequestEndReason.StrategyThrew
                    or RequestEndReason.Cancelled
                    or RequestEndReason.TimeIsUp
                    or RequestEndReason.WaitTooLong
            } end
            ? end
        : null;

    /// <inheritdoc/>
    public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) =>
        EnsureAsync(left, isAfterWait: false, stop);

    /// <inheritdoc/>
    public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) =>
        EnsureAsync(left, isAfterWait: true, stop);

    /// <inheritdoc/>
    public Task<TryAnswer<StorageAnswer<T>>> SendAsync(ITryReport report, CancellationToken stop)
    {
        _isPrepared = false;
        return send(report, stop);
    }

    /// <summary>Nothing to do: what this has brought is the answer, and there is nothing of it before that.</summary>
    public void TryIsOver(bool counts) { }

    private async Task<bool> EnsureAsync(TimeSpan? left, bool isAfterWait, CancellationToken stop)
    {
        Token = await signIn.EnsureAsync(left, stop, isAfterWait).ConfigureAwait(false);
        _isPrepared = Token.IsThere;
        return Token.IsThere;
    }

    private static Uri Bare(Uri address) =>
        address is { Query.Length: 0, Fragment.Length: 0, UserInfo.Length: 0 }
            ? address
#pragma warning disable Ex0100 // Parts of an address that is one already. So they make one again.
            : new Uri(address.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped));
#pragma warning restore Ex0100
}
