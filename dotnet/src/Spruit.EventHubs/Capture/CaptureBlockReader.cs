namespace Spruit.EventHubs.Capture;

/// <summary>Which of the two expected schemas a file has (CAP-10).</summary>
internal enum CaptureSchema
{
    /// <summary>The one that Microsoft documents.</summary>
    Documented,

    /// <summary>The one in real files, with <c>null</c> as a fifth member of the <c>Properties</c> union.</summary>
    Observed,
}

/// <summary>
/// Reads the events of a file, one block at a time, once its header has been read and its schema is known. Like
/// <see cref="CaptureBlocks"/>, it is given the file's bytes for each block. For one caller at a time.
/// </summary>
internal sealed class CaptureBlockReader
{
    /// <summary>The members of the <c>SystemProperties</c> union, and of the documented <c>Properties</c> union.</summary>
    private const int DocumentedBranches = 4;

    /// <summary>The same with <c>null</c>.</summary>
    private const int ObservedBranches = 5;

    /// <summary>The members of the <c>Body</c> union: null, then bytes.</summary>
    private const int BodyBranches = 2;

    private readonly int _propertyBranches;
    private readonly long _maxMapEntries;
    private readonly long _maxBatchBytes;

    /// <summary>The framing of the blocks, to ask what it needs of a file that arrives in pieces.</summary>
    public CaptureBlocks Blocks { get; }

    /// <summary>Where the block starts in the file that was read last.</summary>
    public long BlockOffset { get; private set; }

    /// <summary>Reads the file with this header, as one of this schema, with this decompressor.</summary>
    public CaptureBlockReader(
        CaptureHeader header,
        CaptureSchema schema,
        CaptureLimits limits,
        CaptureInflater inflater
    )
    {
        Blocks = new CaptureBlocks(header, limits, inflater);
        _propertyBranches = schema == CaptureSchema.Observed ? ObservedBranches : DocumentedBranches;
        _maxMapEntries = limits.MaxMapEntries;
        _maxBatchBytes = limits.MaxBatchBytes;
    }

    /// <summary>
    /// Empties <paramref name="batch"/>, gives it this reader's limit and reads the next block's events into it. False means the end of the file. A block
    /// of no records gives true and an empty batch.
    /// </summary>
    /// <remarks>
    /// After any exception, the batch is empty: nothing of a faulty block is delivered (CAP-3). Called again, the reader
    /// reads the same block, and never gives the end of the file. So a fault comes again; a lack of memory may not.
    /// </remarks>
    /// <exception cref="CaptureFormatException">The block or one of its records is damaged or goes over a limit.</exception>
    public bool ReadBlock(in CaptureWindow file, CaptureBatch batch)
    {
        batch.Clear(_maxBatchBytes);
        if (!Blocks.TryRead(file, out CaptureBlock block))
        {
            return false;
        }
        bool whole = false;
        try
        {
            ReadRecords(block, batch);
            whole = true;
        }
        finally
        {
            if (!whole)
            {
                batch.Clear(_maxBatchBytes);
            }
        }
        BlockOffset = block.Offset;
        Blocks.Pass(block.After);
        return true;
    }

    /// <summary>
    /// Reads the records of <paramref name="block"/> into the empty <paramref name="batch"/>. After an exception, it still
    /// has those before the fault.
    /// </summary>
    /// <exception cref="CaptureFormatException">
    /// A record is damaged or goes over a limit, or bytes follow the last one.
    /// </exception>
    private void ReadRecords(in CaptureBlock block, CaptureBatch batch)
    {
        AvroCursor cursor = new(block.Data);
        long record = 0;
        try
        {
            for (; record < block.Count; record++)
            {
                ReadRecord(ref cursor, batch);
            }
        }
        catch (CaptureFormatException fault)
        {
            fault.SetRecord(block.Offset, record);
            throw;
        }
        if (cursor.Remaining > 0)
        {
            CaptureBlocks.ThrowTrailingBytes(block.Offset, cursor.Remaining);
        }
    }

    /// <summary>Reads one record at the cursor into a new last event of <paramref name="batch"/>.</summary>
    /// <exception cref="CaptureFormatException">The record is damaged or goes over a limit.</exception>
    private void ReadRecord(ref AvroCursor cursor, CaptureBatch batch)
    {
        int start = (int)cursor.Position; // In a block's data, which is one span.
        long sequenceNumber = cursor.ReadLong("SequenceNumber");
        ReadOnlySpan<byte> offset = cursor.ReadString("Offset");
        ReadOnlySpan<byte> enqueuedTimeUtc = cursor.ReadString("EnqueuedTimeUtc");
        batch.StartEvent(start, sequenceNumber, offset, enqueuedTimeUtc);
        AvroMapBlocks entries = new(CaptureLimitName.MapEntries, _maxMapEntries);
        while (entries.NextEntry(ref cursor))
        {
            ReadOnlySpan<byte> key = cursor.ReadString("property key");
            batch.AddSystemProperty(key, ReadValue(ref cursor, DocumentedBranches));
        }
        entries = new AvroMapBlocks(CaptureLimitName.MapEntries, _maxMapEntries);
        while (entries.NextEntry(ref cursor))
        {
            ReadOnlySpan<byte> key = cursor.ReadString("property key");
            batch.AddProperty(key, ReadValue(ref cursor, _propertyBranches));
        }
        if (cursor.ReadUnionIndex(BodyBranches, "Body union") == 0)
        {
            batch.EndEvent();
        }
        else
        {
            batch.EndEvent(cursor.ReadBytes("Body"));
        }
    }

    /// <exception cref="CaptureFormatException">The value is damaged.</exception>
    private static BorrowedValue ReadValue(ref AvroCursor cursor, int branches) =>
        // The order of the union in the schema (CAP-10).
        cursor.ReadUnionIndex(branches, "property union") switch
        {
            0 => BorrowedValue.OfLong(cursor.ReadLong("long property")),
            1 => BorrowedValue.OfDouble(cursor.ReadDouble("double property")),
            2 => BorrowedValue.OfText(cursor.ReadString("string property")),
            3 => BorrowedValue.OfBytes(cursor.ReadBytes("bytes property")),
            _ => BorrowedValue.Null,
        };
}
