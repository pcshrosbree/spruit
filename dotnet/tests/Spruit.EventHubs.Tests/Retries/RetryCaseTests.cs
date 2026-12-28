using System.Globalization;
using System.Text.Json;
using Shouldly;
using Spruit.EventHubs.Retries;
using Xunit;

namespace Spruit.EventHubs.Tests.Retries;

/// <summary>
/// The retry cases in <c>testdata/retry/</c>. Each goes through a request with its waits, with a clock of the test's own. What was
/// asked, told and sent is written down as text, and so is what has to come.
/// </summary>
public sealed class RetryCaseTests
{
    private static readonly JsonElement[] s_cases = Read("cases.json");

    /// <summary>A new token is fetched while the old one is still valid.</summary>
    private static readonly JsonElement[] s_renewals = Read("renewals.json");

    private static JsonElement[] Read(string file) =>
        JsonSerializer
            .Deserialize<JsonElement[]>(
                File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "retry", file))
            )
            .ShouldNotBeNull();

    public static TheoryData<string> Names() => NamesOf(s_cases);

    public static TheoryData<string> Renewals() => NamesOf(s_renewals);

    private static TheoryData<string> NamesOf(JsonElement[] cases) =>
        [
            .. cases
                .Where(one => Get(one, "only") is not { } only || only.ValueEquals(".NET"))
                .Select(one => Text(one, "name")),
        ];

    [Fact]
    public void Names_OfTheSharedCases_AreAllThere()
    {
        Names().Count.ShouldBeGreaterThanOrEqualTo(85);
        Renewals().Count.ShouldBeGreaterThanOrEqualTo(27);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public Task RunAsync_SharedCase_AsksTellsSendsAndEndsAsWritten(string name) => PlayAsync(s_cases, name);

    [Theory]
    [MemberData(nameof(Renewals))]
    public Task RunAsync_SharedRenewal_AsksTellsSendsAndEndsAsWritten(string name) => PlayAsync(s_renewals, name);

    private static async Task PlayAsync(JsonElement[] cases, string name)
    {
        JsonElement one = cases.Single(one => one.GetProperty("name").ValueEquals(name));
        using Player player = new(one.GetProperty("given"));

        string end = await player.PlayAsync();

        JsonElement expected = one.GetProperty("expected");
        player.Calls.ShouldBe(List(expected, "calls").Select(ExpectedCall));
        player.Tries.Select(sent => sent.ToString()).ShouldBe(List(expected, "tries").Select(ExpectedTry));
        end.ShouldBe(ExpectedEnd(expected.GetProperty("end")));
        player.Numbers.Distinct().Count().ShouldBeLessThanOrEqualTo(1);
        player.Numbers.ShouldAllBe(number => number > 0);
    }

    private static string Text(JsonElement one, string key) => one.GetProperty(key).GetString().ShouldNotBeNull();

    private static JsonElement? Get(JsonElement one, string key) =>
        one.TryGetProperty(key, out JsonElement value) && value.ValueKind is not JsonValueKind.Null ? value : null;

    private static JsonElement[] List(JsonElement one, string key) => Get(one, key)?.Deserialize<JsonElement[]>() ?? [];

    private static bool Has(JsonElement one, string key) => Get(one, key) is { ValueKind: JsonValueKind.True };

    private static TimeSpan? Time(JsonElement one, string key) =>
        Get(one, key) is { } value ? TimeSpan.FromMilliseconds(value.GetInt64()) : null;

    /// <summary>A number of the case, or "-". The pauses that have passed are added to a moment, and taken from what is left.</summary>
    private static string Number(JsonElement one, string key, int pauses = 0)
    {
        long passed = Get(one, "pauses")?.GetInt64() ?? 0;
        return Get(one, key) is { } value
            ? Show(value.GetInt64() + pauses * passed * Milliseconds(RequestSteps.PauseAfterNo))
            : "-";
    }

    private static string Show(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Show(TimeSpan? time) => time is { } some ? Show(Milliseconds(some)) : "-";

    private static long Milliseconds(TimeSpan time)
    {
        (time.Ticks % TimeSpan.TicksPerMillisecond).ShouldBe(0);
        return time.Ticks / TimeSpan.TicksPerMillisecond;
    }

    /// <summary>A name as the cases write it.</summary>
    private static string Snake<T>(T? name)
        where T : struct, Enum =>
        name is { } some
            ? string.Concat(some.ToString().Select((c, i) => char.IsUpper(c) && i > 0 ? $"_{c}" : $"{c}"))
                .ToLowerInvariant()
            : "-";

    private static string ExpectedCall(JsonElement call) =>
        $"{Text(call, "call")} at {Number(call, "at", 1)}: {(Get(call, "result") is { } result ? result.GetString() : "-")}, "
        + $"elapsed {Number(call, "elapsed", 1)}, left {Number(call, "time_left", -1)}, failed {Number(call, "failed_tries")}, "
        + $"last {(Get(call, "last_failure") is { } last ? last.GetString() : "-")} {Number(call, "http_status")}, "
        + $"requested {Number(call, "requested_wait", -1)}";

    private static string ExpectedTry(JsonElement sent) =>
        $"{Number(sent, "from", 1)} to {Number(sent, "to", 1)}{(Has(sent, "given_up") ? ", given up" : "")}";

    private static string ExpectedEnd(JsonElement end) =>
        $"{Text(end, "outcome")} at {Number(end, "at", 1)} after {Number(end, "tries")}: "
        + (
            Text(end, "outcome") switch
            {
                "answered" => Number(end, "http_status"),
                "gave_up" or "not_tried_again" => Text(end, "last_failure"),
                "threw" => Text(end, "exception"),
                _ => "",
            }
        );

    private sealed class StrategyException(string name) : Exception(name);

    /// <summary>One try that went out.</summary>
    private sealed class Sent(
        JsonElement script,
        TimeSpan from,
        ISilence silence,
        TaskCompletionSource<TryAnswer<int?>> outcome
    )
    {
        public TaskCompletionSource<TryAnswer<int?>> Outcome => outcome;
        public JsonElement Script => script;
        public TimeSpan From => from;
        public ISilence Silence => silence;
        public TimeSpan? To { get; set; }
        public bool IsGivenUp { get; set; }

        public override string ToString() => $"{Show(from)} to {Show(To)}{(IsGivenUp ? ", given up" : "")}";
    }

    /// <summary>
    /// Plays a case: it is the strategy and the storage, moves the clock and cancels. The request waits for one thing at a time, and
    /// only then does the player go on.
    /// </summary>
    private sealed class Player : IRetryStrategy, IRequestWork<int?>, IDisposable
    {
        /// <summary>What happens at a time while the request waits. What has the lower rank goes first at the same time.</summary>
        private readonly record struct Happening(TimeSpan At, int Rank, Func<bool> Do);

        /// <summary>Whoever holds it goes on: the player, or the request with its next call to the strategy.</summary>
        private readonly Lock _turn = new();
        private readonly RequestClock _clock = new();
        private readonly CancellationTokenSource _program = new();
        private readonly StorageMemory _hub = new();
        private readonly JsonElement _given;
        private readonly RequestKind _kind;

        /// <summary>The request is for a new token, and the old one runs out then. Null for any other request.</summary>
        private readonly TimeSpan? _oldTokenUntil;
        private readonly Queue<JsonElement> _answers;
        private readonly Queue<JsonElement> _tries;
        private readonly List<Happening> _coming = [];
        private JsonElement? _runsOut;
        private bool _isReady;

        /// <summary>All that has begun, and what is over once it has heard that nobody waits for it any more.</summary>
        private readonly List<(Task Work, Task Stopped)> _begun = [];
        private int _ended;

        /// <summary>What comes out for a token, so that a lost one is seen. No status is negative.</summary>
        private const int Token = -1;

        public Player(JsonElement given)
        {
            _given = given;
            _oldTokenUntil = Time(given, "old_token_until");
            _kind = Get(given, "kind")?.GetString() switch
            {
                null when _oldTokenUntil is not null => RequestKind.GetToken,
                null or "read_file" => RequestKind.ReadFile,
                "list_files" => RequestKind.ListFiles,
                "get_token" => RequestKind.GetToken,
                { } other => throw new InvalidOperationException(other),
            };
            _answers = new(List(given, "strategy"));
            _tries = new(List(given, "tries"));
            if (!given.TryGetProperty("had_token", out JsonElement had) || had.GetBoolean())
            {
                _hub.TokenCame();
            }
            if (!given.TryGetProperty("found_name", out JsonElement found) || found.GetBoolean())
            {
                _hub.NameWasFound();
            }
        }

        public List<string> Calls { get; } = [];

        public List<Sent> Tries { get; } = [];

        public List<long> Numbers { get; } = [];

        public bool HasToken => _runsOut is null;

        public async Task<string> PlayAsync()
        {
            RequestRun<int?> request = new(
                _kind,
                this,
                this,
                _hub,
                Time(_given, "limit"),
                _clock,
                _program.Token,
                optionalFor: _oldTokenUntil
            );
            TimeSpan? cancelAt = Time(_given, "cancel_at");
            Task run = request.RunAsync();
            while (await _clock.WaitsAnewAsync(run))
            {
                if (_program.IsCancellationRequested)
                {
                    // Nothing that it still waits for lasts.
                    continue;
                }
                int events = 0;
                while (!GoOn(cancelAt))
                {
                    events++;
                    events.ShouldBeLessThan(1_000, "a timer that is set again and again");
                }
            }
            await run;
            if (cancelAt > _clock.Now && cancelAt < Time(_given, "taken_at"))
            {
                _clock.Now = cancelAt.Value;
                await _program.CancelAsync();
            }
            foreach ((Task work, Task stopped) in _begun)
            {
                if (!work.IsCompleted)
                {
                    await stopped.WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken);
                }
            }
            _answers.ShouldBeEmpty();
            _tries.ShouldBeEmpty();
            RequestResult<int?> result = request.Take();
            return Show(result.End, result.HasAnswer(out int? answer) ? answer : null);
        }

        /// <summary>The next thing that happens.</summary>
        /// <returns>Whether it has ended the wait.</returns>
        private bool GoOn(TimeSpan? cancelAt)
        {
            List<Happening> all = [.. _coming];
            if (cancelAt is { } cancel)
            {
                all.Add(new(cancel, 1, Cancel));
            }
            if (_clock.Due is { } due)
            {
                all.Add(new(due, 2, _clock.Fire));
            }
            all.ShouldNotBeEmpty("the request waits for ever");
            Happening next = all.OrderBy(one => one.Rank == 0 ? 0 : 1)
                .ThenBy(one => one.At)
                .ThenBy(one => one.Rank)
                .First();
            lock (_turn)
            {
                _coming.Remove(next);
                _clock.Now = next.At > _clock.Now ? next.At : _clock.Now;
                bool hasEnded = next.Do();
                if (hasEnded && cancelAt <= _clock.Now)
                {
                    // An outcome came just before.
                    _program.Cancel();
                }
                if (hasEnded)
                {
                    _coming.Clear();
                }
                return hasEnded;
            }
        }

        private bool Cancel()
        {
            _program.Cancel();
            return true;
        }

        /// <summary>Room and a token at the beginning, or a new token after a wait.</summary>
        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop)
        {
            if (_isReady && HasToken)
            {
                return Task.FromResult(true);
            }
            TaskCompletionSource<bool> ready = new();
            Begin(ready.Task, stop);
            lock (_turn)
            {
                Come(ready);
            }
            return ready.Task;
        }

        private void Begin(Task work, CancellationToken stop)
        {
            TaskCompletionSource stopped = new();
            stop.Register(stopped.SetResult);
            _begun.Add((work, stopped.Task));
        }

        private void Come(TaskCompletionSource<bool> ready)
        {
            TimeSpan? at;
            bool isToken = true;
            if (_isReady)
            {
                JsonElement renewal = _runsOut.ShouldNotBeNull();
                at = _clock.Now + Time(renewal, "takes");
                isToken = !Has(renewal, "fails");
            }
            else
            {
                at = _given.TryGetProperty("ready_at", out _) ? Time(_given, "ready_at") : TimeSpan.Zero;
            }
            if (at is { } then)
            {
                _coming.Add(new(then, 3, () =>
                    {
                        _isReady = true;
                        _runsOut = isToken ? null : _runsOut;
                        return ready.TrySetResult(isToken);
                    }));
            }
        }

        public Task<TryAnswer<int?>> SendAsync(ISilence silence, CancellationToken stop)
        {
            _isReady.ShouldBeTrue();
            HasToken.ShouldBeTrue();
            // The request hears of the outcome at once, and not only after a cancellation at the same moment.
            TaskCompletionSource<TryAnswer<int?>> outcome = new();
            Sent sent = new(_tries.Dequeue(), _clock.Now, silence, outcome);
            Tries.Add(sent);
            Begin(outcome.Task, stop);
            foreach (JsonElement at in List(sent.Script, "bytes_at"))
            {
                Come(sent, TimeSpan.FromMilliseconds(at.GetInt64()), sent.Silence.BeginAnew);
            }
            if (Get(sent.Script, "sign_in") is { } signIn)
            {
                SignIn(sent, signIn);
            }
            if (!Has(sent.Script, "hangs"))
            {
                int rank = Has(sent.Script, "before_stop") ? 0 : 3;
                _coming.Add(
                    new(sent.From + Time(sent.Script, "after").ShouldNotBeNull(), rank, () =>
                        End(sent, OutcomeOf(sent.Script))
                    )
                );
            }
            return outcome.Task;
        }

        private void SignIn(Sent sent, JsonElement signIn)
        {
            TimeSpan at = Time(signIn, "at").ShouldNotBeNull();
            TimeSpan until = at + Time(signIn, "takes").ShouldNotBeNull();
            Come(sent, at, sent.Silence.StandStill);
            if (Has(signIn, "fails"))
            {
                _coming.Add(new(sent.From + until, 3, () => End(sent, new(new TryOutcome(RetryFailure.NoToken)))));
                return;
            }
            Come(sent, until, () =>
            {
                _hub.TokenCame();
                sent.Silence.BeginAnew();
            });
        }

        private void Come(Sent sent, TimeSpan at, Action what) => _coming.Add(new(sent.From + at, 3, () =>
                {
                    what();
                    return false;
                }));

        private bool End(Sent sent, TryAnswer<int?> outcome)
        {
            sent.To = _clock.Now;
            _runsOut = Get(sent.Script, "token_runs_out");
            return sent.Outcome.TrySetResult(outcome);
        }

        private TryAnswer<int?> OutcomeOf(JsonElement script)
        {
            if (Has(script, "name_found") || Get(script, "status") is not null)
            {
                _hub.NameWasFound();
            }
            if (Has(script, "token"))
            {
                _hub.TokenCame();
                return new(new TryOutcome(null), Token);
            }
            int? status = Get(script, "status")?.GetInt32();
            RetryFailure? failure = Get(script, "fault")?.GetString() switch
            {
                "no_connection" => RetryFailure.NoConnection,
                "host_not_found" => RetryFailure.HostNotFound,
                "no_token" => RetryFailure.NoToken,
                "broken_off" => RetryFailure.BrokenOff,
                { } other => throw new InvalidOperationException(other),
                null => status switch
                {
                    429 or 503 => RetryFailure.Busy,
                    408 or 500 or 502 or 504 => RetryFailure.ServerError,
                    _ => null,
                },
            };
            return new(new TryOutcome(failure, status, Time(script, "requested_wait")), status);
        }

        public TimeSpan? WaitBefore(RetryContext next)
        {
            JsonElement answer = Answer("wait_before", next);
            if (Has(answer, "give_up"))
            {
                return null;
            }
            _runsOut = Get(answer, "token_runs_out");
            return Time(answer, "wait").ShouldNotBeNull();
        }

        public bool MaySend(RetryContext next) => Answer("may_send", next).GetProperty("may_send").GetBoolean();

        public void Ended(RetryContext what, TryResult result)
        {
            if (Tries is [.., { To: null } sent])
            {
                // No outcome has come, so Spruit has given the try up.
                sent.To = _clock.Now;
                sent.IsGivenUp = true;
            }
            Write("ended", what, Snake<TryResult>(result));
            string number = Show(++_ended);
            if (Get(_given, "ended_throws") is { } throws && Get(throws, number) is { } name)
            {
                throw new StrategyException(name.GetString().ShouldNotBeNull());
            }
        }

        private JsonElement Answer(string call, RetryContext context)
        {
            Write(call, context, "-");
            JsonElement answer = _answers.Dequeue();
            _clock.Now += Time(answer, "takes") ?? TimeSpan.Zero;
            if (Has(answer, "cancelled_inside"))
            {
                _program.Cancel();
            }
            return Get(answer, "throws") is { } name
                ? throw new StrategyException(name.GetString().ShouldNotBeNull())
                : answer;
        }

        private void Write(string call, RetryContext context, string result)
        {
            using Lock.Scope turn = _turn.EnterScope();
            context.Kind.ShouldBe(_kind);
            Numbers.Add(context.RequestNumber);
            Calls.Add(
                $"{call} at {Show(_clock.Now)}: {result}, elapsed {Show(context.Elapsed)}, left {Show(context.TimeLeft)}, "
                    + $"failed {Show(context.FailedTries)}, last {Snake(context.LastFailure)} "
                    + $"{(context.HttpStatus is { } status ? Show(status) : "-")}, requested {Show(context.RequestedWait)}"
            );
        }

        private static string Show(RequestEnd end, int? answer)
        {
            (string outcome, string more) = end.Reason switch
            {
                RequestEndReason.Answered => (
                    "answered",
                    answer switch
                    {
                        null => "nothing came out",
                        Token => "-",
                        { } status => RetryCaseTests.Show(status),
                    }
                ),
                RequestEndReason.Failed => ("not_tried_again", Snake(end.LastFailure)),
                RequestEndReason.Refused => ("refused", ""),
                RequestEndReason.GivenUp => ("gave_up", Snake(end.LastFailure)),
                RequestEndReason.TimeIsUp or RequestEndReason.WaitTooLong => ("time_up", ""),
                RequestEndReason.NoToken => ("no_token", ""),
                RequestEndReason.NotNeeded => ("old_token", answer is null ? "" : "a token came out"),
                RequestEndReason.StrategyThrew => ("threw", end.Exception.ShouldNotBeNull().Message),
                _ => ("cancelled", ""),
            };
            return $"{outcome} at {RetryCaseTests.Show(end.Elapsed)} after {RetryCaseTests.Show(end.Tries)}: {more}";
        }

        private static string Show(TimeSpan? time) => RetryCaseTests.Show(time);

        private static string Show(long value) => RetryCaseTests.Show(value);

        public void Dispose()
        {
            _program.Dispose();
            _clock.Dispose();
        }
    }
}
