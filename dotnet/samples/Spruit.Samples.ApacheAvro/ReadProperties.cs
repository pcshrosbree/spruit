using Avro.File;
using Avro.Generic;

namespace Spruit.Samples.ApacheAvro;

internal static class ReadProperties
{
    internal static void Run(string path)
    {
        #region properties
        using FileStream stream = File.OpenRead(path);
        using IFileReader<GenericRecord> file = DataFileReader<GenericRecord>.OpenReader(stream);
        foreach (GenericRecord record in file.NextEntries)
        {
            // Fields of the message are among the system properties, by the names that AMQP gives them.
            var system = (IDictionary<string, object>)record["SystemProperties"];
            string id = system.TryGetValue("message-id", out object? m) && m is string messageId ? messageId : "-";
            string contentType = system.TryGetValue("content-type", out object? c) && c is string type ? type : "-";
            Console.WriteLine($"{record["SequenceNumber"]} id: {id}, content type: {contentType}");

            var properties = (IDictionary<string, object?>)record["Properties"];
            foreach ((string key, object? value) in properties)
            {
                string shown = value switch
                {
                    long number => $"(Long): {number}",
                    double number => $"(Double): {number}",
                    string text => $"(String): {text}",
                    byte[] bytes => $"(Bytes): {bytes.Length} bytes",
                    null => "(Null): null",
                    _ => $"({value.GetType().Name})",
                };
                Console.WriteLine($"  {key} {shown}");
            }

            if (properties.TryGetValue("battery", out object? battery) && battery is double charge)
            {
                Console.WriteLine($"  the battery is {charge:P0} full");
            }
        }
        #endregion
    }
}
