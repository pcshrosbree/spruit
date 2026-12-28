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

/// <summary>What came of a try, apart from whether there is another one.</summary>
/// <param name="Value">What was asked for. There is one if <paramref name="Fault"/> is null and the try has not failed.</param>
/// <param name="Fault">Why there is none, if another try would not help.</param>
/// <param name="Head">The beginning of the answer. Null if none came.</param>
/// <param name="Certificate">Why there was no connection, if the server's certificate was refused and this try knows of it.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct StorageAnswer<T>(
    T? Value,
    AnswerFault? Fault = null,
    AnswerHead? Head = null,
    CertificateRefusal? Certificate = null
);

/// <summary>One kind of request to storage.</summary>
/// <param name="send">Sends it once.</param>
internal sealed class StorageWork<T>(Func<ISilence, CancellationToken, Task<TryAnswer<StorageAnswer<T>>>> send)
    : IRequestWork<StorageAnswer<T>>
{
    /// <inheritdoc/>
    public bool HasToken => true;

    /// <inheritdoc/>
    public Task<bool> PrepareAsync(CancellationToken stop) => Task.FromResult(true);

    /// <inheritdoc/>
    public Task<TryAnswer<StorageAnswer<T>>> SendAsync(ISilence silence, CancellationToken stop) => send(silence, stop);
}
