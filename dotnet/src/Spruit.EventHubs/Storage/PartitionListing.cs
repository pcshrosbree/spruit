using Spruit.EventHubs.Names;

namespace Spruit.EventHubs.Storage;

/// <summary>
/// Makes the list of a partition's files from the entries of a listing (ITEM-23). It says which entries could be a folder. Whoever uses it asks
/// storage about those, and tells it which ones are.
/// </summary>
/// <param name="names">Knows the names of the partition's files.</param>
internal sealed class PartitionListing(PartitionNames names)
{
    /// <summary>The entries with the name of a file of the partition, in the order in which they came.</summary>
    private readonly List<(FileName File, ListedBlob Blob)> _entries = [];
    private readonly HashSet<string> _inDoubt = new(StringComparer.Ordinal);
    private readonly HashSet<string> _folders = new(StringComparer.Ordinal);

    /// <summary>Takes the next entry of the listing.</summary>
    /// <param name="blob">The entry.</param>
    /// <param name="isInDoubt">
    /// Storage has to be asked whether this name is a folder. It is so once for each name: the answer holds for all of its entries that could be one.
    /// </param>
    /// <returns>What its name is for the partition.</returns>
    public NameKind Add(ListedBlob blob, out bool isInDoubt)
    {
        NameKind kind = names.Judge(blob.Name, out FileName? file);
        isInDoubt = false;
        if (file is not null)
        {
            _entries.Add((file, blob));
            isInDoubt = CanBeAFolder(blob) && _inDoubt.Add(blob.Name);
        }
        return kind;
    }

    /// <summary>Storage has said that this name is a folder.</summary>
    /// <param name="name">A name that was in doubt.</param>
    public void IsAFolder(string name) => _folders.Add(name);

    /// <summary>The partition's files, in the order in which they are read. Each name is there once.</summary>
    public List<ListedBlob> Files()
    {
        List<(FileName File, ListedBlob Blob)> files = [];
        Dictionary<string, int> places = new(StringComparer.Ordinal);
        foreach ((FileName File, ListedBlob Blob) entry in _entries)
        {
            // Folders go out first. Otherwise one that is listed last would take the place of a file.
            if (CanBeAFolder(entry.Blob) && _folders.Contains(entry.Blob.Name))
            {
                continue;
            }
            if (places.TryGetValue(entry.Blob.Name, out int place))
            {
                files[place] = entry;
            }
            else
            {
                places.Add(entry.Blob.Name, files.Count);
                files.Add(entry);
            }
        }
        files.Sort(static (one, other) => FileName.Compare(one.File, other.File));
        return files.ConvertAll(static entry => entry.Blob);
    }

    /// <summary>A greater length shows that it is a file. A listing may leave the length out (decision 0122, point 2).</summary>
    private static bool CanBeAFolder(ListedBlob blob) => blob.Length is null or 0;
}
