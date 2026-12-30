namespace Spruit.EventHubs.Connecting;

/// <summary>What becomes of work, and of the stream of a connection, when nobody waits for it any more. For storage and for a hub.</summary>
internal static class LeftBehind
{
    /// <summary>Closes a stream that nobody waits for any more, once it is there.</summary>
    /// <exception cref="OutOfMemoryException">There was not enough memory for that.</exception>
    public static void CloseOnceThere(Task<Stream> coming) =>
        coming.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() => CloseWhatCame(coming));

    /// <summary>The same for work that has ended. Nobody hears an exception from here, and it would end the program.</summary>
    public static void CloseWhatCame(Task<Stream> ended)
    {
        if (!ended.IsCompletedSuccessfully)
        {
            // The program must not hear of a failure that nobody has looked at.
            LookAt(ended);
        }
        else
        {
#pragma warning disable VSTHRD002, Ex0100 // It is there already, so nobody waits, and this throws nothing.
            Close(ended.Result);
#pragma warning restore VSTHRD002, Ex0100
        }
    }

    /// <summary>
    /// If it fails when nobody waits any more, the program must not hear of a failure that nobody has looked at. To ask for that takes memory. If that is lacking, the
    /// caller hears so, and the task goes on.
    /// </summary>
    public static void Observe(Task task) =>
        task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() => LookAt(task));

    /// <summary>
    /// Looks at the failure of a task that has ended, if it has one. This runs where nobody would catch an exception, and that would end the program. So it makes no
    /// object, as <see cref="Task.Exception"/> does.
    /// </summary>
    /// <param name="ended">The task, as one without a result: .NET refuses this for the other kind.</param>
    public static void LookAt(Task ended) =>
#pragma warning disable VSTHRD002, Ex0100 // It has ended, so nobody waits, and with this option it throws nothing.
        ended.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002, Ex0100

    /// <summary>
    /// Closes the stream of a connection that is over. If that fails, there is nothing that anybody could do, and it must not hide why the
    /// connection ended.
    /// </summary>
    /// <remarks>
    /// A lack of memory does not come out either: this can run on the thread of a timer or of a task that has ended, where an exception would end the whole program.
    /// </remarks>
    public static void Close(Stream stream)
    {
        try
        {
#pragma warning disable IDISP007 // The connection's stream ends with it, whichever side ends it.
            stream.Dispose();
#pragma warning restore IDISP007
        }
#pragma warning disable CA1031 // The end of a connection. See above.
        catch (Exception)
#pragma warning restore CA1031
        {
            // It is not used any more in any case.
        }
    }
}
