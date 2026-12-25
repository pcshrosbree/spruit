using Spruit.EventHubs.Tests.Events;
using Xunit;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>Runs a program's loop over events, for the tests that look at what came out before an error.</summary>
internal static class Loop
{
    /// <summary>The events that come out, as <paramref name="written"/> has them, and the error that ends the loop.</summary>
    public static (List<T> Events, Exception? Error) Run<T>(
        IEnumerable<EventHubsEvent> events,
        Func<EventHubsEvent, T> written
    )
    {
        List<T> found = [];
        Exception? error = Record.Exception(() =>
        {
            foreach (EventHubsEvent next in events)
            {
                found.Add(written(next));
            }
        });
        return (found, error);
    }

    /// <summary>All that an event has, in the form of the shared cases.</summary>
    public static string AllOf(EventHubsEvent found) =>
        CanonicalForm.Written(found, includeOffset: true).ToJsonString();
}
