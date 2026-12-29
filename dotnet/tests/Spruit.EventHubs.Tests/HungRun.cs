using System.Diagnostics;
using System.Reflection;
using Shouldly;
using Spruit.EventHubs.Tests;
using Spruit.EventHubs.Tests.Reading;
using Xunit;
using Xunit.v3;

[assembly: AssemblyFixture(typeof(HungRun))]
[assembly: NotesEachTest]

namespace Spruit.EventHubs.Tests;

/// <summary>Which tests run now, and when one last began or ended.</summary>
/// <param name="clock">The clock.</param>
internal sealed class TestsUnderWay(TimeProvider clock)
{
    /// <summary>Tests run side by side.</summary>
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _running = new(StringComparer.Ordinal);
    private long _last = clock.GetTimestamp();
    private string _lastToEnd = "none";

    public void Begins(string id, string name)
    {
        lock (_gate)
        {
            _running[id] = name;
            _last = clock.GetTimestamp();
        }
    }

    public void Ends(string id)
    {
        lock (_gate)
        {
            if (_running.Remove(id, out string? name))
            {
                _lastToEnd = name;
            }
            _last = clock.GetTimestamp();
        }
    }

    /// <summary>What to say if no test has begun or ended for so long. Null if one has.</summary>
    public string? Look(TimeSpan limit)
    {
        lock (_gate)
        {
            return clock.GetElapsedTime(_last) < limit
                ? null
                : $"The tests hang: for {limit.TotalMinutes} minutes, none has begun or ended. These run: "
                    + $"{string.Join("; ", _running.Values.Order(StringComparer.Ordinal))}. The last to end was: {_lastToEnd}.";
        }
    }
}

/// <summary>
/// Ends the process with a message if nothing goes on any more, not even the setting up or the cleaning up of a test. Otherwise a run that hangs in CI ends only with the
/// job's own limit, and nothing says where it hung. xUnit can name a test that runs long, but <c>dotnet test</c> doesn't show it. This begins with the first test and
/// ends with the last one. A test that is only being set up or cleaned up isn't among those that run, but the last one to end is named too. On a machine with far
/// too much to do, single tests have taken six minutes, but some test began or ended at least every three.
/// </summary>
public sealed class HungRun : IDisposable
{
    private static readonly TimeSpan s_limit = TimeSpan.FromMinutes(10);

    private readonly ManualResetEventSlim _isOver = new();
    private readonly Thread _watch;

    public HungRun()
    {
        Tests = new TestsUnderWay(TimeProvider.System);
        // Its own thread: if the pool has none left, nothing else can say so.
        _watch = new Thread(Watch) { IsBackground = true, Name = "Looks for a hung run" };
        _watch.UnsafeStart();
    }

    /// <summary>Those of this run. A program that runs the tests twice makes two of these, one after the other.</summary>
    internal static TestsUnderWay Tests { get; private set; } = new(TimeProvider.System);

    private void Watch()
    {
        while (!_isOver.Wait(TimeSpan.FromSeconds(10)))
        {
            if (Tests.Look(s_limit) is { } hung && !Debugger.IsAttached)
            {
                Environment.FailFast(hung);
            }
        }
    }

    public void Dispose()
    {
        _isOver.Set();
        _watch.Join();
        _isOver.Dispose();
    }
}

/// <summary>Tells <see cref="HungRun"/> of each test.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
internal sealed class NotesEachTestAttribute : BeforeAfterTestAttribute
{
    public override void Before(MethodInfo methodUnderTest, IXunitTest test) =>
        HungRun.Tests.Begins(test.UniqueID, test.TestDisplayName);

    public override void After(MethodInfo methodUnderTest, IXunitTest test) => HungRun.Tests.Ends(test.UniqueID);
}

public sealed class TestsUnderWayTests
{
    private static readonly TimeSpan s_limit = TimeSpan.FromMinutes(10);

    [Fact]
    public void Look_NothingBeginsOrEndsForTheLimit_NamesWhatRuns()
    {
        SetClock clock = new();
        TestsUnderWay tests = new(clock);
        tests.Begins("1", "over");
        tests.Begins("2", "hangs");
        clock.Advance(s_limit - TimeSpan.FromSeconds(1));
        tests.Ends("1");
        clock.Advance(s_limit - TimeSpan.FromSeconds(1));
        tests.Look(s_limit).ShouldBeNull();

        clock.Advance(TimeSpan.FromSeconds(1));

        tests
            .Look(s_limit)
            .ShouldBe(
                "The tests hang: for 10 minutes, none has begun or ended. These run: hangs. The last to end was: over."
            );
        tests.Begins("3", "another");
        tests.Look(s_limit).ShouldBeNull();
    }
}
