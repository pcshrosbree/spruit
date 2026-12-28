using System.Threading.Channels;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Encoding;
using Microsoft.Azure.Amqp.Framing;
using Shouldly;

#pragma warning disable VSTHRD003 // No thread that waits here has to do the work: this class does it.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>A token that a client has handed over.</summary>
/// <param name="Token">The token's own text.</param>
/// <param name="Operation">What the client wants.</param>
/// <param name="Type">The kind of token.</param>
/// <param name="Name">What it is for.</param>
/// <param name="ExpiresOn">When it ends.</param>
/// <param name="Request">The request's own name, which the answer repeats.</param>
/// <param name="Links">How often a link of the more frequent kind had been opened by then, this pair included.</param>
internal sealed record HandedOver(
    string? Token,
    string? Operation,
    string? Type,
    string? Name,
    DateTime? ExpiresOn,
    MessageId Request,
    int Links
);

/// <summary>What a hub ends by itself.</summary>
internal enum Ended
{
    /// <summary>The link on which the client waits for answers.</summary>
    LinkBack,

    /// <summary>The link on which the client sends.</summary>
    LinkThere,

    /// <summary>The session with both.</summary>
    Session,
}

/// <summary>The part of a <see cref="FakeHub"/> that takes tokens. It says yes to each, but for what a test sets.</summary>
internal sealed class FakeTokenDesk
{
    private const string Address = "$cbs";

    private readonly Channel<HandedOver> _came = Channel.CreateUnbounded<HandedOver>();
    private FakeHub? _hub;
    private ushort _channel;

    /// <summary>The number of the link on which the client waits for answers, and of the one on which it sends.</summary>
    private uint _back;
    private uint _there;
    private uint _answers;

    /// <summary>The first link on which the client sent.</summary>
    private (ushort Channel, uint Handle)? _firstThere;

    /// <summary>How often it has answered on this link, and how often it may in all.</summary>
    private uint _answered;
    private uint _mayAnswer;
    private int _theres;
    private int _backs;
    private string? _replyTo;

    /// <summary>The links that it has ended itself.</summary>
    private readonly HashSet<uint> _ended = [];
    private bool _hasEndedTheSession;
    private readonly TaskCompletionSource _left = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _linkEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _sessionLeft = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Ends when the client has ended a session by itself.</summary>
    public Task HasLeftTheSession => _sessionLeft.Task;

    /// <summary>Ends when the client has answered the end of a link or of the session.</summary>
    public Task HasLeft => _left.Task;

    /// <summary>What it answers with. Null for no answer.</summary>
    public int? Status { get; set; } = 202;

    /// <summary>The links open only when this has ended.</summary>
    public Task OpensAfter { get; set; } = Task.CompletedTask;

    /// <summary>So many tokens the client may send on a link, until <see cref="AllowMoreAsync"/>.</summary>
    public uint Allowed { get; set; } = 100;

    /// <summary>Whether it confirms the end of a link or of a session.</summary>
    public bool ConfirmsAnEnd { get; set; } = true;

    /// <summary>Ends when the client has ended a link by itself.</summary>
    public Task HasEndedALink => _linkEnded.Task;

    /// <summary>With this condition it refuses the session. Null if it does not.</summary>
    public string? RefusesSessionWith { get; set; }

    /// <summary>With this condition it refuses the links. Null if it does not.</summary>
    public string? RefusesLinksWith { get; set; }

    /// <summary>The next token that has come.</summary>
    public async Task<HandedOver> NextAsync(CancellationToken stop) => await _came.Reader.ReadAsync(stop);

    /// <summary>Whether this frame was for it.</summary>
    public async Task<bool> ServesAsync(FakeHub hub, Frame frame)
    {
        _hub = hub;
        switch (frame.Command)
        {
            case Begin:
                _channel = frame.Channel;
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
                if (RefusesSessionWith is { } condition)
                {
                    await EndAsync(condition);
                }
                return true;
            case Attach attach:
                await OpenAsync(hub, attach);
                return true;
            case Transfer transfer:
                await TakeAsync(frame.Payload, transfer.Settled == true);
                return true;
            case Detach detach:
                // An answer to an end that came from here gets none.
                if (_ended.Remove(detach.Handle ?? 0))
                {
                    _left.TrySetResult();
                }
                else
                {
                    if (ConfirmsAnEnd)
                    {
                        await SendAsync(new Detach { Handle = detach.Handle, Closed = true });
                    }
                    _linkEnded.TrySetResult();
                }
                return true;
            case End:
                if (_hasEndedTheSession)
                {
                    _left.TrySetResult();
                }
                else
                {
                    if (ConfirmsAnEnd)
                    {
                        await hub.SendAsync(frame.Channel, new End());
                    }
                    _sessionLeft.TrySetResult();
                }
                _hasEndedTheSession = false;
                return true;
            case Flow flow:
                if (flow.Handle == _back)
                {
                    _mayAnswer = (flow.DeliveryCount ?? 0) + (flow.LinkCredit ?? 0);
                }
                return true;
            case Disposition:
                return true;
            default:
                return false;
        }
    }

    private async Task OpenAsync(FakeHub hub, Attach attach)
    {
        bool isBack = attach.Role == true;
        await OpensAfter.WaitAsync(hub.IsOver);
        string? address = (
            isBack ? (attach.Source as Source)?.Address : (attach.Target as Target)?.Address
        )?.ToString();
        string? refusal = RefusesLinksWith
            ?? (string.Equals(address, Address, StringComparison.Ordinal) ? null : "amqp:not-found");
        if (isBack)
        {
            _back = attach.Handle ?? 0;
            _backs++;
            (_answered, _mayAnswer) = (0, 0);
            _replyTo = (attach.Target as Target)?.Address?.ToString();
        }
        else
        {
            _there = attach.Handle ?? 0;
            _theres++;
        }
        await SendAsync(
            new Attach
            {
                LinkName = attach.LinkName,
                Handle = attach.Handle,
                Role = !isBack,
                // As the client wants it. Otherwise it would wait for a word on each token beside the answer.
                SndSettleMode = attach.SndSettleMode,
                RcvSettleMode = attach.RcvSettleMode,
                // By the protocol, the end that is asked for is missing if the link is refused.
                Source = isBack && refusal is not null ? null : attach.Source,
                Target = !isBack && refusal is not null ? null : attach.Target,
                InitialDeliveryCount = isBack ? 0u : null,
            }
        );
        if (refusal is not null)
        {
            await DetachAsync(attach.Handle ?? 0, refusal);
        }
        else if (!isBack)
        {
            await SendAsync(
                new Flow
                {
                    NextIncomingId = 0,
                    IncomingWindow = 1_000,
                    NextOutgoingId = 0,
                    OutgoingWindow = 1_000,
                    Handle = _there,
                    DeliveryCount = 0,
                    LinkCredit = Allowed,
                }
            );
            _firstThere ??= (_channel, _there);
        }
    }

    private async Task TakeAsync(ArraySegment<byte> payload, bool isSettled)
    {
#pragma warning disable IDISP001, CA2000 // The message owns the stream.
        BufferListStream bytes = new([payload]);
#pragma warning restore IDISP001, CA2000
        using AmqpMessage message = AmqpMessage.CreateAmqpStreamMessage(bytes);
        PropertiesMap about = message.ApplicationProperties.Map;
        HandedOver came = new(
            message.ValueBody?.Value as string,
            about["operation"] as string,
            about["type"] as string,
            about["name"] as string,
            about["expiration"] as DateTime?,
            message.Properties.MessageId,
            Math.Max(_theres, _backs)
        );
        // A request has to say where the answer goes, and nobody says a word on it beside the answer.
        bool isKnown =
            isSettled && string.Equals(message.Properties.ReplyTo?.ToString(), _replyTo, StringComparison.Ordinal);
        if (Status is { } status)
        {
            await AnswerAsync(came.Request, isKnown ? status : 400);
        }
        await _came.Writer.WriteAsync(came);
    }

    /// <summary>Answers a request.</summary>
    /// <param name="request">The request's own name.</param>
    /// <param name="status">The number, or something else in its place. Null for none.</param>
    /// <param name="length">So long is the whole answer, in bytes. Null for as long as it happens to be.</param>
    /// <param name="then">What it says right behind it, without a pause.</param>
    public async Task AnswerAsync(MessageId request, object? status, int? length = null, Performative? then = null)
    {
        byte[] whole = Answer(request, status, new string('a', 1_000));
        if (length is { } all)
        {
            whole = Answer(request, status, new string('a', 1_000 + all - whole.Length));
            whole.Length.ShouldBe(all);
        }
        await SendAsync(whole, then);
    }

    private static byte[] Answer(MessageId request, object? status, string text)
    {
        using AmqpMessage answer = AmqpMessage.Create(new AmqpValue { Value = null });
        answer.Properties.CorrelationId = request;
        answer.ApplicationProperties.Map["status-description"] = text;
        if (status is not null)
        {
            answer.ApplicationProperties.Map["status-code"] = status;
        }
        return [.. answer.GetPayload().SelectMany(static part => part)];
    }

    private async Task SendAsync(byte[] whole, Performative? then)
    {
        if (_answered++ >= _mayAnswer)
        {
            return; // The client has not allowed it. It waits then.
        }
        List<byte> frames = [];
        uint number = _answers++;
        // As much as fits into one frame, and then the rest.
        const int Most = 60_000;
        for (int at = 0; at < whole.Length; at += Most)
        {
            bool isFirst = at == 0;
            byte[] part = whole[at..Math.Min(at + Most, whole.Length)];
            Transfer transfer = new() { Handle = _back, More = at + part.Length < whole.Length };
            if (isFirst)
            {
                transfer.DeliveryId = number;
                transfer.DeliveryTag = new ArraySegment<byte>(BitConverter.GetBytes(number));
                transfer.Settled = true;
            }
            frames.AddRange(FakeHub.Encode(FrameType.Amqp, transfer, _channel, part));
        }
        if (then is not null)
        {
            // The end of the whole connection goes over the first channel, and the client's session has it here.
            _hasEndedTheSession |= then is End;
            frames.AddRange(FakeHub.Encode(FrameType.Amqp, then, then is Close ? (ushort)0 : _channel));
        }
        await (_hub ?? throw new InvalidOperationException("Nobody has come yet.")).SendAsync([.. frames]);
    }

    /// <summary>Lets the client send 50 more on the first link, on which one token has come.</summary>
    public Task AllowMoreAsync()
    {
        (ushort channel, uint handle) = _firstThere ?? throw new InvalidOperationException("There is no link yet.");
        return (_hub ?? throw new InvalidOperationException("Nobody has come yet.")).SendAsync(
            channel,
            new Flow
            {
                NextIncomingId = 1,
                IncomingWindow = 1_000,
                NextOutgoingId = 1,
                OutgoingWindow = 1_000,
                Handle = handle,
                DeliveryCount = 1,
                LinkCredit = 50,
            }
        );
    }

    /// <summary>Ends the link on which the client waits for answers.</summary>
    public Task DetachAsync(string? condition) => DetachAsync(_back, condition);

    /// <summary>Ends one of them without a reason.</summary>
    public Task EndAsync(Ended what) =>
        what switch
        {
            Ended.LinkBack => DetachAsync(_back, null),
            Ended.LinkThere => DetachAsync(_there, null),
            _ => EndAsync(null),
        };

    /// <summary>The frame that ends one of them, or the whole connection. It is noted as sent.</summary>
    public Performative EndOf(Ended? what)
    {
        if (what is Ended.LinkBack or Ended.LinkThere)
        {
            uint handle = what is Ended.LinkBack ? _back : _there;
            _ended.Add(handle);
            return new Detach { Handle = handle, Closed = true };
        }
        return what is Ended.Session ? new End() : new Close();
    }

    /// <summary>Ends the session.</summary>
    public Task EndAsync(string? condition)
    {
        _hasEndedTheSession = true;
        return SendAsync(new End { Error = condition is null ? null : new Error { Condition = condition } });
    }

    private Task DetachAsync(uint handle, string? condition)
    {
        _ended.Add(handle);
        return SendAsync(
            new Detach
            {
                Handle = handle,
                Closed = true,
                Error = condition is null ? null : new Error { Condition = condition, Description = "a text" },
            }
        );
    }

    private Task SendAsync(Performative command, byte[]? payload = null) =>
        (_hub ?? throw new InvalidOperationException("Nobody has come yet.")).SendAsync(_channel, command, payload);
}
