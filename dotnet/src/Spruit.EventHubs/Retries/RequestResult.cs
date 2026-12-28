using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Retries;

/// <summary>
/// What a request with all its tries has brought: an answer, or an end without one. Whoever wants the answer has to ask whether there is
/// one: a missing one could look like a good one, such as "no" to a question.
/// </summary>
[StructLayout(LayoutKind.Auto)]
internal readonly struct RequestResult<T>
{
    /// <summary>The answer if the service has answered, and otherwise what the last failed try has left.</summary>
    private readonly T? _brought;

    /// <summary>False also in a result that nobody has made: the first of all reasons to end is that the service has answered.</summary>
    private readonly bool _isAnswered;

    /// <param name="end">How the request ended.</param>
    /// <param name="brought">The answer, or what came with the last failure.</param>
    public RequestResult(RequestEnd end, T? brought)
    {
        End = end;
        _brought = brought;
        _isAnswered = end.Reason is RequestEndReason.Answered;
    }

    /// <summary>How it ended.</summary>
    public RequestEnd End { get; }

    /// <summary>What came with the last failure, for the error that tells of it. Nothing if there is an answer, or if nothing came.</summary>
    public T? LastFailed => _isAnswered ? default : _brought;

    /// <summary>Whether the service has answered.</summary>
    /// <param name="answer">The answer, if so.</param>
    public bool HasAnswer([MaybeNullWhen(false)] out T answer)
    {
        answer = _isAnswered ? _brought : default;
        return _isAnswered;
    }
}
