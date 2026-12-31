using System.Buffers;
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Shouldly;
using Spruit.Envelopes.Checking;
using Xunit;

namespace Spruit.Envelopes.Tests.Checking;

/// <summary>What the check does with a whole event (CHECK-11 to CHECK-15), where the shared lists can't show it.</summary>
public sealed class EventCheckTests
{
    private const string Secret = "The first secret of this test...";

    private readonly List<Finding> _findings = [];

    private Verdict Take(EventCheck check, Step step, EventParts parts) =>
        check.Take(step.Read(), parts.Content, 0, _findings);

    private static EventCheck WithAKnownKey(int mostEvents = DeliveredEvents.Most) =>
        new(PartitionCheck.MostHoles, PartitionCheck.MostRuns, mostEvents, Key);

    private static void Key(Span<byte> room) => System.Text.Encoding.ASCII.GetBytes(Secret, room);

    /// <summary>The first event stays until 16,384 others have gone in, and no longer.</summary>
    [Fact]
    public void Take_AsManyOthersAsThereIsRoomFor_PushTheFirstOneOut()
    {
        using EventCheck check = new();
        Envelope envelope = Step.Ours(1, 1).Read();
        Verdict Give(int content) => check.Take(envelope, EventParts.WithBody(content).Content, 0, _findings);
        for (int i = 0; i < 16_384; i++)
        {
            Give(i).IsDelivered.ShouldBeTrue();
        }

        Give(0).IsDelivered.ShouldBeFalse();
        Give(16_384).IsDelivered.ShouldBeTrue();
        Give(1).IsDelivered.ShouldBeFalse();
        Give(0).IsDelivered.ShouldBeTrue();
        Give(1).IsDelivered.ShouldBeTrue();
    }

    /// <summary>Thousands of different events with one run and number don't make the way to any of them longer.</summary>
    [Fact]
    public void Take_ThousandsOfEventsWithOneNumber_LooksAtFewPlaces()
    {
        using EventCheck check = WithAKnownKey();
        Envelope envelope = Step.Ours(1, 1).Read();

        MostSteps(check, 40_000, i => check.Take(envelope, EventParts.WithBody(i % 20_000).Content, 0, _findings))
            .ShouldBeLessThan(40);

        check.Repeats.ShouldBe(0);
    }

    /// <summary>Numbers whose lowest bits are all the same, as somebody may choose them, don't meet in one place.</summary>
    [Fact]
    public void Take_NumbersChosenToMeet_LooksAtFewPlaces()
    {
        using EventCheck check = WithAKnownKey();
        Envelope[] envelopes = [.. Enumerable.Range(1, 20_000).Select(i => Step.Ours(1, (long)i << 20).Read())];

        MostSteps(check, 40_000, i => check.Take(envelopes[i % 20_000], new EventParts().Content, 0, _findings))
            .ShouldBeLessThan(40);

        check.Repeats.ShouldBe(0);
    }

    private static long MostSteps(EventCheck check, int events, Action<int> take)
    {
        long most = 0;
        for (int i = 0; i < events; i++)
        {
            long before = check.Steps;
            take(i);
            most = Math.Max(most, check.Steps - before);
        }
        // A counter that stands still would let every bound hold.
        check.Steps.ShouldBeGreaterThan(events);
        return most;
    }

    /// <summary>Two events are the same only if the run, the number and the hash are equal, each in all its bits.</summary>
    [Fact]
    public void Has_EventThatDiffersInOnePart_IsNotInTheList()
    {
        UInt128 high = UInt128.One << 64;
        DeliveredEvents list = new(4);
        list.Add(new DeliveredEvent(new RunName(high + 1), 1, high + 1), 0);

        list.Has(new DeliveredEvent(new RunName(high + 1), 1, high + 1)).ShouldBeTrue();
        // Each of these has the same place in the table as the first, so that only the comparison can tell them apart.
        list.Has(new DeliveredEvent(new RunName(1), 1, high + 1)).ShouldBeFalse();
        list.Has(new DeliveredEvent(new RunName(high), 1, high + 1)).ShouldBeFalse();
        list.Has(new DeliveredEvent(new RunName(high + 1), 2, high + 1)).ShouldBeFalse();
        list.Has(new DeliveredEvent(new RunName(high + 1), 1, 1)).ShouldBeFalse();
        list.Has(new DeliveredEvent(new RunName(high + 1), 1, high + 5)).ShouldBeFalse();
    }

    /// <summary>
    /// Somebody makes an event whose bytes would be complete only with those of the next one. If they stayed in the hash, that next event would look like
    /// one that was delivered, and vanish.
    /// </summary>
    [Fact]
    public void Take_EventThatLeavesTheBeginningOfAnother_DoesNotHideTheNextOne()
    {
        const string Run = "0000000000000001000000000000002a";
        EventParts honest = new() { Annotations = [new NamedValue("x", ContentValue.FromLong(7))], Body = null };
        byte[] form = honest.SlowForm(Run, 1);
        // What stands behind the run, up to and with the name. The run itself reads as a count of 1 and a length of 42.
        string name = System.Text.Encoding.ASCII.GetString(form.AsSpan(16, 42));
        EventParts complete = new()
        {
            Properties = [new NamedValue("p", ContentValue.FromBytes(new byte[513]))],
            Annotations = [new NamedValue(name, ContentValue.FromLong(7))],
            Body = null,
        };
        EventParts broken = complete with { Annotations = [new NamedValue(name, ContentValue.FromText("\uD83D"))] };
        complete.SlowForm(Run, 1).AsSpan().EndsWith(form).ShouldBeTrue();
        SortedDictionary<string, string> fields = Properties.Fields(1);
        fields["spruitrun"] = Run;
        Envelope envelope = Properties.Of(fields).Read();
        using EventCheck check = WithAKnownKey();

        foreach (EventParts parts in (EventParts[])[complete, broken, honest])
        {
            check
                .Take(envelope, parts.Content, 0, _findings)
                .ShouldBe(new Verdict(ReferenceEquals(parts, complete) ? Answer.New : Answer.CameBefore, true));
        }
    }

    /// <summary>
    /// An exception once a part of an event has gone to the hash comes out as it is. The bytes that it left behind reach no other event, since the check takes
    /// none of ours any more.
    /// </summary>
    [Fact]
    public void Take_AfterAnExceptionFromTheHash_TakesNoEventOfOurs()
    {
        InvalidOperationException reason = new("The memory is gone.");
        using LostMemory lost = new(reason);
        using EventCheck check = WithAKnownKey();
        EventParts whole = new();
        EventParts broken = new()
        {
            PartitionKey = new string('a', 2_000),
            Properties = [new NamedValue("p", ContentValue.FromBytes(lost.Memory))],
        };
        Take(check, Step.Ours(1, 1), whole).IsDelivered.ShouldBeTrue();

        Should.Throw<InvalidOperationException>(() => Take(check, Step.Ours(1, 2), broken)).ShouldBeSameAs(reason);

        Should.Throw<ObjectDisposedException>(() => Take(check, Step.Ours(1, 1), whole));
        Should.Throw<ObjectDisposedException>(() => Take(check, Step.Ours(1, 3), whole));
        check.Repeats.ShouldBe(0);
    }

    /// <summary>The check borrows an event only for the call, and holds no text or bytes of it after that.</summary>
    [Fact]
    public void Take_EventWithTexts_KeepsNoneOfThem()
    {
        using EventCheck check = WithAKnownKey();
        EventParts parts = new()
        {
            PartitionKey = "borrowed key",
            Properties =
            [
                new NamedValue("borrowed name", ContentValue.FromText("borrowed text")),
                new NamedValue("borrowed other name", default),
            ],
        };

        Take(check, Step.Ours(1, 1), parts).IsDelivered.ShouldBeTrue();
        // The first name is written, and the half of a pair ends the work.
        Take(check, Step.Ours(1, 2), parts with { Annotations = [new NamedValue("borrowed \uD83D", default)] });
        check.NotCompared.ShouldBe(0);

        Shown(check, all: true).ShouldNotContain(text => text.Contains("borrowed", StringComparison.Ordinal));
    }

    /// <summary>Only an event of ours goes into the list, whatever content comes with the others.</summary>
    [Fact]
    public void Take_EventsThatAreNotOurs_AreAlwaysDelivered()
    {
        using EventCheck check = WithAKnownKey();
        foreach (Step step in (Step[])[Step.Ordinary, Step.CloudEvent, Step.Failed(0)])
        {
            Take(check, step, new EventParts()).IsDelivered.ShouldBeTrue();
            Take(check, step, new EventParts()).ShouldBe(new Verdict(Answer.None, true));
        }
        (check.Repeats + check.NotCompared).ShouldBe(0);
    }

    /// <summary>Without random bits, there is no check, and the reason comes out as it is.</summary>
    [Fact]
    public void EventCheck_NoRandomBits_IsNotMade()
    {
        CryptographicException reason = new("No random bits.");

        Should.Throw<CryptographicException>(() => MakeWith(_ => throw reason)).ShouldBeSameAs(reason);
    }

    private static void MakeWith(Action<Span<byte>> fill)
    {
        using EventCheck check = new(PartitionCheck.MostHoles, PartitionCheck.MostRuns, DeliveredEvents.Most, fill);
    }

    /// <summary>Each check draws a key of its own, of 32 bytes.</summary>
    [Fact]
    public void EventCheck_TwoOfThem_HaveDifferentKeys()
    {
        using EventCheck one = new();
        using EventCheck other = new();
        int length = 0;
        using EventCheck third = new(16, 100, 4, room => length = room.Length);

        HashIn(one).ShouldNotBe(HashIn(other));
        length.ShouldBe(32);
    }

    [Fact]
    public void Take_AfterDispose_Throws()
    {
        using EventCheck check = WithAKnownKey();
        End(check);
        End(check);

        Should.Throw<ObjectDisposedException>(() => Take(check, Step.Ours(1, 1), new EventParts()));
    }

    /// <summary>
    /// Neither the key nor a hash can be read from a check: not in what a debugger shows of it, not in a text, and not in an error.
    /// </summary>
    [Fact]
    public void EventCheck_WhateverItShows_HasNoKeyAndNoHash()
    {
        using EventCheck check = WithAKnownKey(4);
        Take(check, Step.Ours(1, 1), new EventParts());
        Verdict verdict = Take(check, Step.Ours(1, 1), EventParts.WithBody(1));
        _findings.ShouldHaveSingleItem();
        UInt128 hash = HashIn(check);
        string[] secrets =
        [
            Secret,
            Convert.ToHexString(System.Text.Encoding.ASCII.GetBytes(Secret)),
            hash.ToString("x32", CultureInfo.InvariantCulture),
            ((ulong)hash).ToString(CultureInfo.InvariantCulture),
            ((ulong)(hash >> 64)).ToString(CultureInfo.InvariantCulture),
        ];

        List<string> shown = Shown(check, all: false);
        shown.AddRange(Shown(_findings, all: false));
        shown.AddRange([Convert.ToString(check, CultureInfo.InvariantCulture) ?? "", verdict.ToString()]);
        shown.AddRange(_findings.Select(one => one.ToString()));
        End(check);
        shown.Add(
            Should.Throw<ObjectDisposedException>(() => Take(check, Step.Ours(1, 1), new EventParts())).ToString()
        );

        shown.ShouldContain(nameof(PartitionCheck), StringComparer.Ordinal);
        foreach (string secret in secrets)
        {
            shown.ShouldNotContain(text => text.Contains(secret, StringComparison.OrdinalIgnoreCase));
        }
        shown.ShouldNotContain(nameof(IncrementalHash), StringComparer.Ordinal);
        // The same walk finds both where nothing is hidden, so it would have found them above.
        List<string> everything = Shown(check, all: true);
        everything.ShouldContain(secrets[^1], StringComparer.Ordinal);
        everything.ShouldContain(nameof(IncrementalHash), StringComparer.Ordinal);
    }

    private static void End(EventCheck check)
    {
#pragma warning disable IDISP007 // To end the check before it is used again is what the tests are about.
        check.Dispose();
#pragma warning restore IDISP007
    }

    /// <summary>The hash that the list of a check has for an event without any content.</summary>
    private static UInt128 HashIn(EventCheck check)
    {
        FieldInfo field = typeof(EventCheck).GetField("_hasher", BindingFlags.Instance | BindingFlags.NonPublic)!; // It has that field.
        var hasher = (EventHasher)field.GetValue(check)!; // The constructor sets it.
        hasher.TryHash(new RunName(1), 1, new EventParts().Content, out UInt128 hash).ShouldBeTrue();
        return hash;
    }

    /// <summary>All that a debugger shows of an object and of what it holds: the names of the types, and the values.</summary>
    /// <param name="root">The object.</param>
    /// <param name="all">Whether to go into what is hidden from a debugger too.</param>
    private static List<string> Shown(object root, bool all)
    {
        List<string> shown = [];
        HashSet<object> seen = new(ReferenceEqualityComparer.Instance);
        Stack<object?> open = new([root]);
        while (open.TryPop(out object? one))
        {
            if (one is null || (!one.GetType().IsValueType && !seen.Add(one)))
            {
                continue;
            }
            shown.Add(one.GetType().Name);
            if (one is byte[] bytes)
            {
                shown.Add(Convert.ToHexString(bytes));
            }
            else if (one is IEnumerable many and not string)
            {
                foreach (object? item in many)
                {
                    open.Push(item);
                }
            }
            else if (one.GetType().Assembly == typeof(EventCheck).Assembly && !one.GetType().IsEnum)
            {
                foreach (
                    FieldInfo field in one.GetType()
                        .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                )
                {
                    bool isHidden =
                        field.GetCustomAttribute<DebuggerBrowsableAttribute>()?.State is DebuggerBrowsableState.Never;
                    // The compiler hides the field behind a property, but a debugger shows the property.
                    if (all || !isHidden || field.IsDefined(typeof(CompilerGeneratedAttribute)))
                    {
                        open.Push(field.GetValue(one));
                    }
                }
            }
            else
            {
                shown.Add(Convert.ToString(one, CultureInfo.InvariantCulture) ?? "");
            }
        }
        return shown;
    }

    /// <summary>Borrowed memory whose owner has taken it back: it still has a length, and reading it throws.</summary>
    /// <param name="reason">What it throws.</param>
    private sealed class LostMemory(Exception reason) : MemoryManager<byte>
    {
        public override Memory<byte> Memory => CreateMemory(8);

        public override Span<byte> GetSpan() => throw reason;

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

        public override void Unpin() { }

#pragma warning disable IDISP010 // The base method is abstract, so there is none to call.
        protected override void Dispose(bool disposing) { }
#pragma warning restore IDISP010
    }
}
