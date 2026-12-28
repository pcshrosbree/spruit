using Azure.Core;
using Spruit.EventHubs.Tests.Storage;

#pragma warning disable VSTHRD003 // No thread that waits here has to do the work: the test or the end of the fetch does it.

namespace Spruit.EventHubs.Tests.Tokens;

/// <summary>
/// Stands around the program's credential and makes faults. The product needs no change for it. It never makes up a token: it lets a real one
/// through or keeps it back.
/// </summary>
/// <param name="inner">The program's credential.</param>
/// <param name="decides">Gets the scope, which says what the token is for, and the number of the call, from one on.</param>
internal sealed class CredentialFaultLayer(TokenCredential inner, Func<string, int, RequestFault> decides)
    : TokenCredential
{
    private readonly TaskCompletionSource _isThrough = NewSource();
    private readonly TaskCompletionSource _holds = NewSource();
    private int _calls;

    /// <summary>Is over when a call is held back or its token is lost, so that nothing more happens by itself.</summary>
    public Task Holds => _holds.Task;

    /// <summary>Ends each <see cref="RequestFault.Delay"/>, now and later.</summary>
    public void LetThrough() => _isThrough.SetResult();

    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Spruit must not block a thread.");

    public override async ValueTask<AccessToken> GetTokenAsync(
        TokenRequestContext requestContext,
        CancellationToken cancellationToken
    )
    {
        RequestFault fault = decides(requestContext.Scopes[0], Interlocked.Increment(ref _calls));
        if (fault is RequestFault.Refuse)
        {
            throw Planned();
        }
        if (fault is RequestFault.Delay)
        {
            _holds.TrySetResult();
            await _isThrough.Task.WaitAsync(cancellationToken);
            // Both can have come.
            cancellationToken.ThrowIfCancellationRequested();
        }
        // If the real one fails, that comes out at once.
        AccessToken token = await inner.GetTokenAsync(requestContext, cancellationToken);
        if (string.IsNullOrEmpty(token.Token))
        {
            // That is a real failure too: Spruit takes no empty token.
            return token;
        }
        if (fault is RequestFault.LoseReply)
        {
            _holds.TrySetResult();
            // Nothing but the end of the fetch ends this wait.
            await NewSource().Task.WaitAsync(cancellationToken);
        }
        return fault is RequestFault.CutOff ? throw Planned() : token;
    }

    private static InvalidOperationException Planned() => new("A planned fault.");

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

#pragma warning restore VSTHRD003
