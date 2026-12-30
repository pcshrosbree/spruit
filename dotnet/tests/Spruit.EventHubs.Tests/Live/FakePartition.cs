using System.Collections.Concurrent;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Framing;

#pragma warning disable VSTHRD003 // No thread that waits here has to do the work: this class or the test does it.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// The part of a <see cref="FakeHub"/> that has events: one partition, for one receiver. It has the second session of a connection, behind the one for
/// tokens. It sends no more than the client has asked for and has room for, but for what a test sets.
/// </summary>
internal sealed class FakePartition : IDisposable
{
    private readonly SemaphoreSlim _one = new(1);
    private readonly Queue<byte[]> _held = new();
    private readonly TaskCompletionSource<Attach> _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _left = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FakeHub? _hub;
    private int _sessions;
    private ushort? _channel;
    private uint _handle;
    private bool _isOpen;
    private volatile TaskCompletionSource? _echo;

    /// <summary>So many messages it has sent on the link, and so many it may send in all.</summary>
    private uint _sent;
    private uint _may;

    /// <summary>So many frames with parts of messages it has sent in the session, and so many it may send in all.</summary>
    private uint _frames;
    private uint _framesBeforeTheEcho;
    private uint _mayInTheSession;

    /// <summary>What the client has asked for when it opened the link.</summary>
    public Task<Attach> Asked => _asked.Task;

    /// <summary>Ends when the client has ended the link by itself.</summary>
    public Task HasLeft => _left.Task;

    /// <summary>What it confirms of the source that was asked for. As long as a test sets nothing, all of it.</summary>
    public Func<Source, Source?> Confirms { get; set; } = static source => source;

    /// <summary>With this condition it refuses the link. Null if it does not.</summary>
    public string? RefusesWith { get; set; }

    /// <summary>It does not answer when the client opens the link.</summary>
    public bool IsSilent { get; set; }

    /// <summary>So many frames with parts of messages it has sent.</summary>
    public uint Frames => _frames;

    /// <summary>So many messages it has sent.</summary>
    public uint Sent => _sent;

    /// <summary>The most that it could ever have sent without another word of the client's, in messages.</summary>
    public uint MostOpen { get; private set; }

    /// <summary>How many messages the client has allowed in all, each time that it has asked.</summary>
    public ConcurrentQueue<uint> Allowed { get; } = new();

    /// <summary>Whether it confirms the end of a link.</summary>
    public bool ConfirmsAnEnd { get; set; } = true;

    /// <summary>The number of the next message in the session.</summary>
    public uint NextNumber { get; set; } = 7;

    /// <summary>The part of a message that goes into one frame, in bytes.</summary>
    public int FrameSize { get; set; } = 60_000;

    /// <summary>Whether this frame was for it.</summary>
    public async Task<bool> ServesAsync(FakeHub hub, Frame frame)
    {
        if (frame.Command is Begin begin)
        {
            if (++_sessions != 2)
            {
                return false;
            }
            (_hub, _channel) = (hub, frame.Channel);
            _mayInTheSession = begin.IncomingWindow ?? 0;
            await SendAsync(
                new Begin
                {
                    RemoteChannel = frame.Channel,
                    NextOutgoingId = 0,
                    IncomingWindow = 1_000,
                    OutgoingWindow = 1_000,
                    HandleMax = 255,
                }
            );
            return true;
        }
        if (_channel is null || frame.Channel != _channel)
        {
            return false;
        }
        switch (frame.Command)
        {
            case Attach attach:
                await OpenAsync(attach);
                break;
            case Flow flow:
                await _one.WaitAsync(hub.IsOver);
                _mayInTheSession = (flow.NextIncomingId ?? 0) + (flow.IncomingWindow ?? 0);
                if (flow.Handle is not null)
                {
                    _may = (flow.DeliveryCount ?? 0) + (flow.LinkCredit ?? 0);
                    MostOpen = Math.Max(MostOpen, _may - _sent);
                    Allowed.Enqueue(_may);
                }
                else if ((flow.NextIncomingId ?? 0) >= _framesBeforeTheEcho)
                {
                    _echo?.TrySetResult();
                }
                _one.Release();
                await SendWhatItMayAsync();
                break;
            case Detach when _isOpen:
                if (ConfirmsAnEnd)
                {
                    await SendAsync(new Detach { Handle = _handle, Closed = true });
                }
                _left.TrySetResult();
                break;
            case End:
                await SendAsync(new End());
                break;
        }
        return true;
    }

    private async Task OpenAsync(Attach attach)
    {
        _handle = attach.Handle ?? 0;
        _asked.TrySetResult(attach);
        if (IsSilent)
        {
            return;
        }
        await SendAsync(
            new Attach
            {
                LinkName = attach.LinkName,
                Handle = _handle,
                Role = false,
                SndSettleMode = attach.SndSettleMode,
                RcvSettleMode = attach.RcvSettleMode,
                Source = attach.Source is Source source ? Confirms(source) : null,
                Target = attach.Target,
                InitialDeliveryCount = 0,
            }
        );
        _isOpen = true;
        if (RefusesWith is { } condition)
        {
            await DetachAsync(condition);
        }
    }

    /// <summary>Messages arrive in the partition. They go out as soon as the client lets them.</summary>
    public async Task ArriveAsync(params byte[][] messages)
    {
        await _one.WaitAsync();
        foreach (byte[] message in messages)
        {
            _held.Enqueue(message);
        }
        _one.Release();
        await SendWhatItMayAsync();
    }

    private async Task SendWhatItMayAsync()
    {
        await _one.WaitAsync();
        try
        {
            while (_sent < _may && _held.TryPeek(out byte[]? next) && _frames + FramesOf(next) <= _mayInTheSession)
            {
                await SendMessageAsync(_held.Dequeue());
            }
        }
        finally
        {
            _one.Release();
        }
    }

    private uint FramesOf(byte[] message) => (uint)((message.Length + FrameSize - 1) / FrameSize);

    /// <summary>Sends a message, whether the client has asked for one or not.</summary>
    public async Task SendUnaskedAsync(byte[] whole)
    {
        await _one.WaitAsync();
        try
        {
            await SendMessageAsync(whole);
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>
    /// Sends the bytes of a message in one frame. A second one has no bytes of it, and either ends the message or takes it back.
    /// </summary>
    /// <param name="part">The bytes.</param>
    /// <param name="counts">False if the hub takes it back.</param>
    public async Task SendInTwoFramesAsync(byte[] part, bool counts)
    {
        await _one.WaitAsync();
        try
        {
            uint number = NextNumber++;
            _frames += 2;
            await SendAsync(
                new Transfer
                {
                    Handle = _handle,
                    DeliveryId = number,
                    DeliveryTag = new ArraySegment<byte>(BitConverter.GetBytes(number)),
                    Settled = true,
                    More = true,
                },
                part
            );
            await SendAsync(
                new Transfer
                {
                    Handle = _handle,
                    More = false,
                    Aborted = !counts,
                },
                []
            );
            _sent++;
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task SendMessageAsync(byte[] whole)
    {
        uint number = NextNumber++;
        for (int at = 0; at < whole.Length; at += FrameSize)
        {
            byte[] part = whole[at..Math.Min(at + FrameSize, whole.Length)];
            Transfer transfer = new() { Handle = _handle, More = at + part.Length < whole.Length };
            if (at == 0)
            {
                transfer.DeliveryId = number;
                transfer.DeliveryTag = new ArraySegment<byte>(BitConverter.GetBytes(number));
                transfer.Settled = true;
            }
            _frames++;
            await SendAsync(transfer, part);
        }
        // Only now: a test that waits for this goes on then.
        _sent++;
    }

    /// <summary>
    /// Ends when the client has read all that was sent before. The library reads one frame after the other, and answers this one. Its answer says how many parts of
    /// messages it has read.
    /// </summary>
    public async Task HasReadAllAsync()
    {
        TaskCompletionSource echo = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await _one.WaitAsync();
        (uint before, _framesBeforeTheEcho, _echo) = (_frames, _frames, echo);
        _one.Release();
        await SendAsync(
            new Flow
            {
                NextIncomingId = 0,
                IncomingWindow = 1_000,
                NextOutgoingId = before,
                OutgoingWindow = 1_000,
                Echo = true,
            }
        );
        await echo.Task;
    }

    /// <summary>Ends the link with a condition, or without one.</summary>
    public Task DetachAsync(string? condition)
    {
        _isOpen = false;
        return SendAsync(
            new Detach
            {
                Handle = _handle,
                Closed = true,
                Error = ErrorOf(condition),
            }
        );
    }

    /// <summary>Ends the session with a condition, or without one.</summary>
    public Task EndAsync(string? condition) => SendAsync(new End { Error = ErrorOf(condition) });

    private static Error? ErrorOf(string? condition) =>
        condition is null ? null : new Error { Condition = condition, Description = "a text" };

    private Task SendAsync(Performative command, byte[]? payload = null) =>
        (_hub ?? throw new InvalidOperationException("Nobody has come yet.")).SendAsync(
            _channel ?? 0,
            command,
            payload
        );

    public void Dispose() => _one.Dispose();
}
