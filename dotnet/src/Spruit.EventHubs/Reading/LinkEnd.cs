namespace Spruit.EventHubs.Reading;

/// <summary>Finds what a link leads to, as the system finds it when it opens the link.</summary>
internal static class LinkEnd
{
    /// <summary>Linux follows as many, and macOS fewer. So whatever goes beyond this cannot be opened either.</summary>
    private const int MostLinks = 40;

    /// <summary>Where Linux has the links to what a program has open.</summary>
    private const string OpenFiles = "/proc/";

    /// <summary>
    /// What Linux puts there behind the old name of a file that has been deleted. The system opens the file, whatever has that name
    /// now.
    /// </summary>
    private const string Deleted = " (deleted)";

    /// <summary>
    /// The path at the end of a link. Null if the path is no link, if there are too many, or if the file has been deleted. Nothing says that there is a
    /// file at that path.
    /// </summary>
    /// <remarks>
    /// On Linux and macOS, .NET's <see cref="File.ResolveLinkTarget"/> puts the texts of the links together, and takes out each
    /// <c>..</c> by the text alone. Behind a folder that is a link itself, this gives another file than the system opens. So each
    /// part of the path is looked at here. Windows gives the end by itself.
    /// <para>
    /// Every link needs this, whatever it leads to: .NET gives the length of the link's own text, and not that of the file.
    /// </para>
    /// <para>
    /// In one case the end is another file than the one that the system opens: the link under <c>/proc/</c> leads to a file that a
    /// program has open, and something has been mounted over the file's folder since. If a pipe or a device is at the old path
    /// then, a good file is refused.
    /// </para>
    /// </remarks>
    /// <exception cref="IOException">The path cannot be looked at.</exception>
    /// <exception cref="UnauthorizedAccessException">The program may not look at the path.</exception>
    public static string? Of(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName;
        }
        if (new FileInfo(path).LinkTarget is null)
        {
            return null;
        }
        Stack<string> parts = new();
        PushParts(parts, path);
        // The parts that have been passed. There is no link in them, so a ".." after them can be taken out by the text.
        string end = "/";
        int links = 0;
        while (parts.TryPop(out string? part))
        {
            string next = Path.GetFullPath(part, end);
            string? target = new FileInfo(next).LinkTarget;
            if (target is null)
            {
                end = next;
                continue;
            }
            bool isDeleted =
                next.StartsWith(OpenFiles, StringComparison.Ordinal)
                && target.EndsWith(Deleted, StringComparison.Ordinal);
            if (++links > MostLinks || isDeleted)
            {
                return null;
            }
            if (Path.IsPathRooted(target))
            {
                end = "/";
            }
            PushParts(parts, target);
        }
        return end;
    }

    /// <summary>The first part of the path comes out first.</summary>
    private static void PushParts(Stack<string> parts, string path)
    {
        string[] names = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = names.Length - 1; i >= 0; i--)
        {
            parts.Push(names[i]);
        }
    }
}
