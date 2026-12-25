namespace Spruit.EventHubs.Reading;

/// <summary>What <see cref="FilesReader.Read"/> has found.</summary>
internal enum FilesItem
{
    /// <summary>The end of the list.</summary>
    End,

    /// <summary>Events of one block, at least one: <see cref="FilesReader.Events"/>.</summary>
    Events,

    /// <summary>A gap: <see cref="FilesReader.Gap"/>.</summary>
    Gap,

    /// <summary>The read has ended with a failure: <see cref="FilesReader.Failure"/>.</summary>
    Failed,
}
