using Spruit.EventHubs;

namespace Spruit.Samples;

internal static class TellErrorsApart
{
    internal static void Run(string path)
    {
        #region tell-errors-apart
        // Before you use this in production: https://pcshrosbree.github.io/spruit/samples/tell-errors-apart.html
        try
        {
            Console.WriteLine($"{CaptureFile.ReadEventsFromFile(path).Count()} events");
        }
        catch (CaptureFormatException error)
        {
            switch (error.Error)
            {
                case CaptureError.LimitExceeded:
                    Console.WriteLine($"over a limit: {error.Limit}, {error.LimitValue}");
                    Console.WriteLine("The file can be sound. Spruit does not read it.");
                    break;
                case CaptureError.BadMagic or CaptureError.UnexpectedSchema or CaptureError.UnsupportedCodec:
                    Console.WriteLine($"not a kind of file that Spruit reads: {error.Error}");
                    Console.WriteLine("Look at where the file comes from. It can be sound.");
                    break;
                case CaptureError.SequenceNumberNotRising
                or CaptureError.EnqueuedTimeUnusable
                or CaptureError.OffsetUnusable:
                    Console.WriteLine($"an event that Spruit cannot use: {error.Error}");
                    Console.WriteLine("Look at where the file comes from. The events before this one are good.");
                    break;
                // Every other kind means damage today. A later version of Spruit can add kinds that don't.
                default:
                    Console.WriteLine($"damaged: {error.Error}");
                    Console.WriteLine("Get another copy. The same bytes fail again.");
                    break;
            }

            Environment.ExitCode = 1;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"the disk or the path: {error.GetType().Name}");
            Console.WriteLine("Look at the path and the rights. Another try can succeed.");
            Environment.ExitCode = 1;
        }
        #endregion
    }
}
