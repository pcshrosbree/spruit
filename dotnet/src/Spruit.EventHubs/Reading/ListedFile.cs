namespace Spruit.EventHubs.Reading;

/// <summary>A file as the listing of a partition gives it, with its bytes.</summary>
/// <param name="Name">The blob's name, cleared of secrets.</param>
/// <param name="Bytes">All of its bytes.</param>
internal sealed record ListedFile(string Name, ReadOnlyMemory<byte> Bytes);
