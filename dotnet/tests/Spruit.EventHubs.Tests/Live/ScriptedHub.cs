using System.Diagnostics;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Encoding;
using Microsoft.Azure.Amqp.Framing;
using Microsoft.Azure.Amqp.Sasl;

#pragma warning disable VSTHRD003 // The test or the client under test ends what is waited for here.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>What comes when a script is at its end.</summary>
internal enum AfterScript
{
    /// <summary>Nothing.</summary>
    Silence,

    /// <summary>The end of the connection.</summary>
    End,

    /// <summary>Frames without content, one after the other for ever, and none of them has to be waited for.</summary>
    SignsOfLife,
}

/// <summary>
/// The client's end of a connection whose hub says what is in a script. A read of it never waits, so the client has read all of it before
/// anything else can happen on its thread. What comes afterwards is up to the test.
/// </summary>
internal sealed class ScriptedHub(AfterScript after, params byte[][] script) : DelegatingStream(Null)
{
    /// <summary>Of real time, and longer than any test waits. A test that has failed must not keep a thread for ever.</summary>
    private static readonly TimeSpan s_tooLong = TimeSpan.FromMinutes(5);

    private static readonly byte[] s_signOfLife = [0, 0, 0, 8, 2, 0, 0, 0];

    private readonly byte[] _script = [.. script.SelectMany(static part => part)];
    private readonly TaskCompletionSource _isAtItsEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _closed = new();
    private readonly Stopwatch _since = Stopwatch.StartNew();
    private int _at;
    private int _writes;

    /// <summary>The answers up to the point where the client opens the connection.</summary>
    public static byte[] Login { get; } =
    [
        .. "AMQP\x03\x01\x00\x00"u8,
        .. FakeHub.Encode(
            FrameType.Sasl,
            new SaslMechanisms { SaslServerMechanisms = new Multiple<AmqpSymbol>(["MSSBCBS"]) }
        ),
        .. FakeHub.Encode(FrameType.Sasl, new SaslOutcome { OutcomeCode = SaslCode.Ok }),
    ];

    /// <summary>The hub speaks AMQP 1.0.</summary>
    public static byte[] Header { get; } = [.. "AMQP\x00\x01\x00\x00"u8];

    /// <summary>The script has been read, and the client wants more.</summary>
    public Task IsAtItsEnd => _isAtItsEnd.Task;

    public bool IsClosed => _closed.Task.IsCompleted;

    /// <summary>What happens when the client has read the script and wants more, on the thread on which it reads. Once.</summary>
    public Action? AtItsEnd { get; set; }

    /// <summary>A write that waited has failed.</summary>
    public bool HasFailedAWrite { get; private set; }

    /// <summary>What closing throws.</summary>
    public Exception? ClosingFails { get; init; }

    /// <summary>So many writes are done at once. Each further one waits, and fails when the client closes.</summary>
    public int Writes { get; init; } = int.MaxValue;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsClosed || _since.Elapsed > s_tooLong, this);
        int count = Math.Min(buffer.Length, _script.Length - _at);
        if (count > 0)
        {
            _script.AsSpan(_at, count).CopyTo(buffer.Span);
            _at += count;
            return count;
        }
        if (_isAtItsEnd.TrySetResult())
        {
            AtItsEnd?.Invoke();
        }
        if (after is AfterScript.Silence)
        {
            await _closed.Task;
            throw new ObjectDisposedException(nameof(ScriptedHub));
        }
        if (after is AfterScript.End)
        {
            return 0;
        }
        for (int i = 0; i < buffer.Length; i++)
        {
            buffer.Span[i] = s_signOfLife[(_at++ - _script.Length) % s_signOfLife.Length];
        }
        return buffer.Length;
    }

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        if (++_writes > Writes)
        {
            await _closed.Task;
            HasFailedAWrite = true;
            throw new IOException("broken");
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _closed.TrySetResult();
            if (ClosingFails is not null)
            {
                throw ClosingFails;
            }
        }
    }
}
