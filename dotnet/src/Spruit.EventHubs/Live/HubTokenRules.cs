using System.Runtime.InteropServices;
using Azure.Core;

namespace Spruit.EventHubs.Live;

/// <summary>One moment, on both clocks. A token ends by the time of day, which somebody can set anew. Waits go by the other one.</summary>
/// <param name="Elapsed">Since the hub was opened.</param>
/// <param name="Day">The time of day.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct HubMoment(TimeSpan Elapsed, DateTimeOffset Day);

/// <summary>
/// A token for the hub. What a renewal has reached with it is no part of it: openings use the same one, and the credential can give it again. It is no
/// record, since a record shows what it holds to whoever prints it.
/// </summary>
/// <param name="token">The token.</param>
internal sealed class HubToken(AccessToken token)
{
    public AccessToken Token => token;

    public DateTimeOffset RunsOutAt => token.ExpiresOn;

    /// <summary>The hub has refused it at an opening. It never counts again. If the credential gives the same text after that, it is another token.</summary>
    public bool IsRefused { get; set; }

    public TimeSpan LeftAt(HubMoment now) => token.ExpiresOn - now.Day;

    /// <summary>It has the same text, also if it came with another answer of the credential.</summary>
    public bool IsSameAs(HubToken? other) =>
        other is not null && string.Equals(token.Token, other.Token.Token, StringComparison.Ordinal);
}

/// <summary>One connection, as far as the rules go. Only <see cref="HubTokenRules"/> changes it.</summary>
internal class HubSeatState
{
    /// <summary>So many notes fit without asking for memory. If there were more, the oldest one goes, and its token could go out again a little early.</summary>
    public const int MostInVain = 16;

    /// <summary>The token that the hub took last on this connection.</summary>
    public HubToken? Taken { get; set; }

    /// <summary>What is being handed over on it now.</summary>
    public HubHandOver? Current { get; set; }

    /// <summary>The receivers of the hub that are open on it.</summary>
    public List<HubReceiving> Receiving { get; } = [];

    /// <summary>So many are. It is counted each time.</summary>
    public virtual int Receivers => Receiving.Count;

    /// <summary>The connection is over, so nothing goes out on it any more.</summary>
    public bool IsOver { get; set; }

    /// <summary>
    /// The renewal has handed these over in vain, and when that ended, the oldest first. A note stays after the pause: the hub can take such a token later on
    /// another connection, and then it matters that it was in vain here.
    /// </summary>
    public List<(HubToken Token, TimeSpan EndedAt)> InVain { get; } = new(MostInVain);

    /// <summary>The number of the last attempt whose token was in vain here. Numbers begin with one.</summary>
    public int LastAttemptInVain { get; set; }

    public TimeSpan? InVainAt(HubToken token)
    {
        foreach ((HubToken one, TimeSpan endedAt) in InVain)
        {
            if (one.IsSameAs(token))
            {
                return endedAt;
            }
        }
        return null;
    }
}

/// <summary>What an opening has to do about its token on a connection.</summary>
internal enum HubAdmission
{
    /// <summary>The connection may read the hub already.</summary>
    NotNeeded,

    /// <summary>To begin a hand-over. It is reserved.</summary>
    Begin,

    /// <summary>To wait for the hand-over that is under way: it is the same token.</summary>
    Join,

    /// <summary>To wait until the hand-over of another token is over, and to ask again.</summary>
    WaitForAnother,

    /// <summary>The hub has refused this token meanwhile, and there is no other one. It does not go out again.</summary>
    IsRefused,

    /// <summary>The connection is over.</summary>
    IsOver,
}

/// <summary>How a hand-over ended.</summary>
internal enum HubHandOverEnd
{
    Taken,

    Refused,

    /// <summary>For any other reason, or for none that is known: it can have been given up.</summary>
    Failed,

    /// <summary>There was not enough memory for it. That is no failed attempt to renew, but it ends all receivers if the renewal waited for it.</summary>
    LacksMemory,
}

/// <summary>
/// All that is decided about a hub's token: which one is held, when to renew it, and on which connection it goes out next (decision 0110, points
/// 14 and 18).
/// </summary>
/// <remarks>
/// It has no clock, calls nobody and is not for several threads at once: whoever uses it holds one lock for each step. What is due follows from the
/// state alone and is not kept anywhere, so nothing that is due can be out of date.
/// <para>
/// A renewal is an <em>attempt</em>, with a token, an end and a number of its own. Its token is not held before the hub has taken it on some connection.
/// Then the attempt is over, and every connection with a receiver should have the held token. If the attempt ends without that, nothing of it is left but
/// the pause.
/// </para>
/// <para>
/// Only a new token and a new hand-over need memory. Every other step goes without, since a lack of memory can be what it follows from, and since it can
/// be made on a timer's thread, where an exception would end the whole program.
/// </para>
/// </remarks>
internal sealed class HubTokenRules
{
    /// <summary>With less time than this left, the token is renewed.</summary>
    public static readonly TimeSpan LeastLeft = TimeSpan.FromMinutes(5);

    /// <summary>After an attempt that has brought nothing, or a hand-over in vain, the next one begins no sooner than this.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(30);

    /// <summary>So long the renewal waits for one hand-over that it repeats, and so long an attempt lasts that no fetch began.</summary>
    public static readonly TimeSpan LongestHandOver = TimeSpan.FromSeconds(30);

    private enum Standing
    {
        /// <summary>An opening has fetched it, and the hub has not taken it anywhere yet.</summary>
        Untried,

        /// <summary>The hub has taken it on some connection.</summary>
        Taken,

        /// <summary>An attempt with it has brought nothing. Openings go on using it.</summary>
        InVain,
    }

    private readonly List<HubSeatState> _seats = [];
    private Standing _standing;

    /// <summary>A receiver has been open since the held token came.</summary>
    private bool _hasReceived;
    private TimeSpan _attemptEndsAt;
    private int _attemptNumber;
    private TimeSpan? _pausesUntil;

    /// <summary>The attempt's token came with little time left, so there is a pause until then. It goes with the attempt if memory was lacking for that.</summary>
    private TimeSpan? _attemptPausesUntil;

    /// <summary>Memory was lacking for the attempt, and since then only openings keep it. So it is no failed one when it ends.</summary>
    private bool _isForOpeningsAlone;

    /// <summary>A renewal has ended in vain, and its pause begins with the next look: whoever noted the end may not have known when it was.</summary>
    private bool _owesPause;

    /// <summary>
    /// Set for as long as a step runs. If it is still set when the next one begins, that one has not been finished: by a mistake of Spruit's own, or since nobody
    /// knew the moment. Nobody could say then what was worked out and what was not, so the notes are thrown away first.
    /// </summary>
    private bool _isInStep;

    /// <summary>
    /// The connections on which the hub is read. One that is over stays until nothing is being handed over on it any more: a no elsewhere has to reach the token
    /// there, and whoever waits has to be found.
    /// </summary>
    public IReadOnlyList<HubSeatState> Seats => _seats;

    /// <summary>
    /// The renewal has stopped by a mistake of Spruit's own. Nothing is due for it, and it waits for nothing, until a receiver opens. Openings go on as always.
    /// </summary>
    public bool IsStopped { get; private set; }

    /// <summary>The token with which connections are opened. It can have run out. Null if none has come yet, or the hub has refused it.</summary>
    public HubToken? Held { get; private set; }

    /// <summary>The token of the attempt to renew that is under way. Null if none is.</summary>
    public HubToken? Attempt { get; private set; }

    /// <summary>The renewal that is under way. Null if none is.</summary>
    public HubRenewal? Renewal { get; private set; }

    /// <summary>The hub was closed. Nothing is due any more, and nothing changes.</summary>
    public bool IsClosed { get; private set; }

    /// <summary>So many receivers of the hub are open, on all connections.</summary>
    public int Receivers
    {
        get
        {
            int all = 0;
            foreach (HubSeatState seat in _seats)
            {
                all += seat.Receivers;
            }
            return all;
        }
    }

    /// <summary>Somebody receives from the hub. This is a fact, and to look at it cannot fail.</summary>
    public bool IsReceiving
    {
        get
        {
            foreach (HubSeatState seat in _seats)
            {
                if (seat.Receiving.Count > 0)
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>A step begins. If the last one was not finished, the notes are written anew first.</summary>
    private void Enter()
    {
        if (_isInStep)
        {
            WriteAnew();
        }
        _isInStep = true;
    }

    /// <summary>A step is finished, unless nobody knew the moment.</summary>
    private void Finish(HubMoment? now)
    {
        SettleAt(now);
        _isInStep = now is null;
    }

    private void SettleAt(HubMoment? now)
    {
        if (now is { } moment)
        {
            Settle(moment, lacksMemory: false);
        }
    }

    /// <summary>The token for an opening, if there is a good one: the held one, or else the one that a renewal has just brought.</summary>
    public HubToken? GoodAt(HubMoment now)
    {
        Settle(now);
        return GoodNow(now);
    }

    private HubToken? GoodNow(HubMoment now) =>
        IsValid(Held, now) ? Held
        : IsValid(Attempt, now) ? Attempt
        : null;

    private static bool IsValid(HubToken? token, HubMoment now) =>
        token is { IsRefused: false } && token.LeftAt(now) > TimeSpan.Zero;

    /// <summary>A connection for this hub. It has taken no token yet. If it is over by now, nothing changes.</summary>
    public void AddSeat(HubSeatState seat)
    {
        if (!seat.IsOver)
        {
            _seats.Add(seat);
        }
    }

    /// <summary>The connection is over, and the renewal waits for nothing on it. What the hub has answered by then still counts.</summary>
    /// <param name="seat">The connection.</param>
    /// <param name="now">When. Null if nobody knows: then it is noted all the same.</param>
    public void EndSeat(HubSeatState seat, HubMoment? now)
    {
        if (seat.IsOver)
        {
            return;
        }
        Enter();
        seat.IsOver = true;
        seat.Receiving.Clear();
        if (seat.Current is { } current)
        {
            LeaveBackground(current);
        }
        else
        {
            _seats.Remove(seat);
        }
        Finish(now);
    }

    /// <summary>A receiver is open on this connection. If the renewal had stopped, it goes on from here. If this fails, nothing of it stays.</summary>
    /// <returns>False if the connection is over or the hub was closed. Then it does not count: its end is on its way.</returns>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    public bool AddReceiver(HubSeatState seat, HubReceiving receiving, HubMoment now)
    {
        if (seat.IsOver || IsClosed)
        {
            return false;
        }
        seat.Receiving.EnsureCapacity(seat.Receiving.Count + 1);
        Enter();
        bool wasStopped = IsStopped;
        bool isOpen = false;
        seat.Receiving.Add(receiving);
        IsStopped = false;
        try
        {
            Settle(now, lacksMemory: false);
            isOpen = true;
        }
        finally
        {
            if (!isOpen)
            {
                seat.Receiving.Remove(receiving);
                IsStopped = wasStopped;
            }
        }
        // Only now: if it had not opened, memory would still have been lacking for all that is under way.
        _isForOpeningsAlone = false;
        if (Renewal is { } renewal)
        {
            renewal.IsForNobody = false;
        }
        _isInStep = false;
        return true;
    }

    /// <summary>One of them is over. With the last one, the renewal has nothing to do there any more.</summary>
    /// <param name="seat">The connection.</param>
    /// <param name="receiving">It. If it does not count any more, nothing changes.</param>
    /// <param name="now">When. Null if nobody knows: then it is noted all the same.</param>
    public void RemoveReceiver(HubSeatState seat, HubReceiving receiving, HubMoment? now)
    {
        if (!seat.Receiving.Contains(receiving))
        {
            return;
        }
        Enter();
        try
        {
            SettleAt(now);
        }
        finally
        {
            seat.Receiving.Remove(receiving);
            if (seat is { Receiving.Count: 0, Current: { } current })
            {
                LeaveBackground(current);
            }
        }
        Finish(now);
    }

    /// <summary>All receivers go at once for a lack of memory, and are told. That is no failed attempt, so no pause begins. It needs no memory itself.</summary>
    /// <param name="now">When. Null if nobody knows: then it is noted all the same.</param>
    public void DropReceivers(HubMoment? now)
    {
        Enter();
        try
        {
            SettleAt(now);
        }
        finally
        {
            DropAll();
        }
        if (now is { } moment)
        {
            Settle(moment, lacksMemory: true);
            _isInStep = false;
        }
    }

    private void DropAll()
    {
        _isForOpeningsAlone = true;
        if (Renewal is { } renewal)
        {
            renewal.IsForNobody = true;
        }
        foreach (HubSeatState seat in _seats)
        {
            foreach (HubReceiving receiving in seat.Receiving)
            {
                receiving.Tell();
            }
            seat.Receiving.Clear();
            if (seat.Current is { } current)
            {
                LeaveBackground(current);
            }
        }
    }

    /// <summary>A renewal begins. None is under way.</summary>
    public void RenewalBegins(HubRenewal renewal) => Renewal = renewal;

    /// <summary>The credential has given this token, before an opening or for the renewal.</summary>
    /// <param name="given">It.</param>
    /// <param name="deliverBy">Until then the attempt lasts, if it is the renewal's.</param>
    /// <param name="now">When it came.</param>
    /// <param name="renewal">The renewal that had a part in that fetch. If it is no longer the one that is under way, the token came for the openings alone.</param>
    /// <returns>The token as the rules know it.</returns>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    public HubToken TokenCame(AccessToken given, TimeSpan deliverBy, HubMoment now, HubRenewal? renewal = null)
    {
        HubToken token = new(given);
        if (IsClosed)
        {
            return token;
        }
        Enter();
        bool cameForIt = renewal is not null && ReferenceEquals(renewal, Renewal);
        // The renewal can have stopped since this fetch began. An opening still waits for the token, so it comes for that alone.
        bool isRenewal = cameForIt && !IsStopped;
        // One that has run out and came for openings alone is theirs. It is held only if the hub takes it, and it holds no renewal back.
        bool isOfUse = isRenewal
            ? Held is null || token.RunsOutAt > Held.RunsOutAt
            : !IsValid(Held, now) && IsValid(token, now);
        if (!isOfUse)
        {
            Settle(now, lacksMemory: false);
            _isInStep = false;
            return token;
        }
        if (IsTakenSomewhere(token))
        {
            Hold(token, Standing.Taken, now);
        }
        else if (isRenewal)
        {
            // An opening's token can be in an attempt since this fetch began. This one runs out later.
            EndAttempt(now.Elapsed);
            BeginAttempt(token, deliverBy);
        }
        else
        {
            Hold(token, Standing.Untried, now);
        }
        Settle(now, lacksMemory: false);
        if (token.LeftAt(now) < LeastLeft)
        {
            if (ReferenceEquals(Attempt, token))
            {
                _attemptPausesUntil = Plus(now.Elapsed, Pause);
            }
            else
            {
                PauseFrom(now.Elapsed);
            }
        }
        if (cameForIt && renewal is not null)
        {
            // Only here: if this step breaks off, the token is lost, and the renewal has brought nothing.
            renewal.HasBrought = true;
        }
        _isInStep = false;
        return token;
    }

    /// <summary>This renewal is over, whatever came of it. If it is not the one that is under way, nothing changes.</summary>
    /// <param name="renewal">It.</param>
    /// <param name="now">When. Null if nobody knows: then its pause begins with the next look.</param>
    public void RenewalIsOver(HubRenewal renewal, HubMoment? now)
    {
        if (!ReferenceEquals(renewal, Renewal))
        {
            return;
        }
        Enter();
        Renewal = null;
        _owesPause |= renewal is { HasBrought: false, HasRunOut: false, IsForNobody: false };
        Finish(now);
    }

    /// <summary>An opening needs the hub to have a token on this connection. This is asked again after each wait.</summary>
    /// <param name="seat">The connection.</param>
    /// <param name="token">The token of this try. If it is of no use any more and there is a good one, it becomes that one.</param>
    /// <param name="now">When.</param>
    /// <param name="handOver">What to begin or to wait for.</param>
    /// <param name="hadRunOut">The token was fetched for this try, and had run out when it came. The hub decides about it, whatever it took here before.</param>
    /// <remarks>If this fails, nothing is reserved, and the opening is not counted.</remarks>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    public HubAdmission Admit(
        HubSeatState seat,
        ref HubToken token,
        HubMoment now,
        out HubHandOver? handOver,
        bool hadRunOut = false
    )
    {
        Enter();
        HubAdmission admission = Decide(seat, ref token, now, out handOver, hadRunOut);
        _isInStep = false;
        return admission;
    }

    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private HubAdmission Decide(
        HubSeatState seat,
        ref HubToken token,
        HubMoment now,
        out HubHandOver? handOver,
        bool hadRunOut
    )
    {
        handOver = null;
        Settle(now, lacksMemory: false);
        if (IsClosed || seat.IsOver)
        {
            return HubAdmission.IsOver;
        }
        if (!IsValid(token, now) && GoodNow(now) is { } good)
        {
            token = good;
        }
        if (token.IsRefused)
        {
            return HubAdmission.IsRefused;
        }
        bool isForTheHub = hadRunOut && token.LeftAt(now) <= TimeSpan.Zero;
        if (IsServed(seat, token) && !isForTheHub)
        {
            return HubAdmission.NotNeeded;
        }
        if (seat.Current is { } current)
        {
            handOver = current;
            // A token that was refused meanwhile can come from the credential again. Then it goes out once more, and not with that hand-over.
            if (!current.Token.IsSameAs(token) || current.Token.IsRefused || current.IsGivenUp)
            {
                return HubAdmission.WaitForAnother;
            }
            current.Openings++;
            return HubAdmission.Join;
        }
        HubHandOver made = Make(seat, token);
        made.Openings = 1;
        bool isReserved = false;
        handOver = seat.Current = made;
        try
        {
            // If the renewal would hand it over here now, it waits for this too, from the same step on.
            Settle(now, lacksMemory: false);
            isReserved = true;
        }
        finally
        {
            if (!isReserved)
            {
                // Nobody would ever begin it.
                seat.Current = null;
            }
        }
        return HubAdmission.Begin;
    }

    /// <summary>All that is asked of memory for a hand-over. The notes are whole at this moment, so if memory is lacking, they stay as they are.</summary>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private HubHandOver Make(HubSeatState seat, HubToken token)
    {
        _isInStep = false;
        HubHandOver made = new(seat, token);
        _isInStep = true;
        return made;
    }

    /// <summary>This hand-over has not ended yet.</summary>
    public static bool IsUnderWay(HubHandOver handOver) => ReferenceEquals(handOver.Seat.Current, handOver);

    /// <summary>An opening waits no longer for this hand-over. If that has ended by now, nothing changes.</summary>
    /// <param name="handOver">It.</param>
    /// <param name="now">When. Null if nobody knows: then it is noted all the same.</param>
    public void LeaveOpening(HubHandOver handOver, HubMoment? now)
    {
        if (!IsUnderWay(handOver))
        {
            return;
        }
        Enter();
        try
        {
            SettleAt(now);
        }
        finally
        {
            handOver.Openings--;
            GiveUpIfNobodyWaits(handOver);
        }
        Finish(now);
    }

    /// <summary>
    /// A hand-over has ended. This is said once for each. After it, <see cref="HubHandOver.BackgroundUntil"/> says whether the renewal waited for it to the end.
    /// </summary>
    /// <remarks>Whoever calls the hub stops listening when the hand-over is given up. An answer that was there before that still counts.</remarks>
    /// <param name="handOver">It.</param>
    /// <param name="end">What the hub has said, or why it has said nothing.</param>
    /// <param name="now">When. Null if nobody knows: then what the hub has said is noted all the same.</param>
    public void HandOverEnded(HubHandOver handOver, HubHandOverEnd end, HubMoment? now)
    {
        HubToken token = handOver.Token;
        if (IsClosed)
        {
            IsOverThere(handOver.Seat);
            return;
        }
        Enter();
        bool isHeldNow = false;
        try
        {
            if (end is not HubHandOverEnd.Taken)
            {
                // Its time can be over, or it can have been due to be repeated here before this end, and nobody has looked since. A yes counts before that.
                SettleAt(now);
            }
        }
        finally
        {
            IsOverThere(handOver.Seat);
            if (end is HubHandOverEnd.Taken)
            {
                isHeldNow = NoteYes(handOver.Seat, token);
            }
            else if (end is HubHandOverEnd.Refused && handOver.Openings > 0)
            {
                NoteNo(token);
            }
            else if (end is HubHandOverEnd.LacksMemory && handOver.BackgroundUntil is not null)
            {
                DropAll();
            }
        }
        if (now is { } moment)
        {
            Follow(handOver, end, isHeldNow, moment);
            Finish(moment);
        }
    }

    /// <summary>What follows from the end of a hand-over for the attempt, and for what was in vain.</summary>
    private void Follow(HubHandOver handOver, HubHandOverEnd end, bool isHeldNow, HubMoment now)
    {
        HubToken token = handOver.Token;
        if (end is HubHandOverEnd.Taken)
        {
            if (!token.IsRefused && token.IsSameAs(Attempt))
            {
                // For whom it went out does not matter.
                Attempt = null;
            }
            else if (isHeldNow)
            {
                EndAttemptIfOlder(now);
            }
            return;
        }
        if (end is HubHandOverEnd.LacksMemory)
        {
            Settle(now, lacksMemory: true);
            return;
        }
        if (handOver.BackgroundUntil is not null)
        {
            NoteInVain(handOver.Seat, token, now.Elapsed);
        }
        if (end is HubHandOverEnd.Refused && handOver.Openings > 0)
        {
            LeaveAllInVain(token, now.Elapsed);
            if (Attempt is { IsRefused: true })
            {
                EndAttempt(now.Elapsed);
            }
        }
    }

    /// <summary>Nothing is being handed over on this connection any more.</summary>
    private void IsOverThere(HubSeatState seat)
    {
        seat.Current = null;
        if (seat.IsOver)
        {
            _seats.Remove(seat);
        }
    }

    /// <summary>Closes the hub, and forgets every token. Whoever waits is told by whoever closes it.</summary>
    public void Close()
    {
        IsClosed = true;
        (Held, Attempt) = (null, null);
        foreach (HubSeatState seat in _seats)
        {
            seat.Receiving.Clear();
            seat.Taken = null;
            seat.InVain.Clear();
            if (seat.Current is { } current)
            {
                (current.BackgroundUntil, current.IsGivenUp) = (null, true);
            }
        }
    }

    /// <summary>
    /// A mistake of Spruit's own was made in the renewal. So that stops until a receiver opens, and the notes are written anew. If its fetch is under way, it has to
    /// leave that.
    /// </summary>
    public void StopRenewing()
    {
        if (IsClosed)
        {
            return;
        }
        IsStopped = true;
        if (Renewal is { } renewal)
        {
            renewal.HasToLeave = true;
        }
        WriteAnew();
        _isInStep = false;
    }

    /// <summary>
    /// The clean start after a mistake of Spruit's own: the notes are thrown away and written anew from what is certain, which is the held token and what each
    /// connection has taken. Of an attempt nothing is left but its pause: without that, one mistake after the other could ask the credential again and again.
    /// </summary>
    /// <remarks>
    /// It needs no memory, looks at no clock and counts nobody: each of those can be what has failed. What is noted at the renewal stays, and so do a pause and the
    /// hand-overs, with the openings that wait for them.
    /// </remarks>
    private void WriteAnew()
    {
        if (IsClosed)
        {
            return;
        }
        bool goesWithTheAttempt = Attempt is not null && _isForOpeningsAlone;
        if (_attemptPausesUntil is { } until && !goesWithTheAttempt)
        {
            PauseUntil(until);
        }
        (Attempt, _attemptPausesUntil) = (null, null);
        (_isForOpeningsAlone, _hasReceived) = (false, false);
        foreach (HubSeatState seat in _seats)
        {
            seat.InVain.Clear();
            seat.LastAttemptInVain = 0;
            if (seat.Current is { } current)
            {
                LeaveBackground(current);
            }
            if (
                seat is { IsOver: false, Taken: { IsRefused: false } taken }
                && (Held is not { } held || taken.RunsOutAt > held.RunsOutAt)
            )
            {
                Held = taken;
            }
        }
        _standing = Held is { } old && IsTakenSomewhere(old) ? Standing.Taken : Standing.Untried;
    }

    /// <summary>A renewal is due. The caller says first that it begins, and then begins its fetch.</summary>
    public bool IsRenewalDue(HubMoment now) => RenewalDueIn(now) <= TimeSpan.Zero;

    /// <summary>
    /// The renewal that has begun is still of use. Between its beginning and its place in the fetch, an opening can have brought a token, or the last
    /// receiver can have gone.
    /// </summary>
    public bool IsRenewalNeeded(HubMoment now)
    {
        Settle(now);
        return NextAttemptIn(now) <= TimeSpan.Zero;
    }

    /// <summary>Reserves one hand-over that is due for the renewal, as the last act of this step. Null if none is.</summary>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    public HubHandOver? TakeDue(HubMoment now)
    {
        Enter();
        Settle(now, lacksMemory: false);
        HubHandOver? due = null;
        foreach (HubSeatState seat in _seats)
        {
            if (seat.Current is null && Wanted is { } token && MayGoIn(seat, token, now) <= TimeSpan.Zero)
            {
                due = Make(seat, token);
                due.BackgroundUntil = WaitsUntil(now);
                seat.Current = due;
                break;
            }
        }
        _isInStep = false;
        return due;
    }

    /// <summary>How long it is until something is due by the time alone. Null if nothing is.</summary>
    public TimeSpan? NextIn(HubMoment now)
    {
        TimeSpan? next = RenewalDueIn(now);
        if (Attempt is not null)
        {
            Consider(Minus(_attemptEndsAt, now.Elapsed));
        }
        foreach (HubSeatState seat in _seats)
        {
            Consider(seat.Current?.BackgroundUntil is { } until ? Minus(until, now.Elapsed) : null);
            if (Wanted is { } token && (seat.Current is null || CanJoin(seat, token)))
            {
                Consider(MayGoIn(seat, token, now));
            }
        }
        return next;

        void Consider(TimeSpan? due) => next = due is null || next < due ? next : due;
    }

    /// <summary>
    /// The token that every connection with an open receiver should have. One that was never in an attempt goes out in one first. Null too if the renewal has stopped.
    /// </summary>
    private HubToken? Wanted =>
        IsStopped ? null
        : Attempt is not null ? Attempt
        : _standing is Standing.Untried ? null
        : Held;

    /// <summary>The hub has taken this token there, or one that lasts longer, and has not refused it at an opening since.</summary>
    private static bool IsServed(HubSeatState seat, HubToken token) =>
        seat.Taken is { IsRefused: false } taken && (taken.IsSameAs(token) || taken.RunsOutAt > token.RunsOutAt);

    /// <summary>An opening hands this very token over there, and the renewal does not wait for that yet.</summary>
    private static bool CanJoin(HubSeatState seat, HubToken token) =>
        seat.Current is { BackgroundUntil: null, IsGivenUp: false, Token.IsRefused: false } current
        && current.Token.IsSameAs(token);

    private bool IsTakenSomewhere(HubToken token)
    {
        foreach (HubSeatState seat in _seats)
        {
            if (seat is { IsOver: false, Taken: { IsRefused: false } taken } && taken.IsSameAs(token))
            {
                return true;
            }
        }
        return false;
    }

    private void BeginAttempt(HubToken token, TimeSpan endsAt)
    {
        (Attempt, _attemptEndsAt, _isForOpeningsAlone) = (token, endsAt, false);
        if (_attemptPausesUntil is { } until)
        {
            PauseUntil(until);
            _attemptPausesUntil = null;
        }
        _attemptNumber++;
    }

    /// <summary>
    /// The attempt has brought nothing, and only the pause is left of it, or nothing at all if memory was lacking. Whatever is still under way, the renewal waits
    /// for no longer.
    /// </summary>
    /// <param name="at">When that was. Whoever looks can be late: it has not lasted longer than its own time.</param>
    private void EndAttempt(TimeSpan at)
    {
        if (Attempt is not { } token)
        {
            return;
        }
        at = at < _attemptEndsAt ? at : _attemptEndsAt;
        LeaveAllInVain(token, at);
        Attempt = null;
        if (token.IsSameAs(Held))
        {
            _standing = Standing.InVain;
        }
        if (_isForOpeningsAlone)
        {
            _attemptPausesUntil = null;
        }
        else
        {
            PauseFrom(at);
        }
    }

    private void Hold(HubToken token, Standing standing, HubMoment now)
    {
        (Held, _standing, _hasReceived) = (token, standing, false);
        EndAttemptIfOlder(now);
    }

    /// <summary>A token that runs out no later than the held one is none.</summary>
    private void EndAttemptIfOlder(HubMoment now)
    {
        if (Attempt is { } attempt && attempt.RunsOutAt <= Held?.RunsOutAt)
        {
            EndAttempt(now.Elapsed);
        }
    }

    /// <summary>The hub has taken this token there. That is certain, also if the connection is over by now.</summary>
    /// <returns>It is the held one from now on.</returns>
    private bool NoteYes(HubSeatState seat, HubToken token)
    {
        seat.Taken = token;
        if (token.IsRefused)
        {
            return false;
        }
        if (Held is not { } held || token.RunsOutAt > held.RunsOutAt)
        {
            (Held, _standing, _hasReceived) = (token, Standing.Taken, false);
            return true;
        }
        if (held.IsSameAs(token))
        {
            _standing = Standing.Taken;
        }
        return false;
    }

    /// <summary>The hub has refused this token at an opening. It is no longer held, and is handed over nowhere again.</summary>
    private void NoteNo(HubToken token)
    {
        MarkRefused(token);
        if (Held is { IsRefused: true })
        {
            Held = null;
        }
    }

    /// <summary>Marks this token, and each one with the same text: it can come from another answer of the credential.</summary>
    private void MarkRefused(HubToken token)
    {
        token.IsRefused = true;
        foreach (HubSeatState seat in _seats)
        {
            if (seat.Taken is { } taken && taken.IsSameAs(token))
            {
                taken.IsRefused = true;
            }
            if (seat.Current is { } current && current.Token.IsSameAs(token))
            {
                // It can come from another answer of the credential. A yes to it lets that connection read, and no more.
                current.Token.IsRefused = true;
            }
        }
        if (Attempt is { } attempt && attempt.IsSameAs(token))
        {
            attempt.IsRefused = true;
        }
        if (Held is { } held && held.IsSameAs(token))
        {
            held.IsRefused = true;
        }
    }

    private void PauseFrom(TimeSpan at) => PauseUntil(Plus(at, Pause));

    private void PauseUntil(TimeSpan until) => _pausesUntil = _pausesUntil is { } old ? Later(old, until) : until;

    /// <summary>
    /// What follows from the state and the time by itself. Every step does this after, and before too if what is over by the time alone matters for it. Whoever wants to know which hand-overs are given up by now
    /// does it first.
    /// </summary>
    public void Settle(HubMoment now)
    {
        Enter();
        Settle(now, lacksMemory: false);
        _isInStep = false;
    }

    /// <param name="now">This moment.</param>
    /// <param name="lacksMemory">There was not enough memory. If no receiver is left, the attempt that is under way does not fail any more.</param>
    private void Settle(HubMoment now, bool lacksMemory)
    {
        if (IsClosed)
        {
            return;
        }
        if (_owesPause)
        {
            _owesPause = false;
            PauseFrom(now.Elapsed);
        }
        _isForOpeningsAlone |= lacksMemory && Receivers == 0;
        if (Attempt is not null && _attemptEndsAt <= now.Elapsed)
        {
            EndAttempt(_attemptEndsAt);
        }
        else if (Attempt is { } attempt && !CanBeTaken(attempt))
        {
            EndAttempt(now.Elapsed);
        }
        _hasReceived |= Receivers > 0;
        if (
            Receivers == 0
            && _hasReceived
            && _standing is not Standing.Taken
            && Held is { } unwanted
            && !IsAwaited(unwanted)
        )
        {
            // An opening had fetched it. The hub has not taken it, and all reads are over. Without a receiver since it came, nobody could tell that from an
            // opening that tries again.
            Held = null;
        }
        if (
            !IsStopped
            && Attempt is null
            && _standing is Standing.Untried
            && Held is { } held
            && IsValid(held, now)
            && IsNeeded(held)
        )
        {
            // An opening has fetched it, and some connection with a receiver has none that lasts as long.
            BeginAttempt(held, Plus(now.Elapsed, LongestHandOver));
        }
        foreach (HubSeatState seat in _seats)
        {
            if (seat.Current is { BackgroundUntil: { } until } current && until <= now.Elapsed)
            {
                LeaveInVain(seat, current, until);
            }
            JoinIfDue(seat, now);
        }
    }

    /// <summary>
    /// The hub can still take the attempt's token: a connection with a receiver needs it, and it was not in vain there in this attempt, or an opening waits
    /// for it.
    /// </summary>
    private bool CanBeTaken(HubToken token)
    {
        foreach (HubSeatState seat in _seats)
        {
            if (seat.Receivers > 0 && seat.LastAttemptInVain != _attemptNumber && !IsServed(seat, token))
            {
                return true;
            }
        }
        return IsAwaited(token);
    }

    /// <summary>Some connection with a receiver has neither this token nor a longer-lasting one.</summary>
    private bool IsNeeded(HubToken token)
    {
        foreach (HubSeatState seat in _seats)
        {
            if (seat.Receivers > 0 && !IsServed(seat, token))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>An opening waits for the hub's answer to this token.</summary>
    private bool IsAwaited(HubToken token)
    {
        foreach (HubSeatState seat in _seats)
        {
            if (
                seat is { IsOver: false, Current: { Openings: > 0, Token.IsRefused: false } current }
                && current.Token.IsSameAs(token)
            )
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>An opening hands over there what the renewal would hand over now. So the renewal waits for that too.</summary>
    private void JoinIfDue(HubSeatState seat, HubMoment now)
    {
        if (
            seat.Current is { } current
            && Wanted is { } token
            && CanJoin(seat, token)
            && MayGoIn(seat, token, now) <= TimeSpan.Zero
        )
        {
            current.BackgroundUntil = WaitsUntil(now);
        }
    }

    /// <summary>Until when the renewal waits for a hand-over that begins now. An attempt has its own end, and a repeat comes after that.</summary>
    private TimeSpan WaitsUntil(HubMoment now) =>
        Attempt is not null ? _attemptEndsAt : Plus(now.Elapsed, LongestHandOver);

    private void LeaveInVain(HubSeatState seat, HubHandOver handOver, TimeSpan at)
    {
        NoteInVain(seat, handOver.Token, at);
        LeaveBackground(handOver);
    }

    private void LeaveAllInVain(HubToken token, TimeSpan at)
    {
        foreach (HubSeatState seat in _seats)
        {
            if (seat.Current is { BackgroundUntil: not null } current && current.Token.IsSameAs(token))
            {
                LeaveInVain(seat, current, at);
            }
        }
    }

    private void NoteInVain(HubSeatState seat, HubToken token, TimeSpan at)
    {
        for (int i = seat.InVain.Count - 1; i >= 0; i--)
        {
            if (seat.InVain[i].Token.IsSameAs(token))
            {
                seat.InVain.RemoveAt(i);
            }
        }
        if (seat.InVain.Count == HubSeatState.MostInVain)
        {
            seat.InVain.RemoveAt(0);
        }
        seat.InVain.Add((token, at));
        if (token.IsSameAs(Attempt))
        {
            seat.LastAttemptInVain = _attemptNumber;
        }
    }

    private static TimeSpan Plus(TimeSpan one, TimeSpan other) => TimeSpan.FromTicks(one.Ticks + other.Ticks);

    private static TimeSpan Minus(TimeSpan one, TimeSpan other) => TimeSpan.FromTicks(one.Ticks - other.Ticks);

    private static TimeSpan Later(TimeSpan one, TimeSpan other) => one > other ? one : other;

    private static void LeaveBackground(HubHandOver handOver)
    {
        handOver.BackgroundUntil = null;
        GiveUpIfNobodyWaits(handOver);
    }

    private static void GiveUpIfNobodyWaits(HubHandOver handOver) =>
        handOver.IsGivenUp |= handOver is { Openings: 0, BackgroundUntil: null };

    private TimeSpan? RenewalDueIn(HubMoment now) => Renewal is null ? NextAttemptIn(now) : null;

    private TimeSpan? NextAttemptIn(HubMoment now)
    {
        if (IsClosed || IsStopped || Receivers == 0 || Attempt is not null)
        {
            return null;
        }
        TimeSpan due =
            Held is { } held && _standing is not Standing.InVain ? Minus(held.LeftAt(now), LeastLeft) : TimeSpan.Zero;
        return Later(due, Later(LeftOf(_pausesUntil), LeftOf(_attemptPausesUntil)));

        TimeSpan LeftOf(TimeSpan? until) =>
            until is { } end ? Later(TimeSpan.Zero, Minus(end, now.Elapsed)) : TimeSpan.Zero;
    }

    /// <summary>When the renewal may hand this token over there, if that connection is free. Null for never.</summary>
    private TimeSpan? MayGoIn(HubSeatState seat, HubToken token, HubMoment now)
    {
        bool isAttempt = Attempt is not null;
        if (seat.Receivers == 0 || IsServed(seat, token) || (isAttempt && seat.LastAttemptInVain == _attemptNumber))
        {
            return null;
        }
        if (seat.InVainAt(token) is not { } endedAt)
        {
            return TimeSpan.Zero;
        }
        // It goes out again only if the hub has taken it elsewhere. With little time left, it is renewed instead.
        return isAttempt || (_standing is Standing.Taken && token.LeftAt(now) >= LeastLeft)
            ? Later(TimeSpan.Zero, Minus(Plus(endedAt, Pause), now.Elapsed))
            : null;
    }
}
