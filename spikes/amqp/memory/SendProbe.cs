using System.Text.Json;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Framing;

namespace Spruit.Spikes.Amqp.Memory;

// Whether the identity may open a sending link to the hub: asked before the runs, whose identity must not.
// It opens the link and sends nothing on it. One line of JSON, with "refused" only for the hub's own
// amqp:unauthorized-access; any other failure says nothing about the identity's rights.
internal static class SendProbe
{
    private const string Unauthorized = "amqp:unauthorized-access";
    private static readonly string[] s_send = ["Send"];

    // A hub may answer the opening first and refuse right after it, so an open link is watched for settle.
    // The exit code: 0 refused, 1 opened, 3 not known.
    public static async Task<int> RunAsync(Target target, TimeSpan settle, TextWriter output)
    {
        (string result, string? condition) = await AskAsync(target, settle);
        using var line = new MemoryStream();
        using (var w = new Utf8JsonWriter(line))
        {
            w.WriteStartObject();
            w.WriteString("kind", "may-send");
            w.WriteString("result", result);
            w.WriteString("condition", Clients.Condition(condition));
            w.WriteEndObject();
        }

        await output.WriteLineAsync(System.Text.Encoding.UTF8.GetString(line.ToArray()));
        return result switch
        {
            "refused" => 0,
            "opened" => 1,
            _ => 3,
        };
    }

    private static async Task<(string Result, string? Condition)> AskAsync(Target target, TimeSpan settle)
    {
        AmqpConnection? connection = null;
        try
        {
            using var timeout = new CancellationTokenSource(Clients.OpenTimeout);
            connection = await AzureConnector.OpenAsync(target.Endpoint, timeout.Token);
            SpikeToken token = await target.TokenAsync(timeout.Token);
            string ns = target.Endpoint.Namespace;
            await AzureCbs.PutAsync(new AmqpCbsLink(connection), ns, target.Audience, s_send, token, timeout.Token);
            AmqpSession session = connection.CreateSession(new AmqpSessionSettings());
            await session.OpenAsync(timeout.Token);
            var link = new SendingAmqpLink(
                new AmqpLinkSettings
                {
                    Role = false,
                    LinkName = "spike-" + Guid.NewGuid().ToString("N"),
                    Source = new Source { Address = Guid.NewGuid().ToString("N") },
                    Target = new Microsoft.Azure.Amqp.Framing.Target { Address = target.Hub },
                    InitialDeliveryCount = 0,
                }
            );
            link.AttachTo(session);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            link.Closed += (_, _) => closed.TrySetResult();
            try
            {
                await link.OpenAsync(timeout.Token);
            }
            catch (AmqpException e)
            {
                return Of(e);
            }

            return await Task.WhenAny(closed.Task, Task.Delay(settle)) == closed.Task
                ? Of(link.TerminalException)
                : ("opened", null);
        }
        catch (Exception e) // containment boundary: the top of a run; whatever failed, the rights aren't known
        {
            return ("unknown: " + Sanitize.Exception(e), null);
        }
        finally
        {
            connection?.Abort();
        }
    }

    private static (string, string?) Of(Exception? e)
    {
        string? condition = (e as AmqpException)?.Error?.Condition.Value;
        return (condition == Unauthorized ? "refused" : "unknown: the link ended", condition);
    }
}
