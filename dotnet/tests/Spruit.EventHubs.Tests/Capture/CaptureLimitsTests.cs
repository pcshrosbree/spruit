using System.Globalization;
using System.Reflection;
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
