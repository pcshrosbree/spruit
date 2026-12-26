using Spruit.EventHubs;

namespace Spruit.Samples;

internal static class ReadProperties
{
    internal static void Run(string path)
    {
        #region properties
        // Before you use this in production: https://pcshrosbree.github.io/spruit/samples/read-properties.html
        foreach (EventHubsEvent found in CaptureFile.ReadEventsFromFile(path))
        {
            // Fields of the message have a name and a type of their own. One that the sender left out is null.
            Console.WriteLine(
                $"{found.SequenceNumber} id: {found.Fields.MessageId ?? "-"}, content type: {found.Fields.ContentType ?? "-"}"
            );

            // The sender's own properties: each value knows its type.
            foreach ((string key, PropertyValue value) in found.Properties)
            {
                Console.WriteLine($"  {key} ({value.Kind}): {value}");
            }

            // One property, if the event has it and it is a double.
            if (
                found.Properties.TryGetValue("battery", out PropertyValue battery)
                && battery.TryGetDouble(out double charge)
            )
            {
                Console.WriteLine($"  the battery is {charge:P0} full");
            }
        }
        #endregion
    }
}
