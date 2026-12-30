namespace Spruit.Envelopes.Counting;

/// <summary>A run that has ended (COUNT-8). What isn't known of it are the numbers after the confirmed one, up to the last one.</summary>
/// <param name="run">The run's name, as it stands in an event.</param>
/// <param name="confirmed">The number up to which the hub has confirmed it.</param>
/// <param name="last">The last number that was used.</param>
internal readonly struct EndedRun(string run, long confirmed, long last)
{
    /// <summary>The run's name, as it stands in an event.</summary>
    internal string Run => run;

    /// <summary>The number up to which the hub has confirmed it.</summary>
    internal long Confirmed => confirmed;

    /// <summary>The last number that was used.</summary>
    internal long Last => last;
}
