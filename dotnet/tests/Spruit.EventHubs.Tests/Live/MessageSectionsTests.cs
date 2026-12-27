using Shouldly;
using Spruit.EventHubs.Live;
using Xunit;
using static Spruit.EventHubs.Tests.Live.AmqpBytes;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>How a message is split (part 3 of the standard). Most inputs are whole messages, written by hand.</summary>
public sealed class MessageSectionsTests
{
    private static readonly byte[] s_header = Section(0x70, List([0x41]));
    private static readonly byte[] s_deliveryAnnotations = Section(0x71, Map(Symbol("d"), [0x41]));
    private static readonly byte[] s_annotations = Section(0x72, Map(Symbol("x-opt-offset"), Text("12")));
    private static readonly byte[] s_properties = Section(0x73, List(Text("id")));
    private static readonly byte[] s_applicationProperties = Section(0x74, Map(Text("k"), Text("v")));
    private static readonly byte[] s_data = Section(0x75, Binary(1, 2));
    private static readonly byte[] s_sequence = Section(0x76, List([0x41]));
    private static readonly byte[] s_value = Section(0x77, Text("v"));
    private static readonly byte[] s_footer = Section(0x78, Map(Symbol("f"), [0x41]));

    private static readonly string[] s_names =
    [
        "amqp:header:list",
        "amqp:delivery-annotations:map",
        "amqp:message-annotations:map",
        "amqp:properties:list",
        "amqp:application-properties:map",
        "amqp:data:binary",
        "amqp:amqp-sequence:list",
        "amqp:amqp-value:*",
        "amqp:footer:map",
    ];

    /// <summary>The same section with its name in place of its number, which is the third byte.</summary>
    internal static byte[] Named(byte[] section) => [0x00, .. Symbol(s_names[section[2] - 0x70]), .. section[3..]];

    private static void Refuse(byte[] message, MessageError error, int position) =>
        ShouldRefuse(() => MessageSections.Split(message), error, position);

    /// <summary>
    /// Every choice of sections that the standard allows: each of the six around the body there or not, with each kind of body. Each
    /// section that is there is found, and none that is not.
    /// </summary>
    [Fact]
    public void Split_EveryChoiceOfSections_FindsThoseThatAreThere()
    {
        (MessageBodyKind Kind, int Count, byte[] Body)[] bodies =
        [
            (MessageBodyKind.None, 0, []),
            (MessageBodyKind.Data, 1, s_data),
            (MessageBodyKind.Data, 3, [.. s_data, .. s_data, .. s_data]),
            (MessageBodyKind.Sequence, 1, s_sequence),
            (MessageBodyKind.Sequence, 2, [.. s_sequence, .. s_sequence]),
            (MessageBodyKind.Value, 1, s_value),
        ];
        byte[][] before = [s_header, s_deliveryAnnotations, s_annotations, s_properties, s_applicationProperties];
        for (int choice = 0; choice < 64; choice++)
        {
            byte[] front = [.. before.Where((_, i) => (choice >> i & 1) != 0).SelectMany(section => section)];
            byte[] back = choice >> 5 == 0 ? [] : s_footer;
            foreach ((MessageBodyKind kind, int count, byte[] body) in bodies)
            {
                MessageSections found = MessageSections.Split([.. front, .. body, .. back]);
                found.HasMessageAnnotations.ShouldBe((choice & 4) != 0);
                found.HasProperties.ShouldBe((choice & 8) != 0);
                found.HasApplicationProperties.ShouldBe((choice & 16) != 0);
                found.BodyKind.ShouldBe(kind);
                found.BodyCount.ShouldBe(count);
                found.Body.ToArray().ShouldBe(body);
            }
        }
    }

    [Fact]
    public void Split_AWholeMessage_GivesTheValuesOfItsSections()
    {
        MessageSections found = MessageSections.Split([
            .. s_header,
            .. s_annotations,
            .. s_properties,
            .. s_applicationProperties,
            .. s_data,
        ]);
        found.MessageAnnotations.Bytes.ToArray().ShouldBe([.. Symbol("x-opt-offset"), .. Text("12")]);
        found.Properties.Bytes.ToArray().ShouldBe(Text("id"));
        found.ApplicationProperties.Bytes.ToArray().ShouldBe([.. Text("k"), .. Text("v")]);
        found.FirstBodyValue.Bytes.ToArray().ShouldBe([1, 2]);
    }

    [Fact]
    public void Split_SeveralSectionsOfData_GivesTheFirstOnesBytes()
    {
        MessageSections found = MessageSections.Split([.. s_data, .. Section(0x75, Binary(3))]);
        found.FirstBodyValue.Bytes.ToArray().ShouldBe([1, 2]);
    }

    /// <summary>No body section and an empty one are different events (EVENT-6).</summary>
    [Fact]
    public void Split_AnEmptyBody_IsNotNone()
    {
        MessageSections found = MessageSections.Split(Section(0x75, Binary()));
        found.BodyKind.ShouldBe(MessageBodyKind.Data);
        found.FirstBodyValue.Bytes.IsEmpty.ShouldBeTrue();
    }

    /// <summary>A sender can write a descriptor as a number of one or eight bytes, or as a name.</summary>
    [Fact]
    public void Split_EachFormOfADescriptor_IsUnderstood()
    {
        (byte Code, byte[] Value)[] sections =
        [
            (0x70, List()),
            (0x71, Map()),
            (0x72, Map()),
            (0x73, List()),
            (0x74, Map()),
            (0x75, Binary()),
            (0x76, List()),
            (0x77, Null),
            (0x78, Map()),
        ];
        foreach ((byte code, byte[] value) in sections)
        {
            byte[][] forms =
            [
                Section(code, value),
                [0x00, 0x80, 0, 0, 0, 0, 0, 0, 0, code, .. value],
                Named(Section(code, value)),
            ];
            foreach (byte[] message in forms)
            {
                MessageSections found = MessageSections.Split(message);
                found.HasMessageAnnotations.ShouldBe(code == 0x72);
                found.HasProperties.ShouldBe(code == 0x73);
                found.HasApplicationProperties.ShouldBe(code == 0x74);
                found.BodyKind.ShouldBe(
                    code switch
                    {
                        0x75 => MessageBodyKind.Data,
                        0x76 => MessageBodyKind.Sequence,
                        0x77 => MessageBodyKind.Value,
                        _ => MessageBodyKind.None,
                    }
                );
            }
        }
    }

    [Theory]
    [InlineData("00 53 6F 40")]
    [InlineData("00 53 79 40")]
    [InlineData("00 80 0100000000000075 A0 00")]
    [InlineData("00 A3 0B 616D71703A6865616465 72 45")]
    [InlineData("00 A3 10 414D51503A646174613A62696E617279 A0 00")]
    [InlineData("00 54 75 A0 00")]
    [InlineData("00 55 75 A0 00")]
    [InlineData("00 50 75 A0 00")]
    [InlineData("00 52 75 A0 00")]
    [InlineData("00 A1 10 616D71703A646174613A62696E617279 A0 00")]
    [InlineData("A0 00")]
    public void Split_WhatIsNoSection_IsRefused(string message)
    {
        Refuse(Hex(message), MessageError.UnknownSection, 0);
    }

    /// <summary>
    /// Each pair of sections in the wrong order, and each section twice that can come only once. With names too, since only its place
    /// tells one section that is left out from another.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Split_ASectionOutOfOrder_IsRefusedWhereItStarts(bool named)
    {
        byte[][] sections =
        [
            s_header,
            s_deliveryAnnotations,
            s_annotations,
            s_properties,
            s_applicationProperties,
            s_data,
            s_sequence,
            s_value,
            s_footer,
        ];
        if (named)
        {
            sections = [.. sections.Select(Named)];
        }
        for (int first = 0; first < sections.Length; first++)
        {
            for (int second = 0; second < sections.Length; second++)
            {
                byte[] message = [.. sections[first], .. sections[second]];
                bool twoBodies = first is >= 5 and <= 7 && second is >= 5 and <= 7;
                bool allowed = twoBodies ? first == second && first != 7 : first < second;
                if (allowed)
                {
                    Should.NotThrow(() => MessageSections.Split(message));
                }
                else
                {
                    Refuse(message, MessageError.SectionOutOfOrder, sections[first].Length);
                }
            }
        }
    }

    /// <summary>Each section with a null, which only the body's one value can be.</summary>
    [Fact]
    public void Split_ASectionOfAnotherType_IsRefused()
    {
        foreach (byte code in new byte[] { 0x70, 0x71, 0x72, 0x73, 0x74, 0x75, 0x76, 0x78 })
        {
            Refuse(Section(code, Null), MessageError.WrongType, 3);
        }
        Should.NotThrow(() => MessageSections.Split(Section(0x77, Null)));
        Refuse(Section(0x72, List()), MessageError.WrongType, 3);
        Refuse(Section(0x73, Map()), MessageError.WrongType, 3);
    }

    [Fact]
    public void Split_ASectionWithAWrongCount_IsRefusedForThat()
    {
        Refuse(Section(0x72, Hex("C1 02 01 41")), MessageError.InvalidCount, 3);
        Refuse(Section(0x73, Hex("C0 02 02 41")), MessageError.InvalidCount, 3);
    }

    /// <summary>Such a body is given as the bytes of its section (EVENT-6), whatever is in them.</summary>
    [Fact]
    public void Split_AValueWithWrongContentsAsTheBody_IsGivenAsItIs()
    {
        byte[] message = Section(0x77, Hex("A1 01 FF"));
        MessageSections found = MessageSections.Split(message);
        found.BodyKind.ShouldBe(MessageBodyKind.Value);
        found.Body.ToArray().ShouldBe(message);
        found.FirstBodyValue.Kind.ShouldBe(AmqpKind.Invalid);
    }

    /// <summary>One wrong value does not hide the others: whoever goes through the map can leave it out, or refuse the event.</summary>
    [Fact]
    public void Split_AnApplicationPropertyWithWrongText_LeavesTheOthersReadable()
    {
        byte[] wrong = Hex("A1 01 FF");
        MessageSections found = MessageSections.Split(Section(0x74, Map(Text("a"), wrong, Text("b"), [0x41])));
        AmqpItems items = new(found.ApplicationProperties);
        List<AmqpKind> kinds = [];
        while (items.TryRead(out AmqpValue value))
        {
            kinds.Add(value.Kind);
        }
        kinds.ShouldBe([AmqpKind.String, AmqpKind.Invalid, AmqpKind.String, AmqpKind.Boolean]);
    }

    [Fact]
    public void Split_AMessageCutInsideASection_IsRefused()
    {
        byte[] message = [.. s_annotations, .. s_data];
        for (int length = 1; length < message.Length; length++)
        {
            if (length != s_annotations.Length)
            {
                byte[] cut = message[..length];
                Should
                    .Throw<MessageFormatException>(() => MessageSections.Split(cut))
                    .Error.ShouldBe(MessageError.Truncated);
            }
        }
    }

    [Fact]
    public void Split_NoBytes_IsAMessageWithoutSections()
    {
        MessageSections found = MessageSections.Split([]);
        found.BodyKind.ShouldBe(MessageBodyKind.None);
        found.HasMessageAnnotations.ShouldBeFalse();
    }
}

/// <summary>That reading a message costs no memory of its own, since that would be a cost for every live event.</summary>
[Collection(MeasuringTests.Name)]
public sealed class MessageAllocationTests
{
    /// <summary>All sections around the body, with each kind of body, and each with numbers and with names for the sections.</summary>
    [Fact]
    public void Split_AMessageOfEverySection_AllocatesNothing()
    {
        byte[][] front =
        [
            Section(0x70, List([0x41])),
            Section(0x71, Map(Symbol("d"), [0x41])),
            Section(0x72, Map(Symbol("x-opt-offset"), Text("12"))),
            Section(0x73, List(Text("id"), Null)),
            Section(
                0x74,
                LongMap(Text("k"), Text("v"), Text("k"), [0x00, 0x53, 0x01, 0x40], Text("wrong"), [0xA1, 1, 0xFF])
            ),
        ];
        byte[][][] bodies =
        [
            [Section(0x75, Binary(1, 2)), Section(0x75, Binary())],
            [Section(0x76, List([0x41])), Section(0x76, LongList([0x41]))],
            [Section(0x77, Text("v"))],
        ];
        byte[][][] sections = [.. bodies.Select(body => (byte[][])[.. front, .. body, Section(0x78, Map())])];
        byte[][] messages =
        [
            .. sections.Select(message => message.SelectMany(section => section).ToArray()),
            .. sections.Select(message => message.SelectMany(MessageSectionsTests.Named).ToArray()),
        ];
        long allocated = Allocations.InRounds(1000, () =>
        {
            foreach (byte[] message in messages)
            {
                MessageSections found = MessageSections.Split(message);
                GoThrough(found.MessageAnnotations);
                GoThrough(found.Properties);
                GoThrough(found.ApplicationProperties);
            }
        });
        allocated.ShouldBe(0);
    }

    private static void GoThrough(in AmqpValue compound)
    {
        AmqpItems items = new(compound);
        while (items.TryRead(out _)) { }
    }
}
