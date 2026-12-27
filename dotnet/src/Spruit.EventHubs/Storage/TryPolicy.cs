using Azure;
using Azure.Core;
using Azure.Core.Pipeline;

namespace Spruit.EventHubs.Storage;

/// <summary>
/// Sits right before the network, so it sees each request that goes out, and an answer before the library does. It reads the answer to a
/// listing itself: the library would copy all of it into memory, however long it is.
/// </summary>
internal sealed class TryPolicy : HttpPipelinePolicy
{
    private const int Success = 200;

    /// <summary>
    /// The library puts the program's current span in these, also with its own traces off. A read can go on for long after that span has
    /// ended, so the id would tie a request to the wrong trace.
    /// </summary>
    private static readonly string[] s_traceHeaders = ["traceparent", "tracestate", "Request-Id"];

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">The library has sent a request of its own accord.</exception>
    /// <exception cref="IOException">The answer has broken off, or is refused. Then the try says why.</exception>
    /// <exception cref="OperationCanceledException">The request was given up.</exception>
    /// <exception cref="NotSupportedException">The answer cannot be read.</exception>
    public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
    {
        StorageTry current = StorageTry.Of(message)
            ?? throw new InvalidOperationException("A request to storage belongs to no try.");
        if (!current.MaySend)
        {
            // A program can add steps of its own to all of the library's clients, and such a step can send again.
            throw new InvalidOperationException("A try sends its request once.");
        }
        foreach (string name in s_traceHeaders)
        {
            message.Request.Headers.Remove(name);
        }
        current.GoesOut();
        await ProcessNextAsync(message, pipeline).ConfigureAwait(false);
        current.LastStatus = message.Response.Status;
        await TakeBodyAsync(message.Response, current, message.CancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">Always: Spruit never blocks a thread for storage.</exception>
    public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) =>
        throw new NotSupportedException();

    /// <summary>
    /// Puts a checked body in the place of the one that comes from the network. A body that comes with a failure is not read at all: the
    /// status and the headers say enough, and its text would only have to be kept out of everything.
    /// </summary>
    /// <exception cref="IOException">The answer has broken off, or is refused.</exception>
    /// <exception cref="OperationCanceledException">The request was given up.</exception>
    /// <exception cref="NotSupportedException">The answer cannot be read.</exception>
    private static async Task TakeBodyAsync(Response response, StorageTry current, CancellationToken cancellationToken)
    {
        MemoryStream? body = null;
        if (response.ContentStream is { } answer)
        {
            await using (answer.ConfigureAwait(false))
            {
                if (response.Status == Success)
                {
                    body = await ListingBody.ReadAsync(answer, cancellationToken).ConfigureAwait(false);
                    current.Fault = body is null ? AnswerFault.TooLarge : ListingBody.FaultOf(body);
                }
            }
        }
        response.ContentStream = body ?? new MemoryStream();
        if (current.Fault is not null)
        {
            throw new IOException("The answer is refused.");
        }
    }
}
