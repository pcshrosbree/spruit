using Azure.Core;

namespace Spruit.EventHubs.Tokens;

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

    /// <summary>The token that is held had already run out when it came.</summary>
    private bool _cameRunOut;

    /// <summary>How often the service has refused the token that was held.</summary>
    private long _refusals;

    /// <summary>When the present pause began, on the clock's own count. Null if there is none.</summary>
    private long? _pausesFrom;

    /// <summary>There is a token with enough time left.</summary>
    public bool IsFresh => Left >= LeastLeft;

    /// <summary>There is a token. It has not run out, and the service has not refused it.</summary>
    public bool IsValid => Left > TimeSpan.Zero;

    /// <summary>The token had already run out when it came, and the service has not refused it.</summary>
    public bool CameRunOut
    {
        get
        {
            lock (_gate)
            {
                return _cameRunOut && !_isRefused;
            }
        }
    }

    /// <summary>The last token, also if the service has refused it. Null if none has come yet.</summary>
    public string? Token
    {
        get
        {
            lock (_gate)
            {
                return _held?.Token;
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

    /// <summary>A fetch compares this with what it was at the start: if the service has refused a token meanwhile, the fetch is needed, for good.</summary>
    public long Refusals
    {
        get
        {
            lock (_gate)
            {
                return _refusals;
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
    public void Hold(AccessToken token)
    {
        lock (_gate)
        {
            bool hasRunOut = token.ExpiresOn <= clock.GetUtcNow();
            bool isTaken = !IsValid || !hasRunOut;
            if (isTaken)
            {
                _held = token;
                _isRefused = false;
                _cameRunOut = hasRunOut;
            }
            if (!isTaken || !IsFresh)
            {
                BeginPause();
            }
        }
    }

    /// <summary>
    /// The service has refused this token, so each look finds none from now on (decision 0124). If a newer one has come meanwhile, nothing
    /// changes. The token is only marked: a try that has leave to go had its look before, and still goes out with it. Without it, that try
    /// would fail for want of a token although nobody has asked the credential.
    /// </summary>
    public void Refuse(string token)
    {
        lock (_gate)
        {
            if (!_isRefused && string.Equals(_held?.Token, token, StringComparison.Ordinal))
            {
                _isRefused = true;
                _refusals++;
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
