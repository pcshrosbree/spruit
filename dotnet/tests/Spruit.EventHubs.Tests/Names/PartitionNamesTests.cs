using System.Globalization;
using System.Numerics;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Names;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Names;

/// <summary>What the shared cases on names cannot show, for any name and many formats.</summary>
public sealed class PartitionNamesTests
{
    private const string Namespace = "contoso";
    private const string NamespaceLast =
        "{EventHub}/{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}/{Namespace}";

    /// <summary>A hub and a partition.</summary>
    private sealed record Source(string Hub, string Partition);

    /// <summary>What can stand between two fields. Short, and of characters that a hub's name can have too, so that names meet.</summary>
    private static readonly Gen<string> s_between = AnyOf(string.Empty, "/", "_", "-", "1", "_1", "0", "o");

    /// <summary>Hubs whose names begin or end like each other.</summary>
    private static readonly string[] s_hubs = ["o", "o1", "1o", "o_1", "1_o", "o-0", "0", "o.1"];
    private static readonly string[] s_partitions = ["0", "1", "2", "10", "11", "21"];
    private static readonly int[] s_seconds = [1, 10, 11, 12];
    private static readonly string[] s_endings = ["", "_1", "_10", "_11"];

    /// <summary>The files of some small sources.</summary>
    private static readonly List<(Source Source, int[] Time, string Ending)> s_smallFiles =
    [
        .. from hub in s_hubs
        from partition in s_partitions
        from second in s_seconds
        from ending in s_endings
        select (new Source(hub, partition), (int[])[2026, 12, 17, 22, 21, second], ending),
    ];
    private static readonly Gen<Source> s_source = Gen.Select(AnyOf(s_hubs), AnyOf(s_partitions), (hub, partition) =>
        new Source(hub, partition)
    );
    private static readonly Gen<string> s_ending = AnyOf(
        "",
        "_1",
        "_2",
        "_9",
        "_10",
        "_11",
        "_999999999",
        "_1000000000",
        "_99999999999999999998",
        "_99999999999999999999"
    );

    /// <summary>Times whose fields can be taken for one another.</summary>
    private static readonly Gen<int[]> s_time = Gen.Select(
        AnyOf(2026, 1111),
        AnyOf(1, 10, 11, 12).Array[5],
        (year, rest) => (int[])[year, .. rest]
    );

    private static readonly Gen<string> s_format = Gen.Select(
        Gen.Shuffle(Enum.GetValues<NameField>()),
        s_between.Array[10],
        (fields, between) => string.Concat(fields.Select((field, at) => $"{between[at]}{{{field}}}")) + between[^1]
    );

    /// <summary>Formats in which the fields of any length, and the second, stand close together. So two sources often share a name.</summary>
    private static readonly Gen<string> s_closeFormat = Gen.Select(
        Gen.Shuffle(new[] { NameField.EventHub, NameField.PartitionId, NameField.Second }),
        s_between.Array[4],
        (fields, between) =>
            "{Namespace}/{Year}/{Month}/{Day}/{Hour}/{Minute}/"
            + string.Concat(fields.Select((field, at) => $"{between[at]}{{{field}}}"))
            + between[^1]
    );

    private static string Filled(string format, Source source, int[] time, string ending) =>
        format
            .Replace("{Namespace}", Namespace, StringComparison.Ordinal)
            .Replace("{EventHub}", source.Hub, StringComparison.Ordinal)
            .Replace("{PartitionId}", source.Partition, StringComparison.Ordinal)
            .Replace("{Year}", $"{time[0]:0000}", StringComparison.Ordinal)
            .Replace("{Month}", $"{time[1]:00}", StringComparison.Ordinal)
            .Replace("{Day}", $"{time[2]:00}", StringComparison.Ordinal)
            .Replace("{Hour}", $"{time[3]:00}", StringComparison.Ordinal)
            .Replace("{Minute}", $"{time[4]:00}", StringComparison.Ordinal)
            .Replace("{Second}", $"{time[5]:00}", StringComparison.Ordinal)
        + ending
        + ".avro";

    private static Gen<T> AnyOf<T>(params T[] values) => Gen.Int[0, values.Length - 1].Select(at => values[at]);

    private static NameFormat FormatOf(string format, string hub = "orders") =>
        NameFormat.Create(format, Namespace, hub, out _).ShouldNotBeNull();

    /// <summary>
    /// A name that Capture gives a file of another source is never one of this partition's, in any format that Spruit accepts. If it is
    /// one of another partition of this hub, it causes no warning.
    /// </summary>
    [Fact]
    public void Judge_AnyNameOfAnySource_IsAFileOfThatSourceAlone()
    {
        Gen.Select(s_format, s_source, s_source, s_time, s_ending)
            .Sample(
                (text, mine, source, time, ending) =>
                {
                    if (NameFormat.Create(text, Namespace, mine.Hub, out _) is not NameFormat format)
                    {
                        return;
                    }
                    string name = Filled(text, source, time, ending);

                    NameKind kind = new PartitionNames(format, mine.Partition).Judge(name, out _);

                    if (mine == source)
                    {
                        kind.ShouldBe(NameKind.File);
                    }
                    else
                    {
                        kind.ShouldNotBe(NameKind.File);
                        if (string.Equals(mine.Hub, source.Hub, StringComparison.Ordinal))
                        {
                            kind.ShouldBe(NameKind.Other, "a sound file of this hub");
                        }
                    }
                },
                iter: 20_000
            );
    }

    /// <summary>
    /// If two sources share a name, the format is refused for both hubs. Here all names of some small sources are written out for each
    /// format, and compared as they are.
    /// </summary>
    [Fact]
    public void Create_TwoSourcesWithOneName_IsRefused()
    {
        s_closeFormat.Sample(
            text =>
            {
                foreach (string hub in HubsWithASharedName(text))
                {
                    NameFormat.Create(text, Namespace, hub, out NameFormatFault? fault).ShouldBeNull();

                    fault.ShouldBe(NameFormatFault.SharedName);
                }
            },
            iter: 300
        );
    }

    /// <summary>The property above would hold for nothing if no two sources of it ever shared a name.</summary>
    [Fact]
    public void HubsWithASharedName_AFormatWithoutABorder_FindsSome() =>
        HubsWithASharedName("{Namespace}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{EventHub}{PartitionId}/{Second}")
            .ShouldContain("o1", StringComparer.Ordinal);

    private static IEnumerable<string> HubsWithASharedName(string format) =>
        s_smallFiles
            .GroupBy(one => Filled(format, one.Source, one.Time, one.Ending), one => one.Source, StringComparer.Ordinal)
            .Where(sources => sources.Distinct().Skip(1).Any())
            .SelectMany(sources => sources.Select(source => source.Hub))
            .Distinct(StringComparer.Ordinal);

    /// <summary>Whatever the format, the time and the number give the whole name back.</summary>
    [Fact]
    public void NameOf_AnyFileInAnyFormat_IsTheNameThatWasJudged() =>
        Gen.Select(s_format, s_source, s_time, s_ending)
            .Sample(
                (format, source, time, ending) =>
                {
                    if (NameFormat.Create(format, Namespace, source.Hub, out _) is not NameFormat made)
                    {
                        return;
                    }
                    PartitionNames names = new(made, source.Partition);
                    string name = Filled(format, source, time, ending);
                    names.Judge(name, out FileName? found).ShouldBe(NameKind.File);
                    FileName file = found.ShouldNotBeNull();

                    names.NameOf(file.Time, file.Number.ToString()).ShouldBe(name);
                }
            );

    /// <summary>The reader does not check whether a date exists, so each digit has to come back as it was.</summary>
    [Fact]
    public void NameOf_ATimeThatIsNone_KeepsEachDigit()
    {
        const string Name = "contoso/orders/0/0007/99/00/99/01/00_1.avro";
        PartitionNames names = new(FormatOf(NameFormat.Default), "0");
        names.Judge(Name, out FileName? file).ShouldBe(NameKind.File);

        names.NameOf(file.ShouldNotBeNull().Time, "1").ShouldBe(Name);
    }

    /// <summary>The order is that of the times and then of the numbers, taken here as numbers of any size.</summary>
    [Fact]
    public void PutInOrder_AnyTwoFiles_GoesByTimeAndThenByNumber()
    {
        PartitionNames names = new(
            FormatOf("{Second}/{Minute}/{Hour}/{Day}/{Month}/{Year}/{PartitionId}/{EventHub}/{Namespace}"),
            "3"
        );
        Gen<(int[] Time, string Ending)> file = Gen.Select(s_time, s_ending);
        Gen.Select(file, file)
            .Sample(
                (one, other) =>
                {
                    PartitionListing listing = new(names, ListBounds.Default);
                    foreach ((int[] Time, string Ending) listed in new[] { one, other })
                    {
                        listing
                            .Add(new ListedBlob(NameOf(listed), 508, null, IsArchived: false))
                            .ShouldBe(NameKind.File);
                    }

                    listing.PutInOrder(static () => { });

                    string[] expected =
                    [
                        .. new[] { one, other }.OrderBy(KeyOf).Select(NameOf).Distinct(StringComparer.Ordinal),
                    ];
                    Enumerable.Range(0, listing.Count).Select(index => listing[index].Name).ShouldBe(expected);
                }
            );
    }

    private static (long, BigInteger) KeyOf((int[] Time, string Ending) file) =>
        (
            file.Time.Aggregate(0L, (all, field) => (all * 100) + field),
            file.Ending.Length == 0 ? 0 : BigInteger.Parse(file.Ending[1..], CultureInfo.InvariantCulture)
        );

    private static string NameOf((int[] Time, string Ending) file) =>
        Filled(
            "{Second}/{Minute}/{Hour}/{Day}/{Month}/{Year}/{PartitionId}/{EventHub}/{Namespace}",
            new Source("orders", "3"),
            file.Time,
            file.Ending
        );

    /// <summary>A name can be anything that storage lists. None may throw.</summary>
    [Fact]
    public void Judge_AnyText_GivesAnAnswer()
    {
        NameFormat format = FormatOf(
            "{Namespace}/{EventHub}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}_{PartitionId}"
        );
        PartitionNames names = new(format, "1");
        string sound = "contoso/orders/2026/12/17/22/21/14_1";
        // The beginning of a sound name, then anything, then perhaps what a sound one ends with.
        Gen<string> any = Gen.Select(
            Gen.Int[0, sound.Length],
            Gen.String[Gen.Char["_019./é０\0"], 0, 12],
            Gen.Bool,
            (length, rest, hasExtension) => sound[..length] + rest + (hasExtension ? ".avro" : string.Empty)
        );
        any.Sample(name => names.Judge(name, out FileName? file) is NameKind.File == file is not null);
    }

    /// <summary>The digits of a date are 0 to 9. A parser of numbers would also take a sign, a space or the digits of other scripts.</summary>
    [Theory]
    [InlineData("2026/+1/17/22/21/14")]
    [InlineData("2026/-1/17/22/21/14")]
    [InlineData("2026/12/ 7/22/21/14")]
    [InlineData("2026/12/17/２２/21/14")]
    [InlineData("+026/12/17/22/21/14")]
    [InlineData("2026/1/17/22/21/14")]
    public void Judge_ADateWithOtherCharacters_IsNoFile(string time)
    {
        PartitionNames names = new(FormatOf(NameFormat.Default), "0");

        names.Judge($"contoso/orders/0/{time}.avro", out _).ShouldBe(NameKind.Other);
    }

    /// <summary>
    /// Crafted names of the greatest length that storage allows, 1,024 characters with <c>.avro</c>. The hub's name can end at 166
    /// places, and only the last one is right. None of them is tried by itself.
    /// </summary>
    [Theory]
    [InlineData("1-1/20261217222114contoso_123", true)]
    [InlineData("1-1/20261217222114contoso_12x", false)]
    public void Fits_ALongNameWithManySplits_GivesTheRightAnswer(string end, bool expected)
    {
        NameFormat format = FormatOf("{EventHub}-{PartitionId}/{Year}{Month}{Day}{Hour}{Minute}{Second}{Namespace}");
        NameMachine any = new(format, hub: null, partition: null, BehindSecond.Nothing, endsWithNumber: true);

        any.Fits(string.Concat(Enumerable.Repeat("1-1_1.", 165)) + end).ShouldBe(expected);
    }

    /// <summary>
    /// What stands behind the format decides, also if the format itself ends with <c>.avro</c>, or with the namespace or the
    /// partition, which another one can begin with. Only the digits 0 to 9 go on a number.
    /// </summary>
    [Theory]
    [InlineData(NameFormat.Default + ".avro", "contoso/orders/0/2026/12/17/22/21/14.avro", (int)NameKind.AlmostFits)]
    [InlineData(NameFormat.Default + ".avro", "contoso/orders/0/2026/12/17/22/21/14.avro.avro", (int)NameKind.File)]
    [InlineData(NameFormat.Default + ".avro", "contoso/orders/0/2026/12/17/22/21/14.avro_1.avro", (int)NameKind.File)]
    [InlineData(NamespaceLast, "orders/0/2026/12/17/22/21/14/contosoA.avro", (int)NameKind.Other)]
    [InlineData(NamespaceLast, "orders/0/2026/12/17/22/21/14/contosoé.avro", (int)NameKind.AlmostFits)]
    [InlineData(NameFormat.Default, "contoso/orders/0/2026/12/17/22/21/14_１.avro", (int)NameKind.AlmostFits)]
    public void Judge_ANameThatGoesOnBehindTheFormat_IsJudgedByWhatFollows(string format, string name, int expected) =>
        new PartitionNames(FormatOf(format), "0").Judge(name, out _).ShouldBe((NameKind)expected);

    /// <summary>As above, for a partition that is not 0, since no number begins with 0 and goes on.</summary>
    [Theory]
    [InlineData("10", (int)NameKind.Other)]
    [InlineData("1０", (int)NameKind.AlmostFits)]
    public void Judge_ANumberThatGoesOn_IsAnotherPartitionOnlyWithADigit(string partition, int expected)
    {
        PartitionNames names = new(
            FormatOf("{Namespace}/{EventHub}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}/{PartitionId}"),
            "1"
        );

        names.Judge($"contoso/orders/2026/12/17/22/21/14/{partition}.avro", out _).ShouldBe((NameKind)expected);
    }

    /// <summary>
    /// The hub <c>1_orders</c> is refused here by a shared case: its files look like numbered ones of <c>orders</c>. But no number
    /// begins with 0, and no hub's name begins with <c>_</c>.
    /// </summary>
    [Theory]
    [InlineData("0_orders")]
    [InlineData("01_orders")]
    [InlineData("1__orders")]
    public void Create_AHubThatOnlyLooksLikeANumberAndAHub_SharesNoName(string hub) =>
        NameFormat
            .Create(
                "{Namespace}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}_{EventHub}/{PartitionId}",
                Namespace,
                hub,
                out _
            )
            .ShouldNotBeNull();

    /// <summary>
    /// Which names another hub can have decides which formats are clear: with a period in the middle, and with a letter or a digit at
    /// the end.
    /// </summary>
    [Fact]
    public void Create_AnotherHub_CanHaveAnyNameThatEventHubsAllows()
    {
        const string Begin = "{Namespace}/{Year}/{Month}/{Day}/{Hour}";
        // orders.eu1014.avro is one of partition 10, or of partition 0 of the hub orders.eu1.
        NameFormat
            .Create(
                Begin + "/{Minute}/{EventHub}{PartitionId}{Second}",
                Namespace,
                "orders.eu",
                out NameFormatFault? fault
            )
            .ShouldBeNull();
        fault.ShouldBe(NameFormatFault.SharedName);

        // orders14_21_12.avro would also be one of the hub orders14_, but no hub's name ends with _.
        NameFormat
            .Create(Begin + "/{PartitionId}/{EventHub}{Second}_{Minute}", Namespace, "orders", out fault)
            .ShouldNotBeNull();
    }

    [Theory]
    [InlineData(
        "{Namespace}/{EventHub}/{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}?sig",
        (int)NameFormatFault.ForbiddenCharacter
    )]
    [InlineData(
        "&{Namespace}/{EventHub}/{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}",
        (int)NameFormatFault.ForbiddenCharacter
    )]
    [InlineData(
        "{Namespace};{EventHub}/{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}",
        (int)NameFormatFault.ForbiddenCharacter
    )]
    [InlineData(
        "{Namespace}/{EventHub}/{PartitionId}%2F{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}",
        (int)NameFormatFault.ForbiddenCharacter
    )]
    [InlineData(
        "{Namespace}/{EventHub}/{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}\n",
        (int)NameFormatFault.ControlCharacter
    )]
    [InlineData(
        "{Namespace}/{EventHub}/{PartitionId}/{Ye\nar}/{Month}/{Day}/{Hour}/{Minute}/{Second}",
        (int)NameFormatFault.ControlCharacter
    )]
    [InlineData(
        "{Namespace}/{EventHub}/{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}?\n",
        (int)NameFormatFault.ControlCharacter
    )]
    [InlineData(
        "{Namespace}/{EventHub}/{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}{",
        (int)NameFormatFault.StrayBrace
    )]
    [InlineData(
        "}{Namespace}/{EventHub}/{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}",
        (int)NameFormatFault.StrayBrace
    )]
    [InlineData(
        "{namespace}/{EventHub}/{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}",
        (int)NameFormatFault.StrayBrace
    )]
    [InlineData("", (int)NameFormatFault.MissingField)]
    [InlineData(
        "{Namespace}/{EventHub}/{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}",
        (int)NameFormatFault.MissingField
    )]
    [InlineData(
        "{Namespace}/{EventHub}/{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}/{Day}",
        (int)NameFormatFault.RepeatedField
    )]
    [InlineData(
        "{Namespace}/{EventHub}/../{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}",
        (int)NameFormatFault.DotsAlone
    )]
    [InlineData(
        "{Namespace}/{EventHub}{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}",
        (int)NameFormatFault.SharedName
    )]
    public void Create_AFormatThatIsRefused_SaysWhy(string format, int expected)
    {
        NameFormat.Create(format, Namespace, "orders", out NameFormatFault? fault).ShouldBeNull();

        fault.ShouldBe((NameFormatFault)expected);
    }

    /// <summary>All of the format up to its first date or time. A partition that stands behind that can't help to find its files.</summary>
    [Theory]
    [InlineData(NameFormat.Default, "contoso/orders/0/")]
    [InlineData("{EventHub}/{Year}-{Month}-{Day}/{PartitionId}/{Namespace}/{Hour}{Minute}{Second}", "orders/")]
    [InlineData("{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}/{Namespace}/{EventHub}/{PartitionId}", "")]
    [InlineData(
        "archive/{Month}/{Year}/{Day}/{Hour}/{Minute}/{Second}/{Namespace}/{EventHub}/{PartitionId}",
        "archive/"
    )]
    [InlineData(
        "a/{PartitionId}-{EventHub}b{Namespace}c{Year}{Month}{Day}{Hour}{Minute}{Second}",
        "a/0-ordersbcontosoc"
    )]
    public void Beginning_AFormat_IsAllBeforeItsFirstTime(string format, string beginning) =>
        new PartitionNames(FormatOf(format), "0").Beginning().ShouldBe(beginning);

    [Fact]
    public void Beginning_AnotherPartition_HasItsNumber() =>
        new PartitionNames(FormatOf(NameFormat.Default), "12").Beginning().ShouldBe("contoso/orders/12/");
}
