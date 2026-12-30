using SharpFuzz;
using Spruit.EventHubs.Fuzz;

// "seeds TESTDATA FOLDER" writes the inputs to start from, and "replay TESTDATA" runs each target once over its own of them, with
// no fuzzer. The fuzzer starts this program with no argument, so a variable of the environment names the target. Started without
// the fuzzer, a target runs the one input whose path is the argument.
const string Variable = "SPRUIT_FUZZ_TARGET";

// Made with the first input: the decoder's changed copy counts in memory that is there only from then on.
BlocksTarget? blocks = null;
SortedDictionary<string, Action<byte[]>> targets = new(StringComparer.Ordinal)
{
    ["answer"] = AnswerTarget.Run,
    ["blocks"] = input => (blocks ??= new BlocksTarget()).Run(input),
    ["envelope"] = EnvelopeTarget.Run,
    ["header"] = HeaderTarget.Run,
    ["message"] = MessageTarget.Run,
};
if (args is ["seeds", string testData, string folder])
{
    Seeds.Write(testData, folder);
    return 0;
}
if (args is ["replay", string data])
{
    string seeds = Directory.CreateTempSubdirectory("spruit-fuzz-seeds-").FullName;
    Seeds.Write(data, seeds);
    foreach ((string name, Action<byte[]> run) in targets)
    {
        string[] paths = Directory.GetFiles(Path.Combine(seeds, name));
        // A target without inputs would pass and show nothing.
        if (paths.Length == 0)
        {
            await Console.Error.WriteLineAsync($"The target {name} has no inputs.").ConfigureAwait(false);
            return 1;
        }
        foreach (string path in paths.Order(StringComparer.Ordinal))
        {
            try
            {
                run(await File.ReadAllBytesAsync(path).ConfigureAwait(false));
            }
            catch
            {
                await Console.Error.WriteLineAsync($"The target {name} failed on {path}.").ConfigureAwait(false);
                throw;
            }
        }
        await Console.Out.WriteLineAsync($"{name}: {paths.Length} inputs").ConfigureAwait(false);
    }
    // After a failure they stay, for the message above names one.
    Directory.Delete(seeds, recursive: true);
    return 0;
}

// The fuzzer gives up on an input after some seconds and ends, but leaves this program running. So for an input that never ends,
// this one ends by itself, well after the fuzzer has kept the input.
TimeSpan longEnough = TimeSpan.FromSeconds(30);
#pragma warning disable RS0030 // The top of a program, whose clock is the system's.
using ITimer giveUp = TimeProvider.System.CreateTimer(
    _ => Environment.Exit(1),
    state: null,
    Timeout.InfiniteTimeSpan,
    Timeout.InfiniteTimeSpan
);
#pragma warning restore RS0030
void Fuzz(Action<byte[]> target) =>
    Fuzzer.LibFuzzer.Run(input =>
    {
        giveUp.Change(longEnough, Timeout.InfiniteTimeSpan);
        target(input.ToArray());
        giveUp.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    });

if (targets.TryGetValue(Environment.GetEnvironmentVariable(Variable) ?? "", out Action<byte[]>? chosen))
{
    Fuzz(chosen);
    return 0;
}
await Console
    .Error.WriteLineAsync($"{Variable} has to be one of: {string.Join(", ", targets.Keys)}.")
    .ConfigureAwait(false);
return 1;
