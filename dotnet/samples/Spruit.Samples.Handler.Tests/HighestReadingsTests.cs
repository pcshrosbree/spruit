using System.Text.Json;
using Shouldly;
using Spruit.EventHubs;
using Xunit;

namespace Spruit.Samples.Handler.Tests;

#region test-your-handler
// Before you use this in production: https://pcshrosbree.github.io/spruit/samples/test-your-handler.html
/// <summary>The handler: it keeps the highest temperature of each sensor.</summary>
internal sealed class HighestReadings
{
    private readonly Dictionary<string, double> _bySensor = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, double> BySensor => _bySensor;

    public void Handle(EventHubsEvent found)
    {
        // A heartbeat has an empty body, or none.
        if (found.Body.IsEmpty)
        {
            return;
        }

        using JsonDocument body = JsonDocument.Parse(found.Body);
        string sensor = body.RootElement.GetProperty("sensor").GetString() ?? throw new JsonException("no sensor");
        double celsius = body.RootElement.GetProperty("celsius").GetDouble();
        if (!_bySensor.TryGetValue(sensor, out double highest) || celsius > highest)
        {
            _bySensor[sensor] = celsius;
        }
    }
}

public sealed class HighestReadingsTests
{
    [Fact]
    public void Handle_EventsOfAFile_KeepsTheHighestOfEachSensor()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "readings.avro");
        HighestReadings readings = new();

        foreach (EventHubsEvent found in CaptureFile.ReadEventsFromFile(path))
        {
            readings.Handle(found);
        }

        readings.BySensor.ShouldBe(
            new Dictionary<string, double>(StringComparer.Ordinal) { ["north"] = 22.0, ["south"] = 19.25 },
            ignoreOrder: true
        );
    }
}
#endregion
