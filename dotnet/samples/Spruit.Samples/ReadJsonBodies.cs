using System.Text.Json;
using Spruit.EventHubs;

namespace Spruit.Samples;

internal static class ReadJsonBodies
{
    internal static void Run(string path)
    {
        #region json-bodies
        // Before you use this in production: https://pcshrosbree.github.io/spruit/samples/read-json-bodies.html
        foreach (EventHubsEvent found in CaptureFile.ReadEventsFromFile(path))
        {
            if (!found.HasBody)
            {
                Console.WriteLine($"{found.SequenceNumber} no body");
            }
            else if (found.Body.IsEmpty)
            {
                Console.WriteLine($"{found.SequenceNumber} an empty body");
            }
            else
            {
                using JsonDocument body = JsonDocument.Parse(found.Body);
                string sensor = body.RootElement.GetProperty("sensor").GetString()
                    ?? throw new JsonException("no sensor");
                double celsius = body.RootElement.GetProperty("celsius").GetDouble();
                Console.WriteLine($"{found.SequenceNumber} {sensor}: {celsius} degrees");
            }
        }
        #endregion
    }
}
