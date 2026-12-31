using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Azure.Core;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Live;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>One thing that happens to a hub's token.</summary>
internal enum HubEvent
{
    /// <summary>An opening on a connection. It takes the good token, or fetches one, or joins the renewal's fetch if the number is even.</summary>
    Open,

    /// <summary>An opening goes out with a token that it has fetched in the middle of its try.</summary>
    OpenWithItsOwn,

    /// <summary>The same, and the credential has given the last token's text again.</summary>
    OpenWithTheLastOne,

    /// <summary>An opening's token was fetched before its try, and comes when there can be a good one of others already.</summary>
    OpenWithALateOne,

    /// <summary>An opening chooses its token, and goes on with it only at the next event of this kind on that connection.</summary>
    OpenSlowly,

    /// <summary>One opening gives up.</summary>
    LeaveOpening,
    AddReceiver,
    RemoveReceiver,
    Taken,
    Refused,
    Failed,
    EndConnection,

    /// <summary>The hub had taken what was under way on the connection that ended last, and that comes to light now.</summary>
    TakenBefore,

    /// <summary>It had refused it.</summary>
    RefusedBefore,

    /// <summary>The renewal's fetch brings a new token.</summary>
    Brings,

    /// <summary>It brings a new token, and before it says that it is over, a mistake of Spruit's own makes both write their notes anew.</summary>
    BringsBeforeAMistake,

    /// <summary>It brings the last one again, or the one that a connection has if the number is odd.</summary>
    BringsTheSame,

    /// <summary>It is over without a token.</summary>
    BringsNothing,

    /// <summary>Time goes by, and the loop wakes.</summary>
    Wait,

    /// <summary>Time goes by, and the loop is late.</summary>
    WaitAndNobodyLooks,

    /// <summary>The held token's end is so many seconds ahead now. Nothing if it was nearer already.</summary>
    WaitUntilTheEnd,

    /// <summary>There was not enough memory for a hand-over.</summary>
    LacksMemory,

    /// <summary>There was not enough for the rest of the renewal.</summary>
    DropReceivers,

    /// <summary>A mistake of Spruit's own: some notes of the library's version are spoiled, and then both write theirs anew. It stops the renewal if the number is odd.</summary>
    BeginAnew,

    /// <summary>The hub is closed. Whatever comes after that changes nothing.</summary>
    Close,
}

/// <summary>It, with its connection and a number: seconds to wait, or how long a new token lasts.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct HubHappening(HubEvent What, int Who, int Number);

/// <summary>
/// The rules of the library and <see cref="PlainHubRules"/>, which is written from the specification alone, live through the same events. After each, both have
/// to say the same.
/// </summary>
public sealed class HubRulesTwiceTests
{
    private static readonly Gen<HubHappening> s_anything = Gen.Select(
        Gen.Frequency(
            (3, Gen.Const(HubEvent.Open)),
            (2, Gen.Const(HubEvent.OpenWithItsOwn)),
            (1, Gen.Const(HubEvent.OpenWithTheLastOne)),
            (1, Gen.Const(HubEvent.OpenWithALateOne)),
            (1, Gen.Const(HubEvent.OpenSlowly)),
            (1, Gen.Const(HubEvent.LeaveOpening)),
            (3, Gen.Const(HubEvent.AddReceiver)),
            (1, Gen.Const(HubEvent.RemoveReceiver)),
            (4, Gen.Const(HubEvent.Taken)),
            (2, Gen.Const(HubEvent.Refused)),
            (3, Gen.Const(HubEvent.Failed)),
            (1, Gen.Const(HubEvent.EndConnection)),
            (1, Gen.Const(HubEvent.TakenBefore)),
            (1, Gen.Const(HubEvent.RefusedBefore)),
            (4, Gen.Const(HubEvent.Brings)),
            (1, Gen.Const(HubEvent.BringsBeforeAMistake)),
            (1, Gen.Const(HubEvent.BringsTheSame)),
            (1, Gen.Const(HubEvent.BringsNothing)),
            (6, Gen.Const(HubEvent.Wait)),
            (2, Gen.Const(HubEvent.WaitAndNobodyLooks)),
            (1, Gen.Const(HubEvent.WaitUntilTheEnd)),
            (1, Gen.Const(HubEvent.LacksMemory)),
            (1, Gen.Const(HubEvent.DropReceivers)),
            (1, Gen.Const(HubEvent.BeginAnew))
        ),
        Gen.Int[0, 2],
        Gen.Frequency((5, Gen.Int[0, 12]), (3, Gen.Int[28, 32]), (2, Gen.Int[200, 400]), (1, Gen.Int[-60, 0])),
        static (what, who, number) => new HubHappening(what, who, number)
    );

    /// <summary>What can happen in the small world: two connections, and the times that matter.</summary>
    private static readonly HubHappening[] s_small =
    [
        .. new[] { 0, 1 }.SelectMany(static who =>
            new HubHappening[]
            {
                new(HubEvent.Open, who, 900),
                new(HubEvent.OpenWithItsOwn, who, 600),
                new(HubEvent.OpenWithTheLastOne, who, 0),
                new(HubEvent.LeaveOpening, who, 0),
                new(HubEvent.AddReceiver, who, 0),
                new(HubEvent.RemoveReceiver, who, 0),
                new(HubEvent.Taken, who, 0),
                new(HubEvent.Refused, who, 0),
                new(HubEvent.Failed, who, 0),
                new(HubEvent.LacksMemory, who, 0),
            }
        ),
        new(HubEvent.EndConnection, 1, 0),
        new(HubEvent.TakenBefore, 0, 0),
        new(HubEvent.RefusedBefore, 0, 0),
        new(HubEvent.DropReceivers, 0, 0),
        new(HubEvent.BeginAnew, 0, 0),
        new(HubEvent.BeginAnew, 0, 1),
        new(HubEvent.Close, 0, 0),
        new(HubEvent.Brings, 0, 900),
        new(HubEvent.Brings, 0, 200),
        new(HubEvent.BringsBeforeAMistake, 0, 900),
        new(HubEvent.BringsBeforeAMistake, 0, 901),
        new(HubEvent.BringsTheSame, 0, 0),
        new(HubEvent.BringsTheSame, 0, 1),
        new(HubEvent.Open, 0, 901),
        new(HubEvent.OpenWithALateOne, 0, 1200),
        new(HubEvent.BringsNothing, 0, 0),
        new(HubEvent.Wait, 0, 1),
        new(HubEvent.Wait, 0, 30),
        new(HubEvent.WaitAndNobodyLooks, 0, 30),
        new(HubEvent.WaitUntilTheEnd, 0, 300),
        new(HubEvent.WaitUntilTheEnd, 0, 0),
    ];

    /// <summary>Where the small world begins: with nothing, and in the middle of a read on one connection or on two.</summary>
    private static readonly HubHappening[][] s_beginnings =
    [
        [],
        [
            new(HubEvent.Open, 0, 900),
            new(HubEvent.Taken, 0, 0),
            new(HubEvent.AddReceiver, 0, 0),
            new(HubEvent.WaitUntilTheEnd, 0, 300),
        ],
        [
            new(HubEvent.Open, 0, 900),
            new(HubEvent.Taken, 0, 0),
            new(HubEvent.AddReceiver, 0, 0),
            new(HubEvent.Open, 1, 900),
            new(HubEvent.Taken, 1, 0),
            new(HubEvent.AddReceiver, 1, 0),
            new(HubEvent.WaitUntilTheEnd, 0, 300),
        ],
        // A renewed token is taken on one of two connections and in vain on the other, where an opening hands it over by now.
        [
            new(HubEvent.Open, 0, 900),
            new(HubEvent.Taken, 0, 0),
            new(HubEvent.AddReceiver, 0, 0),
            new(HubEvent.Open, 1, 900),
            new(HubEvent.Taken, 1, 0),
            new(HubEvent.AddReceiver, 1, 0),
            new(HubEvent.WaitUntilTheEnd, 0, 300),
            new(HubEvent.Brings, 0, 1800),
            new(HubEvent.Taken, 0, 0),
            new(HubEvent.Failed, 1, 0),
            new(HubEvent.Open, 1, 900),
        ],
    ];

    /// <summary>A number that the environment can set, for a longer look than each build has time for.</summary>
    private static int Set(string name, int otherwise) =>
        int.TryParse(
            Environment.GetEnvironmentVariable(name),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out int set
        )
            ? set
            : otherwise;

    [Fact]
    public void AnyOrder_BothSayTheSame()
    {
        int orders = 0;
        s_anything
            .Array[1, 120]
            .Sample(
                // At the end the hub is closed, and some of it happens once more.
                happenings =>
                {
                    LiveThrough(
                        [.. happenings, new HubHappening(HubEvent.Close, 0, 0), .. happenings.Take(20)],
                        connections: 3
                    );
                    Interlocked.Increment(ref orders);
                },
                iter: Set("SPRUIT_HUB_RANDOM_ORDERS", 20_000),
                print: static happenings => string.Join(' ', happenings)
            );
        TestContext.Current.TestOutputHelper?.WriteLine($"{orders} random orders");
    }

    /// <summary>
    /// Every order of so many events after each beginning. Whoever comes to a state that was there before goes no further, since all that follows from it is
    /// looked at already. <c>SPRUIT_HUB_ORDERS</c> sets another length.
    /// </summary>
    [Fact]
    public void EveryOrderInASmallWorld_BothSayTheSame()
    {
        int length = Set("SPRUIT_HUB_ORDERS", 4);
        int states = 0;
        int orders = 0;
        foreach (HubHappening[] beginning in s_beginnings)
        {
            HashSet<string> seen = new(StringComparer.Ordinal);
            List<HubHappening[]> last = [beginning];
            for (int step = 0; step < length; step++)
            {
                List<HubHappening[]> next = [];
                foreach (HubHappening[] order in last)
                {
                    foreach (HubHappening more in s_small)
                    {
                        HubHappening[] longer = [.. order, more];
                        orders++;
                        if (seen.Add(StateAfter(longer)))
                        {
                            next.Add(longer);
                        }
                    }
                }
                last = next;
            }
            states += seen.Count;
        }
        TestContext.Current.TestOutputHelper?.WriteLine($"{orders} orders of up to {length} events, {states} states");
        states.ShouldBeGreaterThan(1000);
    }

    private static string StateAfter(HubHappening[] order) => LiveThrough(order, connections: 2).State();

    private static TwoHubs LiveThrough(HubHappening[] order, int connections)
    {
        if (DifferenceIn(order, connections, out TwoHubs two) is not { } difference)
        {
            return two;
        }
        // Whoever reads it gets the difference with nothing in the order that it does not need.
        for (int i = order.Length - 1; i >= 0; i--)
        {
            HubHappening[] shorter = [.. order[..i], .. order[(i + 1)..]];
            if (DifferenceIn(shorter, connections, out _) is { } still)
            {
                (order, difference) = (shorter, still);
                i = order.Length;
            }
        }
        throw new InvalidOperationException(
            $"After {string.Join(", ", order.Select(static one => $"{one.What} {one.Who} {one.Number}"))}: {difference.Message}",
            difference
        );
    }

    private static ShouldAssertException? DifferenceIn(HubHappening[] order, int connections, out TwoHubs two)
    {
        two = new TwoHubs(connections);
        try
        {
            foreach (HubHappening happening in order)
            {
                two.Do(happening);
            }
            return null;
        }
        catch (ShouldAssertException difference)
        {
            return difference;
        }
    }

    /// <summary>A token, as each version knows it.</summary>
    private sealed record Both(HubToken Real, PlainToken Plain);

    /// <summary>An opening that has a token and is not in a hand-over.</summary>
    private sealed record Waiting(Both Token, bool HadRunOut);

    private sealed class Connection
    {
        public HubSeatState Real { get; } = new();

        public PlainConnection Plain { get; } = new();

        /// <summary>Openings that wait until another token's hand-over is over.</summary>
        public List<Waiting> InTurn { get; } = [];

        /// <summary>So many openings wait for the renewal's fetch.</summary>
        public int Joined { get; set; }

        public Waiting? Slow { get; set; }
    }

    private sealed class TwoHubs
    {
        private readonly HubTokenRules _real = new();
        private readonly PlainHubRules _plain = new();
        private readonly Connection[] _all;

        private double _now;
        private int _count;
        private (string Text, double End)? _last;

        /// <summary>The connection that ended last.</summary>
        private Connection? _gone;

        public TwoHubs(int connections)
        {
            _all = new Connection[connections];
            for (int i = 0; i < connections; i++)
            {
                _all[i] = Connect();
            }
        }

        private HubMoment Now => new(TimeSpan.FromSeconds(_now), DateTimeOffset.UnixEpoch.AddSeconds(_now));

        public void Do(HubHappening happening)
        {
            Connection on = _all[happening.Who % _all.Length];
            bool nobodyLooks = false;
            switch (happening.What)
            {
                case HubEvent.Open:
                    Open(on, happening.Number);
                    break;
                case HubEvent.OpenWithItsOwn:
                    Admit(on, Fetched(New(happening.Number)));
                    break;
                case HubEvent.OpenWithTheLastOne when _last is { } again:
                    Admit(on, Fetched(Token(again.Text, again.End)));
                    break;
                case HubEvent.OpenWithALateOne:
                    Admit(on, Fetched(Comes(New(happening.Number), isRenewal: false)));
                    break;
                case HubEvent.OpenSlowly when on.Slow is { } slow:
                    on.Slow = null;
                    Admit(on, slow);
                    break;
                case HubEvent.OpenSlowly:
                    on.Slow = Good() is { } good ? new Waiting(good, HadRunOut: false) : null;
                    break;
                case HubEvent.LeaveOpening when on is { Plain.Call.Openings: > 0, Real.Current: { } current }:
                    _plain.LeaveOpening(on.Plain.Call, _now, _now);
                    _real.LeaveOpening(current, Now);
                    break;
                case HubEvent.AddReceiver:
                    _real.AddReceiver(on.Real, Now).ShouldBe(_plain.AddReceiver(on.Plain, _now, _now));
                    break;
                case HubEvent.RemoveReceiver:
                    _real.RemoveReceiver(on.Real, Now);
                    _plain.RemoveReceiver(on.Plain, _now, _now);
                    break;
                case HubEvent.Taken:
                    End(on, HubHandOverEnd.Taken, PlainEnd.Taken);
                    break;
                case HubEvent.Refused:
                    End(on, HubHandOverEnd.Refused, PlainEnd.Refused);
                    break;
                case HubEvent.Failed:
                    End(on, HubHandOverEnd.Failed, PlainEnd.Nothing);
                    break;
                case HubEvent.LacksMemory:
                    End(on, HubHandOverEnd.LacksMemory, PlainEnd.LacksMemory);
                    break;
                case HubEvent.EndConnection:
                    _real.EndSeat(on.Real, Now);
                    _plain.EndConnection(on.Plain, _now, _now);
                    Compare();
                    _all[happening.Who % _all.Length] = Connect();
                    _gone = on;
                    // Whoever is late hears that it is over, and changes nothing.
                    _real.RemoveReceiver(on.Real, Now);
                    _plain.RemoveReceiver(on.Plain, _now, _now);
                    _real.AddReceiver(on.Real, Now).ShouldBe(_plain.AddReceiver(on.Plain, _now, _now));
                    Admit(on, Fetched(New(happening.Number)));
                    break;
                case HubEvent.TakenBefore when _gone is { } gone:
                    End(gone, HubHandOverEnd.Taken, PlainEnd.Taken);
                    break;
                case HubEvent.RefusedBefore when _gone is { } gone:
                    End(gone, HubHandOverEnd.Refused, PlainEnd.Refused);
                    break;
                case HubEvent.Brings when _plain.IsFetching:
                    Brings(New(happening.Number));
                    break;
                case HubEvent.BringsBeforeAMistake when _plain.IsFetching:
                    Brings(New(happening.Number), () => BeginAnew(stops: happening.Number % 2 != 0));
                    break;
                case HubEvent.BringsTheSame when _plain.IsFetching && happening.Number % 2 != 0:
                    if (on.Plain.Has is { } has)
                    {
                        Brings(Token(has.Text, has.End));
                    }
                    break;
                case HubEvent.BringsTheSame when _plain.IsFetching && _last is { } last:
                    Brings(Token(last.Text, last.End));
                    break;
                case HubEvent.BringsNothing when _plain.IsFetching:
                    Brings(null);
                    break;
                case HubEvent.Wait:
                    _now += Math.Max(0, happening.Number);
                    break;
                case HubEvent.WaitAndNobodyLooks:
                    _now += Math.Max(0, happening.Number);
                    nobodyLooks = true;
                    break;
                case HubEvent.WaitUntilTheEnd when _plain.Held is { } held:
                    _now = Math.Max(_now, held.End - Math.Max(0, happening.Number));
                    break;
                case HubEvent.DropReceivers:
                    _real.DropReceivers(Now);
                    _plain.DropReceivers(_now, _now);
                    break;
                case HubEvent.BeginAnew:
                    BeginAnew(stops: happening.Number % 2 != 0);
                    break;
                case HubEvent.Close:
                    _real.Close();
                    _plain.Close();
                    break;
                default:
                    break;
            }
            Compare();
            if (!nobodyLooks)
            {
                DoWhatIsDue();
                Compare();
            }
        }

        private void BeginAnew(bool stops)
        {
            if (!_plain.IsClosed)
            {
                Array.ForEach(_all, static one => Spoil(one.Real));
            }
            if (stops)
            {
                _real.StopRenewing();
            }
            else
            {
                // A step that nobody can finish, since nobody knows the moment. It changes nothing by itself.
                HubSeatState another = new();
                _real.AddSeat(another);
                _real.EndSeat(another, now: null);
            }
            _plain.BeginAnew(stops);
            Good();
        }

        /// <summary>What a step can leave behind that broke off. Receivers and openings are counted by the connection, so they are right here.</summary>
        private static void Spoil(HubSeatState seat)
        {
            seat.LastAttemptInVain += 1;
            if (seat.Taken is { } taken)
            {
                seat.InVain.Add((taken, TimeSpan.FromDays(1)));
            }
            if (seat.Current is { BackgroundUntil: null } current)
            {
                current.BackgroundUntil = TimeSpan.FromDays(1);
            }
        }

        private Connection Connect()
        {
            Connection connection = new();
            _real.AddSeat(connection.Real);
            _plain.Add(connection.Plain);
            return connection;
        }

        private Both New(int lasts)
        {
            _last = ($"token {++_count}", _now + lasts);
            return Token(_last.Value.Text, _last.Value.End);
        }

        private static Both Token(string text, double end)
        {
            Both both = new(
                new HubToken(new AccessToken(text, DateTimeOffset.UnixEpoch.AddSeconds(end))),
                new PlainToken(text, end)
            );
            return both;
        }

        /// <summary>The good token of both. They have to agree about it.</summary>
        private Both? Good()
        {
            HubToken? real = _real.GoodAt(Now);
            PlainToken? plain = _plain.ForAnOpening(_now, _now);
            (real?.Token.Token).ShouldBe(plain?.Text);
            (real is null).ShouldBe(plain is null);
            return real is not null && plain is not null ? new Both(real, plain) : null;
        }

        private void Open(Connection on, int lasts)
        {
            if (Good() is { } good)
            {
                Admit(on, new Waiting(good, HadRunOut: false));
            }
            else if (_plain.IsFetching && lasts % 2 == 0)
            {
                on.Joined++;
            }
            else
            {
                Both fetched = Comes(New(lasts), isRenewal: false);
                Admit(on, Fetched(fetched));
            }
        }

        /// <summary>
        /// A renewal's fetch has used ten of its 30 seconds. If an opening needed the token too, "a renewal still has its 30 seconds, counted from when the token
        /// came".
        /// </summary>
        private Both Comes(Both token, bool isRenewal)
        {
            double until = _now + (Array.Exists(_all, static one => one.Joined > 0) ? 30 : 20);
            HubToken real = _real.TokenCame(token.Real.Token, TimeSpan.FromSeconds(until), Now, isRenewal);
            _plain.TokenCame(token.Plain, until, isRenewal, _now, _now);
            return new Both(real, token.Plain);
        }

        /// <param name="token">It. Null if there is none.</param>
        /// <param name="beforeItIsOver">What happens between the token and the end of the fetch.</param>
        private void Brings(Both? token, Action? beforeItIsOver = null)
        {
            Both? came = token is null ? null : Comes(token, isRenewal: true);
            beforeItIsOver?.Invoke();
            Compare();
            _real.FetchIsOver(Now);
            _plain.FetchIsOver(_now, _now);
            foreach (Connection on in _all)
            {
                for (; on.Joined > 0; on.Joined--)
                {
                    if (came is not null)
                    {
                        Admit(on, Fetched(came));
                    }
                }
            }
        }

        private Waiting Fetched(Both token) => new(token, HadRunOut: token.Plain.End <= _now);

        private void Admit(Connection on, Waiting opening)
        {
            HubToken real = opening.Token.Real;
            HubAdmission admission = _real.Admit(on.Real, ref real, Now, out _, opening.HadRunOut);
            (PlainAdmission what, PlainToken plain) = _plain.Admit(
                on.Plain,
                opening.Token.Plain,
                opening.HadRunOut,
                _now,
                _now
            );
            admission.ToString().ShouldBe(what.ToString());
            real.Token.Token.ShouldBe(plain.Text);
            if (what is PlainAdmission.WaitForAnother)
            {
                bool isTheSame = ReferenceEquals(plain, opening.Token.Plain);
                on.InTurn.Add(new Waiting(new Both(real, plain), opening.HadRunOut && isTheSame));
            }
        }

        private void End(Connection on, HubHandOverEnd real, PlainEnd plain)
        {
            if (on is not { Real.Current: { } current, Plain.Call: { } call })
            {
                return;
            }
            _real.HandOverEnded(current, real, Now);
            _plain.Ended(call, plain, _now, _now);
            Waiting[] inTurn = [.. on.InTurn];
            on.InTurn.Clear();
            Compare();
            foreach (Waiting opening in inTurn)
            {
                Admit(on, opening);
            }
        }

        /// <summary>As the loop does it.</summary>
        private void DoWhatIsDue()
        {
            // A call that is given up goes on in this world until it is ended.
            _real.Settle(Now);
            while (_real.TakeDue(Now) is { } due)
            {
                PlainCall call = _plain.NextDue(_now, _now).ShouldNotBeNull();
                due.Token.Token.Token.ShouldBe(call.Token.Text);
                Array
                    .FindIndex(_all, one => ReferenceEquals(one.Real, due.Seat))
                    .ShouldBe(Array.FindIndex(_all, one => ReferenceEquals(one.Plain, call.On)));
            }
            _plain.NextDue(_now, _now).ShouldBeNull();
            bool isDue = _plain.RenewalDueAt(_now, _now) <= _now;
            _real.IsRenewalDue(Now).ShouldBe(isDue);
            _real.IsRenewalNeeded(Now).ShouldBe(_plain.RenewalNeededAt(_now, _now) <= _now);
            if (isDue)
            {
                _real.FetchBegins();
                _plain.FetchBegins();
            }
        }

        /// <summary>Nothing here changes either of them, or a step that was left out would be made by the question.</summary>
        private void Compare()
        {
            (_real.Held?.Token.Token, _real.Attempt?.Token.Token).ShouldBe((_plain.Held?.Text, _plain.Attempt?.Text));
            (_real.Receivers, _real.Renewal is not null).ShouldBe((_plain.Receivers, _plain.IsFetching));
            foreach (Connection on in _gone is { } gone ? [.. _all, gone] : _all)
            {
                Describe(on.Real.Current).ShouldBe(Describe(on.Plain.Call));
                (on.Real.Taken?.Token.Token, on.Real.Taken?.IsRefused).ShouldBe(
                    (on.Plain.Has?.Text, on.Plain.Has?.IsRefused)
                );
                on.Real.Receivers.ShouldBe(on.Plain.Receivers);
            }
            double? next = _real.NextIn(Now)?.TotalSeconds;
            double? plain = _plain.NextAt(_now, _now) - _now;
            // What was due before is due now.
            (next < 0 ? 0 : next).ShouldBe(plain < 0 ? 0 : plain);
        }

        private static string Describe(HubHandOver? one) =>
            one is null
                ? ""
                : $"{one.Token.Token.Token} {one.Token.IsRefused} {one.Openings} {one.BackgroundUntil?.TotalSeconds} {one.IsGivenUp}";

        private static string Describe(PlainCall? one) =>
            one is null
                ? ""
                : $"{one.Token.Text} {one.Token.IsRefused} {one.Openings} {one.RenewalUntil} {one.IsGivenUp}";

        /// <summary>All that what comes can depend on, with times from now on and texts by the order in which they stand here.</summary>
        public string State()
        {
            Dictionary<string, int> names = new(StringComparer.Ordinal);
            StringBuilder state = new();
            Token(_plain.Held);
            Token(_plain.Attempt);
            state
                .Append(_plain.IsClosed)
                .Append(_plain.IsFetching)
                .Append(' ')
                .Append(_plain.NextAt(_now, _now) - _now)
                .Append(' ');
            _plain.Describe(state, _now, Name);
            foreach (Connection on in _gone is { } gone ? [.. _all, gone] : _all)
            {
                state.Append('|').Append(on.Plain.Receivers).Append(' ').Append(on.Joined).Append(' ');
                Token(on.Plain.Has);
                Token(on.Plain.Call?.Token);
                state
                    .Append(on.Plain.Call?.Openings)
                    .Append(' ')
                    .Append(on.Plain.Call?.RenewalUntil - _now)
                    .Append(' ');
                foreach (Waiting waiting in on.InTurn)
                {
                    Token(waiting.Token.Plain);
                    state.Append(waiting.HadRunOut);
                }
                foreach ((HubToken token, TimeSpan endedAt) in on.Real.InVain)
                {
                    state
                        .Append(Name(token.Token.Token))
                        .Append('@')
                        .Append(Math.Max(-31, endedAt.TotalSeconds - _now));
                }
            }
            if (_last is { } last)
            {
                state.Append('|').Append(Name(last.Text)).Append(' ').Append(Math.Max(-1000, last.End - _now));
            }
            return state.ToString();

            int Name(string text) => names.TryGetValue(text, out int name) ? name : names[text] = names.Count;

            void Token(PlainToken? token)
            {
                if (token is not null)
                {
                    state.Append(Name(token.Text)).Append(token.IsRefused ? '!' : ':').Append(token.End - _now);
                }
                state.Append(' ');
            }
        }
    }
}
