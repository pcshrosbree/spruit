using System.Text.Json;
using Spruit.EventHubs;

namespace Spruit.Samples;

internal static class ReadJsonBodies
{
    internal static void Run(string path)
    {
        #region json-bodies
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
                string? sensor = body.RootElement.GetProperty("sensor").GetString();
                double celsius = body.RootElement.GetProperty("celsius").GetDouble();
                Console.WriteLine($"{found.SequenceNumber} {sensor}: {celsius} degrees");
            }
        }
        #endregion
    }
}
