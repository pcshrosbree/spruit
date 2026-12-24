using Xunit;

// proves: IDE1006 namespace
namespace badNamespace;

// proves: nothing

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
        GC.KeepAlive(Task.Delay(1));
        // proves: RS0030 M:System.Threading.Tasks.Task.Delay(System.TimeSpan)
        GC.KeepAlive(Task.Delay(TimeSpan.FromSeconds(1)));
        // proves: RS0030 M:System.Threading.Tasks.Task.Delay(System.Int32,System.Threading.CancellationToken)
        GC.KeepAlive(Task.Delay(1, CancellationToken.None));
        // proves: RS0030 M:System.Threading.Tasks.Task.Delay(System.TimeSpan,System.Threading.CancellationToken)
        GC.KeepAlive(Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None));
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

/// <summary>More rules that are errors under dotnet/, with one use or more for each.</summary>
// proves: MA0053
public class NotSealed
{
    // proves: IDE0044
    private int _neverAssigned = 1;

    // proves: nothing
    internal int Read() => _neverAssigned;
}

internal static class MoreRules
{
    internal static void Drop(Func<Task> work)
    {
        // proves: MA0134
        _ = work();
        // proves: nothing
    }

    internal static int Var(string text)
    {
        // Allowed: the call names its type.
        var second = TimeSpan.FromSeconds(1);
        Console.WriteLine(second);
        // proves: IDE0008 built-in type
        var length = text.Length;
        // proves: IDE0008 other type
        var output = Console.Out;
        // proves: nothing
        output.WriteLine();
        return length;
    }

    // proves: IDE0300
    internal static int[] Initializer() => new int[] { 1, 2 };

    // proves: IDE0301
    internal static int[] Empty() => Array.Empty<int>();

    // proves: IDE0303
    internal static System.Collections.Immutable.ImmutableArray<int> Create() =>
        System.Collections.Immutable.ImmutableArray.Create(1, 2);

    // proves: IDE0305
    internal static List<int> Fluent(int[] numbers) => numbers.ToList();

    // proves: IDE1006 parameter
    internal static void Parameter(int Size) => Console.WriteLine(Size);

    // proves: IDE1006 method
    internal static void badMethod() { }

    // proves: IDE1006 property
    internal static int badProperty => 1;

    // proves: IDE1006 event
    internal static event EventHandler? badEvent;

    // proves: nothing
    internal static void Raise() => badEvent?.Invoke(null, EventArgs.Empty);

    internal static int Locals()
    {
        // Allowed: a constant is PascalCase, a local one too.
        const int Two = 2;
        // proves: IDE1006 local
        int BadLocal = 1;
        // proves: nothing
        return badFunction() + BadLocal + Two;

        // proves: IDE1006 local function
        static int badFunction() => 1;
        // proves: nothing
    }
}

// proves: IDE1006 interface
internal interface NoPrefix { }

// proves: IDE1006 type parameter
internal static class Generic<Item> { }

// proves: IDE1006 class
internal static class badClass { }

// proves: IDE1006 delegate
internal delegate void badDelegate();

// proves: IDE1006 enum
internal enum badEnum
{
    None,
}

// proves: IDE1006 struct
internal readonly struct badStruct { }

// proves: nothing

/// <summary>A rule for tests alone.</summary>
public static class TestRules
{
    // Tests may write `null!`, so an error here means that MA0191's exemption for them is lost.
    internal static string Allowed() => null!;

    // proves: xUnit1004
    [Fact(Skip = "Later.")]
    // proves: nothing
    public static void Skipped() { }
}
