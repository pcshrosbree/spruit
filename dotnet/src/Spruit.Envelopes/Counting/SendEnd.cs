namespace Spruit.Envelopes.Counting;

/// <summary>What has become of a batch or a closing event (COUNT-5 and COUNT-6).</summary>
internal enum SendEnd
{
    /// <summary>Nothing yet: the batch is open.</summary>
    None,

    /// <summary>The send function was never called. The next batch gives the same numbers again.</summary>
    NothingSent,

    /// <summary>The send function ended well.</summary>
    Confirmed,

    /// <summary>The send function was called, and nobody knows whether the hub has the events. The run has ended.</summary>
    NotKnown,
}
