using Shouldly;
using Xunit;

namespace Spruit.Envelopes.Tests;

public sealed class NumberedEventTests
{
    /// <summary>A program may use the struct as a key. The report is internal, so events that look the same from outside have to count as the same.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("key")]
    public void GetHashCode_EventsThatDifferOnlyInTheirReport_IsTheSame(string? partitionKey)
    {
        NumberedEvent one = Read(partitionKey, 7, confirmed: 1, ended: null);
        NumberedEvent other = Read(partitionKey, 7, confirmed: 2, ended: null);
        one.Report.Confirmed.ShouldNotBe(other.Report.Confirmed);
        ShouldCountAsOne(one, other);

        // Only the first event of a run can say how earlier ones ended.
        one = Read(partitionKey, 1, confirmed: 0, ended: null);
        other = Read(partitionKey, 1, confirmed: 0, $"all;{Properties.OtherRun},1,2,2-2");
        other.Report.Statement.Is("").ShouldBeFalse();
        ShouldCountAsOne(one, other);
    }

    private static void ShouldCountAsOne(NumberedEvent one, NumberedEvent other)
    {
        object asKey = one;
        object another = other;
        another.GetHashCode().ShouldBe(asKey.GetHashCode());
        // The runtime takes the hash code of a struct from some of its fields only. So the report's own one is looked at too.
        other.Report.GetHashCode().ShouldBe(one.Report.GetHashCode());
        another.Equals(asKey).ShouldBeTrue();
    }

    private static NumberedEvent Read(string? partitionKey, long number, long confirmed, string? ended)
    {
        SortedDictionary<string, string> fields = Properties.Fields(number);
        fields["spruitconfirmed"] = Properties.Padded(confirmed);
        if (ended is not null)
        {
            fields["spruitended"] = ended;
        }
        if (partitionKey is not null)
        {
            fields["partitionkey"] = partitionKey;
        }
        Properties.Of(fields).Read().TryGetNumbered(out NumberedEvent numbered).ShouldBeTrue();
        return numbered;
    }
}
