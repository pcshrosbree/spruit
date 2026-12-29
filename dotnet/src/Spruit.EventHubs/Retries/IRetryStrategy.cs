namespace Spruit.EventHubs.Retries;

/// <summary>How a try has ended, or a wait that was granted.</summary>
internal enum TryResult
{
    /// <summary>The service has answered, also with "not found" or "forbidden".</summary>
    Answered,

    /// <summary>One of the failures of <see cref="RetryFailure"/>.</summary>
    Failed,

    /// <summary>
    /// Given up before its outcome was known, or the strategy itself said that it may not go out. Also if memory ran out in a request to storage before this is
    /// told, whatever storage had answered.
    /// </summary>
    Abandoned,
}

/// <summary>Decides when a request to storage is sent, and whether it is sent again (decisions 0086, 0090 and 0094).</summary>
/// <remarks>Several threads call it at once. Each call has to return promptly, since Spruit cannot interrupt it.</remarks>
internal interface IRetryStrategy
{
    /// <summary>Asked before each try, the first one too.</summary>
    /// <returns>How long to wait before it. Null gives the request up.</returns>
    public TimeSpan? WaitBefore(RetryContext next);

    /// <summary>Asked after each wait that was granted.</summary>
    /// <returns>
    /// Whether the try may go out. After a no, Spruit pauses a moment and asks <see cref="WaitBefore"/> again. If the request is for a new
    /// token and the old one is still good, a no ends it.
    /// </returns>
    public bool MaySend(RetryContext next) => true;

    /// <summary>Told once for each wait that was granted.</summary>
    /// <param name="what">The same as with the last question.</param>
    /// <param name="result">What came of it.</param>
    public void Ended(RetryContext what, TryResult result) { }
}
