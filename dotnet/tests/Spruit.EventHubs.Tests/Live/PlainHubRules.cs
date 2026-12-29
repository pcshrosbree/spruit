using System.Text;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>A token as one answer of the credential. The same text can come in several answers.</summary>
internal sealed record PlainToken(string Text, double End)
{
    /// <summary>The hub has refused this text at an opening since it came.</summary>
    public bool IsRefused { get; set; }
}

/// <summary>What the hub has said, or that it has said nothing.</summary>
internal enum PlainEnd
{
    Taken,
    Refused,
    Nothing,

    /// <summary>There was not enough memory to hand it over.</summary>
    LacksMemory,
}

/// <summary>What an opening does about its token.</summary>
internal enum PlainAdmission
{
    NotNeeded,
    Begin,
    Join,
    WaitForAnother,
    IsRefused,
    IsOver,
}

/// <summary>One hand-over that is under way.</summary>
internal sealed class PlainCall(PlainConnection on, PlainToken token)
{
    public PlainConnection On => on;

    public PlainToken Token => token;

    public int Openings { get; set; }

    /// <summary>The renewal waits for it until then. Null if it does not wait for it.</summary>
    public double? RenewalUntil { get; set; }

    /// <summary>The hub was closed while it was under way.</summary>
    public bool IsOfAClosedHub { get; set; }

    public bool IsGivenUp => IsOfAClosedHub || (Openings == 0 && RenewalUntil is null);
}

/// <summary>One connection.</summary>
internal sealed class PlainConnection
{
    public int Receivers { get; set; }

    public bool IsOver { get; set; }

    /// <summary>What the hub took last here.</summary>
    public PlainToken? Has { get; set; }

    public PlainCall? Call { get; set; }

    /// <summary>All that the renewal has ever handed over in vain here, and when that ended.</summary>
    public List<(string Text, double At)> InVain { get; } = [];

    /// <summary>The attempts whose token was in vain here.</summary>
    public HashSet<int> AttemptsInVain { get; } = [];
}

/// <summary>
/// The rules for a hub's token a second time, in the plainest way: with lists that only grow, and every step looked at from the beginning. It is written from
/// the sentences of ITEM-25 in <c>spec/stream-items.md</c>, which stand above each rule, and not from the library's code. The tests hold the two
/// against each other.
/// </summary>
/// <remarks>Times are in seconds. <c>now</c> is for waits, <c>day</c> for the end of a token.</remarks>
internal sealed class PlainHubRules
{
    private const double FiveMinutes = 300;
    private const double ThirtySeconds = 30;

    private enum Standing
    {
        /// <summary>An opening has fetched it, and the hub has not taken it anywhere yet.</summary>
        Untried,
        Taken,

        /// <summary>An attempt with it has brought nothing.</summary>
        InVain,
    }

    private readonly List<PlainConnection> _connections = [];

    /// <summary>Those that are over, while the hub's answer on them is still to come.</summary>
    private readonly List<PlainConnection> _leaving = [];

    /// <summary>When a pause began, and for which attempt, if it began with the coming of that one's token. Zero for every other.</summary>
    private readonly List<(double From, int Attempt)> _pauses = [];
    private Standing _standing;
    private (PlainToken Token, double Until, int Number)? _attempt;
    private int _attempts;

    /// <summary>The attempts for which memory was lacking, and no receiver has come since. Only openings still wait for their token.</summary>
    private readonly HashSet<int> _lackedMemory = [];
    private bool _isFetchInVain;

    /// <summary>For so many of the receivers that ever came, a lack of memory has ended the reads. If all are among them, the fetch is nobody's.</summary>
    private int _endedByMemory = -1;
    private int _everCame;

    /// <summary>A receiver has been open since the held token came.</summary>
    private bool _someoneReceived;

    /// <summary>"The renewal begins again when a read of this hub next opens a receiver." Until then nothing of it is due.</summary>
    private bool _isStopped;

    public PlainToken? Held { get; private set; }

    public PlainToken? Attempt => _attempt?.Token;

    public bool IsFetching { get; private set; }

    public bool IsClosed { get; private set; }

    public int Receivers => _connections.Sum(static one => one.Receivers);

    private IEnumerable<PlainConnection> Receiving => _connections.Where(static one => one.Receivers > 0);

    public void Add(PlainConnection connection) => _connections.Add(connection);

    public void EndConnection(PlainConnection connection, double now, double day)
    {
        connection.IsOver = true;
        connection.Receivers = 0;
        if (connection.Call is { } call)
        {
            // "… or no receiver of the hub is left on that connection."
            call.RenewalUntil = null;
            _leaving.Add(connection);
        }
        _connections.Remove(connection);
        Look(now, day);
    }

    public bool AddReceiver(PlainConnection connection, double now, double day)
    {
        if (connection.IsOver || IsClosed)
        {
            return false;
        }
        connection.Receivers++;
        _everCame++;
        _isStopped = false;
        Look(now, day);
        return true;
    }

    public void RemoveReceiver(PlainConnection connection, double now, double day)
    {
        Look(now, day);
        connection.Receivers = Math.Max(0, connection.Receivers - 1);
        if (connection is { Receivers: 0, Call: { } call })
        {
            // "It does so until … no receiver of the hub is left on that connection."
            call.RenewalUntil = null;
        }
        Look(now, day);
    }

    /// <summary>"A lack of memory during a renewal is no failed attempt. It ends every stream that has an open receiver of this hub …"</summary>
    public void DropReceivers(double now, double day)
    {
        Look(now, day);
        _endedByMemory = _everCame;
        foreach (PlainConnection connection in _connections)
        {
            connection.Receivers = 0;
            if (connection.Call is { } call)
            {
                call.RenewalUntil = null;
            }
        }
        Look(now, day, lacksMemory: true);
    }

    /// <summary>
    /// A mistake of Spruit's own has stopped the renewal. Its notes are thrown away and written anew from the old token, from what each connection has taken, and
    /// from the receivers that are open. A hand-over that is under way stays, and the openings that wait for it. So does a pause.
    /// </summary>
    /// <param name="stops">The mistake was made in the renewal.</param>
    public void BeginAnew(bool stops)
    {
        if (IsClosed)
        {
            return;
        }
        _isStopped |= stops;
        // "A lack of memory during a renewal is no failed attempt." A mistake after that does not make it one. If the attempt is over by now, its pause stays.
        int lacking = _attempt is { } attempt && _lackedMemory.Contains(attempt.Number) ? attempt.Number : -1;
        List<double> pauses = [.. _pauses.Where(one => one.Attempt != lacking).Select(static one => one.From)];
        _pauses.Clear();
        _pauses.AddRange(pauses.Select(static from => (from, 0)));
        _attempt = null;
        _lackedMemory.Clear();
        _someoneReceived = false;
        // What the fetch has brought by now, it has brought.
        _isFetchInVain &= IsFetching;
        foreach (PlainConnection connection in _connections)
        {
            connection.InVain.Clear();
            connection.AttemptsInVain.Clear();
            if (connection.Call is { } call)
            {
                call.RenewalUntil = null;
            }
        }
        PlainToken? longest = _connections
            .Select(static one => one.Has)
            .Where(static has => has is { IsRefused: false })
            .MaxBy(static has => has?.End);
        if (longest is not null && (Held is null || longest.End > Held.End))
        {
            Held = longest;
        }
        bool isTaken = _connections.Exists(one => one.Has is { IsRefused: false } has && IsSame(has.Text, Held?.Text));
        _standing = isTaken ? Standing.Taken : Standing.Untried;
    }

    public void FetchBegins()
    {
        IsFetching = true;
        _isFetchInVain = true;
        _endedByMemory = -1;
    }

    /// <summary>"After one that brought nothing, the next begins 30 seconds later." But "a lack of memory during a renewal is no failed attempt."</summary>
    public void FetchIsOver(double now, double day)
    {
        IsFetching = false;
        if (_isFetchInVain && _endedByMemory != _everCame)
        {
            _pauses.Add((now, 0));
        }
        Look(now, day);
    }

    /// <summary>The credential has given a token, before an opening or for the renewal.</summary>
    /// <param name="token">It.</param>
    /// <param name="until">Until when an attempt with it lasts, if it is the renewal's.</param>
    /// <param name="isRenewal">The renewal had a part in that fetch.</param>
    /// <param name="now">When.</param>
    /// <param name="day">The time of day.</param>
    public void TokenCame(PlainToken token, double until, bool isRenewal, double now, double day)
    {
        if (IsClosed)
        {
            return;
        }
        // "A token that runs out no later than the old one is none." One that the hub has refused at an opening is no longer held, so it is no old one.
        bool isBetter = Held is null || token.End > Held.End;
        // "The reader holds it as soon as it is taken on one [connection]." It can have been taken before this answer came.
        bool isTaken = _connections.Exists(one => one.Has is { IsRefused: false } has && IsSame(has.Text, token.Text));
        // "The reader has a valid token before the try goes out, or one that has run out by the rule below." An opening has fetched it. One that has run out is
        // held only by "if the hub takes the token that was fetched for this try".
        // If the renewal has stopped meanwhile, the token comes for the openings alone.
        bool cameForIt = isRenewal;
        isRenewal &= !_isStopped;
        bool isOfUse = isRenewal ? isBetter : IsValid(token, day) && !IsValid(Held, day);
        if (isOfUse && cameForIt)
        {
            _isFetchInVain = false;
        }
        if (isOfUse && (isTaken || !isRenewal))
        {
            Hold(token, isTaken ? Standing.Taken : Standing.Untried, now);
        }
        else if (isOfUse)
        {
            EndAttempt(now);
            _attempt = (token, until, ++_attempts);
        }
        Look(now, day);
        int attempt = ReferenceEquals(_attempt?.Token, token) ? _attempts : 0;
        if (isOfUse && token.End - day < FiveMinutes)
        {
            // "So it does after one whose token has less than five minutes left when it comes, or has already run out."
            _pauses.Add((now, attempt));
        }
    }

    /// <summary>"An opening uses every token that has not run out."</summary>
    public PlainToken? ForAnOpening(double now, double day)
    {
        Look(now, day);
        return IsValid(Held, day) ? Held
            : IsValid(_attempt?.Token, day) ? _attempt?.Token
            : null;
    }

    /// <summary>An opening wants to hand its token over on this connection.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="token">The token of its try.</param>
    /// <param name="hadRunOut">It was fetched for this try, and had run out when it came.</param>
    /// <param name="now">When.</param>
    /// <param name="day">The time of day.</param>
    /// <returns>What it does, and with which token.</returns>
    public (PlainAdmission What, PlainToken Token) Admit(
        PlainConnection connection,
        PlainToken token,
        bool hadRunOut,
        double now,
        double day
    )
    {
        Look(now, day);
        if (IsClosed || connection.IsOver)
        {
            return (PlainAdmission.IsOver, token);
        }
        // "If the reader holds another valid token by then, it hands that one over first." And: "the reader holds a valid one by then, that one goes out in
        // their place."
        if ((token.IsRefused || token.End <= day) && ForAnOpening(now, day) is { } good)
        {
            token = good;
        }
        if (token.IsRefused)
        {
            return (PlainAdmission.IsRefused, token);
        }
        // "If the next one has run out too, the reader hands it to the hub all the same, and the hub decides."
        bool theHubDecides = hadRunOut && token.End <= day;
        if (HasAsGood(connection, token) && !theHubDecides)
        {
            return (PlainAdmission.NotNeeded, token);
        }
        if (connection.Call is { } call)
        {
            if (!IsSame(call.Token.Text, token.Text) || call.Token.IsRefused || call.IsGivenUp)
            {
                return (PlainAdmission.WaitForAnother, token);
            }
            call.Openings++;
            return (PlainAdmission.Join, token);
        }
        connection.Call = new PlainCall(connection, token) { Openings = 1 };
        Look(now, day);
        return (PlainAdmission.Begin, token);
    }

    public void LeaveOpening(PlainCall call, double now, double day)
    {
        Look(now, day);
        call.Openings--;
        Look(now, day);
    }

    /// <summary>
    /// A hand-over is over. "It no longer hears the hub's answer": whoever hands over listens no more once nobody waits for the call. So an answer that comes
    /// to here was there before that, and it counts.
    /// </summary>
    public void Ended(PlainCall call, PlainEnd end, double now, double day)
    {
        PlainConnection connection = call.On;
        if (end is not PlainEnd.Taken)
        {
            // Its time can be over, or it can have been due to be repeated here before this end, whether somebody has looked since or not. A yes counts
            // before that.
            Look(now, day);
        }
        connection.Call = null;
        _leaving.Remove(connection);
        if (IsClosed)
        {
            return;
        }
        PlainToken token = call.Token;
        if (end is PlainEnd.Taken)
        {
            connection.Has = token;
            if (!token.IsRefused)
            {
                if (IsSame(_attempt?.Token.Text, token.Text))
                {
                    // It does not matter for whom it went out: "if the hub takes it, the reader holds it."
                    _attempt = null;
                }
                // "… the reader holds it from then on like any other, but only if it runs out later than the one that it holds by then."
                if (Held is null || token.End > Held.End)
                {
                    Hold(token, Standing.Taken, now);
                }
                else if (IsSame(Held.Text, token.Text))
                {
                    _standing = Standing.Taken;
                }
            }
        }
        else if (end is PlainEnd.LacksMemory)
        {
            if (call.RenewalUntil is not null)
            {
                DropReceivers(now, day);
            }
            Look(now, day, lacksMemory: true);
        }
        else
        {
            if (call.RenewalUntil is not null)
            {
                NoteInVain(connection, token.Text, now);
            }
            if (end is PlainEnd.Refused && call.Openings > 0)
            {
                RefusedAtAnOpening(token, now);
            }
        }
        Look(now, day);
    }

    /// <summary>What the renewal hands over now, one after the other. Null if nothing is due.</summary>
    public PlainCall? NextDue(double now, double day)
    {
        Look(now, day);
        foreach (PlainConnection connection in Receiving)
        {
            if (connection.Call is null && Wanted is { } token && MayGoAt(connection, token, now, day) <= now)
            {
                return connection.Call = new PlainCall(connection, token) { RenewalUntil = WaitsUntil(now) };
            }
        }
        return null;
    }

    /// <summary>
    /// "The reader renews it five minutes before it runs out." "After one that brought nothing, the next begins 30 seconds later." And: "Renewing the token in
    /// time is one attempt and one pause for the whole hub."
    /// </summary>
    /// <returns>When the next fetch is due. Null if none is.</returns>
    public double? RenewalDueAt(double now, double day) => IsFetching ? null : RenewalNeededAt(now, day);

    /// <summary>The same for a renewal that has begun, and asks before its fetch whether it is still of use.</summary>
    public double? RenewalNeededAt(double now, double day)
    {
        // A closed hub has no receiver.
        if (_isStopped || Receivers == 0 || _attempt is not null)
        {
            return null;
        }
        // "If none takes it, the attempt has brought nothing, and the next one fetches again."
        double byTheToken = Held is null || _standing is Standing.InVain ? now : now + Held.End - day - FiveMinutes;
        double byThePause = _pauses.Count == 0 ? now : _pauses.Max(static one => one.From) + ThirtySeconds;
        return Math.Max(byTheToken, byThePause);
    }

    /// <summary>When something is due by the time alone. Null if nothing is.</summary>
    public double? NextAt(double now, double day)
    {
        List<double?> all = [RenewalDueAt(now, day), _attempt?.Until];
        foreach (PlainConnection connection in _connections)
        {
            all.Add(connection.Call?.RenewalUntil);
            if (connection.Receivers > 0 && Wanted is { } token && WouldGo(connection, token))
            {
                all.Add(MayGoAt(connection, token, now, day));
            }
        }
        return all.Min();
    }

    /// <summary>What nobody can see from outside and what comes can depend on.</summary>
    public void Describe(StringBuilder to, double now, Func<string, int> name)
    {
        double pause = PauseWithout(attempt: -1);
        double without = _attempt is null ? pause : PauseWithout(_attempts);
        to.Append(_standing)
            .Append(_someoneReceived)
            .Append(_isStopped)
            .Append(_attempt is { } current && _lackedMemory.Contains(current.Number))
            .Append(' ')
            .Append(pause)
            .Append(' ')
            .Append(without)
            .Append(' ')
            .Append(_isFetchInVain)
            .Append(IsFetching && _endedByMemory == _everCame)
            .Append(' ');
        to.Append(_attempt?.Until - now).Append(' ');
        foreach (PlainConnection connection in _connections)
        {
            to.Append(_attempt is { } attempt && connection.AttemptsInVain.Contains(attempt.Number)).Append(' ');
            foreach (
                IGrouping<string, (string Text, double At)> one in connection.InVain.GroupBy(
                    static one => one.Text,
                    StringComparer.Ordinal
                )
            )
            {
                to.Append(name(one.Key))
                    .Append('@')
                    .Append(Math.Max(-ThirtySeconds, one.Max(static x => x.At) - now))
                    .Append(' ');
            }
        }

        double PauseWithout(int attempt) =>
            Math.Max(
                -ThirtySeconds,
                _pauses.Where(one => one.Attempt != attempt).Select(static one => one.From).DefaultIfEmpty(-1e9).Max()
                    - now
            );
    }

    /// <summary>The hub was closed.</summary>
    public void Close()
    {
        IsClosed = true;
        (Held, _attempt) = (null, null);
        foreach (PlainConnection connection in _connections.Concat(_leaving))
        {
            connection.Receivers = 0;
            connection.Has = null;
            connection.InVain.Clear();
            if (connection.Call is { } call)
            {
                call.IsOfAClosedHub = true;
                call.RenewalUntil = null;
            }
        }
    }

    private static bool IsSame(string? one, string? other) => string.Equals(one, other, StringComparison.Ordinal);

    private static bool IsValid(PlainToken? token, double day) => token is { IsRefused: false } && token.End > day;

    /// <summary>
    /// The token that each connection with a receiver should have. "The new token is handed over on each of them", and afterwards: "If one has taken it and
    /// another has refused it, or not answered in time, the reader hands the same token over again there". And: "Otherwise the held one stays, and the reader
    /// hands that over on this connection too, as soon as the receiver is open."
    /// </summary>
    private PlainToken? Wanted => _isStopped ? null : _attempt?.Token ?? (_standing is Standing.Untried ? null : Held);

    /// <summary>The connection has this token, or one that runs out later and still counts.</summary>
    private static bool HasAsGood(PlainConnection connection, PlainToken token) =>
        connection.Has is { IsRefused: false } has && (IsSame(has.Text, token.Text) || has.End > token.End);

    /// <summary>Nothing is under way there, or an opening hands over that very token, and nobody else waits for that.</summary>
    private static bool WouldGo(PlainConnection connection, PlainToken token) =>
        connection.Call is null
        || (
            connection.Call is { RenewalUntil: null, IsGivenUp: false, Token.IsRefused: false } call
            && IsSame(call.Token.Text, token.Text)
        );

    /// <summary>When the renewal may hand this token over there. Null for never.</summary>
    private double? MayGoAt(PlainConnection connection, PlainToken token, double now, double day)
    {
        if (HasAsGood(connection, token))
        {
            return null;
        }
        if (_attempt is { } attempt && connection.AttemptsInVain.Contains(attempt.Number))
        {
            // One attempt hands it over once on each connection.
            return null;
        }
        List<double> inVain =
        [
            .. connection.InVain.Where(one => IsSame(one.Text, token.Text)).Select(static one => one.At),
        ];
        if (inVain.Count == 0)
        {
            return now;
        }
        if (_attempt is null && _standing is not Standing.Taken)
        {
            // It is handed over again only "if one has taken it".
            return null;
        }
        if (_attempt is null && token.End - day < FiveMinutes)
        {
            // "Once the token has less than five minutes left, it is renewed as above instead."
            return null;
        }
        // "… hands the same token over again there 30 seconds later, without fetching one and without asking the strategy."
        return Math.Max(now, inVain.Max() + ThirtySeconds);
    }

    /// <summary>"An attempt has 30 seconds to fetch the new token and hand it to the hub." A repeat has as long for itself.</summary>
    private double WaitsUntil(double now) => _attempt?.Until ?? now + ThirtySeconds;

    private void Join(PlainConnection connection, double now, double day)
    {
        if (
            connection
                is { Receivers: > 0, Call: { RenewalUntil: null, IsGivenUp: false, Token.IsRefused: false } call }
            && Wanted is { } token
            && IsSame(call.Token.Text, token.Text)
            && MayGoAt(connection, token, now, day) <= now
        )
        {
            call.RenewalUntil = WaitsUntil(now);
        }
    }

    private void NoteInVain(PlainConnection connection, string text, double now)
    {
        connection.InVain.Add((text, now));
        if (_attempt is { } attempt && IsSame(attempt.Token.Text, text))
        {
            connection.AttemptsInVain.Add(attempt.Number);
        }
    }

    private void Hold(PlainToken token, Standing standing, double now)
    {
        (Held, _standing, _someoneReceived) = (token, standing, false);
        if (_attempt is { } attempt && attempt.Token.End <= token.End)
        {
            // "A token that runs out no later than the old one is none." So this attempt can bring nothing any more.
            EndAttempt(now);
        }
    }

    /// <summary>
    /// "A token that the hub has refused at an opening is no longer held." And, if a renewal waited for the same hand-over: "it is handed over nowhere again."
    /// </summary>
    private void RefusedAtAnOpening(PlainToken token, double now)
    {
        token.IsRefused = true;
        // "It is handed over nowhere again", and it is no longer held, whichever connection it is still under way on.
        foreach (PlainConnection connection in _connections.Concat(_leaving))
        {
            if (connection.Has is { } has && IsSame(has.Text, token.Text))
            {
                has.IsRefused = true;
            }
            if (connection.Call is { } call && IsSame(call.Token.Text, token.Text))
            {
                // It can come from another answer of the credential. A yes to it lets that connection read, and no more.
                call.Token.IsRefused = true;
                if (call.RenewalUntil is not null)
                {
                    NoteInVain(connection, token.Text, now);
                    call.RenewalUntil = null;
                }
            }
        }
        if (_attempt is { } attempt && IsSame(attempt.Token.Text, token.Text))
        {
            attempt.Token.IsRefused = true;
            EndAttempt(now);
        }
        if (Held is { } held && IsSame(held.Text, token.Text))
        {
            held.IsRefused = true;
            Held = null;
        }
    }

    /// <summary>
    /// The attempt has brought nothing: "After one that brought nothing, the next begins 30 seconds later." Whatever of it is still under way, the renewal waits
    /// for no longer.
    /// </summary>
    private void EndAttempt(double now)
    {
        if (_attempt is not { } attempt)
        {
            return;
        }
        // "30 seconds after the end of one that brought nothing": it ends with its time, also if nobody has looked since.
        now = Math.Min(now, attempt.Until);
        foreach (PlainConnection connection in _connections)
        {
            if (connection.Call is { RenewalUntil: not null } call && IsSame(call.Token.Text, attempt.Token.Text))
            {
                NoteInVain(connection, attempt.Token.Text, now);
                call.RenewalUntil = null;
            }
        }
        if (ReferenceEquals(Held, attempt.Token))
        {
            // Openings go on using it: "An opening uses every token that has not run out."
            _standing = Standing.InVain;
        }
        _attempt = null;
        if (_lackedMemory.Contains(attempt.Number))
        {
            // "A lack of memory during a renewal is no failed attempt."
            _pauses.RemoveAll(one => one.Attempt == attempt.Number);
        }
        else
        {
            _pauses.Add((now, 0));
        }
    }

    private bool AnOpeningWaitsFor(PlainToken token) =>
        _connections.Exists(one =>
            one.Call is { Openings: > 0, Token.IsRefused: false } call && IsSame(call.Token.Text, token.Text)
        );

    /// <summary>All that follows from the time and from what has happened, until nothing changes any more.</summary>
    private void Look(double now, double day, bool lacksMemory = false)
    {
        if (IsClosed)
        {
            return;
        }
        // "If the hub's last receiver goes before the hub has taken the new token on any connection, … the attempt has brought nothing, and the reader does not
        // keep the token."
        // "If none takes it, the attempt has brought nothing". And it has thirty seconds.
        if (_attempt is { } attempt)
        {
            bool isLeft =
                Receiving.Any(one => !one.AttemptsInVain.Contains(attempt.Number) && !HasAsGood(one, attempt.Token))
                || AnOpeningWaitsFor(attempt.Token);
            if (lacksMemory && Receivers == 0)
            {
                _lackedMemory.Add(attempt.Number);
            }
            if (attempt.Until <= now)
            {
                // It was over then, whenever somebody looks.
                EndAttempt(attempt.Until);
            }
            else if (!isLeft)
            {
                EndAttempt(now);
            }
            if (Receivers > 0)
            {
                _lackedMemory.Remove(attempt.Number);
            }
        }
        _someoneReceived |= Receivers > 0;
        if (
            Receivers == 0
            && _someoneReceived
            && _standing is not Standing.Taken
            && Held is { } unwanted
            && !AnOpeningWaitsFor(unwanted)
        )
        {
            // "… and no opening waits for that token, … the reader does not keep the token." And: "if no receiver has been open since that token came, the
            // reader keeps it".
            Held = null;
        }
        if (
            !_isStopped
            && _attempt is null
            && _standing is Standing.Untried
            && Held is { } held
            && IsValid(held, day)
            && Receiving.Any(one => !HasAsGood(one, held))
        )
        {
            // An opening has fetched it, and receivers are open that do not have it, nor a longer one.
            _attempt = (held, now + ThirtySeconds, ++_attempts);
        }
        foreach (PlainConnection connection in _connections)
        {
            if (connection.Call is { RenewalUntil: { } until } call && until <= now)
            {
                // "… or not answered in time …"
                NoteInVain(connection, call.Token.Text, until);
                call.RenewalUntil = null;
            }
            Join(connection, now, day);
        }
    }
}
