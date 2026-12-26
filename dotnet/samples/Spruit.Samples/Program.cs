// Runs one sample by its name: dotnet run --framework net10.0 -- read-file PATH
using Spruit.Samples;

Dictionary<string, Action<string>> samples = new(StringComparer.Ordinal)
{
    ["read-file"] = ReadFile.Run,
    ["read-json-bodies"] = ReadJsonBodies.Run,
    ["read-properties"] = ReadProperties.Run,
    ["keep-good-events"] = KeepGoodEvents.Run,
    ["tell-errors-apart"] = TellErrorsApart.Run,
};

if (args is not [string name, string path] || !samples.TryGetValue(name, out Action<string>? run))
{
    Console.Error.WriteLine(
        $"Give the name of a sample and the path of a Capture file. Samples: {string.Join(", ", samples.Keys)}"
    );
    return 2;
}
run(path);
return 0;
