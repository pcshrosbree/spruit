using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Live;

/// <summary>The token of one try to open, and how the try came by it. One try uses it, for one thing at a time.</summary>
internal sealed class HubTokenUse
{
    /// <summary>The token. Null before <see cref="HubSignIn.EnsureAsync"/> has found one.</summary>
    public HubToken? Token { get; private set; }

    /// <summary>It was fetched for this try. If the hub refuses it, another one would not help.</summary>
    public bool IsFetched { get; private set; }

    /// <summary>It had run out when it came. So it goes to the hub, whatever that has taken on the connection.</summary>
    public bool HadRunOut { get; private set; }

    /// <summary>
    /// So many fetches before the try, one after the other, have brought a token that had run out by then. The second such token goes out all the same.
    /// </summary>
    public int RunOut { get; private set; }

    /// <summary>After a refusal, this try has gone on with a token that another one had brought. It does that once.</summary>
    public bool HasGoneOnWithHeld { get; set; }

    /// <summary>This try has asked the credential for all that it may. So the next refusal ends it.</summary>
    public bool HasAskedAgain { get; set; }

    /// <summary>Takes a token that was fetched for this try.</summary>
    public void TakeFetched(HubToken token, bool hadRunOut)
    {
        (Token, IsFetched, HadRunOut) = (token, true, hadRunOut);
        RunOut = hadRunOut ? RunOut + 1 : 0;
    }

    /// <summary>
    /// Takes the token that is held. If that is the one that was fetched for this try, it stays so. After two that had run out, it goes out in their place:
    /// the try has asked by then, and does not ask again.
    /// </summary>
    public void TakeHeld(HubToken token)
    {
        if (!ReferenceEquals(Token, token))
        {
            HasAskedAgain |= RunOut > 1;
            (Token, IsFetched, HadRunOut, RunOut) = (token, false, false, 0);
        }
    }
}

/// <summary>What came of handing a token over for an opening.</summary>
/// <param name="Ending">Why the hub does not let this connection read. Null if it does, or if memory was lacking.</param>
/// <param name="LacksMemory">There was not enough memory. That ends the read, whatever token there is.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct HubTokenResult(HubEnding? Ending, bool LacksMemory = false)
{
    /// <summary>The hub lets this connection read.</summary>
    public bool IsTaken => Ending is null && !LacksMemory;
}

/// <summary>The time that a try to open has. It belongs to whoever opens.</summary>
internal interface IOpeningTime
{
    /// <summary>The credential is asked in the middle of the try. Its time does not count (decision 0110, point 4). If this fails, the try's time runs on.</summary>
    public void StandStill();

    /// <summary>The try waits for the credential no longer, and the rest of its time goes on.</summary>
    public void GoOn();
}
