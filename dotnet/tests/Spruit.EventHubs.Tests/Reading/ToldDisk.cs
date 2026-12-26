using Microsoft.Win32.SafeHandles;
using Spruit.EventHubs.Reading;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>One file on a disk that does as it is told, and writes down every call.</summary>
internal sealed class Told(byte[] file)
{
    public const string Fails = "The disk fails.";
    public const string LengthFails = "The length fails.";

    /// <summary>The bytes that the disk has now.</summary>
    public byte[] File { get; set; } = file;

    /// <summary>How long it says that the file is. Null if that call fails.</summary>
    public long? Length { get; set; } = file.Length;

    /// <summary>How much longer it says that the file is from the second time on.</summary>
    public long Growth { get; init; }

    /// <summary>The most bytes that one read brings.</summary>
    public int AtMost { get; init; } = int.MaxValue;

    /// <summary>A read that asks for bytes from here on fails.</summary>
    public long FailsFrom { get; init; } = long.MaxValue;

    /// <summary>Only the first such read fails.</summary>
    public bool Recovers { get; init; }

    /// <summary>How many reads have failed.</summary>
    public int Failures { get; set; }

    /// <summary>What it throws then.</summary>
    public Exception Failure { get; init; } = new IOException(Fails);

    /// <summary>The read with this number fails, whatever it asks for. The first one has the number 1.</summary>
    public int FailsAt { get; init; }

    /// <summary>What happens as a read begins.</summary>
    public Action? BeforeRead { get; set; }

    /// <summary>Where each read started, and how much it asked for.</summary>
    public List<(long Place, int Asked)> Reads { get; } = new(capacity: 1000);

    /// <summary>The last read through each opened file.</summary>
    public Dictionary<SafeFileHandle, (long Place, int Asked)> LastReads { get; } = new(capacity: 1000);

    /// <summary>How often it was asked for the length.</summary>
    public int Lengths { get; set; }

    /// <summary>The files that were opened.</summary>
    public List<SafeFileHandle> Opened { get; } = [];
}

/// <summary>The form that the reader takes a disk in.</summary>
internal readonly struct ToldDisk(Told told) : IDisk
{
    public SafeFileHandle Open()
    {
        SafeFileHandle handle = new(preexistingHandle: 0, ownsHandle: false);
        told.Opened.Add(handle);
        return handle;
    }

    public long GetLength(SafeFileHandle file)
    {
        told.Lengths++;
        long length = told.Length ?? throw new IOException(Told.LengthFails);
        return told.Lengths == 1 ? length : length + told.Growth;
    }

    public int Read(SafeFileHandle file, Span<byte> into, long place)
    {
        told.BeforeRead?.Invoke();
        // Whatever came of a read, the same one again has no sense, and would go on without an end (CAP-36, CAP-37).
        if (told.LastReads.TryGetValue(file, out (long Place, int Asked) last) && last == (place, into.Length))
        {
            throw new InvalidOperationException("The disk has answered this already.");
        }
        told.LastReads[file] = (place, into.Length);
        told.Reads.Add((place, into.Length));
        bool isBad = place + into.Length > told.FailsFrom && !(told.Recovers && told.Failures > 0);
        if (isBad || told.Reads.Count == told.FailsAt)
        {
            told.Failures++;
            throw told.Failure;
        }
        if (place >= told.File.Length)
        {
            return 0;
        }
        ReadOnlySpan<byte> there = told.File.AsSpan((int)place);
        there = there[..Math.Min(there.Length, Math.Min(into.Length, told.AtMost))];
        there.CopyTo(into);
        return there.Length;
    }

#pragma warning disable IDISP007 // Closing the file is what the caller asks for.
    public void Close(SafeFileHandle file) => file.Dispose();
#pragma warning restore IDISP007
}
