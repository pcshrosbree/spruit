namespace Spruit.EventHubs;

/// <summary>
/// An asynchronous loop over a file was refused, because too many earlier ones have left a step behind that the system has not
/// given back.
/// </summary>
/// <remarks>
/// It says nothing about this file, which has not been opened. The usual cause is a drive that does not answer. The program can try
/// again later. Who wants no difference between this and other failures to read a file catches <see cref="IOException"/>.
/// </remarks>
public sealed class TooManyPendingReadsException : IOException
{
    internal TooManyPendingReadsException(string message)
        : base(message) { }
}
