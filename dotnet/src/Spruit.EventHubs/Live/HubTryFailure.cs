using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Live;

/// <summary>Which endings of a receiver end the read at once, and what the strategy hears of the others (decision 0110, points 7 and 9).</summary>
internal static class HubTryFailure
{
    /// <summary>What the strategy hears of it. Null if there is no other try: only a person can mend it, the hub has refused the place, or memory ran out for a token.</summary>
    /// <param name="ending">How the receiver ended, or why it did not open. Given up means here that the time of one opening is over.</param>
    public static RetryFailure? Of(HubEnding ending) =>
        ending.Kind switch
        {
            HubEndingKind.AnotherReader
            or HubEndingKind.RightRefused
            or HubEndingKind.TokenRefused
            or HubEndingKind.PlaceRefused
            or HubEndingKind.TokenLacksMemory
            or HubEndingKind.BadAnswer => null,
            HubEndingKind.NotFound => ending.Step is HubStep.Name ? RetryFailure.HostNotFound : null,
            HubEndingKind.GivenUp => RetryFailure.NoAnswer,
            HubEndingKind.NoToken => RetryFailure.NoToken,
            HubEndingKind.TokenRanOut => IsOpen(ending) ? RetryFailure.BrokenOff : RetryFailure.NoToken,
            HubEndingKind.TooManyReaders => RetryFailure.TooManyReaders,
            HubEndingKind.Busy => RetryFailure.Busy,
            HubEndingKind.ConnectionFailed or HubEndingKind.ConnectionLacksMemory => ending.Step <= HubStep.Tls
                ? RetryFailure.NoConnection
                : RetryFailure.BrokenOff,
            _ => ByCondition(ending),
        };

    /// <summary>The hub ended it, and the kind alone does not say why.</summary>
    private static RetryFailure ByCondition(HubEnding ending) =>
        ending.Condition switch
        {
            HubCondition.InternalError or HubCondition.Timeout => RetryFailure.ServerError,
            HubCondition.ServerBusy => RetryFailure.Busy,
            // The hub ends the connection with this, and not the link alone. That is the same whether it says goodbye or not.
            HubCondition.ConnectionForced => RetryFailure.BrokenOff,
            HubCondition.None or HubCondition.DetachForced or HubCondition.EntityUpdated when IsOpen(ending) =>
                RetryFailure.BrokenOff,
            _ => RetryFailure.Unknown,
        };

    private static bool IsOpen(HubEnding ending) => ending.Step is HubStep.Receiving;
}
