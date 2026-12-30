using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Retries;

/// <summary>Why a request with all its tries is over.</summary>
internal enum RequestEndReason
{
    /// <summary>The service has answered.</summary>
    Answered,

    /// <summary>The last try failed in a way that allows no other one.</summary>
    Failed,

    /// <summary>The strategy gave up before any try.</summary>
    Refused,

    /// <summary>The strategy gave up after a failed try.</summary>
    GivenUp,

    /// <summary>The limit is over.</summary>
    TimeIsUp,

    /// <summary>The wait that the strategy chose does not end before the limit.</summary>
    WaitTooLong,

    /// <summary>A token that the request needs before a try did not come.</summary>
    NoToken,

    /// <summary>
    /// It goes on without what this request was to bring: a new token, while the old one is still good. One try has failed, the
    /// strategy has held it back, or there was too little time for a try (decision 0107).
    /// </summary>
    NotNeeded,

    /// <summary>The strategy threw.</summary>
    StrategyThrew,

    /// <summary>The program has cancelled.</summary>
    Cancelled,

    /// <summary>There was not enough memory for a try, or to get the token for it. That is no failure of the service, and ends the request at once.</summary>
    LacksMemory,
}

/// <summary>How a request ended.</summary>
/// <param name="Reason">Why.</param>
/// <param name="Elapsed">How long it took.</param>
/// <param name="Tries">How many tries went out.</param>
/// <param name="LastFailure">Why the last failed try failed. Null if none has.</param>
/// <param name="Exception">What the strategy threw first.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct RequestEnd(
    RequestEndReason Reason,
    TimeSpan Elapsed,
    long Tries,
    RetryFailure? LastFailure,
    Exception? Exception = null
);

/// <summary>What came of a try.</summary>
/// <param name="Failure">Why it failed. Null if the service has answered, or if memory was lacking.</param>
/// <param name="HttpStatus">The status that came with a failure, if one did.</param>
/// <param name="RequestedWait">How long storage asks to wait.</param>
/// <param name="LacksMemory">There was not enough memory for the try. Then the service has neither failed nor answered, whatever came.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct TryOutcome(
    RetryFailure? Failure,
    int? HttpStatus = null,
    TimeSpan? RequestedWait = null,
    bool LacksMemory = false
);

/// <summary>
/// What an open hub remembers of storage, for all its reads (decision 0087, point 6), and in one of its own of the live hub (decision 0110, point 9). Each of the two only ever becomes true, as soon
/// as it has happened, also in a try that fails afterwards.
/// </summary>
internal sealed class StorageMemory
{
    private volatile bool _hasHadToken;
    private volatile bool _hasFoundName;

    /// <summary>The credential has given a token for storage.</summary>
    public bool HasHadToken => _hasHadToken;

    /// <summary>The name server has given an address for the storage account.</summary>
    public bool HasFoundName => _hasFoundName;

    public void TokenCame() => _hasHadToken = true;

    public void NameWasFound() => _hasFoundName = true;
}
