using Amqp;
using Amqp.Framing;

namespace Spruit.Spikes.Amqp;

// The CBS put-token exchange, written by hand for AMQP Lite, which has none: a sender link to
// $cbs, a receiver link from $cbs to a reply address, and a request whose reply carries the
// request's message id as its correlation id. The reply's status code decides: 200 or 202 is
// acceptance; anything else is a refusal.
internal sealed class LiteCbs
{
    private readonly SenderLink _sender;
    private readonly ReceiverLink _receiver;
    private readonly string _replyTo = "cbs-reply-" + Guid.NewGuid().ToString("N");
    private readonly TimeSpan _timeout;

    public LiteCbs(Session session, TimeSpan timeout)
    {
        _timeout = timeout;
        _sender = new SenderLink(session, "cbs-sender", "$cbs");
        var attach = new Attach
        {
            Source = new Source { Address = "$cbs" },
            Target = new Target { Address = _replyTo },
        };
        _receiver = new ReceiverLink(session, "cbs-receiver", attach, null);
        _receiver.SetCredit(10, CreditMode.Auto);
    }

    public async Task PutTokenAsync(SpikeToken token, string audience)
    {
        string id = Guid.NewGuid().ToString("N");
        var request = new Message(token.Value)
        {
            Properties = new Properties { MessageId = id, ReplyTo = _replyTo },
            ApplicationProperties = new ApplicationProperties(),
        };
        request.ApplicationProperties["operation"] = "put-token";
        request.ApplicationProperties["type"] = token.Type;
        request.ApplicationProperties["name"] = audience;
        request.ApplicationProperties["expiration"] = token.ExpiresAt.UtcDateTime;
        await _sender.SendAsync(request, _timeout).ConfigureAwait(false);
        while (true)
        {
            Message reply = await _receiver.ReceiveAsync(_timeout).ConfigureAwait(false)
                ?? throw new TimeoutException("no reply to put-token");
            _receiver.Accept(reply);
            if (!Equals(reply.Properties?.CorrelationId, id))
            {
                continue; // a late reply to an earlier request
            }

            object? code = reply.ApplicationProperties?["status-code"];
            if (code is int status && status is 200 or 202)
            {
                return;
            }

            throw new CbsRefusedException(code as int?, null);
        }
    }
}
