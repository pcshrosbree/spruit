using Avro.File;
using Avro.Generic;

namespace Spruit.Samples.ApacheAvro;

internal static class ReadFile
{
    internal static void Run(string path)
    {
        #region print-events
        using FileStream stream = File.OpenRead(path);
        using IFileReader<GenericRecord> file = DataFileReader<GenericRecord>.OpenReader(stream);
        foreach (GenericRecord record in file.NextEntries)
        {
            long number = (long)record["SequenceNumber"];
            // The time with its milliseconds is among the system properties. EnqueuedTimeUtc is a text, here with whole seconds.
            var system = (IDictionary<string, object>)record["SystemProperties"];
            var enqueued = DateTimeOffset.FromUnixTimeMilliseconds((long)system["x-opt-enqueued-time"]);
            Console.WriteLine($"{number} {enqueued:O}");
        }
        #endregion
    }
}
