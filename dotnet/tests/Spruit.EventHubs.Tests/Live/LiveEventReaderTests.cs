using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Xunit;
using static Spruit.EventHubs.Tests.Live.AmqpBytes;
using static Spruit.EventHubs.Tests.Live.LiveMessages;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>A message becomes an event, an event that cannot be read, or the end of the read.</summary>
public sealed class LiveEventReaderTests
{
    private static readonly byte[] s_wrongText = [0xA1, 1, 0xFF];

    /// <summary>A length that no message here has bytes for.</summary>
    private static readonly byte[] s_tooLong = [0xA1, 200, 0x61];

    [Fact]
    public void Read_AWholeMessage_GivesEveryPartOfTheEvent()
    {
        EventHubsEvent found = ReadEvent(
            Section(0x70, List([0x41])),
            Section(0x71, Map(Symbol("d"), [0x41])),
            Annotations(
                Symbol("x-opt-partition-key"),
                Text("pk"),
                Symbol("x-opt-sequence-number-epoch"),
                Hex("54 FF"),
                Symbol("own"),
                Hex("41")
            ),
            Fields(
                Text("id"),
                Binary(1, 2),
                Text("to"),
                Text("subject"),
                Text("reply-to"),
                Text("correlation"),
                Symbol("type"),
                Symbol("encoding"),
                Timestamp(0),
                Timestamp(1500),
                Text("group"),
                Hex("70 FFFFFFFF"),
                Text("reply-group")
            ),
            Properties(Text("k"), Text("v")),
            Section(0x75, Binary(9, 8)),
            Section(0x78, Map(Symbol("f"), [0x41]))
        );

        found.SequenceNumber.ShouldBe(7);
        found.Offset.ShouldBe("100");
        found.EnqueuedTime.ShouldBe(DateTimeOffset.FromUnixTimeMilliseconds(Time));
        found.MergeTime.ShouldBe(found.EnqueuedTime);
        found.PartitionKey.ShouldBe("pk");
        found.Body.ToArray().ShouldBe([9, 8]);
        Show(found.Annotations).ShouldBe(["own: long 1"]);
        Show(found.Properties).ShouldBe(["k: string v"]);
        found.Dropped.ShouldBeEmpty();
        MessageFields fields = found.Fields;
        fields.MessageId.ShouldBe("id");
        fields.UserId.ShouldNotBeNull().ToArray().ShouldBe([1, 2]);
        fields.To.ShouldBe("to");
        fields.Subject.ShouldBe("subject");
        fields.ReplyTo.ShouldBe("reply-to");
        fields.CorrelationId.ShouldBe("correlation");
        fields.ContentType.ShouldBe("type");
        fields.ContentEncoding.ShouldBe("encoding");
        fields.AbsoluteExpiryTime.ShouldBe(DateTimeOffset.UnixEpoch);
        fields.CreationTime.ShouldBe(DateTimeOffset.UnixEpoch.AddMilliseconds(1500));
        fields.GroupId.ShouldBe("group");
        fields.GroupSequence.ShouldBe(uint.MaxValue);
        fields.ReplyToGroupId.ShouldBe("reply-group");
    }

    /// <summary>EVENT-6. A null body is not an empty one, and what is not plain data comes as its encoded sections.</summary>
    [Theory]
    [InlineData("", null)]
    [InlineData("00 53 75 A0 00", "")]
    [InlineData("00 53 75 A0 02 0102", "0102")]
    [InlineData("00 53 75 A0 02 0102 00 53 75 B0 00000001 03 00 53 75 A0 00 00 53 75 A0 01 04", "01020304")]
    [InlineData("00 53 77 A1 01 61", "005377A10161")]
    [InlineData("00 53 77 A1 01 FF", "005377A101FF")]
    [InlineData("00 53 76 C0 02 01 41 00 53 76 45", "005376C002014100537645")]
    // Nobody looks into a body: a text that is too long for its list, and counts that are wrong.
    [InlineData("00 53 76 C0 03 01 A1 09", "005376C00301A109")]
    [InlineData("00 53 76 C0 01 07 00 53 76 D0 00000004 00000009", "005376C00107005376D00000000400000009")]
    [InlineData("00 53 77 C1 02 01 41", "005377C1020141")]
    public void Read_EachKindOfBody_GivesItsBytes(string body, string? expected)
    {
        EventHubsEvent found = ReadEvent(Annotations(), Hex(body));

        found.HasBody.ShouldBe(expected is not null);
        Convert.ToHexString(found.Body.Span).ShouldBe(expected ?? "");
    }

    /// <summary>EVENT-10, step 1: the message's own value wins, also over a repeat, and also if it cannot be used itself.</summary>
    [Fact]
    public void Read_AnnotationsNamedLikeFieldsOfTheMessage_AreLeftOutWithoutAWord()
    {
        EventHubsEvent found = ReadEvent(
            Annotations(
                Symbol("message-id"),
                Text("other"),
                Symbol("to"),
                Text("1"),
                Symbol("to"),
                Text("2"),
                Symbol("subject"),
                Text("other"),
                Symbol("group-id"),
                Text("from the annotation")
            ),
            Fields(Text("id"), Null, Text("to"), Hex("41"))
        );

        found.Fields.MessageId.ShouldBe("id");
        found.Fields.To.ShouldBe("to");
        found.Fields.Subject.ShouldBeNull();
        found.Fields.GroupId.ShouldBe("from the annotation");
        ShowDropped(found).ShouldBe(["Field subject"]);
        Show(found.Annotations).ShouldBeEmpty();
    }

    /// <summary>Each field with a value that does not fit it.</summary>
    [Fact]
    public void Read_FieldsOfWrongTypes_DropsEachByItsName()
    {
        byte[] number = Hex("41");

        EventHubsEvent found = ReadEvent(
            Annotations(),
            Fields(
                number,
                Text("user"),
                number,
                number,
                number,
                number,
                number,
                number,
                number,
                number,
                number,
                Hex("55 FF"),
                number
            )
        );

        found.Fields.ShouldBeEquivalentTo(MessageFields.None);
        ShowDropped(found)
            .ShouldBe([
                "Field absolute-expiry-time",
                "Field content-encoding",
                "Field content-type",
                "Field correlation-id",
                "Field creation-time",
                "Field group-id",
                "Field group-sequence",
                "Field message-id",
                "Field reply-to",
                "Field reply-to-group-id",
                "Field subject",
                "Field to",
                "Field user-id",
            ]);
    }

    /// <summary>A value that cannot be used has bytes for a kind, and must not pass for them.</summary>
    [Fact]
    public void Read_AUserIdThatCannotBeUsed_IsDropped()
    {
        EventHubsEvent found = ReadEvent(Annotations(Symbol("user-id"), Hex("45")), Fields(Text("id")));

        found.Fields.UserId.ShouldBeNull();
        ShowDropped(found).ShouldBe(["Field user-id"]);
        ShowDropped(ReadEvent(Annotations(), Fields(Null, Hex("45")))).ShouldBe(["Field user-id"]);
    }

    [Fact]
    public void Read_MoreThanThirteenFields_PassesOverTheOthers()
    {
        byte[][] thirteen = [.. Enumerable.Repeat(Null, 12), Text("last")];

        foreach (byte[] more in new[] { Text("more"), s_wrongText, s_tooLong, [0x99] })
        {
            EventHubsEvent found = ReadEvent(Annotations(), Fields([.. thirteen, more]), Section(0x75, Binary(1)));

            found.Fields.ReplyToGroupId.ShouldBe("last");
            found.Dropped.ShouldBeEmpty();
            found.Body.ToArray().ShouldBe([1]);
        }
        // Thirteen by the count, and a byte behind them.
        byte[] inside = [.. thirteen.SelectMany(value => value), 0x40];
        Read(Annotations(), [0x00, 0x53, 0x73, 0xD0, .. Four(inside.Length + 4), .. Four(13), .. inside])
            .ShouldBe(Unreadable(MessageError.BytesLeftOver));
    }

    /// <summary>
    /// EVENT-15: a repeat drops every value of the key, also if one cannot be used. A null counts among the properties, and an annotation with one
    /// is as if it were not there.
    /// </summary>
    [Fact]
    public void Read_ARepeatedKey_DropsAllItsValuesAndNamesItOnce()
    {
        EventHubsEvent found = ReadEvent(
            Annotations(
                Symbol("a"),
                s_wrongText,
                Symbol("a"),
                Hex("41"),
                Symbol("b"),
                Null,
                Symbol("b"),
                Hex("41"),
                Text("c"),
                Null,
                Symbol("c"),
                Null
            ),
            Properties(Text("p"), Hex("45"), Symbol("p"), Hex("41"), Text("q"), Null, Text("q"), Null, Text(""), Null)
        );

        Show(found.Properties).ShouldBe([": null"]);
        Show(found.Annotations).ShouldBe(["b: long 1"]);
        ShowDropped(found).ShouldBe(["Annotation a", "Property p", "Property q"]);
    }

    /// <summary>A null hides neither a partition key nor a field, before or behind it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Read_ANullBesideAPartitionKeyOrAField_IsPassedOver(bool isNullFirst)
    {
        byte[][] Both(string key, byte[] value) =>
            isNullFirst ? [Symbol(key), Null, Symbol(key), value] : [Symbol(key), value, Symbol(key), Null];

        EventHubsEvent found = ReadEvent(
            Annotations([
                .. Both("x-opt-partition-key", Text("key")),
                .. Both("subject", Text("about")),
                .. Both("x-opt-kafka-key", Text("no bytes")),
            ])
        );

        found.PartitionKey.ShouldBe("key");
        found.Fields.Subject.ShouldBe("about");
        Show(found.Annotations).ShouldBe(["x-opt-kafka-key: string no bytes"]);
        ShowDropped(found).ShouldBeEmpty();
    }

    /// <summary>Each of the hub's three has to be there once. A null is one too many.</summary>
    [Theory]
    [InlineData("x-opt-sequence-number", "SequenceNumberUnusable")]
    [InlineData("x-opt-enqueued-time", "EnqueuedTimeUnusable")]
    [InlineData("x-opt-offset", "OffsetUnusable")]
    public void Read_ANullBesideOneOfTheHubsThree_MakesItUnusable(string key, string fault)
    {
        byte[][] own = HubsOwn();
        foreach (
            byte[] message in new[]
            {
                Annotations(Symbol(key), Null),
                Section(0x72, LongMap([Text(key), Null, .. own])),
            }
        )
        {
            LiveError error = Read(message).Error.ShouldNotBeNull();
            error.Fault.ShouldBe(Enum.Parse<LiveFault>(fault));
        }
    }

    /// <summary>However many there are, they do not count.</summary>
    [Fact]
    public void Read_MoreNullAnnotationsThanTheLimit_GivesTheEvent()
    {
        byte[][] nulls =
        [
            .. Enumerable.Range(0, 10 * MostEntries).SelectMany(i => (byte[][])[Symbol($"n{i % 7}"), Null]),
        ];
        byte[][] full =
        [
            .. Enumerable.Range(0, MostEntries - 1).SelectMany(i => (byte[][])[Symbol($"k{i}"), Hex("41")]),
        ];

        EventHubsEvent found = ReadEvent(Annotations([.. nulls, .. full, .. nulls]));

        found.Annotations.Count.ShouldBe(MostEntries - 1);
        found.Dropped.ShouldBeEmpty();
        Read(Annotations([.. nulls, .. full, Symbol("more"), Hex("41")]))
            .ShouldBe(Unreadable(MessageError.TooManyEntries));
    }

    /// <summary>
    /// A message can have very many annotations. The hub's three are looked for among all of them, and what that takes in memory does not grow
    /// with the number of the others.
    /// </summary>
    [Fact]
    public void Read_VeryManyAnnotationsOverTheLimit_MakesNoTextOfTheirNames()
    {
        const int Many = 50_000;
        byte[] message = Annotations([
            .. Enumerable.Range(0, Many).SelectMany(i => (byte[][])[Symbol($"n{i}"), Hex("41")]),
        ]);
        LiveEventReader reader = new(new EventResolver(), MostEntries);
        reader.Read(message).ShouldBe(Unreadable(MessageError.TooManyEntries));

        // The runtime can take memory for itself on this thread. The same message takes the same steps each time, so the least counts.
        long least = long.MaxValue;
        for (int round = 0; round < 10; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            _ = reader.Read(message);
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        // The shortest text has more than 20 bytes.
        least.ShouldBeLessThan(Many);
    }

    /// <summary>
    /// A key that is no text, or has wrong contents, is dropped without its name, once for each place. An annotation with a null is left out
    /// without a word, also then.
    /// </summary>
    [Fact]
    public void Read_KeysThatCannotBeUsed_AreOneDroppedKeyForEachPlace()
    {
        byte[] wrongSymbol = [0xA3, 1, 0x80];

        EventHubsEvent found = ReadEvent(
            Annotations(wrongSymbol, Hex("41"), Hex("53 01"), Hex("41"), Text("a"), Hex("41"), wrongSymbol, Null),
            Properties(
                s_wrongText,
                Hex("41"),
                Null,
                Null,
                Hex("45"),
                s_wrongText,
                Symbol("p"),
                Hex("41"),
                Text(""),
                Hex("41")
            )
        );

        Show(found.Annotations).ShouldBe(["a: long 1"]);
        Show(found.Properties).ShouldBe([": long 1", "p: long 1"]);
        ShowDropped(found).ShouldBe(["Annotation -", "Property -"]);
        // As the program sees it: no key, and not an empty one.
        found.Dropped.ShouldAllBe(dropped => dropped.Key == null);
        ShowDropped(ReadEvent(Annotations(wrongSymbol, Null))).ShouldBeEmpty();
        ShowDropped(ReadEvent(Annotations(), Properties(s_wrongText, Null))).ShouldBe(["Property -"]);
    }

    /// <summary>EVENT-17, for values that only a live message can have.</summary>
    [Theory]
    [InlineData("A3 01 61", null, "a", null, null)]
    [InlineData("73 00000061", null, "a", null, null)]
    [InlineData("A1 01 FF", null, null, "Field partition-key", null)]
    [InlineData("45", null, null, "Field partition-key", null)]
    [InlineData("41", null, null, "Field partition-key", null)]
    [InlineData("40", null, null, null, null)]
    [InlineData("A1 01 FF", "A0 01 62", "b", null, "bytes 62")]
    [InlineData("A1 01 61", "45", "a", "Annotation x-opt-kafka-key", null)]
    [InlineData("A1 01 61", "A1 01 62", "a", null, "string b")]
    [InlineData("A1 01 61", "A0 00", "", null, "bytes ")]
    [InlineData("A1 01 61", "A0 01 FF", null, null, "bytes FF")]
    public void Read_APartitionKey_FollowsTheKafkaKeyFirst(
        string key,
        string? kafka,
        string? expected,
        string? dropped,
        string? kept
    )
    {
        byte[][] more = kafka is null ? [] : [Symbol("x-opt-kafka-key"), Hex(kafka)];

        EventHubsEvent found = ReadEvent(Annotations([Symbol("x-opt-partition-key"), Hex(key), .. more]));

        found.PartitionKey.ShouldBe(expected);
        ShowDropped(found).ShouldBe(dropped is null ? [] : [dropped]);
        // The Kafka key itself stays, also if it is no text.
        Show(found.Annotations).ShouldBe(kept is null ? [] : [$"x-opt-kafka-key: {kept}"]);
    }

    /// <summary>EVENT-15 and EVENT-17, for the names that have a rule of their own.</summary>
    [Fact]
    public void Read_ARepeatedNameWithItsOwnRule_FollowsThat()
    {
        byte[][] epoch = [Symbol("x-opt-sequence-number-epoch"), Hex("41")];
        byte[][] key = [Symbol("x-opt-partition-key"), Text("p")];
        byte[][] kafka = [Symbol("x-opt-kafka-key"), Binary(0x6B)];
        byte[][] subject = [Symbol("subject"), Text("s")];

        EventHubsEvent twoEpochs = ReadEvent(Annotations([.. epoch, .. epoch]));
        ShowDropped(twoEpochs).ShouldBeEmpty();
        Show(twoEpochs.Annotations).ShouldBeEmpty();
        EventHubsEvent twoSubjects = ReadEvent(Annotations([.. subject, .. subject]));
        ShowDropped(twoSubjects).ShouldBe(["Field subject"]);
        twoSubjects.Fields.Subject.ShouldBeNull();
        Show(twoSubjects.Annotations).ShouldBeEmpty();
        EventHubsEvent twoKafka = ReadEvent(Annotations([.. kafka, .. key, .. kafka]));
        twoKafka.PartitionKey.ShouldBe("p");
        ShowDropped(twoKafka).ShouldBe(["Annotation x-opt-kafka-key"]);
        Show(twoKafka.Annotations).ShouldBeEmpty();
        EventHubsEvent twoKeys = ReadEvent(Annotations([.. key, .. key]));
        twoKeys.PartitionKey.ShouldBeNull();
        ShowDropped(twoKeys).ShouldBe(["Field partition-key"]);
        Show(twoKeys.Annotations).ShouldBeEmpty();
        EventHubsEvent hidden = ReadEvent(Annotations([.. key, .. kafka, .. key]));
        hidden.PartitionKey.ShouldBe("k");
        ShowDropped(hidden).ShouldBeEmpty();
        Show(hidden.Annotations).ShouldBe(["x-opt-kafka-key: bytes 6B"]);
    }

    /// <summary>The texts that Capture stores for a lost value count in the message's own fields too, but not in a partition key.</summary>
    [Fact]
    public void Read_SpecialTextsAndTimesInFields_FollowTheTable()
    {
        const string Lost = "x cannot be converted to an Avro type";
        const string Early = "0001-01-01T00:00:00.0000000";

        EventHubsEvent texts = ReadEvent(
            Annotations(Symbol("x-opt-partition-key"), Text(Lost)),
            Fields(Null, Null, Text(Lost), Text(Early), Text("9999-12-31T23:59:59.9999999"))
        );
        EventHubsEvent times = ReadEvent(
            Annotations(),
            Fields([.. Enumerable.Repeat(Null, 8), Hex("83 FFFFC77CEDD327FF"), Hex("83 0000E677D21FDC00")])
        );

        texts.PartitionKey.ShouldBe(Lost);
        texts.Fields.Subject.ShouldBe(Early + "Z");
        ShowDropped(texts).ShouldBe(["Field reply-to", "Field to"]);
        texts.Fields.To.ShouldBeNull();
        texts.Fields.ReplyTo.ShouldBeNull();
        times.Fields.AbsoluteExpiryTime.ShouldBe(DateTimeOffset.MinValue);
        ShowDropped(times).ShouldBe(["Field creation-time"]);
        times.Fields.CreationTime.ShouldBeNull();
    }

    /// <summary>Values of the right type that do not fit their field all the same.</summary>
    [Theory]
    [InlineData(11, "81 0000000100000000", "group-sequence")]
    [InlineData(9, "2026-02-30T10:00:00.1230000Z", "creation-time")]
    [InlineData(9, "2026-02-20T10:00:00.1234000Z", "creation-time")]
    public void Read_AFieldOutOfItsRange_IsDropped(int place, string value, string name)
    {
        byte[] bytes = value.StartsWith("81 ", StringComparison.Ordinal) ? Hex(value) : Text(value);

        EventHubsEvent found = ReadEvent(Annotations(), Fields([.. Enumerable.Repeat(Null, place), bytes]));

        ShowDropped(found).ShouldBe([$"Field {name}"]);
        found.Fields.ShouldBeEquivalentTo(MessageFields.None);
    }

    /// <summary>The hub's three fields: each missing, of another type, or there twice. The first fault in this order is given.</summary>
    [Theory]
    [InlineData(0, "", nameof(LiveFault.SequenceNumberUnusable))]
    [InlineData(0, "53 07", nameof(LiveFault.SequenceNumberUnusable))]
    [InlineData(0, "54 07", nameof(LiveFault.SequenceNumberUnusable))]
    [InlineData(0, "40", nameof(LiveFault.SequenceNumberUnusable))]
    [InlineData(1, "", nameof(LiveFault.OffsetUnusable))]
    [InlineData(1, "A1 00", nameof(LiveFault.OffsetUnusable))]
    [InlineData(1, "A3 01 31", nameof(LiveFault.OffsetUnusable))]
    [InlineData(1, "A1 01 FF", nameof(LiveFault.OffsetUnusable))]
    [InlineData(2, "", nameof(LiveFault.EnqueuedTimeUnusable))]
    [InlineData(2, "81 000001A2871F7D8B", nameof(LiveFault.EnqueuedTimeUnusable))]
    [InlineData(2, "83 7FFFFFFFFFFFFFFF", nameof(LiveFault.EnqueuedTimeUnusable))]
    public void Read_OneOfTheHubsFieldsUnusable_EndsTheRead(int which, string bytes, string name)
    {
        LiveFault fault = Enum.Parse<LiveFault>(name);
        byte[][] own = HubsOwn();
        byte[][] changed = [.. own];
        changed[(2 * which) + 1] = Hex(bytes);
        byte[][] entries = bytes.Length == 0 ? [.. own[..(2 * which)], .. own[((2 * which) + 2)..]] : changed;
        LiveError expected = new(
            fault,
            fault is LiveFault.SequenceNumberUnusable ? null : 7,
            fault is LiveFault.EnqueuedTimeUnusable ? null : DateTimeOffset.FromUnixTimeMilliseconds(Time)
        );
        string? offset = fault is LiveFault.OffsetUnusable ? null : "100";

        Read(Section(0x72, LongMap(entries))).ShouldBe(new LiveReading(expected, offset));
        Read(Section(0x72, LongMap([.. own, own[2 * which], own[(2 * which) + 1]])))
            .ShouldBe(new LiveReading(expected, offset));
        // Also if the message cannot be read, since then nobody can say which event it is.
        Read(Section(0x72, LongMap(entries)), [0xFF]).ShouldBe(new LiveReading(expected, offset));
    }

    [Fact]
    public void Read_AllThreeFieldsUnusable_NamesTheNumberFirstAndThenTheTime()
    {
        Read([]).ShouldBe(new LiveReading(new LiveError(LiveFault.SequenceNumberUnusable, null, null), offset: null));
        Read(Section(0x72, LongMap(HubsOwn()[..2])))
            .ShouldBe(new LiveReading(new LiveError(LiveFault.EnqueuedTimeUnusable, 7, null), offset: null));
    }

    /// <summary>Faults behind the hub's three fields: the event cannot be read, and the message still says which one it is.</summary>
    [Fact]
    public void Read_AFaultBehindTheHubsFields_SaysWhichEventItIs()
    {
        byte[] hubs = Annotations();
        byte[] keyAlone = [.. HubsOwn().SelectMany(value => value), .. Symbol("k")];
        (byte[][] Message, MessageError Why)[] cases =
        [
            ([hubs, [0xFF]], MessageError.UnknownSection),
            ([hubs, Section(0x71, Map())], MessageError.SectionOutOfOrder),
            ([hubs, hubs], MessageError.SectionOutOfOrder),
            ([hubs, Section(0x73, Map())], MessageError.WrongType),
            ([hubs, Section(0x74, List())], MessageError.WrongType),
            ([hubs, Section(0x75, Text("no bytes"))], MessageError.WrongType),
            ([hubs, Fields(s_tooLong)], MessageError.Truncated),
            ([hubs, Fields([0x99])], MessageError.UnknownType),
            ([hubs, Properties(Text("k"), s_tooLong)], MessageError.Truncated),
            ([hubs, Properties(s_tooLong)], MessageError.InvalidCount),
            ([hubs, Hex("00 53 74 C1 04 02 41 41 41")], MessageError.BytesLeftOver),
            ([hubs, Hex("00 53 73 C0 03 01 41 41")], MessageError.BytesLeftOver),
            ([hubs, Section(0x76, Map())], MessageError.WrongType),
            ([hubs, Section(0x78, Map(Symbol("f"), [0x99]))], MessageError.UnknownType),
            ([Annotations(Symbol("k"), s_tooLong)], MessageError.Truncated),
            ([Annotations(Symbol("k"), [0x99])], MessageError.UnknownType),
            ([Annotations(Symbol("k"))], MessageError.InvalidCount),
            // The count says one value too few, and one key and value too many.
            (
                [
                    [0x00, 0x53, 0x72, 0xD1, .. Four(keyAlone.Length + 4), .. Four(6), .. keyAlone],
                ],
                MessageError.BytesLeftOver
            ),
            (
                [
                    [0x00, 0x53, 0x72, 0xD1, .. Four(keyAlone.Length + 4), .. Four(8), .. keyAlone],
                ],
                MessageError.Truncated
            ),
            // The map says that it goes on behind the message's end.
            (
                [
                    [0x00, 0x53, 0x72, 0xD1, .. Four(1000), .. Four(8), .. keyAlone],
                ],
                MessageError.Truncated
            ),
        ];
        foreach ((byte[][] message, MessageError why) in cases)
        {
            Read(message).ShouldBe(Unreadable(why), Convert.ToHexString([.. message.SelectMany(section => section)]));
        }
    }

    /// <summary>What stands behind the fault does not count, even if it looks sound. Nor does a field that came twice before it.</summary>
    [Fact]
    public void Read_TheHubsFieldsBehindAFault_DoNotCount()
    {
        LiveReading none = new(new LiveError(LiveFault.SequenceNumberUnusable, null, null), offset: null);

        Read(Section(0x70, Map()), Annotations()).ShouldBe(none);
        Read(Section(0x70, List([0x99])), Annotations()).ShouldBe(none);
        Read(Fields(), Annotations()).ShouldBe(none);
        Read(Section(0x72, LongMap([Symbol("k"), [0x99], .. HubsOwn()]))).ShouldBe(none);
        Read(Section(0x71, Map()), Section(0x70, List()), Annotations()).ShouldBe(none);
        // The same names among the application properties are the sender's.
        Read(Properties(HubsOwn()), [0xFF]).ShouldBe(none);
        // The map ends before the third field, by its count or by its length, though the bytes are there.
        LiveReading withoutTime = new(new LiveError(LiveFault.EnqueuedTimeUnusable, 7, null), "100");
        byte[] inside = [.. HubsOwn().SelectMany(value => value)];
        int two = HubsOwn()[..4].Sum(value => value.Length);
        Read([0x00, 0x53, 0x72, 0xD1, .. Four(inside.Length + 4), .. Four(4), .. inside]).ShouldBe(withoutTime);
        Read([0x00, 0x53, 0x72, 0xD1, .. Four(two + 4), .. Four(6), .. inside]).ShouldBe(withoutTime);
        // A length without room for the count.
        Read([0x00, 0x53, 0x72, 0xC1, 0, 6, .. inside]).ShouldBe(none);
        Read([0x00, 0x53, 0x72, 0xD1, .. Four(3), .. Four(6), .. inside]).ShouldBe(none);
        Read(Section(0x72, LongList([.. HubsOwn()]))).ShouldBe(none);
        Read(Section(0x72, LongMap([.. HubsOwn(), Symbol("x-opt-sequence-number"), Number(7), Symbol("k"), [0x99]])))
            .ShouldBe(
                new LiveReading(
                    new LiveError(
                        LiveFault.SequenceNumberUnusable,
                        null,
                        DateTimeOffset.FromUnixTimeMilliseconds(Time)
                    ),
                    "100"
                )
            );
    }

    /// <summary>A message cut anywhere: whatever comes of it follows from which of the hub's fields are whole before the cut.</summary>
    [Fact]
    public void Read_AMessageCutAnywhere_DependsOnWhereTheHubsFieldsEnd()
    {
        byte[] header = Section(0x70, List([0x41]));
        byte[] annotations = Annotations(Symbol("k"), Text("v"));
        byte[] message = [.. header, .. annotations, .. Properties(Text("p"), Text("v")), .. Section(0x75, Binary(1))];
        // The section's descriptor, and the map's code, size and count.
        int start = header.Length + 3 + 9;
        int[] ends = [.. HubsOwn().Select((_, i) => start + HubsOwn()[..(i + 1)].Sum(value => value.Length))];
        int[] sound =
        [
            header.Length + annotations.Length,
            message.Length - Section(0x75, Binary(1)).Length,
            message.Length,
        ];
        for (int length = 0; length <= message.Length; length++)
        {
            LiveReading found = Read(message[..length]);

            (found.Event is not null).ShouldBe(sound.Contains(length), $"cut at {length}");
            LiveFault? fault =
                length < ends[1] ? LiveFault.SequenceNumberUnusable
                : length < ends[5] ? LiveFault.EnqueuedTimeUnusable
                : null;
            found.Error.ShouldBe(
                fault is LiveFault wrong ? new LiveError(wrong, length < ends[1] ? null : 7, null) : null,
                $"cut at {length}"
            );
            if (fault is null && !sound.Contains(length))
            {
                found.ShouldBe(Unreadable(MessageError.Truncated), $"cut at {length}");
            }
            if (found.Event is EventHubsEvent whole)
            {
                whole.SequenceNumber.ShouldBe(7);
                Show(whole.Annotations).ShouldBe(["k: string v"]);
                Show(whole.Properties).ShouldBe(length == sound[0] ? [] : ["p: string v"]);
                whole.HasBody.ShouldBe(length == sound[2]);
            }
        }
    }

    /// <summary>Whatever comes, there is one answer and no exception.</summary>
    [Fact]
    public void Read_AnyBytes_GivesOneAnswer()
    {
        byte[] sound =
        [
            .. Annotations(Symbol("own"), Text("a")),
            .. Fields(Text("id"), Binary(1)),
            .. Properties(Text("k"), Text("v")),
            .. Section(0x75, Binary(1)),
        ];
        Gen.Select(Gen.Int[0, sound.Length - 1], Gen.Byte)
            .Array[1, 6]
            .Sample(changes =>
            {
                byte[] message = [.. sound];
                foreach ((int place, byte value) in changes)
                {
                    message[place] = value;
                }
                LiveEventReader reader = new(new EventResolver(), MostEntries);

                LiveReading found = reader.Read(message);

                int answers =
                    (found.Event is null ? 0 : 1) + (found.Unreadable is null ? 0 : 1) + (found.Error is null ? 0 : 1);
                answers.ShouldBe(1);
            });
    }

    /// <summary>Nothing of a message is left for the next one: no value, no dropped key, no key that could not be used.</summary>
    [Fact]
    public void Read_AfterAnyOtherMessage_GivesTheSameAsWithoutIt()
    {
        byte[] full =
        [
            .. Annotations(Symbol("own"), Text("a"), s_wrongText, Hex("41"), Symbol("lost"), Hex("45")),
            .. Fields(Text("id"), Binary(1)),
            .. Properties(Text("k"), Text("v"), s_wrongText, Hex("41"), Text("lost"), Hex("45")),
            .. Section(0x75, Binary(1)),
        ];
        byte[][] before = [full, [.. full, 0xFF], full[..^20], []];
        foreach (byte[] first in before)
        {
            LiveEventReader reader = new(new EventResolver(), MostEntries);
            _ = reader.Read(first);

            EventHubsEvent next = reader.Read(Section(0x72, LongMap(HubsOwn(8)))).Event.ShouldNotBeNull();

            next.HasBody.ShouldBeFalse();
            next.Properties.Count.ShouldBe(0);
            next.Annotations.Count.ShouldBe(0);
            next.Fields.ShouldBeSameAs(MessageFields.None);
            next.Dropped.ShouldBeEmpty();
        }
    }

    [Theory]
    [InlineData(7)]
    [InlineData(6)]
    public void Read_ANumberThatDoesNotRise_EndsTheRead(long number)
    {
        LiveEventReader reader = new(new EventResolver(), MostEntries);
        reader.Read(Annotations()).Event.ShouldNotBeNull();

        reader
            .Read(Section(0x72, LongMap(HubsOwn(number))))
            .ShouldBe(
                new LiveReading(
                    new LiveError(
                        LiveFault.SequenceNumberNotRising,
                        number,
                        DateTimeOffset.FromUnixTimeMilliseconds(Time)
                    ),
                    "100"
                )
            );
    }

    /// <summary>The limit holds for each of the two maps, before anything is made for its entries.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Read_MoreEntriesThanAllowed_CannotBeRead(bool inAnnotations)
    {
        byte[][] Entries(int count) =>
            [.. Enumerable.Range(0, count).SelectMany(i => (byte[][])[Symbol($"k{i}"), Hex("41")])];
        byte[][] With(int count) =>
            // Of the hub's three, only the time counts.
            inAnnotations ? [Annotations(Entries(count - 1))] : [Annotations(), Properties(Entries(count))];

        ReadEvent(With(MostEntries)).Dropped.ShouldBeEmpty();
        Read(With(MostEntries + 1)).ShouldBe(Unreadable(MessageError.TooManyEntries));
    }

    /// <summary>The offset does not count. The same letters under a key that is no text are another annotation, and that one does.</summary>
    [Fact]
    public void Read_AKeyThatOnlyLooksLikeTheOffsets_Counts()
    {
        byte[][] full =
        [
            .. Enumerable.Range(0, MostEntries - 1).SelectMany(i => (byte[][])[Symbol($"k{i}"), Hex("41")]),
        ];

        Read(Annotations([.. full, Binary("x-opt-offset"u8.ToArray()), Hex("41")]))
            .ShouldBe(Unreadable(MessageError.TooManyEntries));
    }
}

/// <summary>What a live event costs, and that neither it nor the reader keeps anything of the message.</summary>
[Collection(MeasuringTests.Name)]
public sealed class LiveEventMemoryTests
{
    private const int Rounds = 10;

    /// <summary>An event and what it holds, and nothing beside that.</summary>
    [Fact]
    public void Read_AnOrdinaryMessage_AllocatesWhatTheEventHolds()
    {
        byte[][] messages =
        [
            .. Enumerable
                .Range(1, Rounds * Allocations.Groups)
                .Select(number =>
                    (byte[])
                        [
                            .. Section(0x72, LongMap([.. HubsOwn(number), Symbol("x-opt-partition-key"), Text("key")])),
                            .. Properties(Text("name"), Text("value"), Text("n"), Hex("41")),
                            .. Section(0x75, Binary(new byte[100])),
                        ]
                ),
        ];
        LiveEventReader reader = new(new EventResolver(), MostEntries);
        int next = 0;
        EventHubsEvent? kept = null;

        long allocated = Allocations.InRounds(Rounds, () => kept = reader.Read(messages[next++]).Event);

        byte[] text = "100keynamevaluen"u8.ToArray();
        long expected = Allocations.InRounds(Rounds, () =>
            kept = new EventHubsEvent
            {
                Offset = Encoding.UTF8.GetString(text, 0, 3),
                PartitionKey = Encoding.UTF8.GetString(text, 3, 3),
                StoredBody = new byte[100],
                Properties = new EventProperties([
                    new StoredProperty(Encoding.UTF8.GetString(text, 6, 4), BorrowedValue.OfText(text.AsSpan(10, 5))),
                    new StoredProperty(Encoding.UTF8.GetString(text, 15, 1), BorrowedValue.OfLong(1)),
                ]),
            }
        );
        GC.KeepAlive(kept);
        allocated.ShouldBe(expected);
        expected.ShouldBeGreaterThan(0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (EventHubsEvent Event, WeakReference Message) ReadAndKeepTheEvent(LiveEventReader reader)
    {
        byte[] message =
        [
            .. Annotations(Symbol("own"), Binary(1)),
            .. Fields(Null, Binary(4)),
            .. Properties(Text("k"), Binary(2)),
            .. Section(0x75, Binary(3)),
        ];
        return (reader.Read(message).Event.ShouldNotBeNull(), new WeakReference(message));
    }

    /// <summary>The values themselves and not the event's lists of them: the reader has lists of its own.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] ReadAndForgetTheEvent(LiveEventReader reader)
    {
        (EventHubsEvent found, WeakReference message) = ReadAndKeepTheEvent(reader);
        found.Annotations.TryGetValue("own", out PropertyValue value).ShouldBeTrue();
        value.TryGetBytes(out ReadOnlyMemory<byte> annotation).ShouldBeTrue();
        found.Properties.TryGetValue("k", out value).ShouldBeTrue();
        value.TryGetBytes(out ReadOnlyMemory<byte> property).ShouldBeTrue();
        return
        [
            message,
            ToTheArrayOf(annotation),
            ToTheArrayOf(property),
            ToTheArrayOf(found.Fields.UserId.ShouldNotBeNull()),
            ToTheArrayOf(found.Body),
        ];
    }

    private static WeakReference ToTheArrayOf(ReadOnlyMemory<byte> bytes)
    {
        MemoryMarshal.TryGetArray(bytes, out ArraySegment<byte> array).ShouldBeTrue();
        return new WeakReference(array.Array);
    }

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    [Fact]
    public void Read_AnEventThatIsKept_DoesNotKeepTheMessage()
    {
        (EventHubsEvent found, WeakReference message) = ReadAndKeepTheEvent(new(new EventResolver(), MostEntries));

        Collect();

        message.IsAlive.ShouldBeFalse();
        GC.KeepAlive(found);
    }

    [Fact]
    public void Read_AfterAMessage_TheReaderKeepsNothingOfIt()
    {
        LiveEventReader reader = new(new EventResolver(), MostEntries);

        WeakReference[] watched = ReadAndForgetTheEvent(reader);
        Collect();

        watched.Select(one => one.IsAlive).ShouldBe([false, false, false, false, false]);
        GC.KeepAlive(reader);
    }
}
