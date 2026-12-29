using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Storage;

/// <summary>
/// Sits right before the network, so it sees each request that goes out, and an answer before the library does. It reads the answer to a
/// listing itself: the library would copy all of it into memory, however long it is.
/// </summary>
/// <param name="container">The address of the container. A request that leads anywhere else does not go out: it has the token with it.</param>
/// <param name="clock">Tells the time of day, for a wait that storage gives as a moment.</param>
internal sealed class TryPolicy(Uri container, TimeProvider clock) : HttpPipelinePolicy
{
    /// <summary>
    /// The library puts the program's current span in these, also with its own traces off. A read can go on for long after that span has
    /// ended, so the id would tie a request to the wrong trace.
    /// </summary>
    private static readonly string[] s_traceHeaders = ["traceparent", "tracestate", "Request-Id"];

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">The library has sent a request of its own accord, or to another host.</exception>
    /// <exception cref="IOException">The answer has broken off, or is refused. Then the try says why.</exception>
    /// <exception cref="OperationCanceledException">The request was given up.</exception>
    /// <exception cref="NotSupportedException">The answer cannot be read.</exception>
    /// <exception cref="RequestFailedException">No whole answer has come, or nobody can say where it ends.</exception>
    public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
    {
        StorageTry current = StorageTry.Of(message)
            ?? throw new InvalidOperationException("A request to storage belongs to no try.");
        LetOut(message, current);
        try
        {
            await ProcessNextAsync(message, pipeline).ConfigureAwait(false);
            Response response = message.Response;
            // The question about an entry is about its kind alone, whatever the length is.
            if (!current.AsksForKind && !PartBody.HasPossibleLength(response.Headers))
            {
                // Before anything else is looked at, also before the library sees a demand to sign in. The answer counts as one that broke off before its first byte. This
                // exception is the one that .NET's client has for an answer that is no HTTP.
                // It is made first: if memory is lacking for that, the end of the body can't take the place of it.
                RequestFailedException wrong = new(
                    "The length of the answer cannot be right.",
                    new HttpRequestException(HttpRequestError.InvalidResponse)
                );
                await using ((response.ContentStream ?? Stream.Null).ConfigureAwait(false))
                {
                    // With a body, the connection closes too: nobody can say where the next answer would begin. After an answer that cannot have one, such as a 204,
                    // that is known.
                    throw wrong;
                }
            }
            current.Begins(
                AnswerHead.Of(response.Status, response.Headers),
                RequestedWait.Of(response.Headers, clock.GetUtcNow())
            );
            await TakeBodyAsync(response, current, message.CancellationToken).ConfigureAwait(false);
            if (current is { AsksForKind: true, IsGood: true })
            {
                current.Properties = PropertiesIn(response.Headers);
                message.Response = new TakenAnswer(response);
            }
            else if (current is { Part: not null, IsGood: true })
            {
                // The whole part is in its place, or the line above would have thrown. An answer without any body gets here too: `TryFinish` says no to that one later.
                message.Response = new TakenAnswer(response);
            }
        }
        catch (Exception exception) when (current.Fails(exception))
        {
            // The filter never says yes.
        }
    }

    /// <summary>
    /// Looks whether the request may go out, and says that it does. A refusal is nothing that the try has seen, so it keeps no more of it than whether memory was lacking. It
    /// isn't async: so nothing goes on behind it that nobody hears of.
    /// </summary>
    /// <exception cref="InvalidOperationException">It may not.</exception>
    private void LetOut(HttpMessage message, StorageTry current)
    {
        try
        {
            if (!current.MaySend())
            {
                // A program can add steps of its own to all of the library's clients, and such a step can send again.
                throw new InvalidOperationException("A try sends its request once.");
            }
            if (!LeadsToTheContainer(message.Request.Uri))
            {
                throw new InvalidOperationException("The request leads to another host than the container's.");
            }
            foreach (string name in s_traceHeaders)
            {
                message.Request.Headers.Remove(name);
            }
            current.GoesOut();
        }
        catch (Exception exception) when (current.KeepsLack(exception))
        {
            // The filter never says yes.
        }
    }

    /// <summary>Only an account with folders has the header for the kind.</summary>
    private static EntryProperties PropertiesIn(ResponseHeaders headers) =>
        new(
            string.Equals(
                AnswerHeaders.Only(headers, "x-ms-resource-type"),
                "directory",
                StringComparison.OrdinalIgnoreCase
            ),
            AnswerHeaders.LengthOf(AnswerHeaders.Only(headers, "Content-Length")),
            AnswerHeaders.TagOf(AnswerHeaders.Only(headers, "ETag"))
        );

    private bool LeadsToTheContainer(RequestUriBuilder address) =>
        string.Equals(address.Scheme, container.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(address.Host, container.Host, StringComparison.OrdinalIgnoreCase)
        && address.Port == container.Port;

    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">Always: Spruit never blocks a thread for storage.</exception>
    public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) =>
        throw new NotSupportedException();

    /// <summary>
    /// Puts a checked body in the place of the one that comes from the network. A page of a listing comes with the status 200 alone, and the bytes of a part go straight to
    /// their place, so that the library gets none. No other body is read at all: its text would only have to be kept out of everything.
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
                try
                {
                    if (current is { Kind: RequestKind.ListFiles, Head.Status: 200 })
                    {
                        body = await ListingBody.ReadAsync(answer, cancellationToken).ConfigureAwait(false);
                        current.Fault = body is null ? AnswerFault.TooLarge : ListingBody.FaultOf(body);
                    }
                    else if (current is { Part: { } part, Head.IsSuccess: true })
                    {
                        current.Fault = await part.TakeAsync(response, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception exception) when (current.Fails(exception))
                {
                    // The filter never says yes. It runs before the body is closed: if that fails too, its exception comes out in the place of this one.
                }
            }
        }
        if (current is { AsksForKind: true, Head: { IsSuccess: true, Status: not 200 } })
        {
            // Only a 200 says what an entry is.
            current.Fault = AnswerFault.NotWhatWasAsked;
        }
        response.ContentStream = body ?? new MemoryStream();
        if (current.Fault is not null)
        {
            throw new IOException("The answer is refused.");
        }
    }
}
