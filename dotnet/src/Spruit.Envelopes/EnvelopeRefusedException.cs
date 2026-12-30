using System.Globalization;
using System.Text;

namespace Spruit.Envelopes;

/// <summary>An event can't get a number, for example since a text in it couldn't be stored. The batch goes on without it.</summary>
/// <remarks>It never holds a value of the event, since a key can name a person. It holds the name of what is wrong.</remarks>
public sealed class EnvelopeRefusedException : ArgumentException
{
    /// <summary>So many characters of a name are shown. All of them are ASCII, so it is as many bytes.</summary>
    private const int MostOfTheName = 1024;

    internal EnvelopeRefusedException(RefusalReason reason, string name)
        : base($"The event can't get a number. \"{Shown(name)}\" {Why(reason)}")
    {
        Reason = reason;
        Name = name;
    }

    /// <summary>Why. If several reasons apply, it is the one that stands first in <see cref="RefusalReason"/>.</summary>
    public RefusalReason Reason { get; }

    /// <summary>
    /// What it is about: <c>type</c>, <c>source</c>, <c>id</c>, <c>partitionkey</c>, <c>contentType</c>, or the name of an attribute or a property, as you
    /// gave it. If you didn't choose that name yourself, escape it before you print it. <see cref="Exception.Message"/> does so, and shows 1,024 characters
    /// of it at most.
    /// </summary>
    public string Name { get; }

    private static string Why(RefusalReason reason) =>
        reason switch
        {
            RefusalReason.Empty => "is empty or missing.",
            RefusalReason.ForbiddenCharacter => "has a character that isn't allowed in it.",
            RefusalReason.AboveTheBasicPlane =>
                "has a character above U+FFFF, such as an emoji. Event Hubs Capture can't store it.",
            RefusalReason.ReadsAsAnError => "ends as the trace of a value that Event Hubs Capture couldn't store.",
            RefusalReason.WrongFormat => "doesn't have the form that CloudEvents asks for.",
            RefusalReason.OtherMode => "says that the event is in the structured mode of CloudEvents.",
            _ => "is a name that a program can't use here.",
        };

    /// <summary>The name as it can stand in a line of a log: what isn't printable ASCII, a quotation mark and a backslash are written as an escape.</summary>
    private static string Shown(string name)
    {
        StringBuilder shown = new();
        foreach (char one in name)
        {
            string text = one is >= ' ' and <= '~' and not ('"' or '\\')
                ? one.ToString()
                : string.Create(CultureInfo.InvariantCulture, $"\\u{(int)one:x4}");
            if (shown.Length + text.Length > MostOfTheName)
            {
                return shown.Append("...").ToString();
            }
            _ = shown.Append(text);
        }
        return shown.ToString();
    }
}
