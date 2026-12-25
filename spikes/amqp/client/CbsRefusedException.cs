namespace Spruit.Spikes.Amqp;

// A CBS request the service answered with a refusal: its status code and condition, if any.
internal sealed class CbsRefusedException(int? statusCode, string? condition)
    : Exception("put-token refused: " + statusCode)
{
    public int? StatusCode { get; } = statusCode;

    public string? Condition { get; } = condition;
}
