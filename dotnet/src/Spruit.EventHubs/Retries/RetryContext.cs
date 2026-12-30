using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Retries;

/// <summary>What a request is for: to storage, but for the last one.</summary>
internal enum RequestKind
{
    /// <summary>A page of the list of files.</summary>
    ListFiles,

    /// <summary>A part of a file, or its properties.</summary>
    ReadFile,

    /// <summary>The token that the others need.</summary>
    GetToken,

    /// <summary>A receiver at the hub, from the first need of one until its connection counts as repaired (decision 0110, point 15).</summary>
    OpenReceiver,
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

    /// <summary>No byte has come for 30 seconds. At a hub, no receiver opened in that time, or the hub took too long to repeat the events that are needed after a break.</summary>
    NoAnswer,

    /// <summary>The connection broke, or the answer is cut short or is not HTTP.</summary>
    BrokenOff,

    /// <summary>HTTP 429 or 503, or a hub that says it is too busy.</summary>
    Busy,

    /// <summary>HTTP 408, 500, 502 or 504, or a fault of its own that a hub reports.</summary>
    ServerError,

    /// <summary>The consumer group has as many readers of this partition as the hub allows.</summary>
    TooManyReaders,

    /// <summary>The hub gave a reason that Spruit does not know, or none when a receiver was to open.</summary>
    Unknown,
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
