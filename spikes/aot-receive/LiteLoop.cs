using Amqp;
using Amqp.Framing;
using Amqp.Sasl;
using Amqp.Types;

namespace Spruit.Spikes.AotReceive;

// The receive path on AMQP Lite: TLS and SASL connection, a CBS token exchange written by hand
// (the library has none), a receiver link with manual credit, and message decoding.
internal static class LiteLoop
{
    // What both libraries must read back from the sample message.
    public const string SampleText =
        "wire=101 durable=True id=sample delivery=[d=1] annotations=[x-opt-sequence-number=42] "
        + "properties=[kind=probe] body=3 footer=[f=2]";

    public static async Task RunAsync(Target target, CancellationToken cancellationToken)
    {
        var factory = new ConnectionFactory();
        factory.SASL.Profile = SaslProfile.Anonymous;
        factory.AMQP.HostName = target.Namespace;
        factory.AMQP.ContainerId = Guid.NewGuid().ToString("N");
        var address = new Address(target.Namespace, 5671, null, null, "/", "amqps");
        Connection connection = await factory.CreateAsync(address, cancellationToken).ConfigureAwait(false);
        try
        {
            var cbs = new Session(connection);
            await PutTokenAsync(cbs, target, TimeSpan.FromMinutes(10)).ConfigureAwait(false);
            ReceiverLink link = Attach(new Session(connection), target);
            link.SetCredit(target.Count, CreditMode.Manual);
            await PutTokenAsync(cbs, target, TimeSpan.FromMinutes(20)).ConfigureAwait(false);
            await ReceiveAsync(link, target.Count).ConfigureAwait(false);
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    private static async Task ReceiveAsync(ReceiverLink link, int count)
    {
        for (int received = 0; received < count; received++)
        {
            using Message message = await link.ReceiveAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false)
                ?? throw new TimeoutException("no event within 60 seconds");
            Console.WriteLine("lite: " + Describe(message, wireLength: null));
        }
    }

    public static byte[] EncodeSample()
    {
        using var message = new Message
        {
            Header = new Header { Durable = true },
            DeliveryAnnotations = new DeliveryAnnotations(),
            MessageAnnotations = new MessageAnnotations(),
            Properties = new Properties { MessageId = "sample" },
            ApplicationProperties = new ApplicationProperties(),
            BodySection = new Data { Binary = [1, 2, 3] },
            Footer = new Footer(),
        };
        message.MessageAnnotations[new Symbol("x-opt-sequence-number")] = 42L;
        message.ApplicationProperties["kind"] = "probe";
        message.DeliveryAnnotations[new Symbol("d")] = 1;
        message.Footer[new Symbol("f")] = 2;
        ByteBuffer buffer = message.Encode();
        return buffer.Buffer[buffer.Offset..(buffer.Offset + buffer.Length)];
    }

    public static string DecodeSample(byte[] wire)
    {
        using Message message = Message.Decode(new ByteBuffer(wire, 0, wire.Length, wire.Length));
        return Describe(message, wire.Length);
    }

    private static ReceiverLink Attach(Session session, Target target)
    {
        var attach = new Attach
        {
            Source = new Source
            {
                Address = target.Path,
                FilterSet = new Map
                {
                    { new Symbol(Target.FilterName), new DescribedValue(Target.FilterCode, Target.FromStart) },
                },
            },
            Target = new Amqp.Framing.Target { Address = Guid.NewGuid().ToString("N") },
            SndSettleMode = SenderSettleMode.Settled,
            RcvSettleMode = ReceiverSettleMode.First,
            Properties = new Fields { { new Symbol(Target.EpochName), 1L } },
            DesiredCapabilities = [new Symbol(Target.RuntimeMetric)],
        };
        return new ReceiverLink(session, "aot-" + Guid.NewGuid().ToString("N"), attach, null);
    }

    // The put-token request of the protocol guide's section on claims-based authorization: a pair of
    // links with the $cbs node, the request on one of them, and the hub's answer on the other.
    private static async Task PutTokenAsync(Session session, Target target, TimeSpan lifetime)
    {
        string exchange = Guid.NewGuid().ToString("N");
        string answerNode = "aot-token-" + exchange;
        (string token, DateTime expires) = target.SasToken(lifetime);
        var answers = new ReceiverLink(
            session,
            "aot-token-answers-" + exchange,
            new Attach
            {
                Source = new Source { Address = "$cbs" },
                Target = new Amqp.Framing.Target { Address = answerNode },
            },
            null
        );
        var requests = new SenderLink(session, "aot-token-requests-" + exchange, "$cbs");
        try
        {
            using var request = new Message
            {
                BodySection = new AmqpValue { Value = token },
                Properties = new Properties { MessageId = exchange, ReplyTo = answerNode },
                ApplicationProperties = new ApplicationProperties
                {
                    ["operation"] = "put-token",
                    ["type"] = Target.TokenType,
                    ["name"] = target.Audience,
                    ["expiration"] = expires,
                },
            };
            await requests.SendAsync(request).ConfigureAwait(false);
            using Message answer = await answers.ReceiveAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false)
                ?? throw new TimeoutException("put-token was not answered within 30 seconds");
            answers.Accept(answer);
            // The guide gives an HTTP status code, so any code of the 200s accepts the token.
            if (answer.ApplicationProperties?["status-code"] is not (>= 200 and < 300))
            {
                throw new UnauthorizedAccessException("put-token was refused");
            }
        }
        finally
        {
            await requests.CloseAsync().ConfigureAwait(false);
            await answers.CloseAsync().ConfigureAwait(false);
        }
    }

    // Reads every section, so that the analysis covers the decoding of each.
    private static string Describe(Message message, int? wireLength)
    {
        int body = message.BodySection switch
        {
            Data data => data.Binary.Length,
            DataList list => list.Count,
            AmqpValue value => value.Value is null ? 0 : 1,
            AmqpSequence sequence => sequence.List.Count,
            _ => 0,
        };
        return $"wire={wireLength} durable={message.Header?.Durable} id={message.Properties?.MessageId} "
            + $"delivery=[{Text(message.DeliveryAnnotations?.Map)}] annotations=[{Text(message.MessageAnnotations?.Map)}] "
            + $"properties=[{Text(message.ApplicationProperties?.Map)}] body={body} footer=[{Text(message.Footer?.Map)}]";
    }

    private static string Text(Map? map) =>
        map is null ? "" : string.Join(',', map.Select(pair => $"{pair.Key}={pair.Value}"));
}
