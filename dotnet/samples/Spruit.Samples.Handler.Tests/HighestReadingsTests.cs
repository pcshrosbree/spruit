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
    // One entry for each name, and the sender chooses the names.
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
        if (!double.IsFinite(celsius)) // 1e400, for example, would stay the highest for good
        {
            throw new JsonException("no finite temperature");
        }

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

/// <summary>What the page says of the handler, and does not show.</summary>
public sealed class RefusedReadingsTests
{
    [Fact]
    public void Handle_TemperatureNotFinite_Refuses()
    {
        // The file holds the bodies as they are, so a value of the same length can take the place of another.
        byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "readings.avro"));
        int at = file.AsSpan().IndexOf(": 21.5"u8);
        at.ShouldBeGreaterThan(0);
        ":1e400"u8.CopyTo(file.AsSpan(at));
        EventHubsEvent found = CaptureFile.ReadEvents(file).First();
        HighestReadings readings = new();

        Should.Throw<JsonException>(() => readings.Handle(found)).Message.ShouldBe("no finite temperature");

        readings.BySensor.ShouldBeEmpty();
    }
}
