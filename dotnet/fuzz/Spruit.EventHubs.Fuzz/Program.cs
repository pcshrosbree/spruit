using SharpFuzz;
using Spruit.EventHubs.Fuzz;

// "seeds TESTDATA FOLDER" writes the inputs to start from. The fuzzer starts this program with no argument, so a variable of
// the environment names the target. Started without the fuzzer, a target runs the one input whose path is the argument.
const string Variable = "SPRUIT_FUZZ_TARGET";
if (args is ["seeds", string testData, string folder])
{
    Seeds.Write(testData, folder);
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

switch (Environment.GetEnvironmentVariable(Variable))
{
    case "answer":
        Fuzz(AnswerTarget.Run);
        return 0;
    case "blocks":
        // Made with the first input: the decoder's changed copy counts in memory that is there only from then on.
        BlocksTarget? blocks = null;
        Fuzz(input => (blocks ??= new BlocksTarget()).Run(input));
        return 0;
    case "envelope":
        Fuzz(EnvelopeTarget.Run);
        return 0;
    case "header":
        Fuzz(HeaderTarget.Run);
        return 0;
    case "message":
        Fuzz(MessageTarget.Run);
        return 0;
    default:
        await Console
            .Error.WriteLineAsync($"{Variable} has to be answer, blocks, envelope, header or message.")
            .ConfigureAwait(false);
        return 1;
}
