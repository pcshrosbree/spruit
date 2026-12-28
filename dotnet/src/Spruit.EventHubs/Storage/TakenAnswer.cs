using System.Diagnostics.CodeAnalysis;
using Azure;
using Azure.Core;

namespace Spruit.EventHubs.Storage;

/// <summary>
/// A good answer as the library gets it after Spruit has taken all that it needs from it. The library reads many more headers, and throws if one of them makes no
/// sense to it. That says nothing about the bytes, so it gets only those that Spruit has checked, and the id that storage gave the request.
/// </summary>
/// <param name="answer">The one from the network. It is disposed of with this one.</param>
internal sealed class TakenAnswer(Response answer) : Response
{
    /// <inheritdoc/>
    public override int Status => answer.Status;

    /// <inheritdoc/>
    public override string ReasonPhrase => answer.ReasonPhrase;

    /// <inheritdoc/>
    public override Stream? ContentStream
    {
        get => answer.ContentStream;
        set => answer.ContentStream = value;
    }

    /// <inheritdoc/>
    public override string ClientRequestId
    {
        get => answer.ClientRequestId;
        set => answer.ClientRequestId = value;
    }

#pragma warning disable IDISP007, IDISP010 // It takes the other one's place, so nobody else disposes of that. The base class has nothing to dispose of.
    /// <inheritdoc/>
    public override void Dispose() => answer.Dispose();
#pragma warning restore IDISP007, IDISP010

    /// <inheritdoc/>
    protected override bool ContainsHeader(string name) => IsKept(name) && answer.Headers.Contains(name);

    /// <inheritdoc/>
    protected override IEnumerable<HttpHeader> EnumerateHeaders() =>
        answer.Headers.Where(header => IsKept(header.Name));

    /// <inheritdoc/>
    protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value)
    {
        value = null;
        return IsKept(name) && answer.Headers.TryGetValue(name, out value);
    }

    /// <inheritdoc/>
    protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
    {
        values = null;
        return IsKept(name) && answer.Headers.TryGetValues(name, out values);
    }

    private static bool IsKept(string name) =>
        name.Equals("ETag", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Content-Range", StringComparison.OrdinalIgnoreCase)
        || name.Equals("x-ms-request-id", StringComparison.OrdinalIgnoreCase);
}
