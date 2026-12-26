using System.Formats.Tar;
using Microsoft.Win32.SafeHandles;

namespace Spruit.EventHubs.Reading;

/// <summary>A file on a local disk, through the operating system.</summary>
internal readonly struct LocalDisk : IDisk
{
    /// <summary>The length of a file's head in a tar file. The file's own bytes follow it.</summary>
    private const int TarHead = 512;

    /// <summary>Where the head has the file's type.</summary>
    private const int TypeInTarHead = 156;

    private readonly string _path;

    /// <summary>
    /// Whether an error may hold the path. .NET's own exceptions repeat all of it, also a URL's query with a signature in it
    /// (docs/decisions/0080, "Consequences").
    /// </summary>
    private readonly bool _canBeNamed;

    /// <summary>
    /// Makes the path absolute. That can take away the sign that a secret follows, as in <c>events.avro?next=/../sig=...</c>. So
    /// the path that the program gave is judged too.
    /// </summary>
    /// <exception cref="ArgumentException">The path is empty, or cannot be one on this system.</exception>
    /// <exception cref="IOException">The path is too long, or the current folder cannot be had.</exception>
    /// <exception cref="UnauthorizedAccessException">The program may not look at the current folder.</exception>
    public LocalDisk(string path)
    {
        string? name = CaptureFormatException.WithoutSecrets(path);
        bool isWhole = CanBeNamed(path);
        try
        {
            _path = Path.GetFullPath(path);
        }
        catch (IOException fault) when (!isWhole)
        {
            throw WithoutPath(fault);
        }
        _canBeNamed = isWhole && CanBeNamed(_path);
        // What is left of a path that was cut need not be a path, so it stays as it is.
        Name = isWhole ? CaptureFormatException.WithoutSecrets(_path) : name;
    }

    /// <summary>The path for an error about the file, without what could hold a secret. Null if nothing is left.</summary>
    public string? Name { get; }

    /// <inheritdoc/>
    public SafeFileHandle Open() => OpenRegular(OpenShared);

    /// <summary>
    /// Opens a path that leads to a regular file. The path is looked at first, since opening a pipe can wait for its other end. The
    /// opened file is what counts, because another one can have taken its place in between. A test shows that with an
    /// <paramref name="open"/> that opens another path.
    /// </summary>
    /// <exception cref="IOException">There is no such file, it is no regular file, or it cannot be opened.</exception>
    /// <exception cref="UnauthorizedAccessException">The program may not read it.</exception>
    internal SafeFileHandle OpenRegular(Func<string, SafeFileHandle> open)
    {
        if (IsSeenToBeNoRegularFile())
        {
            throw NotRegular();
        }
        SafeFileHandle file;
        try
        {
            file = open(_path);
        }
        catch (IOException fault) when (!_canBeNamed)
        {
            throw WithoutPath(fault);
        }
        catch (UnauthorizedAccessException) when (!_canBeNamed)
        {
            throw NoRight();
        }
#if NET11_0_OR_GREATER
        // Before .NET 11, a handle cannot say what it has opened.
        bool isRegular = false;
        try
        {
            isRegular = file.Type == FileHandleType.RegularFile;
        }
        finally
        {
            // Also if the system does not say what it is.
            if (!isRegular)
            {
                file.Dispose();
            }
        }
        if (!isRegular)
        {
            throw NotRegular();
        }
#endif
        return file;
    }

    /// <inheritdoc/>
    public long GetLength(SafeFileHandle file)
    {
        try
        {
            return RandomAccess.GetLength(file);
        }
        catch (NotSupportedException)
        {
            // It has no places to read from, so a pipe or a device has taken the file's place.
            throw NotRegular();
        }
        catch (IOException fault) when (!_canBeNamed)
        {
            throw WithoutPath(fault);
        }
        catch (UnauthorizedAccessException) when (!_canBeNamed)
        {
            throw NoRight();
        }
    }

    /// <inheritdoc/>
    // The length has been asked for, which only a file with places to read from allows.
    // ExceptionAdjustment: M:System.IO.RandomAccess.Read(Microsoft.Win32.SafeHandles.SafeFileHandle,System.Span{System.Byte},System.Int64) -T:System.NotSupportedException
    public int Read(SafeFileHandle file, Span<byte> into, long place)
    {
        try
        {
            return RandomAccess.Read(file, into, place);
        }
        catch (IOException fault) when (!_canBeNamed)
        {
            throw WithoutPath(fault);
        }
        catch (UnauthorizedAccessException) when (!_canBeNamed)
        {
            throw NoRight();
        }
    }

    /// <inheritdoc/>
#pragma warning disable IDISP007 // Closing the file is what the caller asks for.
    public void Close(SafeFileHandle file) => file.Dispose();
#pragma warning restore IDISP007

    /// <summary>Others may write to it: whether the file has changed shows as it is read.</summary>
    /// <exception cref="IOException">The file cannot be opened.</exception>
    /// <exception cref="UnauthorizedAccessException">The program may not read it.</exception>
    private static SafeFileHandle OpenShared(string path) =>
        File.OpenHandle(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            FileOptions.SequentialScan
        );

    /// <summary>
    /// Whether the path has been seen to lead to a folder, a pipe or a device. It opens no pipe that it has seen.
    /// </summary>
    /// <remarks>
    /// If the look itself fails, the answer is no. Then the system says what is wrong when it opens the path, and a look that finds
    /// nothing cannot refuse a file that is there. Opening cannot wait for a file that is not there. Nor does it wait for the
    /// pipe that a shell makes for a command's output, which has no name that the look could find.
    /// </remarks>
    // It is an IOException, which is caught below. The analyser does not see that.
    // ExceptionAdjustment: P:System.IO.FileInfo.Length get -T:System.IO.FileNotFoundException
    private bool IsSeenToBeNoRegularFile()
    {
        try
        {
            // Of what a link leads to, .NET asks the system only whether it is a folder.
            if (File.GetAttributes(_path).HasFlag(FileAttributes.Directory))
            {
                return true;
            }
            string found = LinkEnd.Of(_path) ?? _path;
            // Whatever is neither a regular file nor a folder has the length 0 here, and so has an empty file.
            return new FileInfo(found).Length == 0 && !IsRegular(found);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether a path whose length is given as 0 leads to an empty file. .NET says it nowhere else before the file is opened: the writer
    /// of tar files looks at the path, and opens regular files only.
    /// </summary>
    /// <remarks>
    /// The writer copies what is in the file, and another program can have filled it since its length was looked at. Only the
    /// head is kept, so the memory is bounded. The rest is read all the same: the writer closes the file only
    /// after it has copied all of it, so an exception that ends the copy would leave the file open.
    /// </remarks>
    /// <exception cref="IOException">It leads to a socket, or its type cannot be told.</exception>
    /// <exception cref="UnauthorizedAccessException">The program may not read it.</exception>
    internal static bool IsRegular(string path)
    {
        byte[] head = new byte[TarHead];
        using Beginning stream = new(head);
        // Not the older form Ustar, which throws if the number of the file's owner is large.
        using (TarWriter writer = new(stream, TarEntryFormat.Gnu, leaveOpen: true))
        {
            writer.WriteEntry(path, "file");
        }
        // .NET's reader of tar files would look for the end of the file's bytes, which are not here.
        return (TarEntryType)head[TypeInTarHead] is TarEntryType.RegularFile;
    }

    private static bool CanBeNamed(string path) =>
        string.Equals(CaptureFormatException.WithoutSecrets(path), path, StringComparison.Ordinal);

    private static IOException NotRegular() => new("The path leads to no regular file.");

    private static UnauthorizedAccessException NoRight() => new("The program may not read the file.");

    /// <summary>An exception of the same kind that does not hold the first one, which names a path that it may not.</summary>
    private static IOException WithoutPath(IOException fault) =>
        fault switch
        {
            FileNotFoundException => new FileNotFoundException("The file was not found."),
            DirectoryNotFoundException => new DirectoryNotFoundException("A folder of the path was not found."),
            DriveNotFoundException => new DriveNotFoundException("The drive of the path was not found."),
            PathTooLongException => new PathTooLongException("The path is too long."),
            _ => new IOException("The file cannot be opened or read.", fault.HResult),
        };

    /// <summary>Keeps the beginning of what is written to it, as much as there is room for, and lets the rest pass.</summary>
    private sealed class Beginning(byte[] room) : MemoryStream(room)
    {
        /// <summary>A span comes here too: that is what the base class does for a class derived from it.</summary>
        // The stream can be written to until it is closed, and what does not fit does not get to the base class.
        // ExceptionAdjustment: M:System.IO.MemoryStream.Write(System.Byte[],System.Int32,System.Int32) -T:System.NotSupportedException
        // ExceptionAdjustment: M:System.IO.MemoryStream.Write(System.Byte[],System.Int32,System.Int32) -T:System.IO.IOException
        public override void Write(byte[] buffer, int offset, int count)
        {
            base.Write(buffer, offset, (int)Math.Min(count, Length - Position));
        }
    }
}
