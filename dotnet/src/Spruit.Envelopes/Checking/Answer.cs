namespace Spruit.Envelopes.Checking;

/// <summary>What the check says of an event itself (CHECK-2). None of them is a reason to leave the event out.</summary>
internal enum Answer
{
    /// <summary>The event has no number that can be trusted, so there is nothing to say.</summary>
    None,

    /// <summary>No event with this number has arrived in this run.</summary>
    New,

    /// <summary>One has. It can be a second copy, or another event with the same number.</summary>
    CameBefore,

    /// <summary>The number lies below those that the check still judges.</summary>
    CannotTell,
}
