using System.Globalization;
using System.Reflection;
using System.Xml.Linq;
using Shouldly;
using Spruit.EventHubs.Capture;
using Xunit;

namespace Spruit.EventHubs.Tests.Capture;

public sealed class CaptureLimitsTests
{
    public static TheoryData<CaptureLimitName> EachLimit => [.. Enum.GetValues<CaptureLimitName>()];

    /// <summary>Sets one limit of the defaults, by its name, and gives what it then is.</summary>
    private static long Set(CaptureLimitName name, int value)
    {
        PropertyInfo limit = typeof(CaptureLimits).GetProperty($"Max{name}").ShouldNotBeNull();
        CaptureLimits limits = new();
        object given = Convert.ChangeType(value, limit.PropertyType, CultureInfo.InvariantCulture);
        limit.SetValue(limits, given, BindingFlags.DoNotWrapExceptions, null, null, null);
        return Convert.ToInt64(limit.GetValue(limits), CultureInfo.InvariantCulture);
    }

    [Theory]
    [MemberData(nameof(EachLimit))]
    public void Limit_Negative_IsRefused(CaptureLimitName name) =>
        Should.Throw<ArgumentOutOfRangeException>(() => Set(name, -1));

    [Theory]
    [MemberData(nameof(EachLimit))]
    public void Limit_ZeroOrSeven_IsKept(CaptureLimitName name)
    {
        Set(name, 0).ShouldBe(0);
        Set(name, 7).ShouldBe(7);
    }

    /// <summary>The text that a user reads must not keep an old value.</summary>
    [Theory]
    [MemberData(nameof(EachLimit))]
    public void Documentation_OfEachLimit_GivesItsDefault(CaptureLimitName name)
    {
        PropertyInfo limit = typeof(CaptureLimits).GetProperty($"Max{name}").ShouldNotBeNull();
        long value = Convert.ToInt64(limit.GetValue(CaptureLimits.Default), CultureInfo.InvariantCulture);
        XDocument texts = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Spruit.EventHubs.xml"));
        string member = $"F:{typeof(CaptureLimitName).FullName}.{name}";
        string text = texts
            .Descendants("member")
            .Single(found => string.Equals((string?)found.Attribute("name"), member, StringComparison.Ordinal))
            .Value;
        string[] told =
        [
            .. text.Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.Contains("today", StringComparison.OrdinalIgnoreCase)),
        ];
        told.ShouldBe([$"Today {Written(name, value)}; this can change before the first release."]);
    }

    /// <summary>A limit on bytes is written in the largest unit that divides it, and any other as a plain number.</summary>
    private static string Written(CaptureLimitName name, long value)
    {
        if (!name.ToString().EndsWith("Bytes", StringComparison.Ordinal))
        {
            return value.ToString("N0", CultureInfo.InvariantCulture);
        }
        (int shift, string unit) = (value % (1 << 30), value % (1 << 20)) switch
        {
            (0, _) => (30, "GiB"),
            (_, 0) => (20, "MiB"),
            _ => (10, "KiB"),
        };
        (value % (1L << shift)).ShouldBe(0);
        return string.Create(CultureInfo.InvariantCulture, $"{value >> shift} {unit}");
    }

    /// <summary>The numbers are CAP-31's, and the same as in the Rust tests.</summary>
    [Fact]
    public void MaxDecompressedBlockBytes_OverItsHighestValue_IsRefused()
    {
        Set(CaptureLimitName.DecompressedBlockBytes, 2_147_483_590).ShouldBe(2_147_483_590);
        Should.Throw<ArgumentOutOfRangeException>(() => Set(CaptureLimitName.DecompressedBlockBytes, 2_147_483_591));
    }

    /// <summary>If a later .NET has shorter arrays, a block of the highest limit could not be read any more.</summary>
    [Fact]
    public void HighestDecompressedBlockBytes_AndOneMore_FitAnArray() =>
        (Array.MaxLength - CaptureLimits.HighestDecompressedBlockBytes).ShouldBeGreaterThanOrEqualTo(1);
}
