using Xunit;

namespace ForbiddenUses.Tests;

/// <summary>
/// One use of everything that a test must not use, so that `just dotnet-forbidden-uses` can check that each is reported. A
/// comment that starts with "proves:" names the rule, and the entry of the list, for the lines up to the next one.
/// </summary>
internal static class Uses
{
    internal static void Run()
    {
        // proves: RS0030 M:System.Threading.Thread.Sleep(System.Int32)
        Thread.Sleep(1);
        // proves: RS0030 M:System.Threading.Thread.Sleep(System.TimeSpan)
        Thread.Sleep(TimeSpan.FromSeconds(1));
        // proves: RS0030 M:System.Threading.Tasks.Task.Delay(System.Int32)
        _ = Task.Delay(1);
        // proves: RS0030 M:System.Threading.Tasks.Task.Delay(System.TimeSpan)
        _ = Task.Delay(TimeSpan.FromSeconds(1));
        // proves: RS0030 M:System.Threading.Tasks.Task.Delay(System.Int32,System.Threading.CancellationToken)
        _ = Task.Delay(1, CancellationToken.None);
        // proves: RS0030 M:System.Threading.Tasks.Task.Delay(System.TimeSpan,System.Threading.CancellationToken)
        _ = Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
        // proves: RS0030 T:Xunit.Assert
        Assert.True(true);
        // proves: nothing
    }
}

/// <summary>The rules that Spruit raises to errors, one use each.</summary>
// proves: IDE0250
internal struct NeverChanges
{
    public NeverChanges(int value) => Value = value;

    public int Value { get; }
}

internal struct Counter
{
    private int _count;

    // proves: IDE0251
    public int Read() => _count;

    // proves: nothing
    public void Add() => _count++;
}

internal static class Rules
{
    // proves: MA0168
    internal static void Change(in Counter counter) => counter.Add();

    internal static void CatchAll()
    {
        // proves: nothing
        try
        {
            Console.WriteLine();
        }
        // proves: CA1031
        catch (Exception)
        {
            Console.WriteLine();
        }
    }
}
