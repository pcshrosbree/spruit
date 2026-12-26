using Avro;
using Avro.File;
using Avro.Generic;

namespace Spruit.Samples.ApacheAvro;

internal static class KeepGoodEvents
{
    internal static void Run(string path)
    {
        #region keep-good-events
        List<GenericRecord> good = [];
        AvroException? fault = null;
        try
        {
            using FileStream stream = File.OpenRead(path);
            using IFileReader<GenericRecord> file = DataFileReader<GenericRecord>.OpenReader(stream);
            foreach (GenericRecord record in file.NextEntries)
            {
                good.Add(record);
            }
        }
        catch (AvroException error)
        {
            fault = error;
        }

        Console.WriteLine($"{good.Count} good events");
        if (fault is not null)
        {
            Environment.ExitCode = 1; // Events are missing.
            // The message goes on with a stack trace.
            Console.WriteLine($"fault: {fault.Message.Split(Environment.NewLine)[0]}");
            if (good.Count > 0)
            {
                Console.WriteLine($"last good event: {good[^1]["SequenceNumber"]}");
            }
        }
        #endregion
    }
}
