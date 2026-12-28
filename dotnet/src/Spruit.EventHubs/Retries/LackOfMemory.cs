namespace Spruit.EventHubs.Retries;

/// <summary>Tells a lack of memory from every other failure: it is nobody's answer, and no other try helps.</summary>
internal static class LackOfMemory
{
    /// <summary>Whether this exception, or one inside it, says that there was not enough memory.</summary>
    public static bool IsIn(Exception exception)
    {
        for (Exception? one = exception; one is not null; one = one.InnerException)
        {
            if (one is OutOfMemoryException)
            {
                return true;
            }
            if (one is AggregateException several)
            {
                // The first of them is also the inner one. So the way ends here.
                foreach (Exception each in several.InnerExceptions)
                {
                    if (IsIn(each))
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
