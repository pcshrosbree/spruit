using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using static Spruit.EventHubs.Tests.Live.AmqpBytes;

namespace Spruit.EventHubs.Fuzz;

/// <summary>Takes an input as a live message, splits it, and goes through the lists and maps in every section.</summary>
/// <remarks>
/// <b>What has to hold:</b> the message is read or refused with a <see cref="MessageFormatException"/>, and the refusal's place is in it or at
/// its end. A list or a map gives as many values as it says. If a message is split, then one more byte that begins no section is
/// refused where it stands. Nothing goes into arrays and described values, since the decoder does not either. The reader of live events
/// gives one answer for every input and no exception, and an event only for a message that is split.
/// </remarks>
internal static class MessageTarget
{
    private const int MostEntries = 1000;

    /// <summary>The annotations without which no message gives an event.</summary>
    private static readonly byte[] s_hubsOwn = Section(
        0x72,
        LongMap(
            Symbol("x-opt-sequence-number"),
            [0x55, 7],
            Symbol("x-opt-offset"),
            Text("12"),
            Symbol("x-opt-enqueued-time"),
            Hex("83 000001A2833B6FD8"),
            Symbol("a"),
            Text("b")
        )
    );

    /// <summary>Messages to start from: every section, each form of a body, nested and described values.</summary>
    public static byte[][] Seeds { get; } =
    [
        [
            .. Section(0x70, List([0x41])),
            .. Section(0x71, Map(Symbol("d"), [0x41])),
            .. s_hubsOwn,
            .. Section(0x73, List(Text("id"), Binary(1), Null, Symbol("s"))),
            .. Section(0x74, LongMap(Text("k"), Text("v"), Text("k"), [0x00, 0x53, 1, 0x40])),
            .. Section(0x75, Binary(1, 2)),
            .. Section(0x75, Binary()),
            .. Section(0x78, Map()),
        ],
        [
            .. s_hubsOwn,
            .. Section(0x76, LongList(List(Map(Text("a"), Null)), [0xE0, 3, 1, 0x50, 1])),
            .. Section(0x76, List(List([0x41]), Map(Text("b"), List()))),
        ],
        [0x00, .. Symbol("amqp:amqp-value:*"), 0x00, 0x00, 0x53, 1, 0x40, .. Text("v")],
        [.. s_hubsOwn, .. Section(0x73, List(Text("id"))), .. Section(0x74, Map(Text("k"), Text("v")))],
    ];

    /// <summary>The names that stand for a section's descriptor.</summary>
    public static byte[][] Words { get; } =
    [
        [.. "amqp:header:list"u8],
        [.. "amqp:delivery-annotations:map"u8],
        [.. "amqp:message-annotations:map"u8],
        [.. "amqp:properties:list"u8],
        [.. "amqp:application-properties:map"u8],
        [.. "amqp:data:binary"u8],
        [.. "amqp:amqp-sequence:list"u8],
        [.. "amqp:amqp-value:*"u8],
        [.. "amqp:footer:map"u8],
    ];

    public static void Run(byte[] input)
    {
        bool isSplit = Read(input);
        LiveReading reading = new LiveEventReader(new EventResolver(), MostEntries).Read(input);
        int answers =
            (reading.Event is null ? 0 : 1) + (reading.Unreadable is null ? 0 : 1) + (reading.Error is null ? 0 : 1);
        answers.ShouldBe(1);
        (reading.Event is null || isSplit).ShouldBeTrue();
        if (!isSplit)
        {
            return;
        }
        byte[] longer = [.. input, .. Null];
        MessageFormatException refused = Should.Throw<MessageFormatException>(() => MessageSections.Split(longer));
        refused.Error.ShouldBe(MessageError.UnknownSection);
        refused.Position.ShouldBe(input.Length);
    }

    /// <summary>Whether the message is split. What is inside its values can still be refused.</summary>
    private static bool Read(byte[] input)
    {
        bool split = false;
        try
        {
            _ = MessageSections.Split(input);
            split = true;
            AmqpCursor cursor = new(input);
            while (cursor.TryReadDescriptor())
            {
                _ = cursor.Read();
                Walk(input, cursor.Read());
            }
            cursor.AtEnd.ShouldBeTrue();
        }
        catch (MessageFormatException refused)
        {
            refused.Position.ShouldBeInRange(0, input.Length);
        }
        return split;
    }

    /// <summary>Goes through a value and all that is in it. What is still to come waits in a list, so depth costs no stack.</summary>
    private static void Walk(byte[] input, in AmqpValue value)
    {
        Stack<int> waiting = new();
        Expand(value, waiting);
        while (waiting.TryPop(out int position))
        {
            AmqpCursor cursor = new(input.AsSpan(position), position);
            Expand(cursor.Read(), waiting);
        }
    }

    private static void Expand(in AmqpValue value, Stack<int> waiting)
    {
        if (value.Kind is not (AmqpKind.List or AmqpKind.Map))
        {
            return;
        }
        AmqpItems items = new(value);
        uint count = 0;
        while (items.TryRead(out AmqpValue item))
        {
            count++;
            if (item.Kind is AmqpKind.List or AmqpKind.Map)
            {
                waiting.Push(item.Position);
            }
        }
        count.ShouldBe(value.Count);
    }
}
