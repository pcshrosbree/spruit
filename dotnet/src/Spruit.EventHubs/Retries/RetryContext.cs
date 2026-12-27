using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Retries;

/// <summary>What a request to storage is for.</summary>
internal enum RequestKind
{
    /// <summary>A page of the list of files.</summary>
    ListFiles,

    /// <summary>A part of a file, or its properties.</summary>
    ReadFile,

    /// <summary>The token that the others need.</summary>
    GetToken,
}

/// <summary>The failures after which Spruit can try again (decision 0094, point 2).</summary>
internal enum RetryFailure
{
    /// <summary>Connecting has failed.</summary>
    NoConnection,

    /// <summary>There is no such name, or the system does not tell this from a name server that is silent.</summary>
    HostNotFound,

    /// <summary>The credential gives no token.</summary>
    NoToken,

    /// <summary>No byte has come for 30 seconds.</summary>
    NoAnswer,

    /// <summary>The connection broke, or the answer is cut short or is not HTTP.</summary>
    BrokenOff,

    /// <summary>HTTP 429 or 503.</summary>
    Busy,

    /// <summary>HTTP 408, 500, 502 or 504.</summary>
    ServerError,
}

/// <summary>What a strategy is told with each call.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct RetryContext
{
    /// <summary>The request's number. No other request in the process has it, and it stays the same over all tries.</summary>
    public long RequestNumber { get; init; }

    /// <summary>What the request is for.</summary>
    public required RequestKind Kind { get; init; }

    /// <summary>How many tries of it have failed.</summary>
    public required long FailedTries { get; init; }

    /// <summary>Why the last one failed. Null if none has.</summary>
    public RetryFailure? LastFailure { get; init; }

    /// <summary>The HTTP status of the last failure, after <see cref="RetryFailure.Busy"/> and <see cref="RetryFailure.ServerError"/>.</summary>
    public int? HttpStatus { get; init; }

    /// <summary>The time since the request began.</summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>The time until the request's limit. Null if it has none.</summary>
    public TimeSpan? TimeLeft { get; init; }

    /// <summary>What is left of the wait that storage asked for. Null if it asked for none.</summary>
    public TimeSpan? RequestedWait { get; init; }
}
