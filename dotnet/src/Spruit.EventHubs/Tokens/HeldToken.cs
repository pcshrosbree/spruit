using System.Runtime.InteropServices;
using Azure.Core;

namespace Spruit.EventHubs.Tokens;

/// <summary>What there is of a token at one moment.</summary>
internal enum TokenState
{
    /// <summary>None has come yet, or the service has refused it.</summary>
    None,

    /// <summary>It has run out by this machine's clock, and nobody has refused it.</summary>
    RunOut,

    /// <summary>It can be used.</summary>
    Valid,
}

/// <summary>A token as a try takes it with it. It is no record, since a record shows what it holds to whoever prints it.</summary>
/// <param name="text">The token.</param>
/// <param name="number">Its number, by which it is known if the service refuses it.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly struct TokenOfTry(string text, long number)
{
    public string Text => text;

    public long Number => number;
}

/// <summary>The token with which tries go out, for one service, and the pause between two attempts to renew it.</summary>
/// <param name="clock">Tells the time of day, by which a token ends.</param>
internal sealed class HeldToken(TimeProvider clock)
{
    /// <summary>With less time than this left, Spruit fetches a new token before the next try.</summary>
    public static readonly TimeSpan LeastLeft = TimeSpan.FromMinutes(5);

    /// <summary>After an attempt that brought no better token, the next one begins no sooner than this (decision 0107, points 4 and 5).</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private AccessToken? _held;

    /// <summary>The service has refused the token that is held.</summary>
    private bool _isRefused;

    /// <summary>The number of the token that is held. A later one has a higher number.</summary>
    private long _number;

    /// <summary>When the present pause began, on the clock's own count. Null if there is none.</summary>
    private long? _pausesFrom;

    /// <summary>There is a token with enough time left.</summary>
    public bool IsFresh => Left >= LeastLeft;

    /// <summary>There is a token. It has not run out, and the service has not refused it.</summary>
    public bool IsValid => Left > TimeSpan.Zero;

    /// <summary>The token and its number, in one look. Another request can bring the next one, or have this one refused, between two.</summary>
    public (TokenState State, long Number) Look()
    {
        lock (_gate)
        {
            TokenState state = Left switch
            {
                null => TokenState.None,
                { } left when left > TimeSpan.Zero => TokenState.Valid,
                _ => TokenState.RunOut,
            };
            return (state, _number);
        }
    }

    /// <summary>
    /// The last token and its number, in one look, also if the service has refused it. Null if none has come yet. A try keeps both until its end, whatever is held by
    /// then.
    /// </summary>
    public TokenOfTry? ForTry
    {
        get
        {
            lock (_gate)
            {
                return _held is { } held ? new TokenOfTry(held.Token, _number) : null;
            }
        }
    }

    /// <summary>The time until the token runs out. Null if there is none, or the service has refused it.</summary>
    public TimeSpan? Left
    {
        get
        {
            lock (_gate)
            {
                return _held is { } held && !_isRefused ? held.ExpiresOn - clock.GetUtcNow() : null;
            }
        }
    }

    /// <summary>No fetch is due: the token has enough time left, or it is good, and the pause after an attempt is not over.</summary>
    public bool IsEnough
    {
        get
        {
            // Another request can bring a token or begin a pause meanwhile. Both are looked at in one moment.
            lock (_gate)
            {
                bool isPausing = _pausesFrom is { } from && clock.GetElapsedTime(from) < Pause;
                return IsFresh || (IsValid && isPausing);
            }
        }
    }

    /// <summary>
    /// Keeps a token. One that comes with little time left is used too, but the next attempt comes only after a pause. One that has already
    /// run out never takes the place of a good one: then the attempt has brought nothing (decision 0124).
    /// </summary>
    /// <param name="token">The token.</param>
    /// <param name="number">Its number. A later one has a higher number.</param>
    /// <param name="cameAt">When the credential gave it, on the clock's own count. A pause counts from there (ITEM-24).</param>
    public void Hold(AccessToken token, long number, long cameAt)
    {
        lock (_gate)
        {
            bool hasRunOut = token.ExpiresOn <= clock.GetUtcNow();
            bool isTaken = !IsValid || !hasRunOut;
            if (isTaken)
            {
                _held = token;
                _isRefused = false;
                _number = number;
            }
            if (!isTaken || !IsFresh)
            {
                _pausesFrom = cameAt;
            }
        }
    }

    /// <summary>
    /// The service has refused this token, so each look finds none from now on (decision 0124). If a newer one has come meanwhile, nothing
    /// changes. The token is only marked: a try that has leave to go had its look before, and still goes out with it. Without it, that try
    /// would fail for want of a token although nobody has asked the credential.
    /// </summary>
    /// <param name="number">
    /// The number of the token with which the try went out. The text would not do: a credential can give the same one again, and a refusal that comes late says nothing
    /// about that.
    /// </param>
    public void Refuse(long number)
    {
        lock (_gate)
        {
            _isRefused |= number == _number;
        }
    }

    /// <summary>
    /// A token that nobody uses, since the strategy threw when it heard of it. If it had little time left, or none, the pause begins all the same: it counts
    /// from when the credential gave it.
    /// </summary>
    public void PassOver(AccessToken token, long cameAt)
    {
        lock (_gate)
        {
            if (token.ExpiresOn - clock.GetUtcNow() < LeastLeft)
            {
                _pausesFrom = cameAt;
            }
        }
    }

    /// <summary>The next attempt begins no sooner than after the pause.</summary>
    public void BeginPause()
    {
        lock (_gate)
        {
            _pausesFrom = clock.GetTimestamp();
        }
    }
}
