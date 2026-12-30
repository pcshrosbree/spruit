using System.Runtime.ExceptionServices;
using Spruit.EventHubs.Capture;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// Does what <see cref="FilesSteps{TError}"/> asks for, with files that are in memory. For one caller at a time. Nothing in Spruit reads with it
/// yet: <see cref="FilesReader"/> does.
/// </summary>
/// <param name="files">The files, in the order of their windows.</param>
/// <param name="start">Where the read starts.</param>
/// <param name="limits">The limits for each file.</param>
internal sealed class MemoryFilesReader(IReadOnlyList<ListedFile> files, Start start, CaptureLimits limits)
{
    /// <summary>Let go of at the end, with all bytes that nobody else holds.</summary>
    private IReadOnlyList<ListedFile> _files = files;
    private readonly ReadState _state = new();
    private readonly FilesSteps<Exception> _steps = new(files.Count, start);
    private CaptureFileReader? _file;

    /// <summary>The number of the last event that the program has been given.</summary>
    private long? _lastGiven;
    private bool _ended;

    /// <summary>The events, after <see cref="PartitionItem.Events"/>. The next call of <see cref="Read"/> changes the list.</summary>
    public List<EventHubsEvent> Events => _state.Events;

    /// <summary>The gap, after <see cref="PartitionItem.Gap"/>.</summary>
    public Gap Gap { get; private set; }

    /// <summary>Why the read ended, after <see cref="PartitionItem.Failed"/>.</summary>
    public FilesFailure? Failure { get; private set; }

    /// <summary>Goes on to the next item. After an exception or <see cref="PartitionItem.Failed"/>, the read is at its end.</summary>
    /// <exception cref="CaptureFormatException">A file cannot be read, or not to its end. The good events before the fault have come out.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    public PartitionItem Read()
    {
        if (_ended)
        {
            return PartitionItem.End;
        }
        // It stays so if an exception of any kind ends the read.
        _ended = true;
        try
        {
            PartitionItem item = ReadOn();
            _ended = item is PartitionItem.End or PartitionItem.Failed;
            return item;
        }
        finally
        {
            if (_ended)
            {
                // A program can keep this reader for long.
                _file = null;
                _files = [];
                _state.Release();
            }
        }
    }

    /// <exception cref="CaptureFormatException">A file cannot be read, or not to its end.</exception>
    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private PartitionItem ReadOn()
    {
        if (_steps.Step is FilesStep.GiveGap or FilesStep.GiveEvents)
        {
            // The program has it by now, or it would not ask for more.
            _steps.GoOn();
        }
        while (true)
        {
            switch (_steps.Step)
            {
                case FilesStep.OpenFile:
                    Open(_files[_steps.File]);
                    break;
                case FilesStep.NextBlock:
                    ReadBlock();
                    break;
                case FilesStep.GiveGap:
                    Gap = _steps.Gap;
                    return PartitionItem.Gap;
                case FilesStep.GiveEvents:
                    _state.Resolver.MakeEvents(
                        _state.Stored.Events,
                        Events,
                        _steps.Count,
                        _steps.GreatestBefore,
                        _steps.First
                    );
                    _lastGiven = Events[^1].SequenceNumber;
                    return PartitionItem.Events;
                case FilesStep.End:
                    return PartitionItem.End;
                default:
                    return Fail();
            }
        }
    }

    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private void Open(ListedFile file)
    {
        _file = null;
        if (_steps.Failure is not null)
        {
            // The search for a new start needs no memory of the failed file, and the block that failed can have taken much.
            _state.Release();
        }
        try
        {
            _file = file.Open(limits, _state);
        }
        catch (Exception fault) when (fault is CaptureFormatException or OutOfMemoryException)
        {
            _steps.Fails(FilesErrors.KindOf(fault), fault);
            return;
        }
        if (_file is null)
        {
            _steps.Fails(
                file.Why is Unavailable.InArchiveTier ? FailureKind.InArchiveTier : FailureKind.ChangedOrGone,
                error: null
            );
            return;
        }
        _steps.Opened();
    }

    /// <exception cref="OutOfMemoryException">There is not enough memory.</exception>
    private void ReadBlock()
    {
        bool isThere;
        try
        {
            isThere = _file is not null && _file.ReadStored();
        }
        catch (Exception fault) when (fault is CaptureFormatException or OutOfMemoryException)
        {
            _steps.Fails(FilesErrors.KindOf(fault), fault);
            return;
        }
        if (isThere)
        {
            _steps.Block(new StoredBlock(_state.Stored.Events), _file?.BlockOffset ?? 0);
        }
        else
        {
            _steps.EndOfFile();
        }
    }

    /// <summary>Ends the read with what the steps say, and with the last event that the program has had.</summary>
    /// <exception cref="CaptureFormatException">A file that is there cannot be read.</exception>
    private PartitionItem Fail()
    {
        if (_steps.NotFound is OffsetSearch search)
        {
            Failure = NotFoundIn(search);
            return PartitionItem.Failed;
        }
        FilesFault<Exception> failure = _steps.Failure.GetValueOrDefault();
        ListedFile file = _files[failure.File];
        if (
            (
                FilesErrors.Of(failure, failure.Error as CaptureFormatException, file.Name, _lastGiven) ?? failure.Error
            ) is
            { } error
        )
        {
            ExceptionDispatchInfo.Throw(error);
        }
        Failure = FilesFailure.OfFile(file.Name, file.Why.GetValueOrDefault(), _lastGiven) with
        {
            NewStart = FilesErrors.NewStartOf(failure, _lastGiven),
        };
        return PartitionItem.Failed;
    }

    /// <summary>The offset is in none of the files that could be read.</summary>
    private FilesFailure NotFoundIn(OffsetSearch search)
    {
        List<string> names = new(search.Unread.Length);
        foreach (int place in search.Unread)
        {
            names.Add(_files[place].Name);
        }
        return FilesFailure.OffsetNotFound(names, search.UnreadCount, search.OtherNumber);
    }
}
