using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Retries;

/// <summary>What a request to storage is for.</summary>
internal enum RequestKind
{
    /// <summary>A page of the list of files.</summary>
    ListFiles,

    /// <summary>A part of a file, or its properties.</summary>
    ReadFile,

    /// <summary>The token that the others need.</summary>
    GetToken,
}

/// <summary>What the wait before the next try of a request can depend on.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct RetryContext
{
    /// <summary>What the request is for.</summary>
    public required RequestKind Kind { get; init; }

    /// <summary>How many tries of it have failed.</summary>
    public required int FailedTries { get; init; }

    /// <summary>The time until the request's limit. Null if it has none.</summary>
    public TimeSpan? TimeLeft { get; init; }

    /// <summary>What is left of the wait that storage asked for. Null if it asked for none.</summary>
    public TimeSpan? RequestedWait { get; init; }
}
