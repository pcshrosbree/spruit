namespace Spruit.Spikes.LoadGenerator;

/// <summary>
/// Where the manifest may go: a new file outside any git checkout. It names the namespace, and
/// spikes/README.md asks that such output is never committed.
/// </summary>
internal static class OutputGuard
{
    private const int MaximumLinkDepth = 40;

    /// <summary>
    /// The full path of <paramref name="path"/>, or a refusal if it exists, lies in a checkout or has no folder.
    /// Both the path as written and its physical path, with every symbolic link in it followed,
    /// are checked, so a link into a checkout is refused too.
    /// </summary>
    public static string Check(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length == 0)
        {
            throw new UsageException("--manifest needs a file name");
        }
        string full = Path.GetFullPath(path);
        string physical = Physical(full, 0);
        foreach (string candidate in new[] { full, physical })
        {
            if (File.Exists(candidate) || Directory.Exists(candidate))
            {
                throw new UsageException($"{full} exists; give a new file name");
            }
            for (DirectoryInfo? dir = new FileInfo(candidate).Directory; dir is not null; dir = dir.Parent)
            {
                string dotGit = Path.Combine(dir.FullName, ".git");
                if (Directory.Exists(dotGit) || File.Exists(dotGit))
                {
                    throw new UsageException(
                        $"{full} is inside the git checkout {dir.FullName}; write it outside, because it names the namespace"
                    );
                }
            }
        }
        if (!Directory.Exists(Path.GetDirectoryName(full)))
        {
            throw new UsageException($"the folder of {full} does not exist");
        }
        return full;
    }

    /// <summary>
    /// Creates the file now, empty and owner-only on Unix, so that a run never ends with nowhere
    /// to write; the run writes it at the end with <see cref="ReservedFile.Write"/>.
    /// </summary>
    public static ReservedFile Reserve(string fullPath)
    {
        try
        {
            return new ReservedFile(fullPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new UsageException($"{fullPath} cannot be made: {e.Message}");
        }
    }

    /// <summary>The path with each symbolic link in it replaced by its final target.</summary>
    private static string Physical(string full, int depth)
    {
        if (depth > MaximumLinkDepth)
        {
            throw new UsageException($"{full}: too many symbolic links");
        }
        string root = Path.GetPathRoot(full) ?? "";
        string current = root;
        foreach (
            string part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
        )
        {
            string next = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            if (info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
            {
                next = Physical(target.FullName, depth + 1);
            }
            current = next;
        }
        return current;
    }
}

/// <summary>An output file created at the start of a run and written once, at its end.</summary>
internal sealed class ReservedFile : IManifestWriter
{
    private readonly FileStream _file;

    public ReservedFile(string fullPath)
    {
        // Without a buffer, so that a full disk fails the write and not the close.
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            BufferSize = 0,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        _file = new FileStream(fullPath, options);
    }

    public void Write(string text)
    {
        _file.Write(new System.Text.UTF8Encoding(false).GetBytes(text));
        // On Unix, a write to a file that was removed succeeds.
        if (!File.Exists(_file.Name))
        {
            throw new IOException("the file is gone");
        }
    }

    public void Dispose() => _file.Dispose();
}
