using Azure.Core;
using Azure.Core.Pipeline;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Storage;

/// <summary>One try of a request: what <see cref="TryPolicy"/> and <see cref="ConnectionStream"/> have to know, and what they have seen.</summary>
/// <param name="silence">Is told when bytes of the answer come.</param>
internal sealed class StorageTry(ISilence silence)
{
    private const string Key = "Spruit.EventHubs.StorageTry";
    private const int SignIn = 401;

    /// <summary>For the connection, which hears nothing of the library's messages.</summary>
    private static readonly AsyncLocal<StorageTry?> s_onItsWay = new();

    private ConnectionStream? _connection;
    private int _requests;

    /// <summary>Why the answer was refused. Null if it was not.</summary>
    public AnswerFault? Fault { get; set; }

    /// <summary>The status of the last answer. Null as long as none has come.</summary>
    public int? LastStatus { get; set; }

    /// <summary>
    /// Whether a request may go out now. A try has one, and a second one only if storage has answered the first with a demand to sign in
    /// (decision 0072, point 5).
    /// </summary>
    public bool MaySend => _requests == 0 || (_requests == 1 && LastStatus == SignIn);

    /// <summary>The try whose request is being sent here. Null if there is none.</summary>
    public static StorageTry? OnItsWay => s_onItsWay.Value;

    /// <summary>The try to which a message of the library belongs.</summary>
    /// <returns>Null if the library has made the message outside of a try.</returns>
    public static StorageTry? Of(HttpMessage message) =>
        message.TryGetProperty(Key, out object? value) ? value as StorageTry : null;

    /// <summary>All messages that the library makes until the end of this scope belong to this try.</summary>
    public IDisposable Begin() =>
        HttpPipeline.CreateHttpMessagePropertiesScope(
            new Dictionary<string, object?>(StringComparer.Ordinal) { [Key] = this }
        );

    /// <summary>A request goes out now, once. It is on its way until the caller's method returns.</summary>
    public void GoesOut()
    {
        _requests++;
        _connection = null;
        s_onItsWay.Value = this;
        silence.BeginAnew();
    }

    /// <summary>Whether the request may be written to this connection. It may not if it has begun to go out over another one.</summary>
    public bool MayUse(ConnectionStream connection)
    {
        _connection ??= connection;
        return ReferenceEquals(_connection, connection);
    }

    /// <summary>Bytes of the answer have come.</summary>
    public void Hears() => silence.BeginAnew();
}
