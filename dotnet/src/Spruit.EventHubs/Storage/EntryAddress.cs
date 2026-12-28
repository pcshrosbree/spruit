using Azure.Storage.Blobs;

namespace Spruit.EventHubs.Storage;

/// <summary>The address of one entry of a container. There is no other way to ask storage about an entry.</summary>
internal sealed class EntryAddress
{
    private EntryAddress(Uri address) => Address = address;

    /// <summary>It means this entry and no other.</summary>
    public Uri Address { get; }

    /// <summary>Makes the address of an entry, and looks whether it means that one and no other.</summary>
    /// <param name="container">The address of the container.</param>
    /// <param name="name">The entry's whole name, as a listing gives it. That is foreign text.</param>
    /// <returns>
    /// Null if no address can mean this name. An address is tidied up when it is made: <c>a/../b</c> becomes <c>b</c>, which is another
    /// entry. Whoever gets null must not pass over the entry without a word.
    /// </returns>
    public static EntryAddress? Of(Uri container, string name)
    {
        try
        {
            // A name can begin with a slash. If the library took it away, the address would mean another entry.
            Uri address = new BlobUriBuilder(container, trimBlobNameSlashes: false) { BlobName = name }.ToUri();
            // A slash divides names, and is the only sign that stays as it is although it means something in an address.
            string written = Uri.EscapeDataString(name).Replace("%2F", "/", StringComparison.Ordinal);
            string expected = $"{container.AbsoluteUri.TrimEnd('/')}/{written}";
            return string.Equals(address.AbsoluteUri, expected, StringComparison.Ordinal)
                ? new EntryAddress(address)
                : null;
        }
        catch (UriFormatException)
        {
            // .NET says that an address can be too long. .NET 10 and 11 take any length that a page can hold.
            return null;
        }
    }
}
