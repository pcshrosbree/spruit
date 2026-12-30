using System.Globalization;
using System.Text.Json;
using Shouldly;
using Spruit.Envelopes.Counting;
using Spruit.Envelopes.Writing;

namespace Spruit.Envelopes.Tests.Counting;

#pragma warning disable IDISP003, IDISP006, IDISP016 // A list says when a batch is disposed of, and it can be used after that.
#pragma warning disable VSTHRD003 // The lists hold a send on one step and let it end on another. No thread has to come back for it.

/// <summary>Plays one of the shared lists of steps, as <c>testdata/envelopes/counting.md</c> says it.</summary>
internal sealed class ListPlayer(long limit)
{
    private const int KindsOfFailure = 4;

    /// <summary>A function can break its promise, as code without the checks for null does.</summary>
    private static readonly Task s_noTask = null!; // As above.

    private readonly EventNumbering _numbering = new("3", limit);

    /// <summary>The names of the runs that have begun, by their number in the list.</summary>
    private readonly Dictionary<int, string> _runs = [];

    /// <summary>All names that an event has had, also those that were forgotten.</summary>
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    private readonly Queue<Pending> _stale = new();
    private NumberedBatch? _newest;
    private NumberedBatch? _old;
    private Pending? _pending;

    /// <summary>The run that the newest batch would begin, as long as its send function wasn't called.</summary>
    private (int Run, string Name)? _drawn;

    /// <summary>The last number of the open run that was confirmed, and how many events the newest batch has. So it is known whether a number is left.</summary>
    private long _confirmed;
    private long _inBatch;

    private int _failures;
    private int _addCalls;
    private int _sendCalls;

    private sealed record Pending(TaskCompletionSource Function, Task<SendEnd> Call, NumberedBatch Batch);

    private NumberedBatch Newest => _newest.ShouldNotBeNull();

    internal async Task PlayAsync(JsonElement step)
    {
        (_addCalls, _sendCalls) = (0, 0);
        JsonElement does = step.GetProperty("do");
        JsonElement gives = step.GetProperty("gives");
        string call = "";
        string? answer = null;
        using (JsonElement.ObjectEnumerator all = does.EnumerateObject())
        {
            JsonProperty first = all.First();
            (call, answer) = (first.Name, first.Value.GetString());
        }
        switch (call)
        {
            case "begin":
                Begin(gives);
                break;
            case "add":
                Add(answer, does.GetProperty("source").GetString().ShouldNotBeNull(), gives);
                break;
            case "send":
                await SendAsync(answer, gives);
                break;
            case "late":
                await EndSendAsync(_pending.ShouldNotBeNull(), answer, gives.GetString());
                _pending = null;
                CountTheEnd();
                break;
            case "stale":
                await EndSendAsync(_stale.Dequeue(), answer, "not-known");
                break;
            case "end":
                End(gives.GetString());
                break;
            case "old":
                UseOld(answer);
                break;
            case "close":
                await CloseAsync(answer, gives);
                break;
            default:
                throw new InvalidOperationException($"There is no step {call}.");
        }
    }

    private void Begin(JsonElement gives)
    {
        if (gives.GetString() is "throws")
        {
            Should.Throw<InvalidOperationException>(_numbering.BeginBatch);
            return;
        }
        _old = _newest;
        _newest = _numbering.BeginBatch();
        _drawn = null;
        _inBatch = 0;
        _newest.End.ShouldBe(SendEnd.None);
    }

    private void Add(string? answer, string source, JsonElement gives)
    {
        Sent? sent = null;
        EnvelopeDetails details = new() { Type = answer is "refused" ? "" : "com.example.reading", Source = source };
        Refusal? refusal = null;

        bool TryAdd() =>
            Newest.TryAdd(
                details,
                ownProperties: null,
                answer,
                (answer, envelope) =>
                {
                    _addCalls++;
                    sent = new Sent(envelope);
                    return answer is "throws" ? throw new ProgramException() : answer is "fits";
                },
                out refusal
            );

        if (gives.ValueKind is JsonValueKind.Object)
        {
            TryAdd().ShouldBeTrue();
            refusal.ShouldBeNull();
            _addCalls.ShouldBe(1);
            _inBatch++;
            Check(sent, gives, source);
            return;
        }
        switch (gives.GetString())
        {
            case "refused":
                TryAdd().ShouldBeFalse();
                refusal.ShouldBe(new Refusal(RefusalReason.Empty, "type"));
                _addCalls.ShouldBe(0);
                break;
            case "no-room":
                TryAdd().ShouldBeFalse();
                refusal.ShouldBeNull();
                // The function is asked only if a number is left.
                _addCalls.ShouldBe(_confirmed + _inBatch < limit ? 1 : 0);
                break;
            case "throws" when Newest.End is SendEnd.None && _pending is null:
                Should.Throw<ProgramException>(() => TryAdd());
                _addCalls.ShouldBe(1);
                Newest.End.ShouldBe(SendEnd.NothingSent);
                break;
            case "throws":
                Should.Throw<InvalidOperationException>(() => TryAdd());
                _addCalls.ShouldBe(0);
                break;
            default:
                throw new InvalidOperationException($"No answer {gives}.");
        }
    }

    private async Task SendAsync(string? answer, JsonElement gives)
    {
        SendEnd before = Newest.End;
        TaskCompletionSource function = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<SendEnd> CallAsync() =>
            Newest.SendAsync(function, Called(answer), new CancellationToken(answer is "cancelled-before"));

        switch (gives.GetString())
        {
            case "throws":
                ShouldBeRefused(CallAsync);
                (_sendCalls, Newest.End).ShouldBe((0, before));
                return;
            case "pending":
                _pending = new Pending(function, CallAsync(), Newest);
                _pending.Call.IsCompleted.ShouldBeFalse();
                break;
            case "not-called":
                await CheckNotCalledAsync(CallAsync(), answer);
                Newest.End.ShouldBe(SendEnd.NothingSent);
                return;
            case "confirmed":
                (await CallAsync()).ShouldBe(SendEnd.Confirmed);
                Newest.End.ShouldBe(SendEnd.Confirmed);
                break;
            default:
                gives.GetString().ShouldBe("not-known");
                await ShouldFailAsync(CallAsync());
                Newest.End.ShouldBe(SendEnd.NotKnown);
                break;
        }
        _sendCalls.ShouldBe(1);
        BeginRun();
        if (_pending is null)
        {
            CountTheEnd();
        }
    }

    /// <summary>The send function that was held ends now.</summary>
    private static async Task EndSendAsync(Pending pending, string? answer, string? end)
    {
        SendEnd wanted = end is "confirmed" ? SendEnd.Confirmed : SendEnd.NotKnown;
        if (answer is "ok")
        {
            pending.Function.SetResult();
            (await pending.Call).ShouldBe(wanted);
        }
        else
        {
            pending.Function.SetException(new ProgramException());
            await ShouldFailAsync(pending.Call);
        }
        pending.Batch.End.ShouldBe(wanted);
    }

    private void End(string? gives)
    {
        SendEnd before = Newest.End;
        Newest.Dispose();
        if (gives is "not-known")
        {
            Newest.End.ShouldBe(SendEnd.NotKnown);
            _stale.Enqueue(_pending.ShouldNotBeNull());
            _pending = null;
            CountTheEnd();
            return;
        }
        Newest.End.ShouldBe(before is SendEnd.None ? SendEnd.NothingSent : before);
    }

    private void UseOld(string? call)
    {
        NumberedBatch old = _old.ShouldNotBeNull();
        SendEnd before = old.End;
        switch (call)
        {
            case "end":
                old.Dispose();
                break;
            case "add":
                EnvelopeDetails details = new() { Type = "com.example.reading", Source = "a" };
                Should.Throw<InvalidOperationException>(() =>
                    old.TryAdd(details, ownProperties: null, 0, (_, _) => ++_addCalls > 0, out _)
                );
                break;
            default:
                call.ShouldBe("send");
                ShouldBeRefused(() => old.SendAsync(new TaskCompletionSource(), Called("ok"), CancellationToken.None));
                break;
        }
        (_addCalls, _sendCalls, old.End).ShouldBe((0, 0, before));
    }

    private async Task CloseAsync(string? answer, JsonElement gives)
    {
        Sent? sent = null;
        Func<TaskCompletionSource, CancellationToken, Task> called = Called(answer);
        Task<SendEnd> CallAsync() =>
            _numbering.EndRunAsync(
                new TaskCompletionSource(),
                (function, closing, cancellation) =>
                {
                    sent = new Sent(closing.Envelope);
                    return called(function, cancellation);
                },
                new CancellationToken(answer is "cancelled-before")
            );

        if (gives.ValueKind is not JsonValueKind.Object)
        {
            if (gives.GetString() is "throws")
            {
                ShouldBeRefused(CallAsync);
                _sendCalls.ShouldBe(0);
                return;
            }
            gives.GetString().ShouldBe("not-called");
            await CheckNotCalledAsync(CallAsync(), answer);
            return;
        }
        _drawn = null;
        if (gives.GetProperty("batch").GetString() is "confirmed")
        {
            (await CallAsync()).ShouldBe(SendEnd.Confirmed);
        }
        else
        {
            await ShouldFailAsync(CallAsync());
        }
        _sendCalls.ShouldBe(1);
        Check(sent, gives, gives.GetProperty("source").GetString());
        sent.ShouldNotBeNull()["type"].ShouldBe("spruit.run.closed");
        BeginRun();
        _confirmed = 0;
    }

    private async Task CheckNotCalledAsync(Task<SendEnd> call, string? answer)
    {
        // Before the wait: a function that was called all the same can be one that never ends.
        _sendCalls.ShouldBe(0);
        if (answer is "cancelled-before")
        {
            await Should.ThrowAsync<OperationCanceledException>(call);
        }
        else
        {
            (await call).ShouldBe(SendEnd.NothingSent);
        }
    }

    /// <summary>A send function that ends in this way. Each failure takes the next of four kinds.</summary>
    private Func<TaskCompletionSource, CancellationToken, Task> Called(string? answer) =>
        (function, _) =>
        {
            _sendCalls++;
            return answer switch
            {
                "pending" => function.Task,
                "fails" => (_failures++ % KindsOfFailure) switch
                {
                    0 => throw new ProgramException(),
                    1 => Task.FromException(new ProgramException()),
                    2 => Task.FromCanceled(new CancellationToken(canceled: true)),
                    _ => s_noTask,
                },
                _ => Task.CompletedTask,
            };
        };

    /// <summary>The call fails at once, and not only when somebody waits for it.</summary>
    private static void ShouldBeRefused(Func<Task<SendEnd>> call)
    {
        Task<SendEnd>? started = null;
        Should.Throw<InvalidOperationException>(void () => started = call());
        started.ShouldBeNull();
    }

    private static async Task ShouldFailAsync(Task call)
    {
        Exception thrown = await Should.ThrowAsync<Exception>(call);
        (thrown is ProgramException or OperationCanceledException or NullReferenceException).ShouldBeTrue(
            thrown.ToString()
        );
    }

    /// <summary>The newest batch's send has ended. If it wasn't confirmed, or the run is full, the next event begins a new run.</summary>
    private void CountTheEnd()
    {
        long last = _confirmed + _inBatch;
        _confirmed = Newest.End is SendEnd.Confirmed && last < limit ? last : 0;
    }

    /// <summary>The send function was called, so a name that was drawn for the batch is the run's for good.</summary>
    private void BeginRun()
    {
        if (_drawn is { } drawn)
        {
            _runs.Add(drawn.Run, drawn.Name);
            _drawn = null;
        }
    }

    private void Check(Sent? sent, JsonElement gives, string? source)
    {
        sent.ShouldNotBeNull();
        CheckRun(gives.GetProperty("run").GetInt32(), sent["spruitrun"].ShouldNotBeNull());
        long number = gives.GetProperty("number").GetInt64();
        bool isClosing = gives.TryGetProperty("closing", out _);
        sent["spruitnumber"].ShouldBe(Properties.Padded(number));
        sent["spruitconfirmed"].ShouldBe(Properties.Padded(gives.GetProperty("confirmed").GetInt64()));
        sent["spruitended"].ShouldBe(number == 1 ? Earlier(gives) : null);
        sent["spruitclosing"].ShouldBe(isClosing ? "true" : null);
        sent["source"].ShouldBe(source);

        sent.Read(isClosing ? ClosingEvent.JsonContentType : null)
            .TryGetNumbered(out NumberedEvent read)
            .ShouldBeTrue();
        (read.Number, read.IsClosing, read.PartitionKey).ShouldBe((number, isClosing, null));
    }

    private void CheckRun(int run, string name)
    {
        if (_runs.TryGetValue(run, out string? known))
        {
            name.ShouldBe(known);
        }
        else if (_drawn is { } drawn)
        {
            (run, name).ShouldBe(drawn);
        }
        else
        {
            _seen.Add(name).ShouldBeTrue("a new run has the name of an earlier one, or of a batch that was never sent");
            _drawn = (run, name);
        }
    }

    private string? Earlier(JsonElement gives)
    {
        JsonElement earlier = gives.GetProperty("earlier");
        if (earlier.GetArrayLength() == 0)
        {
            return null;
        }
        List<string> parts = [gives.GetProperty("more").GetBoolean() ? "more" : "all"];
        using JsonElement.ArrayEnumerator all = earlier.EnumerateArray();
        foreach (JsonElement one in all)
        {
            JsonElement unknown = one.GetProperty("unknown");
            string range =
                unknown.ValueKind is JsonValueKind.Null ? "" : $",{unknown[0].GetInt64()}-{unknown[1].GetInt64()}";
            parts.Add(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{_runs[one.GetProperty("run").GetInt32()]},{one.GetProperty("confirmed").GetInt64()},{one.GetProperty("last").GetInt64()}{range}"
                )
            );
        }
        return string.Join(';', parts);
    }
}
