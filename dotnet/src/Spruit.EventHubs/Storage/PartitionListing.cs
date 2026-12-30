using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Spruit.EventHubs.Names;

namespace Spruit.EventHubs.Storage;

/// <summary>How long the list of a partition's files can get (ITEM-24). Each entry counts, also one whose name has come before.</summary>
/// <param name="Names">So many names at most.</param>
/// <param name="NumberDigits">So many digits at most in the numbers at the end of the names, all together.</param>
/// <param name="ETagCharacters">So many characters at most in the ETags, all together.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct ListBounds(int Names, long NumberDigits, long ETagCharacters)
{
    /// <summary>Spruit's own. There is no setting for them.</summary>
    public static ListBounds Default => new(Names: 10_000_000, NumberDigits: 200_000_000, ETagCharacters: 400_000_000);
}

/// <summary>
/// The files of a partition, from the entries of a listing (ITEM-23): first all entries are added, and then the list is put in order. Storage is
/// asked nothing here. The list says which file could be a folder, and whoever needs that file asks.
/// </summary>
/// <remarks>
/// A list can have millions of files, so each is kept as numbers, and its name is made again when it is needed. Only the ETag, and a number of more
/// than nine digits, are kept as text.
/// </remarks>
/// <param name="names">Knows the names of the partition's files.</param>
/// <param name="bounds">How long the list can get.</param>
internal sealed class PartitionListing(PartitionNames names, ListBounds bounds)
{
    /// <summary>Every number with no more digits fits into 32 bits.</summary>
    private const int DigitsThatFit = 9;

    /// <summary>Room for so many files at first.</summary>
    private const int FirstRoom = 16;

    /// <summary>No length is below zero, so this stands for one that the listing does not give.</summary>
    private const long NoLength = -1;

    private readonly List<Kept> _files = [];
    private readonly TextStore _texts = new();
    private long _numberDigits;
    private long _eTagCharacters;

    /// <summary>For the place of a file whose last entry could be a folder: the last entry of that name that is a file for sure.</summary>
    private readonly Dictionary<int, Kept> _besideFolders = [];

    /// <summary>An entry of the listing.</summary>
    /// <param name="Time">The date and time in its name, as one number.</param>
    /// <param name="Length">Its length, or <see cref="NoLength"/>.</param>
    /// <param name="Texts">
    /// The place of its ETag, which is empty if there is none. The digits of a long number stand behind that. Every entry has a place of its own, and
    /// an entry that was listed later has a greater one.
    /// </param>
    /// <param name="Number">The number at the end of its name. Zero if there is none, since no number is zero.</param>
    /// <param name="HasLongNumber">The number is too long for that.</param>
    /// <param name="IsArchived">It is in the archive tier.</param>
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Kept(
        long Time,
        long Length,
        long Texts,
        int Number,
        bool HasLongNumber,
        bool IsArchived
    )
    {
        /// <summary>A greater length shows that it is a file. A listing may leave the length out (decision 0122, point 2).</summary>
        public bool CanBeAFolder => Length is NoLength or 0;
    }

    /// <summary>The list has gone over a bound. Nothing more is kept, and the read has to end.</summary>
    public bool IsTooLong { get; private set; }

    /// <summary>How many entries had a name that almost fits (ITEM-23). None of them is kept.</summary>
    public long AlmostFitting { get; private set; }

    /// <summary>How many entries are kept. After <see cref="PutInOrder"/>, each name is there once.</summary>
    public int Count => _files.Count;

    /// <summary>
    /// The file at this place of the order, as the last entry of its name gives it. If that <see cref="CanBeAFolder"/>, storage has to be asked before it
    /// is read, and before a warning about it.
    /// </summary>
    /// <param name="index">The place, once the list is in order.</param>
    public ListedBlob this[int index] => BlobOf(_files[index]);

    /// <summary>Whether the file at this place could be a folder, by what the listing says of it.</summary>
    /// <param name="index">The place, once the list is in order.</param>
    public bool CanBeAFolder(int index) => _files[index].CanBeAFolder;

    /// <summary>
    /// What stands at this place if storage has said that the name is a folder: the last entry with a length above zero, which is a file for sure. Null if
    /// there is none. Then the name is left out.
    /// </summary>
    /// <param name="index">The place, once the list is in order.</param>
    public ListedBlob? BesideFolder(int index) =>
        _besideFolders.TryGetValue(index, out Kept file) ? BlobOf(file) : null;

    /// <summary>Takes the next entry of the listing. It is kept if its name is that of a file of the partition, unless the list gets too long.</summary>
    /// <returns>What its name is for the partition.</returns>
    /// <exception cref="OutOfMemoryException">There is not enough memory for the list.</exception>
    public NameKind Add(ListedBlob blob)
    {
        NameKind kind = names.Judge(blob.Name, out FileName? file);
        AlmostFitting += kind is NameKind.AlmostFits ? 1 : 0;
        if (file is not FileName name || IsTooLong)
        {
            return kind;
        }
        int eTagLength = blob.ETag?.Length ?? 0;
        // Before it is kept, so that what is kept never goes over a bound.
        IsTooLong =
            _files.Count >= bounds.Names
            || name.NumberDigits > bounds.NumberDigits - _numberDigits
            || eTagLength > bounds.ETagCharacters - _eTagCharacters;
        if (!IsTooLong)
        {
            _numberDigits += name.NumberDigits;
            _eTagCharacters += eTagLength;
            Keep(name, blob);
        }
        return kind;
    }

    /// <exception cref="OutOfMemoryException">There is not enough memory for the list.</exception>
    private void Keep(FileName name, ListedBlob blob)
    {
        long texts = _texts.Add(blob.ETag);
        bool isLong = name.NumberDigits > DigitsThatFit;
        int number = 0;
        if (isLong)
        {
            _ = _texts.Add(name.Number);
        }
        else
        {
            foreach (char digit in name.Number)
            {
                number = (number * 10) + (digit - '0');
            }
        }
        if (_files.Count == _files.Capacity)
        {
            // It would double by itself, and take room for millions of files that can never come.
            _files.Capacity = (int)Math.Min(bounds.Names, Math.Max(FirstRoom, 2L * _files.Count));
        }
        _files.Add(new Kept(name.Time, blob.Length ?? NoLength, texts, number, isLong, blob.IsArchived));
    }

    /// <summary>
    /// All entries have been added. Puts the files in the order in which they are read, and leaves one for each name. To be called once: with millions of
    /// files that have long numbers, it can take most of a minute.
    /// </summary>
    /// <param name="look">
    /// Is called before each comparison, once more for each entry, and once at the end. If the program has cancelled, it throws an <see cref="OperationCanceledException"/>
    /// and nothing else. That comes out as it is, and the list is of no use then.
    /// </param>
    /// <exception cref="OutOfMemoryException">There is not enough memory for the list.</exception>
    public void PutInOrder(Action look)
    {
        try
        {
            // The entries of one name stand together then, in the order in which they were listed.
            _files.Sort(
                (one, other) =>
                {
                    look();
                    return Compare(one, other) is not 0 and int order ? order : one.Texts.CompareTo(other.Texts);
                }
            );
        }
        catch (InvalidOperationException failed)
            when (failed.InnerException is OperationCanceledException or OutOfMemoryException)
        {
            // .NET puts whatever a comparison throws into an exception of its own.
            ExceptionDispatchInfo.Throw(failed.InnerException);
        }
        int count = 0;
        Kept? lastSure = null;
        for (int i = 0; i < _files.Count; i++)
        {
            look();
            Kept file = _files[i];
            lastSure = file.CanBeAFolder ? lastSure : file;
            if (i + 1 < _files.Count && Compare(file, _files[i + 1]) == 0)
            {
                continue;
            }
            // The last entry of a name counts (decision 0108). Folders are left out before that, so another one can count once storage has been asked.
            if (file.CanBeAFolder && lastSure is Kept sure)
            {
                _besideFolders.Add(count, sure);
            }
            _files[count++] = file;
            lastSure = null;
        }
        _files.RemoveRange(count, _files.Count - count);
        _files.TrimExcess();
        // To give back the room takes its time too, and without a file nothing has looked so far.
        look();
    }

    /// <summary>By the date and time, and within a second by the number, where a file without one is the first. Zero for the same name.</summary>
    private int Compare(Kept one, Kept other)
    {
        int order = one.Time.CompareTo(other.Time);
        // A long number is greater than each one that is not.
        order = order != 0 ? order : one.HasLongNumber.CompareTo(other.HasLongNumber);
        order = order != 0 ? order : one.Number.CompareTo(other.Number);
        return order != 0 || !one.HasLongNumber
            ? order
            : _texts.CompareNumbers(PlaceOfNumber(one), PlaceOfNumber(other));
    }

    /// <summary>The digits of a long number stand behind the ETag.</summary>
    private long PlaceOfNumber(Kept file)
    {
        long place = file.Texts;
        _texts.Skip(ref place);
        return place;
    }

    private ListedBlob BlobOf(Kept file)
    {
        long place = file.Texts;
        string eTag = _texts.Read(ref place);
        string number =
            file.HasLongNumber ? _texts.Read(ref place)
            : file.Number == 0 ? ""
            : file.Number.ToString(CultureInfo.InvariantCulture);
        return new ListedBlob(
            names.NameOf(file.Time, number),
            file.Length is NoLength ? null : file.Length,
            eTag.Length == 0 ? null : eTag,
            file.IsArchived
        );
    }
}
