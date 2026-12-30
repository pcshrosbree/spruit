namespace Spruit.Envelopes;

/// <summary>What has become of a batch or a closing event. If nobody knows, there is a <see cref="SendOutcomeUnknownException"/> in its place.</summary>
public enum SendOutcome
{
    /// <summary>Your function wasn't called, since there was nothing to send.</summary>
    NothingSent,

    /// <summary>Your function's task ended well. By that, the hub has the events.</summary>
    Confirmed,
}
