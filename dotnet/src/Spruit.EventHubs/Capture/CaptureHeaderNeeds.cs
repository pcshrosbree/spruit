using System.Runtime.InteropServices;
using System.Text.Unicode;

namespace Spruit.EventHubs.Capture;

/// <summary>
/// Goes through a header that arrives in pieces, item by item, and says up to where the next one needs the file. For one file
/// and one caller at a time.
/// </summary>
/// <remarks>
/// It refuses nothing. At the first thing that <see cref="CaptureHeader.Read"/> will refuse, it says that the bytes are enough,
/// and that method then gives the error. So it makes the same checks in the same order (CAP-2), and asks for the bytes of a
/// value only after the checks of its length (CAP-35). It goes on from where it stopped: a header in many small pieces is not
/// read again from its start each time.
/// </remarks>
internal sealed class CaptureHeaderNeeds(CaptureLimits limits)
{
    private Item _next = Item.Magic;

    /// <summary>Where that item starts.</summary>
    private long _place;

    /// <summary>The entries of the current map block that are still to come.</summary>
    private long _leftInBlock;

    /// <summary>The entries that all map blocks up to here claim.</summary>
    private long _total;

    /// <summary>Where the current map block ends, if it gives its size.</summary>
    private long? _blockEnd;

    private Key _key;
    private Value? _schema;
    private Value? _codec;

    private enum Item
    {
        Magic,

        /// <summary>A map block's count, and its size if it gives one.</summary>
        MapBlock,
        Key,
        Value,
        SyncMarker,
    }

    private enum Key
    {
        Other,
        Schema,
        Codec,
    }

    /// <summary>
    /// Up to where the file's bytes are needed next, or null if <see cref="CaptureHeader.Read"/> can be called. The window has
    /// to hold the file from its first byte.
    /// </summary>
    public long? Next(in CaptureWindow window)
    {
        CaptureLook look = new(window);
        while (TryPass(ref look)) { }
        return look.Needs;
    }

    /// <summary>Passes over the next item. False if the look ends there.</summary>
    private bool TryPass(ref CaptureLook look) =>
        _next switch
        {
            Item.Magic => TryPassMagic(ref look),
            Item.MapBlock => TryPassMapBlock(ref look),
            Item.Key => TryPassKey(ref look),
            Item.Value => TryPassValue(ref look),
            _ => look.TryBytes(_place, CaptureHeader.SyncBytes, look.FileLength, out _) && false,
        };

    private void GoOn(long place, Item next)
    {
        _place = place;
        _next = next;
    }

    private bool TryPassMagic(ref CaptureLook look)
    {
        ReadOnlySpan<byte> expected = CaptureHeader.Magic;
        if (
            !look.TryBytes(_place, expected.Length, look.FileLength, out ReadOnlySpan<byte> magic)
            || !magic.SequenceEqual(expected)
        )
        {
            return false;
        }
        GoOn(expected.Length, Item.MapBlock);
        return true;
    }

    private bool TryPassMapBlock(ref CaptureLook look)
    {
        if (_blockEnd is long declared && declared != _place)
        {
            return false;
        }
        if (!look.TryLong(_place, look.FileLength, out long count, out long start))
        {
            return false;
        }
        if (count == 0)
        {
            // These checks come before the sync marker, so nothing of that is asked for if one fails.
            if (!HasSchemaAndCodec(ref look))
            {
                return false;
            }
            GoOn(start, Item.SyncMarker);
            return true;
        }
        long? blockEnd = null;
        if (count < 0)
        {
            if (count == long.MinValue || !look.TryLength(start, look.FileLength, out long size, out start))
            {
                return false;
            }
            count = -count;
            blockEnd = start + size;
        }
        long room = (blockEnd ?? look.FileLength) - start;
        // The total so far is within the limit, so the difference is not negative.
        if (count > limits.MaxMetadataEntries - _total || count > room / AvroMapBlocks.MinEntryBytes)
        {
            return false;
        }
        _total += count;
        _leftInBlock = count;
        _blockEnd = blockEnd;
        GoOn(start, Item.Key);
        return true;
    }

    private bool TryPassKey(ref CaptureLook look)
    {
        if (!TryEntry(ref look, out Value place, out ReadOnlySpan<byte> key) || !Utf8.IsValid(key))
        {
            return false;
        }
        _key =
            key.SequenceEqual(CaptureHeader.SchemaKey) ? Key.Schema
            : key.SequenceEqual(CaptureHeader.CodecKey) ? Key.Codec
            : Key.Other;
        GoOn(place.Start + place.Length, Item.Value);
        return true;
    }

    private bool TryPassValue(ref CaptureLook look)
    {
        if (!TryEntry(ref look, out Value value, out _))
        {
            return false;
        }
        if ((_key == Key.Schema && _schema is not null) || (_key == Key.Codec && _codec is not null))
        {
            return false;
        }
        if (_key == Key.Schema)
        {
            _schema = value;
        }
        else if (_key == Key.Codec)
        {
            _codec = value;
        }
        _leftInBlock--;
        GoOn(value.Start + value.Length, _leftInBlock == 0 ? Item.MapBlock : Item.Key);
        return true;
    }

    /// <summary>The key or value whose length is next, once its bytes are there.</summary>
    private bool TryEntry(ref CaptureLook look, out Value place, out ReadOnlySpan<byte> bytes)
    {
        place = default;
        bytes = default;
        long inputEnd = _blockEnd ?? look.FileLength;
        if (
            !look.TryLength(_place, inputEnd, out long length, out long start)
            || length > limits.MaxMetadataEntryBytes
            || !look.TryBytes(start, length, inputEnd, out bytes)
        )
        {
            return false;
        }
        place = new Value(start, length);
        return true;
    }

    /// <summary>Whether there is a schema that is UTF-8, and a codec that Spruit reads or none.</summary>
    private bool HasSchemaAndCodec(ref CaptureLook look)
    {
        if (
            _schema is not Value schema
            || !look.TryBytes(schema.Start, schema.Length, look.FileLength, out ReadOnlySpan<byte> text)
            || !Utf8.IsValid(text)
        )
        {
            return false;
        }
        return _codec is not Value codec
            || (
                look.TryBytes(codec.Start, codec.Length, look.FileLength, out ReadOnlySpan<byte> name)
                && CaptureHeader.TryParseCodec(name, out _)
            );
    }

    /// <summary>Where the bytes of a key or value start, and how many they are.</summary>
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Value(long Start, long Length);
}
