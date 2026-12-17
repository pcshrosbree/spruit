using Shouldly;
using Xunit;

namespace Spruit.EventHubs.Tests;

public sealed class SmokeTests
{
    [Fact]
    public void Assembly_Referenced_HasPackageName()
    {
        typeof(NamespaceDoc).Assembly.GetName().Name.ShouldBe("Spruit.EventHubs");
    }
}
