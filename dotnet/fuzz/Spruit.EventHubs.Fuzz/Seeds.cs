using Spruit.EventHubs.Capture;

namespace Spruit.EventHubs.Fuzz;

/// <summary>
/// Makes the inputs that the fuzzer starts from, and its dictionaries: out of the shared Capture files, and by hand for live messages and a
/// hub's answers. For numbered events, the inputs are the shared cases, and the dictionary is made by hand.
/// </summary>
internal static class Seeds
{
    /// <summary>Longer than every header in the shared files.</summary>
    private const int HeaderBytes = 8 * 1024;

    /// <summary>Writes a folder and a dictionary for each target.</summary>
    public static void Write(string testData, string folder)
    {
        string header = Directory.CreateDirectory(Path.Combine(folder, "header")).FullName;
        string blocks = Directory.CreateDirectory(Path.Combine(folder, "blocks")).FullName;
        BlocksTarget target = new();
        int number = 0;
        string[] paths = Directory.GetFiles(testData, "*.avro", SearchOption.AllDirectories);
        foreach (string path in paths.Order(StringComparer.Ordinal))
        {
            byte[] file = File.ReadAllBytes(path);
            string name = $"{number++:000}-{Path.GetFileNameWithoutExtension(path)}";
            File.WriteAllBytes(Path.Combine(header, name), file[..Math.Min(file.Length, HeaderBytes)]);
            foreach ((int which, byte[] seed) in target.SeedsOf(file).Index())
            {
                File.WriteAllBytes(Path.Combine(blocks, $"{name}-{which}"), seed);
            }
        }
        WriteDictionary(
            header,
            [
                [.. CaptureHeader.Magic],
                [.. CaptureHeader.SchemaKey],
                [.. CaptureHeader.CodecKey],
            ]
        );
        WriteDictionary(blocks, target.SyncMarkers);
        WriteTarget(folder, "message", MessageTarget.Seeds, MessageTarget.Words);
        WriteTarget(folder, "answer", AnswerTarget.Seeds, AnswerTarget.Words);
        WriteTarget(folder, "envelope", EnvelopeTarget.SeedsOf(testData), EnvelopeTarget.Words);
    }

    private static void WriteTarget(string folder, string name, byte[][] seeds, byte[][] words)
    {
        string target = Directory.CreateDirectory(Path.Combine(folder, name)).FullName;
        foreach ((int which, byte[] seed) in seeds.Index())
        {
            File.WriteAllBytes(Path.Combine(target, $"{which}"), seed);
        }
        WriteDictionary(target, words);
    }

    private static void WriteDictionary(string target, IEnumerable<byte[]> words) =>
        File.WriteAllLines(
            target + ".dict",
            words.Select(word => $"\"{string.Concat(word.Select(value => $"\\x{value:x2}"))}\"")
        );
}
