using Azure.Core;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Encoding;
using Microsoft.Azure.Amqp.Framing;
using Spruit.EventHubs.Connecting;
using ValueSection = Microsoft.Azure.Amqp.Framing.AmqpValue;

namespace Spruit.EventHubs.Live;

/// <summary>
/// Hands tokens over to the hub on one connection, and hears whether it takes them. It gets no token itself, and knows nothing of another try.
/// </summary>
/// <remarks>
/// The library has a class for this too. It makes an exception of the hub's answer, and a link that breaks can bring the same one. Here the
/// two have to stay apart: a token that is refused can end a read, and a broken link does not.
/// </remarks>
internal sealed class HubTokenLink
{
    /// <summary>The longest answer that Spruit takes, in bytes. A real one has a number and one line of text.</summary>
    public const ulong LongestAnswer = 64 * 1024;

    private readonly HubConnection _connection;
    private readonly string _hostName;
    private readonly Lock _gate = new();
    private Links? _links;

    /// <summary>For one connection. There is nothing to close: the links end with the connection.</summary>
    /// <param name="connection">The connection. It stays the caller's.</param>
    /// <param name="hostName">The namespace's own host name.</param>
    public HubTokenLink(HubConnection connection, string hostName)
    {
        _connection = connection;
        _hostName = hostName;
        // The library can take its time until it notices the end of the connection. This is done once, and not for each pair of links: a
        // connection can outlive many of them, and would keep them all.
        connection.Ended.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(End);
    }

    /// <summary>
    /// Hands a token over. From then on, the hub lets this connection read the event hub for as long as the token is good. Several can be
    /// handed over at the same time.
    /// </summary>
    /// <param name="token">The token. Nothing of it is in what comes back.</param>
    /// <param name="hub">The event hub that it is for.</param>
    /// <param name="stop">Fires when the caller gives up. The hub can have taken the token all the same.</param>
    /// <returns>Null if the hub has taken it, and otherwise why not. The task does not fail, but for a lack of memory.</returns>
    public async Task<HubEnding?> HandOverAsync(AccessToken token, string hub, CancellationToken stop)
    {
        Links? links = null;
        try
        {
            links = Current();
        }
#pragma warning disable CA1031 // The library gives no session on a connection that is over, and does not say what it throws then.
        catch (Exception failure) when (failure is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            // There are no links then.
        }
        if (links is not null)
        {
            return await links.AskAsync(token, $"amqp://{_hostName}/{hub}", stop).ConfigureAwait(false);
        }
        return _connection.HowItEnded is { } end
            ? Ending(_connection, end.Kind, end.Condition)
            : Ending(_connection, HubEndingKind.Other);
    }

    /// <summary>The connection is over. No links are made from then on.</summary>
    private void End()
    {
        lock (_gate)
        {
            _links?.End();
        }
    }

    private static HubEnding Ending(
        HubConnection connection,
        HubEndingKind kind,
        HubCondition condition = HubCondition.None
    ) => new(kind, HubStep.SignIn, condition, connection.Number);

    /// <summary>The links that are open or opening. If the last ones are over, there are new ones. Null if the connection is over.</summary>
    private Links? Current()
    {
        lock (_gate)
        {
            if (_connection.HowItEnded is not null)
            {
                return null;
            }
            if (_links is not { IsOver: false })
            {
                // Somebody can still wait on them, and the hub can take its time to confirm the end.
                _links?.End();
                _links = new Links(_connection);
            }
            return _links;
        }
    }

    /// <summary>A session with one link to the hub and one back. Whoever needs them first opens them, and others wait for that too.</summary>
    /// <remarks>
    /// Each request has one outcome, and the first stands: the answer, the caller's giving up, or the end of the links. An answer is taken on
    /// the thread that reads the connection, before the next frame is looked at. So what the hub says after it can't take its place.
    /// </remarks>
    private sealed class Links
    {
        private const string Address = "$cbs";

        /// <summary>So many answers may be on their way at the same time. Each belongs to a request that somebody has sent.</summary>
        private const uint Answers = 50;

        /// <summary>
        /// With so many tokens without an answer after their callers have gone, the links end. The library can still hold them, so there has to be
        /// a bound.
        /// Those that somebody waits for are not counted: whoever hands them over limits them.
        /// </summary>
        private const int MostUnanswered = 10;

        private readonly HubConnection _connection;
        private readonly string _name = "token-" + Guid.NewGuid().ToString("N");
        private readonly AmqpSession _session;
        private readonly SendingAmqpLink _there;
        private readonly ReceivingAmqpLink _back;
        private readonly Task _opened;
        private readonly Lock _gate = new();

        /// <summary>The requests that somebody waits for, by their names.</summary>
        private readonly Dictionary<MessageId, TaskCompletionSource<HubEnding?>> _asked = [];

        /// <summary>The requests that were sent, and whose callers have gone without an answer.</summary>
        private readonly HashSet<MessageId> _unanswered = [];
        private int _requests;

        /// <summary>Why they are over. Null while they are not.</summary>
        private HubEnding? _end;

        public Links(HubConnection connection)
        {
            _connection = connection;
            _session = connection.NewSession();
            _there = new SendingAmqpLink(
                _session,
                new AmqpLinkSettings
                {
                    LinkName = _name + "-there",
                    Role = false,
                    SettleType = SettleMode.SettleOnSend,
                    Source = new Source { Address = _name },
                    Target = new Target { Address = Address },
                }
            );
            _back = new ReceivingAmqpLink(
                _session,
                new AmqpLinkSettings
                {
                    LinkName = _name + "-back",
                    Role = true,
                    SettleType = SettleMode.SettleOnSend,
                    Source = new Source { Address = Address },
                    Target = new Target { Address = _name },
                    TotalLinkCredit = Answers,
                    AutoSendFlow = true,
                    MaxMessageSize = LongestAnswer,
                }
            );
            _back.RegisterMessageListener(Hear);
            // If the session ends, the library ends both links.
            _there.Closed += (_, _) => End();
            _back.Closed += (_, _) => End();
            _opened = OpenAsync();
            LeftBehind.Observe(_opened);
        }

        /// <summary>
        /// No token can be handed over on them any more. The library knows that a part is closing a moment before it says that it is closed.
        /// </summary>
        public bool IsOver
        {
            get
            {
                lock (_gate)
                {
                    return _end is not null || IsClosing;
                }
            }
        }

        private bool IsClosing => _there.IsClosing() || _back.IsClosing();

        /// <summary>It is nobody's own opening, so nobody's giving up ends it. The end of the connection does.</summary>
        private async Task OpenAsync()
        {
            try
            {
                await _session.OpenAsync(CancellationToken.None).ConfigureAwait(false);
                await Task.WhenAll(_there.OpenAsync(CancellationToken.None), _back.OpenAsync(CancellationToken.None))
                    .ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The library does not say what it throws if the hub refuses. What the hub has said is looked up.
            catch (Exception failure) when (failure is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                End();
            }
        }

        /// <summary>Sends one token, and waits for what comes of it.</summary>
        public async Task<HubEnding?> AskAsync(AccessToken token, string audience, CancellationToken stop)
        {
            TaskCompletionSource<HubEnding?> asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationTokenRegistration givingUp = stop.UnsafeRegister(
                _ => asked.TrySetResult(Ending(_connection, HubEndingKind.GivenUp)),
                state: null
            );
            await using (givingUp.ConfigureAwait(false))
            {
                MessageId name = Enter(asked);
                bool isSent = false;
                try
                {
#pragma warning disable VSTHRD003 // The library's reading ends it, and needs no thread of whoever waits.
                    if (await Task.WhenAny(_opened, asked.Task).ConfigureAwait(false) == _opened)
                    {
                        await _opened.ConfigureAwait(false);
                    }
#pragma warning restore VSTHRD003
                    // Whoever has given up meanwhile hands nothing over any more. Something else that waits for the same token can hold up the
                    // call from it, so it is looked at too.
                    if (!asked.Task.IsCompleted && !stop.IsCancellationRequested)
                    {
                        isSent = true;
#pragma warning disable CA2000 // If the hub grants nothing for a while, the library still holds it after its caller has gone.
                        Send(Request(token, audience, name));
#pragma warning restore CA2000
                    }
                    return await asked.Task.ConfigureAwait(false);
                }
                finally
                {
                    if (IsTooMuch(name, isSent))
                    {
                        End();
                    }
                }
            }
        }

        /// <summary>From now on, the end of the links is the request's end too, if nothing else has come before.</summary>
        /// <returns>The request's name.</returns>
        private MessageId Enter(TaskCompletionSource<HubEnding?> asked)
        {
            lock (_gate)
            {
                MessageId name = $"{_name}-{++_requests}";
                _asked.Add(name, asked);
                if (_end is not null)
                {
                    asked.TrySetResult(_end);
                }
                return name;
            }
        }

        /// <summary>The caller goes.</summary>
        /// <returns>Whether the hub has left too much without an answer by now.</returns>
        private bool IsTooMuch(MessageId name, bool isSent)
        {
            lock (_gate)
            {
                // An answer has taken it off the list already.
                if (_asked.Remove(name) && isSent)
                {
                    _unanswered.Add(name);
                }
                return _unanswered.Count >= MostUnanswered;
            }
        }

        private AmqpMessage Request(AccessToken token, string audience, MessageId name)
        {
            AmqpMessage request = AmqpMessage.Create(new ValueSection { Value = token.Token });
            request.Properties.MessageId = name;
            request.Properties.ReplyTo = _name;
            PropertiesMap about = request.ApplicationProperties.Map;
            about["operation"] = "put-token";
            about["type"] = "jwt";
            about["name"] = audience;
            about["expiration"] = token.ExpiresOn.UtcDateTime;
            return request;
        }

        private void Send(AmqpMessage request)
        {
            try
            {
                // It is settled when it goes out, so nobody asks for it by a tag.
                _there.SendMessageNoWait(request, AmqpConstants.EmptyBinary, default);
            }
#pragma warning disable CA1031 // The link can have ended just now. Why, is looked up.
            catch (Exception failure) when (failure is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                End();
            }
        }

        /// <summary>An answer has come. The library calls this from its reading. One that nobody waits for any more is dropped.</summary>
        private void Hear(AmqpMessage answer)
        {
#pragma warning disable IDISP007 // The library leaves it to whoever listens.
            using (answer)
#pragma warning restore IDISP007
            {
                _back.DisposeDelivery(answer, settled: true, new Accepted());
                if (answer.Properties?.CorrelationId is not { } name)
                {
                    return;
                }
                lock (_gate)
                {
                    if (_asked.Remove(name, out TaskCompletionSource<HubEnding?>? asked))
                    {
                        asked.TrySetResult(Meaning(answer));
                    }
                    else
                    {
                        _unanswered.Remove(name);
                    }
                }
            }
        }

        /// <summary>What the hub's number means. Its text is not looked at.</summary>
        private HubEnding? Meaning(AmqpMessage answer)
        {
            if (answer.ApplicationProperties?.Map is not { } said || !said.TryGetValue("status-code", out int status))
            {
                return Ending(_connection, HubEndingKind.BadAnswer);
            }
            return status switch
            {
                200 or 202 => null,
                401 => Ending(_connection, HubEndingKind.TokenRefused),
                404 => Ending(_connection, HubEndingKind.NotFound),
                _ => Ending(_connection, HubEndingKind.Other),
            };
        }

        /// <summary>One part of them is over, or the connection, so all are. The first call says why.</summary>
        public void End()
        {
            HubEnding why = WhyOver();
            lock (_gate)
            {
                if (_end is not null)
                {
                    return;
                }
                _end = why;
                foreach (TaskCompletionSource<HubEnding?> asked in _asked.Values)
                {
                    asked.TrySetResult(why);
                }
            }
            if (!_session.IsClosing())
            {
                // The hub hears that the rest is not needed any more. Nobody waits for its answer.
                _session.SafeClose();
            }
        }

        private HubEnding WhyOver()
        {
            if (_connection.HowItEnded is { } end)
            {
                return Ending(_connection, end.Kind, end.Condition);
            }
            Error? back = ErrorOf(_back);
            if (back is not null && back.Condition.Equals(AmqpErrorCode.MessageSizeExceeded))
            {
                // An answer was too long. Only Spruit can say so, since the limit is its own.
                return Ending(_connection, HubEndingKind.BadAnswer);
            }
            HubCondition said = HubConditions.Of(back ?? ErrorOf(_there) ?? ErrorOf(_session));
            // Without a word of the hub and without an end, the library itself has failed, or the hub has left too much without an answer.
            return said is HubCondition.None && !IsClosing
                ? Ending(_connection, HubEndingKind.Other)
                : Ending(_connection, HubConnection.KindOf(said), said);
        }

        private static Error? ErrorOf(AmqpObject part) => (part.TerminalException as AmqpException)?.Error;
    }
}
