using System.Runtime.ExceptionServices;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Storage;

/// <summary>
/// Reads the files of one partition from storage, one after the other, to the end of the list: from its start, which can be a checkpoint, or behind the last event of a read before. It does what
/// <see cref="FilesSteps{TError}"/> asks for, and nothing else. For one caller at a time. No program can call it yet.
/// </summary>
/// <remarks>
/// One request is under way at a time, and none goes out while the program has an item. So a slow program holds the read up. Beside the list, it holds one decoded block and
/// a window of the bytes of one file, each within the limits for a single file, and what the search for the start keeps of each file.
/// </remarks>
/// <param name="files">The whole list, in its order. The reader lets go of it at the end.</param>
/// <param name="start">Where the read starts. It doesn't count if <paramref name="behind"/> is there.</param>
/// <param name="limits">The limits for each file.</param>
/// <param name="source">Where the files are.</param>
/// <param name="stop">The program's.</param>
/// <param name="behind">Where the read stands, if it has started already and goes on with these files. Null if it begins with them.</param>
/// <param name="alsoUsesHub">The read takes events from the hub too.</param>
/// <param name="part">The size of a part. Only a test takes another one.</param>
internal sealed class StorageFilesReader(
    PartitionListing files,
    Start start,
    CaptureLimits limits,
    PartSource source,
    CancellationToken stop,
    ReadPlace? behind = null,
    bool alsoUsesHub = false,
    int part = StorageFileReader.PartBytes
)
{
    /// <summary>Its errors are the exceptions of the decoder, a <see cref="FileFailure"/> or a <see cref="FileObstacle"/>.</summary>
    private readonly FilesSteps<object> _steps = behind is { } place
        ? new(files.Count, place) { AlsoUsesHub = alsoUsesHub }
        : new(files.Count, start) { AlsoUsesHub = alsoUsesHub };
    private readonly ReadState _state = new();
    private readonly SearchTime _search = new(source.Limit, source.Clock);

    /// <summary>Its requests share the time of a search.</summary>
    private PartSource Source => field ??= source with { Search = _search };

    /// <summary>Null from the end on.</summary>
    private PartitionListing? _files = files;

    /// <summary>The open file. Null if it is a folder: that has no block.</summary>
    private StorageFileReader? _file;

    /// <summary>The number of the last event that the program has been given.</summary>
    private long? _lastGiven = behind?.Last.SequenceNumber;

    /// <summary>The place in the list of the last file that has given an event.</summary>
    private int? _lastFile;

    /// <summary>The program has the item that the steps say. Otherwise it is still due, as behind <see cref="FindFirstCheckpointAsync"/>.</summary>
    private bool _isGiven;

    /// <summary>What has ended the read, if that was an exception.</summary>
    private Exception? _error;

    /// <summary>
    /// How many names of files of the partition the list has, each counted once. A folder can be among them. With none, the format of the names can be the wrong one.
    /// </summary>
    public int FileCount { get; } = files.Count;

    /// <summary>How many entries of the listing have a name that almost fits. They are not in the list.</summary>
    public long AlmostFitting { get; } = files.AlmostFitting;

    /// <summary>The events, after <see cref="PartitionItem.Events"/>. The next call of <see cref="ReadAsync"/> changes the list.</summary>
    public List<EventHubsEvent> Events => _state.Events;

    /// <summary>The gap, after <see cref="PartitionItem.Gap"/>.</summary>
    public Gap Gap { get; private set; }

    /// <summary>
    /// After <see cref="PartitionItem.End"/>: which file the last event came from. A later listing is compared with it. If the read was to go on behind a checkpoint's event, and that is the last one, it is
    /// that one's file. Null if none of these files had an event.
    /// </summary>
    public FileMark? LastFile { get; private set; }

    /// <summary>
    /// After <see cref="PartitionItem.End"/>, if the read was to start at a number or a time and has given no event: the last event of the files. Null if they have none. At a start at a time,
    /// it is also there with the first events: the last one before that time.
    /// </summary>
    public EventFields? LastBefore => _steps.LastPassed;

    /// <inheritdoc cref="FilesSteps{TError}.GreatestPassed"/>
    public EventPosition? GreatestBefore => _steps.GreatestPassed;

    /// <summary>How the search for a checkpoint's event has ended, from the first item on, also if that is an error. Null for the other starts.</summary>
    public CheckpointEnd? CheckpointEnd => _steps.CheckpointEnd;

    /// <summary>The error for the next event behind the checkpoint's, if the search has met one that can't be used. Null otherwise. The last event given isn't named in it.</summary>
    /// <param name="list">The list of the files. The reader lets go of it when it ends.</param>
    public CaptureFormatException? ErrorOfNext(PartitionListing list) =>
        _steps.NextFault is { } fault
            ? FilesErrors.Of(fault, error: null, list[fault.File].Name, lastGiven: null)
            : null;

    /// <inheritdoc cref="FilesSteps{TError}.Unusable"/>
    public KnownEvent? Unusable => _steps.Unusable;

    /// <summary>The event at whose offset the read starts, or behind it. Null until it is found, and for the other starts.</summary>
    public EventFields? Found => _steps.Found;

    /// <summary>Why the read ended, after <see cref="PartitionItem.Failed"/>.</summary>
    public StorageFilesFailure? Failure { get; private set; }

    /// <summary>
    /// The checkpoint in front of the first event, as it stands now (ITEM-19). Null at the newest event until <see cref="FindFirstCheckpointAsync"/> or the first <see cref="ReadAsync"/> has found the end of the
    /// files (without any file, it is the earliest event at once), and for good if the last event can't be named. It may be asked for while a call waits.
    /// </summary>
    public Start? FirstCheckpoint => _steps.FirstCheckpoint.Place;

    /// <inheritdoc cref="Reading.FirstCheckpoint.Above"/>
    public FirstCheckpoint? Above
    {
        init => _steps.FirstCheckpoint.Above = value;
    }

    /// <summary>
    /// The step in front of the first item: afterwards, <see cref="FirstCheckpoint"/> is as well known as it can be. Only at the newest event does it have to read for that. It gives no item: one that is due comes with
    /// <see cref="ReadAsync"/>, which does the same if nobody has called this.
    /// </summary>
    /// <returns>False if the read has ended on the way: see <see cref="Failure"/>.</returns>
    /// <exception cref="CaptureFormatException">A file that can hold the last event can't be read, and the read can't go past it. Behind a damaged one, there is no checkpoint, and the gap item for that comes with <see cref="ReadAsync"/>.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    public async ValueTask<bool> FindFirstCheckpointAsync() =>
        FirstCheckpoint is not null
        || await RunAsync(untilPlace: true).ConfigureAwait(false) is not PartitionItem.Failed;

    /// <summary>
    /// Goes on to the next item. After an exception or <see cref="PartitionItem.Failed"/> the read is over, and each further call gives the same again. So nobody can take
    /// it for the end of the files.
    /// </summary>
    /// <exception cref="CaptureFormatException">A file cannot be read, or not to its end. The good events before the fault have come out.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    public async ValueTask<PartitionItem> ReadAsync() =>
        // Without a place to stop at, it goes on until there is an item.
        (await RunAsync(untilPlace: false).ConfigureAwait(false)).GetValueOrDefault(PartitionItem.End);

    /// <summary>Goes on to the next item, or only until it is known where the read begins.</summary>
    /// <returns>Null if that is known, and nothing has come out.</returns>
    /// <exception cref="CaptureFormatException">A file cannot be read, or not to its end.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask<PartitionItem?> RunAsync(bool untilPlace)
    {
        if (_files is not { } list)
        {
            if (_error is { } error)
            {
                ExceptionDispatchInfo.Throw(error);
            }
            return Failure is null ? PartitionItem.End : PartitionItem.Failed;
        }
        bool goesOn = false;
        // It stays so if an exception of any kind ends the read.
        _files = null;
        try
        {
            PartitionItem? item = await ReadOnAsync(list, untilPlace).ConfigureAwait(false);
            goesOn = item is null or PartitionItem.Events or PartitionItem.Gap;
            return item;
        }
        catch (Exception error) when (Keep(error))
        {
            // Never here: the line above only takes note.
            throw;
        }
        finally
        {
            // If memory is lacking just as this method begins to wait, this may not run. Then the read is over all the same, and the memory goes with the reader.
            if (goesOn)
            {
                _files = list;
            }
            else
            {
                Close();
            }
        }
    }

    /// <summary>Lets go of the list and of all memory. To be called if the program wants no more, and not while a call is under way. A second call does nothing.</summary>
    public void Close()
    {
        _files = null;
        _file = null;
        _state.Release();
    }

    private bool Keep(Exception error)
    {
        _error = error;
        return false;
    }

    /// <summary>Does what the rules ask for, until there is an item, or until it is known where the read begins.</summary>
    /// <exception cref="CaptureFormatException">A file cannot be read, or not to its end.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask<PartitionItem?> ReadOnAsync(PartitionListing list, bool untilPlace)
    {
        if (_isGiven && !untilPlace)
        {
            _isGiven = false;
            _steps.GoOn();
        }
        while (true)
        {
            if (untilPlace && !_steps.IsSearching && _steps.Failure is null)
            {
                return null;
            }
            switch (_steps.Step)
            {
                case FilesStep.OpenFile or FilesStep.NextBlock:
                    await FetchAsync(list).ConfigureAwait(false);
                    break;
                case FilesStep.GiveGap:
                    Gap = _steps.Gap;
                    return Give(PartitionItem.Gap);
                case FilesStep.GiveEvents:
                    _state.Resolver.MakeEvents(
                        _state.Stored.Events,
                        Events,
                        _steps.Count,
                        _steps.GreatestBefore,
                        _steps.First
                    );
                    _lastGiven = Events[^1].SequenceNumber;
                    _lastFile = _steps.File;
                    return Give(PartitionItem.Events);
                case FilesStep.End:
                    int? lastFile = _lastFile
                        ?? (_steps.CheckpointEnd is { Step: CheckpointStep.AtCheckpoint, File: var its } ? its : null);
                    LastFile = lastFile is int last ? list.MarkOf(last) : null;
                    return PartitionItem.End;
                default:
                    return Fail(list);
            }
        }
    }

    /// <summary>This comes out. The next call goes on behind it.</summary>
    private PartitionItem Give(PartitionItem item)
    {
        _isGiven = true;
        _steps.FirstCheckpoint.Comes(item, Events);
        return item;
    }

    /// <summary>Gets what the rules ask for, and tells them what has come.</summary>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask FetchAsync(PartitionListing list)
    {
        try
        {
            if (_steps.Step is FilesStep.OpenFile)
            {
                await OpenAsync(list, _steps.File).ConfigureAwait(false);
            }
            else
            {
                await ReadBlockAsync().ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // The search for a new start ends at whatever goes wrong, what the program's strategy throws and a cancellation included. The read's own error stands (ITEM-22).
        catch (Exception) when (_steps.Failure is not null)
#pragma warning restore CA1031
        {
            _steps.Fails(FailureKind.RequestFailed, error: null);
        }
        catch (Exception fault) when (fault is CaptureFormatException or OutOfMemoryException)
        {
            _steps.Fails(FilesErrors.KindOf(fault), fault);
        }
        if (!_steps.IsSearching)
        {
            // Each request has a limit of its own again (decision 0130, point 9).
            _search.End();
        }
    }

    /// <summary>Opens a file from its beginning. If its entry could be a folder, storage is asked first.</summary>
    /// <exception cref="CaptureFormatException">A file cannot be read, or not to its end.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask OpenAsync(PartitionListing list, int index)
    {
        _file = null;
        if (_steps.Failure is not null)
        {
            // The search for a new start needs no memory of the failed file, and the block that failed can have taken much.
            _state.Release();
        }
        stop.ThrowIfCancellationRequested();
        ListedBlob blob = list[index];
        EntryAddress? address = Source.Container.AddressOf(blob.Name);
        EntryProperties? said = null;
        if (address is not null && list.CanBeAFolder(index))
        {
            (RequestResult<StorageAnswer<EntryProperties>> request, TokenResult token) = await Source
                .AskAsync(address, stop)
                .ConfigureAwait(false);
            if (
                !request.HasAnswer(out StorageAnswer<EntryProperties> answer)
                || !answer.HasValue(out EntryProperties properties)
            )
            {
                Tell(FileFailure.Of(request, token, stop));
                return;
            }
            if (!properties.IsFolder)
            {
                said = properties;
            }
            else if (list.BesideFolder(index) is { } file)
            {
                blob = file;
            }
            else
            {
                // It has no block, so the next answer is its end.
                _steps.Opened();
                return;
            }
        }
        FileStart begins = FileStart.Of(blob, address, said);
        if (begins.File is not { } stored)
        {
            Tell(begins.Obstacle.GetValueOrDefault());
            return;
        }
        StorageFileReader opened = new(Source, stored, limits, _state, stop, part);
        if (!await opened.OpenAsync().ConfigureAwait(false))
        {
            Tell(opened.Failure);
            return;
        }
        _file = opened;
        _steps.Opened();
    }

    /// <summary>Gets the next block of the open file.</summary>
    /// <exception cref="CaptureFormatException">A file cannot be read, or not to its end.</exception>
    /// <exception cref="OperationCanceledException">The program has cancelled.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private async ValueTask ReadBlockAsync()
    {
        if (_file is not { } file)
        {
            _steps.EndOfFile();
            return;
        }
        switch (await file.ReadBlockAsync().ConfigureAwait(false))
        {
            case FileStep.Block:
                _steps.Block(new StoredBlock(_state.Stored.Events), file.BlockOffset);
                break;
            case FileStep.End:
                _steps.EndOfFile();
                break;
            default:
                Tell(file.Failure);
                break;
        }
    }

    /// <summary>A request for the file has failed for good.</summary>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private void Tell(FileFailure? failure)
    {
        FailureKind kind = failure?.Kind switch
        {
            FileFailureKind.Changed or FileFailureKind.Gone => FailureKind.ChangedOrGone,
            FileFailureKind.SomebodyHasToAct => failure.Fault is AnswerFault.InArchiveTier
                ? FailureKind.InArchiveTier
                : FailureKind.SomebodyHasToAct,
            _ => FailureKind.RequestFailed,
        };
        if (_search.IsUp)
        {
            // The error of the request that started the time counts, whatever has been met since (decision 0130, point 10).
            _steps.SearchTimeIsOver();
            return;
        }
        _steps.Fails(kind, failure);
        if (kind is FailureKind.RequestFailed)
        {
            // If no search is under way, or this has ended it, the time ends again at once.
            _search.Begin();
        }
    }

    /// <summary>No part of the file can be asked for.</summary>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private void Tell(FileObstacle obstacle) =>
        _steps.Fails(
            obstacle switch
            {
                FileObstacle.InArchiveTier => FailureKind.InArchiveTier,
                FileObstacle.Changed => FailureKind.ChangedOrGone,
                // Such a file counts as one that cannot be read (decision 0070).
                FileObstacle.NoETag => FailureKind.Damaged,
                _ => FailureKind.SomebodyHasToAct,
            },
            obstacle
        );

    /// <summary>Ends the read with what the rules say, and with the last event that the program has had.</summary>
    /// <exception cref="CaptureFormatException">A file that is there cannot be read.</exception>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private PartitionItem Fail(PartitionListing list)
    {
        if (_steps.NotFound is OffsetSearch search)
        {
            Failure = StorageFilesFailure.Of(FilesFailure.OffsetNotFound(search, place => list[place].Name));
            return PartitionItem.Failed;
        }
        if (_steps.Mismatch is { } mismatch)
        {
            Failure = StorageFilesFailure.Of(FilesFailure.Of(mismatch));
            return PartitionItem.Failed;
        }
        FilesFault<object> fault = _steps.Failure.GetValueOrDefault();
        string name = list[fault.File].Name;
        if (
            (
                FilesErrors.Of(fault, fault.Error as CaptureFormatException, name, _lastGiven)
                ?? fault.Error as Exception
            ) is
            { } error
        )
        {
            ExceptionDispatchInfo.Throw(error);
        }
        NameInError kept = NameInError.Of(name);
        FileFailure? request = fault.Error as FileFailure;
        FileObstacle? obstacle = fault.Error as FileObstacle?;
        Failure = new StorageFilesFailure(
            request?.Kind ?? FileStart.KindOf(obstacle.GetValueOrDefault()),
            kept.Field,
            kept.Text,
            request,
            obstacle,
            _lastGiven,
            FilesErrors.NewStartOf(fault, _lastGiven)
        );
        return PartitionItem.Failed;
    }
}
