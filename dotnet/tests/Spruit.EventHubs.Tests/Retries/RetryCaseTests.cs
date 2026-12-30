using System.Text.Json;
using Shouldly;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Retries;

/// <summary>
/// The retry cases in <c>testdata/retry/</c> about requests to storage. Each goes through a request with its waits, with a clock of the test's own.
/// What was asked, told and sent is written down as text, and so is what has to come. The cases about a token are in <see cref="TokenCaseTests"/>.
/// </summary>
public sealed class RetryCaseTests
{
    private static readonly JsonElement[] s_cases =
    [
        .. RetryCase.Read("cases.json").Where(one => !RetryCase.IsAboutAToken(one)),
    ];

    public static TheoryData<string> Names() => RetryCase.NamesOf(s_cases);

    [Fact]
    public void Names_OfTheSharedCases_AreAllThere() => Names().Count.ShouldBeGreaterThanOrEqualTo(84);

    [Theory]
    [MemberData(nameof(Names))]
    public async Task RunAsync_SharedCase_AsksTellsSendsAndEndsAsWritten(string name)
    {
        JsonElement one = s_cases.Single(one => one.GetProperty("name").ValueEquals(name));
        using Player player = new(one.GetProperty("given"));

        string end = await player.PlayAsync();

        player.ShouldBeAsWritten(one, end);
    }

    private static RequestKind KindOf(JsonElement given) =>
        RetryCase.Get(given, "kind")?.GetString() switch
        {
            null or "read_file" => RequestKind.ReadFile,
            "list_files" => RequestKind.ListFiles,
            { } other => throw new InvalidOperationException(other),
        };

    /// <summary>Plays a case in the storage's place.</summary>
    private sealed class Player : CasePlayer, IRequestWork<int?>
    {
        private JsonElement? _runsOut;
        private bool _isReady;

        public Player(JsonElement given)
            : base(given, KindOf(given))
        {
            if (!given.TryGetProperty("had_token", out JsonElement had) || had.GetBoolean())
            {
                Hub.TokenCame();
            }
            if (!given.TryGetProperty("found_name", out JsonElement found) || found.GetBoolean())
            {
                Hub.NameWasFound();
            }
        }

        public bool HasToken => _runsOut is null;

        public async Task<string> PlayAsync()
        {
            RequestRun<int?> request = new(Kind, this, this, Hub, RetryCase.Time(Given, "limit"), Clock, Program.Token);
            await GoThroughAsync(request.RunAsync());
            if (CancelAt is { } cancelAt && cancelAt > Clock.Now && cancelAt < RetryCase.Time(Given, "taken_at"))
            {
                Clock.Now = cancelAt;
                await Program.CancelAsync();
            }
            await IsPlayedToTheEndAsync();
            RequestResult<int?> result = request.Take();
            return Show(result.End, result.HasAnswer(out int? answer) ? answer : null);
        }

        /// <summary>Room and a token at the beginning, or a new token after a wait. It ends by itself at the limit and at a cancellation, and says which it was.</summary>
        public async Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop)
        {
            NotPrepared = null;
            if (_isReady && HasToken)
            {
                return true;
            }
            TaskCompletionSource<Prepared> over = new();
            lock (Turn)
            {
                Come(over);
            }
            using CancellationTokenRegistration cancelled = stop.Register(() =>
                over.TrySetResult(new(IsToken: false, RequestEndReason.Cancelled))
            );
            // The timer comes last: it tells the player that the request waits.
            using ITimer timer = Clock.CreateTimer(
                _ => over.TrySetResult(new(IsToken: false, RequestEndReason.TimeIsUp)),
                state: null,
                left ?? Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan
            );
            // What comes first settles it. All else is too late, and leaves nothing behind.
            Prepared first = await over.Task;
            if (first.Why is { } why)
            {
                NotPrepared = new RequestEnd(why, Clock.Now, Tries.Count, null, null);
                return false;
            }
            _isReady = true;
            _runsOut = first.IsToken ? null : _runsOut;
            return first.IsToken;
        }

        /// <summary>What has ended a preparation.</summary>
        /// <param name="IsToken">A token has come.</param>
        /// <param name="Why">The limit or a cancellation. Null if the credential has answered.</param>
        private readonly record struct Prepared(bool IsToken, RequestEndReason? Why = null);

        private void Come(TaskCompletionSource<Prepared> over)
        {
            TimeSpan? at;
            bool isToken = true;
            if (_isReady)
            {
                JsonElement renewal = _runsOut.ShouldNotBeNull();
                at = Clock.Now + RetryCase.Time(renewal, "takes");
                isToken = !RetryCase.Has(renewal, "fails");
            }
            else
            {
                at = Given.TryGetProperty("ready_at", out _) ? RetryCase.Time(Given, "ready_at") : TimeSpan.Zero;
            }
            if (at is { } then)
            {
                Come(then, () => over.TrySetResult(new(isToken)));
            }
        }

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) => PrepareAsync(left, stop);

        public RequestEnd? NotPrepared { get; private set; }

        public void TryIsOver(bool counts) { }

        public Task<TryAnswer<int?>> SendAsync(ITryReport report, CancellationToken stop)
        {
            _isReady.ShouldBeTrue();
            HasToken.ShouldBeTrue();
            // The request hears of the outcome at once, and not only after a cancellation at the same moment.
            TaskCompletionSource<TryAnswer<int?>> outcome = new();
            Sent sent = Send(outcome.Task, stop);
            foreach (JsonElement at in RetryCase.List(sent.Script, "bytes_at"))
            {
                Come(sent, TimeSpan.FromMilliseconds(at.GetInt64()), report.BeginAnew);
            }
            if (RetryCase.Get(sent.Script, "sign_in") is { } signIn)
            {
                SignIn(sent, report, outcome, signIn);
            }
            ComeToAnEnd(sent, () => End(sent, outcome, OutcomeOf(sent.Script)));
            return outcome.Task;
        }

        private void SignIn(
            Sent sent,
            ITryReport report,
            TaskCompletionSource<TryAnswer<int?>> outcome,
            JsonElement signIn
        )
        {
            TimeSpan at = RetryCase.Time(signIn, "at").ShouldNotBeNull();
            TimeSpan until = at + RetryCase.Time(signIn, "takes").ShouldNotBeNull();
            Come(sent, at, report.StandStill);
            if (RetryCase.Has(signIn, "fails"))
            {
                Come(sent.From + until, () => End(sent, outcome, new(new TryOutcome(RetryFailure.NoToken))));
                return;
            }
            Come(sent, until, () =>
            {
                Hub.TokenCame();
                report.BeginAnew();
            });
        }

        private void Come(Sent sent, TimeSpan at, Action what) => Come(sent.From + at, () =>
            {
                what();
                return false;
            });

        private bool End(Sent sent, TaskCompletionSource<TryAnswer<int?>> outcome, TryAnswer<int?> answer)
        {
            sent.To = Clock.Now;
            _runsOut = RetryCase.Get(sent.Script, "token_runs_out");
            return outcome.TrySetResult(answer);
        }

        private TryAnswer<int?> OutcomeOf(JsonElement script)
        {
            if (RetryCase.Has(script, "name_found") || RetryCase.Get(script, "status") is not null)
            {
                Hub.NameWasFound();
            }
            int? status = RetryCase.Get(script, "status")?.GetInt32();
            RetryFailure? failure = RetryCase.Get(script, "fault")?.GetString() switch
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
            return new(new TryOutcome(failure, status, RetryCase.Time(script, "requested_wait")), status);
        }

        protected override void IsGranted(JsonElement answer) => _runsOut = RetryCase.Get(answer, "token_runs_out");

        private static string Show(RequestEnd end, int? answer)
        {
            (string outcome, string more) = end.Reason switch
            {
                RequestEndReason.Answered => (
                    "answered",
                    answer is { } status ? RetryCase.Show(status) : "nothing came out"
                ),
                RequestEndReason.Failed => ("not_tried_again", RetryCase.Snake(end.LastFailure)),
                RequestEndReason.Refused => ("refused", ""),
                RequestEndReason.GivenUp => ("gave_up", RetryCase.Snake(end.LastFailure)),
                RequestEndReason.TimeIsUp or RequestEndReason.WaitTooLong => ("time_up", ""),
                RequestEndReason.NoToken => ("no_token", ""),
                RequestEndReason.StrategyThrew => ("threw", end.Exception.ShouldNotBeNull().Message),
                RequestEndReason.Cancelled => ("cancelled", ""),
                _ => (end.Reason.ToString(), ""),
            };
            return $"{outcome} at {RetryCase.Show(end.Elapsed)} after {RetryCase.Show(end.Tries)}: {more}";
        }
    }
}
