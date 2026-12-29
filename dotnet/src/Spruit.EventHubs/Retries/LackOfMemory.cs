using System.Collections.ObjectModel;

namespace Spruit.EventHubs.Retries;

/// <summary>What a look for a lack of memory has found in an exception.</summary>
internal enum LackLook
{
    /// <summary>None.</summary>
    None,

    /// <summary>The exception is one, or holds one.</summary>
    Inside,

    /// <summary>Memory was lacking for the look itself. Another look can find that the exception holds none, so whoever looks keeps this.</summary>
    OnlyForTheLook,
}

/// <summary>Tells a lack of memory from every other failure: it is nobody's answer, and no other try helps.</summary>
internal static class LackOfMemory
{
    /// <summary>
    /// A look goes into so many exceptions in all that hold several others. They can stand inside each other, and an exception can come from the program. So without a bound, a look
    /// could need more of the stack than there is, or never end. What stands behind the last of them isn't looked at, and counts as no lack of memory.
    /// </summary>
    public const int MostLists = 100;

    /// <summary>
    /// Whether this exception, or one inside it, says that there was not enough memory. The look itself never fails: .NET makes the list of several exceptions
    /// only when somebody first asks for it, and if memory is lacking for that, it is lacking. So the first yes counts, and nobody asks again.
    /// </summary>
    public static bool IsIn(Exception exception) => LookAt(exception) is not LackLook.None;

    /// <summary>The same, for whoever has to know which of the two it was.</summary>
    public static LackLook LookAt(Exception exception)
    {
        try
        {
            int left = MostLists;
            return IsWithin(exception, ref left) ? LackLook.Inside : LackLook.None;
        }
        catch (OutOfMemoryException)
        {
            return LackLook.OnlyForTheLook;
        }
    }

    /// <param name="exception">Where the look begins.</param>
    /// <param name="left">So many exceptions with a list may still be looked into.</param>
    private static bool IsWithin(Exception exception, ref int left)
    {
        for (Exception? one = exception; one is not null; one = one.InnerException)
        {
            if (one is OutOfMemoryException)
            {
                return true;
            }
            if (one is AggregateException several)
            {
                if (left == 0)
                {
                    return false;
                }
                left--;
                // The first of them is also the inner one. So the way ends here. An enumerator would be an object, and this runs when memory can be lacking.
                ReadOnlyCollection<Exception> all = several.InnerExceptions;
                for (int i = 0; i < all.Count; i++)
                {
                    if (IsWithin(all[i], ref left))
                    {
                        return true;
                    }
                }
                return false;
            }
        }
        return false;
    }
}
