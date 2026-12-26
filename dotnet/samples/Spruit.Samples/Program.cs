// Runs one sample by its name: dotnet run --framework net10.0 -- read-file PATH
using Spruit.Samples;

Dictionary<string, Func<string, CancellationToken, Task>> samples = new(StringComparer.Ordinal)
{
    ["read-file"] = Plain(ReadFile.Run),
    ["read-json-bodies"] = Plain(ReadJsonBodies.Run),
    ["read-properties"] = Plain(ReadProperties.Run),
    ["keep-good-events"] = Plain(KeepGoodEvents.Run),
    ["read-asynchronously"] = ReadAsynchronously.RunAsync,
    ["tell-errors-apart"] = Plain(TellErrorsApart.Run),
};

if (
    args is not [string name, string path]
    || !samples.TryGetValue(name, out Func<string, CancellationToken, Task>? run)
)
{
    await Console
        .Error.WriteLineAsync(
            $"Give the name of a sample and the path of a Capture file. Samples: {string.Join(", ", samples.Keys)}"
        )
        .ConfigureAwait(false);
    return 2;
}

#pragma warning disable RS0030 // The program starts here, so it chooses the clock.
using CancellationTokenSource limit = new(TimeSpan.FromMinutes(1), TimeProvider.System);
#pragma warning restore RS0030
await run(path, limit.Token).ConfigureAwait(false);

// A sample that could not do its whole task has set it.
return Environment.ExitCode;

static Func<string, CancellationToken, Task> Plain(Action<string> sample) =>
    (path, _) =>
    {
        sample(path);
        return Task.CompletedTask;
    };
