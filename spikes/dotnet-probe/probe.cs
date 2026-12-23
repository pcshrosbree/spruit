#:package Azure.Messaging.EventHubs@5.12.2
#:package Azure.Identity@1.21.0
#:property TargetFramework=net11.0
#:property Nullable=enable
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true
#:property TreatWarningsAsErrors=true
#:property IsPackable=false
#:property IsPublishable=false

// Spike probe in .NET, as the service principal (certificate credential) or as the Azure CLI's
// active account; no keys.
//   dotnet run --file spikes/dotnet-probe/probe.cs -- send HUB PARTITION RUN
//       send the probe matrix with exact AMQP types and every section (SENDS events)
//   dotnet run --file spikes/dotnet-probe/probe.cs -- receive HUB PARTITION FROM TO
//       print every event FROM..TO (sequence numbers, inclusive); read-only. The last line is a
//       summary; the exit code is 1 if the read failed or no event numbered TO or later arrived.
//       Exit 0 does not prove the range was read: check firstPrinted against FROM and the count
// Settings come from the environment: SPRUIT_FQNS, and either all of SPRUIT_TENANT, SPRUIT_CLIENT and
// SPRUIT_CERT (PEM holding the certificate and its private key) or none of them (the Azure CLI's
// sign-in); some but not all of the three exits with code 2. Output goes to stdout as one JSON
// object per line.

#pragma warning disable CA2007 // A console program has no SynchronizationContext, so ConfigureAwait(false) changes nothing here.

using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Azure.Core;
using Azure.Core.Amqp;
using Azure.Identity;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Consumer;
using Azure.Messaging.EventHubs.Producer;

var fq = Environment.GetEnvironmentVariable("SPRUIT_FQNS")!;
var tenant = Environment.GetEnvironmentVariable("SPRUIT_TENANT");
var client = Environment.GetEnvironmentVariable("SPRUIT_CLIENT");
var pem = Environment.GetEnvironmentVariable("SPRUIT_CERT");
TokenCredential cred;
if (!string.IsNullOrEmpty(tenant) && !string.IsNullOrEmpty(client) && !string.IsNullOrEmpty(pem))
{
    cred = new ClientCertificateCredential(tenant, client, X509Certificate2.CreateFromPemFile(pem, pem));
}
else if (string.IsNullOrEmpty(tenant) && string.IsNullOrEmpty(client) && string.IsNullOrEmpty(pem))
{
    cred = new AzureCliCredential();
}
else
{
    Console.Error.WriteLine(
        "set all of SPRUIT_TENANT, SPRUIT_CLIENT and SPRUIT_CERT, or none to sign in with the Azure CLI"
    );
    Environment.ExitCode = 2;
    return;
}
var mode = args[0];
var hub = args[1];
var partition = args[2];

if (mode == "send")
{
    var run = args[3];
    await using var producer = new EventHubProducerClient(fq, hub, cred);
    var now = DateTimeOffset.UtcNow;
    var cases = new (string Name, object? Value)[]
    {
        ("net-sbyte", (sbyte)-5),
        ("net-byte", (byte)250),
        ("net-short", (short)-30000),
        ("net-ushort", (ushort)65000),
        ("net-int", -2_000_000_000),
        ("net-uint", 4_000_000_000u),
        ("net-long", 1L << 40),
        ("net-ulong", (1UL << 63) + 5),
        ("net-float", 1.25f),
        ("net-double", 1.25d),
        ("net-decimal", 12.5m),
        ("net-char", 'Z'),
        ("net-bool", true),
        ("net-guid", new Guid("00000000-0000-0000-0000-00000000002a")),
        ("net-datetime", now.UtcDateTime),
        ("net-datetimeoffset", now),
        ("net-timespan", TimeSpan.FromSeconds(90)),
        ("net-string", "s"),
        ("net-bytes", new byte[] { 1, 2 }),
        ("net-uri", new Uri("https://example.com/x")),
        ("net-null", null),
    };
    var sent = new List<string>();
    var failed = new List<string>();
    foreach (var (name, value) in cases)
    {
        var data = new EventData(System.Text.Encoding.UTF8.GetBytes($"{{\"probe\":\"{name}\"}}"));
        data.Properties["spruit-probe"] = name;
        data.Properties["spruit-run"] = run;
        data.Properties["p-value"] = value!;
        try
        {
            await producer.SendAsync(new[] { data }, new SendEventOptions { PartitionId = partition });
            sent.Add(name);
        }
        catch (Exception e)
        {
            failed.Add($"{name}: {e.GetType().Name}: {e.Message[..Math.Min(150, e.Message.Length)]}");
        }
    }
    // Every other section, with exact AMQP types, on one message.
    var msg = new AmqpAnnotatedMessage(
        AmqpMessageBody.FromData(
            new[] { new ReadOnlyMemory<byte>(System.Text.Encoding.UTF8.GetBytes("{\"probe\":\"net-sections\"}")) }
        )
    );
    msg.ApplicationProperties["spruit-probe"] = "net-sections";
    msg.ApplicationProperties["spruit-run"] = run;
    msg.Header.Durable = true;
    msg.Header.Priority = 7;
    msg.Header.TimeToLive = TimeSpan.FromHours(1);
    msg.Footer["x-opt-spruit-footer"] = "foot-net";
    msg.DeliveryAnnotations["x-opt-spruit-delivery"] = "deliv-net";
    msg.MessageAnnotations["x-opt-spruit-int"] = 42;
    msg.MessageAnnotations["x-opt-spruit-bool"] = true;
    msg.MessageAnnotations["x-opt-spruit-time"] = now.UtcDateTime;
    msg.Properties.MessageId = new AmqpMessageId("msg-net");
    msg.Properties.CorrelationId = new AmqpMessageId("corr-net");
    msg.Properties.ContentType = "application/json";
    msg.Properties.Subject = "subj-net";
    msg.Properties.To = new AmqpAddress("to-net");
    msg.Properties.ReplyTo = new AmqpAddress("reply-net");
    msg.Properties.UserId = new byte[] { 0x75, 0x73, 0x65, 0x72 };
    msg.Properties.CreationTime = now;
    msg.Properties.AbsoluteExpiryTime = now.AddDays(1);
    msg.Properties.GroupId = "group-net";
    msg.Properties.GroupSequence = 3;
    msg.Properties.ReplyToGroupId = "rgroup-net";
    msg.Properties.ContentEncoding = "gzip";
    try
    {
        await producer.SendAsync(new[] { new EventData(msg) }, new SendEventOptions { PartitionId = partition });
        sent.Add("net-sections");
    }
    catch (Exception e)
    {
        failed.Add($"net-sections: {e.GetType().Name}: {e.Message}");
    }
    Console.WriteLine(
        JsonSerializer.Serialize(
            new
            {
                now,
                sent,
                failed,
            }
        )
    );
    return;
}

if (mode == "receive")
{
    long from = long.Parse(args[3]),
        to = long.Parse(args[4]);
    await using var consumer = new EventHubConsumerClient(
        EventHubConsumerClient.DefaultConsumerGroupName,
        fq,
        hub,
        cred
    );
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    // Read one event at a time (no prefetch, a one-event cache), so the events before one the SDK
    // cannot convert are printed before the read throws: a map-valued application property throws
    // SerializationException in 5.12.2 (Azure/azure-sdk-for-net#65781).
    var options = new ReadEventOptions
    {
        MaximumWaitTime = TimeSpan.FromSeconds(15),
        PrefetchCount = 0,
        CacheEventCount = 1,
    };
    long last = from - 1;
    long? firstPrinted = null;
    long? lastPrinted = null;
    var printed = 0;
    var failed = false;
    try
    {
        await foreach (
            var pe in consumer.ReadEventsFromPartitionAsync(
                partition,
                EventPosition.FromSequenceNumber(from, isInclusive: true),
                options,
                cts.Token
            )
        )
        {
            if (pe.Data is null)
            {
                Console.WriteLine("{\"wait\":\"no event within 15 s\"}");
                continue;
            }
            var e = pe.Data;
            last = e.SequenceNumber;
            if (e.SequenceNumber > to)
                break;
            var m = e.GetRawAmqpMessage();
            Console.WriteLine(
                JsonSerializer.Serialize(
                    new
                    {
                        seq = e.SequenceNumber,
                        offset = e.OffsetString,
                        enqueued = e.EnqueuedTime.ToString("O"),
                        bodyType = m.Body.BodyType.ToString(),
                        body = Describe(
                            m.Body.BodyType == AmqpMessageBodyType.Value && m.Body.TryGetValue(out var v) ? v
                            : m.Body.BodyType == AmqpMessageBodyType.Sequence && m.Body.TryGetSequence(out var s) ? s
                            : m.Body.BodyType == AmqpMessageBodyType.Data && m.Body.TryGetData(out var d) ? d
                            : null
                        ),
                        applicationProperties = m.ApplicationProperties.ToDictionary(
                            kv => kv.Key,
                            kv => Describe(kv.Value)
                        ),
                        messageAnnotations = m.MessageAnnotations.ToDictionary(kv => kv.Key, kv => Describe(kv.Value)),
                        deliveryAnnotations = m.DeliveryAnnotations.ToDictionary(
                            kv => kv.Key,
                            kv => Describe(kv.Value)
                        ),
                        footer = m.Footer.ToDictionary(kv => kv.Key, kv => Describe(kv.Value)),
                        header = new
                        {
                            m.Header.Durable,
                            m.Header.Priority,
                            ttl = m.Header.TimeToLive?.ToString(),
                            m.Header.FirstAcquirer,
                            m.Header.DeliveryCount,
                        },
                        properties = new
                        {
                            messageId = m.Properties.MessageId?.ToString(),
                            correlationId = m.Properties.CorrelationId?.ToString(),
                            m.Properties.ContentType,
                            m.Properties.ContentEncoding,
                            m.Properties.Subject,
                            to = m.Properties.To?.ToString(),
                            replyTo = m.Properties.ReplyTo?.ToString(),
                            userId = m.Properties.UserId is { } u ? Convert.ToHexString(u.ToArray()) : null,
                            creationTime = m.Properties.CreationTime?.ToString("O"),
                            absoluteExpiryTime = m.Properties.AbsoluteExpiryTime?.ToString("O"),
                            m.Properties.GroupId,
                            m.Properties.GroupSequence,
                            m.Properties.ReplyToGroupId,
                        },
                    }
                )
            );
            firstPrinted ??= e.SequenceNumber;
            lastPrinted = e.SequenceNumber;
            printed++;
            if (e.SequenceNumber >= to)
                break;
        }
    }
    catch (Exception ex)
    {
        failed = true;
        Console.WriteLine(
            JsonSerializer.Serialize(
                new
                {
                    error = ex.GetType().FullName,
                    message = ex.Message,
                    lastRead = last,
                }
            )
        );
    }
    // The last line says which part of FROM..TO was printed. reachedTo means an event numbered TO or
    // later arrived, and that event may lie beyond TO, unprinted; the first event may also lie after
    // FROM (a start the hub no longer keeps). So a failed read, or one that never reached TO, exits 1,
    // but exit 0 alone does not prove the range was read: compare firstPrinted with FROM and the count.
    var reachedTo = last >= to;
    Console.WriteLine(
        JsonSerializer.Serialize(
            new
            {
                summary = new
                {
                    from,
                    to,
                    firstPrinted,
                    lastPrinted,
                    events = printed,
                    reachedTo,
                    failed,
                },
            }
        )
    );
    if (failed || !reachedTo)
        Environment.ExitCode = 1;
    return;
}

static object? Describe(object? v) =>
    v switch
    {
        null => new { type = "null" },
        byte[] b => new { type = "byte[]", value = Convert.ToHexString(b) },
        ReadOnlyMemory<byte> rm => new { type = "ReadOnlyMemory<byte>", value = Convert.ToHexString(rm.Span) },
        System.Collections.IDictionary d => new
        {
            type = v.GetType().FullName,
            value = d.Keys.Cast<object>().Select(k => new[] { Describe(k), Describe(d[k]) }).ToList(),
        },
        System.Collections.IEnumerable en when v is not string => new
        {
            type = v.GetType().FullName,
            value = en.Cast<object?>().Select(Describe).ToList(),
        },
        IFormattable f => new
        {
            type = v.GetType().FullName,
            value = f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        },
        _ => new { type = v.GetType().FullName, value = v.ToString() },
    };
