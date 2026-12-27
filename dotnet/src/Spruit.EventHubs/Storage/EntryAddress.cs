using Azure.Storage.Blobs;

namespace Spruit.EventHubs.Storage;

/// <summary>The address of one entry of a container. There is no other way to ask storage about an entry.</summary>
internal sealed class EntryAddress
{
    private EntryAddress(BlobClient client) => Client = client;

    /// <summary>Asks about this entry.</summary>
    public BlobClient Client { get; }

    /// <summary>Makes the address of an entry, and looks whether it means that one and no other.</summary>
    /// <param name="container">Where the entry is.</param>
    /// <param name="name">Its whole name, as a listing gives it. That is foreign text.</param>
    /// <returns>
    /// Null if no address can mean this name. An address is tidied up when it is made: <c>a/../b</c> becomes <c>b</c>, which is another
    /// entry. Whoever gets null must not pass over the entry without a word.
    /// </returns>
    public static EntryAddress? Of(BlobContainerClient container, string name)
    {
        try
        {
            BlobClient client = container.GetBlobClient(name);
            // A slash divides names, and is the only sign that stays as it is although it means something in an address.
            string written = Uri.EscapeDataString(name).Replace("%2F", "/", StringComparison.Ordinal);
            string expected = $"{container.Uri.AbsoluteUri.TrimEnd('/')}/{written}";
            return string.Equals(client.Uri.AbsoluteUri, expected, StringComparison.Ordinal)
                ? new EntryAddress(client)
                : null;
        }
        catch (UriFormatException)
        {
            // .NET says that an address can be too long. .NET 10 and 11 take any length that a page can hold.
            return null;
        }
    }
}
