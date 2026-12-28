using System.Globalization;
using System.Text.Json;
using Shouldly;
using Spruit.EventHubs.Retries;
using Xunit;

namespace Spruit.EventHubs.Tests.Retries;

/// <summary>Reads the shared cases in <c>testdata/retry/</c>, and writes down as text what has to come.</summary>
internal static class RetryCase
{
    public static JsonElement[] Read(string file) =>
        JsonSerializer
            .Deserialize<JsonElement[]>(
                File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "retry", file))
            )
            .ShouldNotBeNull();

    public static TheoryData<string> NamesOf(IEnumerable<JsonElement> cases) =>
        [
            .. cases
                .Where(one => Get(one, "only") is not { } only || only.ValueEquals(".NET"))
                .Select(one => Text(one, "name")),
        ];

    /// <summary>The case is about the fetch of a new token, and not about a request to storage.</summary>
    public static bool IsAboutAToken(JsonElement one)
    {
        JsonElement given = one.GetProperty("given");
        return Get(given, "old_token_until") is not null
            || Get(given, "kind") is { } kind && kind.ValueEquals("get_token");
    }

    public static string Text(JsonElement one, string key) => one.GetProperty(key).GetString().ShouldNotBeNull();

    public static JsonElement? Get(JsonElement one, string key) =>
        one.TryGetProperty(key, out JsonElement value) && value.ValueKind is not JsonValueKind.Null ? value : null;

    public static JsonElement[] List(JsonElement one, string key) => Get(one, key)?.Deserialize<JsonElement[]>() ?? [];

    public static bool Has(JsonElement one, string key) => Get(one, key) is { ValueKind: JsonValueKind.True };

    public static TimeSpan? Time(JsonElement one, string key) =>
        Get(one, key) is { } value ? TimeSpan.FromMilliseconds(value.GetInt64()) : null;

    public static string Show(long value) => value.ToString(CultureInfo.InvariantCulture);

    public static string Show(TimeSpan? time) => time is { } some ? Show(Milliseconds(some)) : "-";

    /// <summary>A name as the cases write it.</summary>
    public static string Snake<T>(T? name)
        where T : struct, Enum =>
        name is { } some
            ? string.Concat(some.ToString().Select((c, i) => char.IsUpper(c) && i > 0 ? $"_{c}" : $"{c}"))
                .ToLowerInvariant()
            : "-";

    /// <summary>Compares all that was asked, told and sent, and how it ended, with what is written.</summary>
    public static void ShouldBeAsWritten(this CasePlayer player, JsonElement one, string end)
    {
        JsonElement expected = one.GetProperty("expected");
        player.Calls.ShouldBe(List(expected, "calls").Select(ExpectedCall));
        player.Tries.Select(sent => sent.ToString()).ShouldBe(List(expected, "tries").Select(ExpectedTry));
        end.ShouldBe(ExpectedEnd(expected.GetProperty("end")));
        player.Numbers.ShouldAllBe(number => number > 0);
    }

    private static string ExpectedCall(JsonElement call) =>
        $"{Text(call, "call")} at {Number(call, "at", 1)}: {(Get(call, "result") is { } result ? result.GetString() : "-")}, "
        + $"fetch {(Get(call, "fetch") is null ? "1" : Number(call, "fetch"))}, "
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

    /// <summary>A number of the case, or "-". The pauses that have passed are added to a moment, and taken from what is left.</summary>
    private static string Number(JsonElement one, string key, int pauses = 0)
    {
        long passed = Get(one, "pauses")?.GetInt64() ?? 0;
        return Get(one, key) is { } value
            ? Show(value.GetInt64() + pauses * passed * Milliseconds(RequestSteps.PauseAfterNo))
            : "-";
    }

    private static long Milliseconds(TimeSpan time)
    {
        (time.Ticks % TimeSpan.TicksPerMillisecond).ShouldBe(0);
        return time.Ticks / TimeSpan.TicksPerMillisecond;
    }
}

/// <summary>
/// What every case needs: it is the strategy, moves the clock and cancels. The request waits for one thing at a time, and only then does the
/// player go on. A player of its own is the storage or the credential.
/// </summary>
/// <param name="given">What the case gives.</param>
/// <param name="kind">What the request is for.</param>
internal abstract class CasePlayer(JsonElement given, RequestKind kind) : IRetryStrategy, IDisposable
{
    private sealed class StrategyException(string name) : Exception(name);

    /// <summary>What happens at a time while the request waits. What has the lower rank goes first at the same time.</summary>
    private readonly record struct Happening(TimeSpan At, int Rank, Func<bool> Do);

    /// <summary>One try that went out.</summary>
    internal sealed class Sent(JsonElement script, TimeSpan from)
    {
        public JsonElement Script => script;
        public TimeSpan From => from;
        public TimeSpan? To { get; set; }
        public bool IsGivenUp { get; set; }

        public override string ToString() =>
            $"{RetryCase.Show(from)} to {RetryCase.Show(To)}{(IsGivenUp ? ", given up" : "")}";
    }

    /// <summary>The rank of what comes as the case says: after a cancellation and a timer of the same moment.</summary>
    private const int LastRank = 3;

    private readonly Queue<JsonElement> _answers = new(RetryCase.List(given, "strategy"));
    private readonly Queue<JsonElement> _tries = new(RetryCase.List(given, "tries"));
    private readonly List<Happening> _coming = [];

    /// <summary>All that has begun, and what is over once it has heard that nobody waits for it any more.</summary>
    private readonly List<(Task Work, Task Stopped)> _begun = [];
    private int _ended;

    public List<string> Calls { get; } = [];

    public List<Sent> Tries { get; } = [];

    /// <summary>Each number under which the strategy was asked, once.</summary>
    public List<long> Numbers { get; } = [];

    protected JsonElement Given => given;

    protected RequestKind Kind => kind;

    protected TimeSpan? CancelAt { get; } = RetryCase.Time(given, "cancel_at");

    protected RequestClock Clock { get; } = new();

    protected StorageMemory Hub { get; } = new();

    protected CancellationTokenSource Program { get; } = new();

    /// <summary>
    /// The player cancels right after an outcome that comes at the same moment. False if the outcome can be on its way for longer: then the player itself
    /// has to cancel once it has arrived.
    /// </summary>
    protected virtual bool CancelsRightAfterAnOutcome => true;

    /// <summary>Whoever holds it goes on: the player, or the request with its next call to the strategy.</summary>
    protected Lock Turn { get; } = new();

    /// <summary>Lets all happen that the case says, until the request is over.</summary>
    protected async Task GoThroughAsync(Task run)
    {
#pragma warning disable VSTHRD003 // The request needs no thread of the test's.
        while (await Clock.WaitsAnewAsync(run))
        {
            if (Program.IsCancellationRequested)
            {
                // Nothing that it still waits for lasts.
                continue;
            }
            await HasBegunToWaitAsync();
            int events = 0;
            while (!GoOn())
            {
                events++;
                events.ShouldBeLessThan(1_000, "a timer that is set again and again");
            }
        }
        await run;
#pragma warning restore VSTHRD003
    }

    /// <summary>The request has made its timer. What it waits for may still have to begin, on a thread of its own.</summary>
    protected virtual Task HasBegunToWaitAsync() => Task.CompletedTask;

    /// <summary>All of the case has happened, and whatever still runs was told to stop.</summary>
    protected async Task IsPlayedToTheEndAsync()
    {
        foreach ((Task work, Task stopped) in _begun)
        {
            if (!work.IsCompleted)
            {
                await stopped.WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken);
            }
        }
        _answers.ShouldBeEmpty();
        _tries.ShouldBeEmpty();
    }

    /// <summary>The next thing that happens.</summary>
    /// <returns>Whether it has ended the wait.</returns>
    private bool GoOn()
    {
        List<Happening> all;
        lock (Turn)
        {
            all = [.. _coming];
        }
        Happening[] ofThisWait = [.. all];
        if (CancelAt is { } cancel)
        {
            all.Add(new(cancel, 1, Cancel));
        }
        if (Clock.Due is { } due)
        {
            all.Add(new(due, 2, Clock.Fire));
        }
        all.ShouldNotBeEmpty("the request waits for ever");
        Happening next = all.OrderBy(one => one.Rank == 0 ? 0 : 1)
            .ThenBy(one => one.At)
            .ThenBy(one => one.Rank)
            .First();
        lock (Turn)
        {
            _coming.Remove(next);
            Clock.Now = next.At > Clock.Now ? next.At : Clock.Now;
            bool hasEnded = next.Do();
            if (hasEnded && CancelAt <= Clock.Now && CancelsRightAfterAnOutcome)
            {
                // An outcome came just before.
                Program.Cancel();
            }
            if (hasEnded)
            {
                // The next wait can have begun by now, with what comes in it.
                _coming.RemoveAll(one => ofThisWait.Contains(one));
            }
            return hasEnded;
        }
    }

    private bool Cancel()
    {
        Program.Cancel();
        return true;
    }

    /// <summary>Something has begun that has to hear if nobody waits for it any more.</summary>
    protected void Begin(Task work, CancellationToken stop)
    {
        TaskCompletionSource stopped = new();
        stop.Register(stopped.SetResult);
        _begun.Add((work, stopped.Task));
    }

    /// <summary>The next try of the case goes out.</summary>
    protected Sent Send(Task outcome, CancellationToken stop)
    {
        Sent sent = new(_tries.Dequeue(), Clock.Now);
        Tries.Add(sent);
        Begin(outcome, stop);
        return sent;
    }

    /// <summary>The outcome of this try comes when the case says so, if it comes at all.</summary>
    /// <param name="sent">The try.</param>
    /// <param name="end">Gives the outcome. Says whether that has ended the wait.</param>
    protected void ComeToAnEnd(Sent sent, Func<bool> end)
    {
        if (RetryCase.Has(sent.Script, "hangs"))
        {
            return;
        }
        int rank = RetryCase.Has(sent.Script, "before_stop") ? 0 : LastRank;
        Come(sent.From + RetryCase.Time(sent.Script, "after").ShouldNotBeNull(), end, rank);
    }

    /// <summary>This happens then.</summary>
    protected void Come(TimeSpan at, Func<bool> what, int rank = LastRank)
    {
        lock (Turn)
        {
            _coming.Add(new(at, rank, what));
        }
    }

    public virtual TimeSpan? WaitBefore(RetryContext next)
    {
        JsonElement answer = Answer("wait_before", next);
        if (RetryCase.Has(answer, "give_up"))
        {
            return null;
        }
        IsGranted(answer);
        return RetryCase.Time(answer, "wait").ShouldNotBeNull();
    }

    /// <summary>The strategy grants a wait with this answer.</summary>
    protected virtual void IsGranted(JsonElement answer) { }

    public virtual bool MaySend(RetryContext next) => Answer("may_send", next).GetProperty("may_send").GetBoolean();

    public virtual void Ended(RetryContext what, TryResult result)
    {
        if (Tries is [.., { To: null } sent])
        {
            // No outcome has come, so Spruit has given the try up.
            sent.To = Clock.Now;
            sent.IsGivenUp = true;
        }
        Write("ended", what, RetryCase.Snake<TryResult>(result));
        string number = RetryCase.Show(++_ended);
        if (RetryCase.Get(given, "ended_takes") is { } takes)
        {
            Clock.Now += RetryCase.Time(takes, number) ?? TimeSpan.Zero;
        }
        if (RetryCase.Get(given, "ended_throws") is { } throws && RetryCase.Get(throws, number) is { } name)
        {
            throw new StrategyException(name.GetString().ShouldNotBeNull());
        }
    }

    private JsonElement Answer(string call, RetryContext context)
    {
        Write(call, context, "-");
        JsonElement answer = _answers.Dequeue();
        Clock.Now += RetryCase.Time(answer, "takes") ?? TimeSpan.Zero;
        if (RetryCase.Has(answer, "cancelled_inside"))
        {
            Program.Cancel();
        }
        return RetryCase.Get(answer, "throws") is { } name
            ? throw new StrategyException(name.GetString().ShouldNotBeNull())
            : answer;
    }

    private void Write(string call, RetryContext context, string result)
    {
        using Lock.Scope turn = Turn.EnterScope();
        context.Kind.ShouldBe(kind);
        if (!Numbers.Contains(context.RequestNumber))
        {
            Numbers.Add(context.RequestNumber);
        }
        Calls.Add(
            $"{call} at {RetryCase.Show(Clock.Now)}: {result}, fetch {RetryCase.Show(Numbers.IndexOf(context.RequestNumber) + 1)}, "
                + $"elapsed {RetryCase.Show(context.Elapsed)}, left {RetryCase.Show(context.TimeLeft)}, "
                + $"failed {RetryCase.Show(context.FailedTries)}, last {RetryCase.Snake(context.LastFailure)} "
                + $"{(context.HttpStatus is { } status ? RetryCase.Show(status) : "-")}, requested {RetryCase.Show(context.RequestedWait)}"
        );
    }

    public virtual void Dispose()
    {
        Program.Dispose();
        Clock.Dispose();
    }
}
