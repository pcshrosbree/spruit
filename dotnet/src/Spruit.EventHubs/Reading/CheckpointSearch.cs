using System.Runtime.InteropServices;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>What the search for a checkpoint's event needs next, or how it ends.</summary>
internal enum CheckpointStep
{
    /// <summary>The file at <see cref="CheckpointDecision{TError}.File"/>, from its beginning.</summary>
    AskForFile,

    /// <summary>The read goes on at the checkpoint's event, or right behind it.</summary>
    AtCheckpoint,

    /// <summary>The files have gone past the checkpoint's event. The read goes on at the first event with a greater number.</summary>
    AtLaterEvent,

    /// <summary>The files end before the checkpoint's event.</summary>
    AtEnd,

    /// <summary>The files hold another event under the checkpoint's number.</summary>
    Mismatch,

    /// <summary>The files show another history of the partition (decision 0097).</summary>
    OtherHistory,

    /// <summary>A file that can hold the event cannot be read, or an event in it cannot be used.</summary>
    Failed,
}

/// <summary>Why the search needs a file.</summary>
internal enum CheckpointAsk
{
    /// <summary>For the first look, which goes by the numbers.</summary>
    FirstLook,

    /// <summary>For something else that nobody has asked for yet.</summary>
    Ordinary,

    /// <summary>Its request had failed in the first look, and it can still be the file at which the way forward begins.</summary>
    AgainGoingBack,

    /// <summary>It is the file's one turn on the way forward or behind it: a request for what is needed has failed.</summary>
    Turn,
}

/// <summary>What follows from all that is known of the files.</summary>
/// <param name="Step">What comes next.</param>
/// <param name="File">The file that is needed, or the one with the event.</param>
/// <param name="Block">Where the event's block is in the file, in the words of whoever told it.</param>
/// <param name="Place">The event's place in its block.</param>
/// <param name="Gap">The reason of the gap item that comes first. Null for none.</param>
/// <param name="Found">The event that does not fit the checkpoint. Null if it shows another history and is no longer known. Then it is in the file.</param>
/// <param name="Fault">What ends the read.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct CheckpointDecision<TError>(
    CheckpointStep Step,
    int File = 0,
    long Block = 0,
    int Place = 0,
    GapReason? Gap = null,
    Reference? Found = null,
    FilesFault<TError>? Fault = null
)
    where TError : class
{
    /// <summary>The read goes on at an event. Its block may have to be read once more.</summary>
    public bool IsAtEvent => Step is CheckpointStep.AtCheckpoint or CheckpointStep.AtLaterEvent;

    /// <summary>
    /// The search would say that the checkpoint's event is missing, or end with a fault. A later file that has not answered can still show otherwise
    /// (decision 0134).
    /// </summary>
    public bool CanBeUntrue =>
        Step is CheckpointStep.Failed or CheckpointStep.Mismatch or CheckpointStep.OtherHistory
        || Gap is GapReason.FilesPositionMissing or GapReason.FileUnreadable;

    /// <summary>Why the file is needed.</summary>
    public CheckpointAsk Ask { get; init; }

    /// <summary>Where the event that was found stands in the partition. Null if its number or time can't be used.</summary>
    public EventPosition? FoundAt { get; init; }

    /// <summary>A file that can hold the checkpoint's event can't be read: it is damaged, or in the archive tier.</summary>
    public bool IsPastUnreadable { get; init; }

    /// <summary>The event with a greater number than the checkpoint's to which the way forward has come. Null if there is none.</summary>
    public EventFields? Next { get; init; }
}

/// <summary>How the search for a checkpoint's event has ended, for a read that also asks the hub (decision 0177).</summary>
/// <param name="Step">The end.</param>
/// <param name="File">The file with the event at which the search has ended: the checkpoint's, a later one, or one that doesn't fit it. Without such an event, it says nothing.</param>
/// <param name="Next">The first event with a greater number, whether it can be used or not. Null if there is none.</param>
/// <param name="IsPastUnreadable">A file that can hold the checkpoint's event can't be read, and nothing else is wrong.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct CheckpointEnd(CheckpointStep Step, int File, EventFields? Next, bool IsPastUnreadable)
{
    /// <summary>The files don't have the checkpoint's event, and nothing in them ends the read for that alone. So the hub decides.</summary>
    public bool IsForTheHub =>
        Step is CheckpointStep.AtEnd or CheckpointStep.AtLaterEvent
        || (Step is CheckpointStep.Failed && (Next is not null || IsPastUnreadable));

    /// <summary>That event, if all three fields can be used. Otherwise it is never held against another one (ITEM-18, "A mismatch").</summary>
    public Reference? SoundNext =>
        Next is { Position: { } position } next && next.FaultBehind(last: null) is null
            ? new Reference(position, next.Offset)
            : null;
}

/// <summary>
/// Looks for the event that a checkpoint names (ITEM-19, "The search for a checkpoint's event"). It keeps a few facts of each file, and <see cref="Decide"/> says
/// what follows from them. It asks nobody and has no clock.
/// </summary>
/// <remarks>
/// A file is looked through from its first event to the first one with the checkpoint's number or a greater one. What that has brought is known from then on,
/// so no file is asked for twice for the same thing. Most files take two bytes here. Only one with such an event, or with a fault that came with more than its
/// kind, takes an object.
/// <para>
/// A file whose request has failed counts as not heard from yet (decision 0134). If it answers later, the search is worked out anew, from what is known by then.
/// </para>
/// </remarks>
/// <typeparam name="TError">What is known of a failure. It is only carried.</typeparam>
/// <param name="files">How many files the list has.</param>
/// <param name="resume">The checkpoint.</param>
internal sealed class CheckpointSearch<TError>(int files, Start.Resume resume)
    where TError : class
{
    /// <summary>
    /// An event with a lower number than the checkpoint's shows another history if it is later by more than this, in ticks (decision 0097).
    /// </summary>
    private const long AnotherHistory = 10 * TimeSpan.TicksPerSecond;

    /// <summary>What is known of a file: how it begins, and three things beside it.</summary>
    [Flags]
    private enum Facts : ushort
    {
        /// <summary>Nobody has asked yet.</summary>
        Unknown = 0,

        /// <summary>Its first event has the checkpoint's number or a lower one, and is not later. A time that cannot be used counts as not later.</summary>
        UpTo = 1,

        /// <summary>The number is such a one, but the event is later than the checkpoint's.</summary>
        UpToButLater = 2,

        /// <summary>Its first event has a greater number.</summary>
        Beyond = 3,

        /// <summary>It has no event.</summary>
        Empty = 4,

        /// <summary>It has changed or gone, and no event of it has come.</summary>
        ChangedOrGone = 5,

        /// <summary>It is in the archive tier.</summary>
        InArchiveTier = 6,

        /// <summary>It has another fault before its first event.</summary>
        AtFault = 7,

        /// <summary>It has been looked through, as far as the search needs it.</summary>
        LookedThrough = 8,

        /// <summary>An event in it shows another history.</summary>
        HasOtherHistory = 16,

        /// <summary>There is more to say. It stands in <see cref="_details"/>.</summary>
        HasDetails = 32,

        /// <summary>The last request for something of it has failed, and it has not brought that since.</summary>
        HasFailed = 64,

        /// <summary>One failed in the first look.</summary>
        HasFailedInFirstLook = 128,

        /// <summary>It has been asked for again on a way back.</summary>
        HasGoneBack = 256,

        /// <summary>It has had its turn.</summary>
        HasHadTurn = 512,
    }

    /// <summary>The bits that say how a file begins. The first seven values above are numbers in them, and not bits of their own.</summary>
    private const Facts HowItBegins = Facts.UpTo | Facts.UpToButLater | Facts.Empty;

    /// <summary>The first event of a file with the checkpoint's number or a greater one.</summary>
    private enum Stop
    {
        /// <summary>There is none, as far as anybody knows.</summary>
        None,

        /// <summary>The checkpoint's event.</summary>
        Exact,

        /// <summary>Only its offset is another one, so it is probably the checkpoint's (decision 0098).</summary>
        Probable,

        /// <summary>Another event with the same number.</summary>
        OtherEvent,

        /// <summary>An event with the same number whose time or offset cannot be used.</summary>
        CannotBeUsed,

        /// <summary>An event with a greater number.</summary>
        Later,

        /// <summary>One with a greater number between which and the checkpoint's nothing can be missing.</summary>
        Next,
    }

    /// <summary>What a look through a file has brought, apart from the usual.</summary>
    private sealed class Details
    {
        public Stop Stop { get; set; }

        public long Block { get; set; }

        public int Place { get; set; }

        /// <summary>Where the event of the stop stands in the partition. Null if its number or time can't be used.</summary>
        public EventPosition? Position { get; set; }

        /// <summary>That event, as it is stored.</summary>
        public EventFields Fields { get; set; }

        /// <summary>The other event, if the stop is one.</summary>
        public Reference? Other { get; set; }

        /// <summary>
        /// What is wrong with the event, if it is the checkpoint's or the next one and cannot be used. Every fault of the first two groups goes before it, and before
        /// that of the next one another history too.
        /// </summary>
        public FilesFault<TError>? Unusable { get; set; }

        /// <summary>A number did not rise before the stop. No event behind it is the checkpoint's then.</summary>
        public bool HasFallen { get; set; }

        /// <summary>Of the file's faults, the one that decides.</summary>
        public FilesFault<TError>? Fault { get; set; }
    }

    /// <summary>Where the read is to go on.</summary>
    public Start.Resume Checkpoint => resume;

    private readonly Reference _wanted = resume.Event;
    private readonly long _number = resume.Event.Position.SequenceNumber;
    private readonly Facts[] _facts = new Facts[files];
    private readonly Dictionary<int, Details> _details = [];

    /// <summary>The first event that shows another history, and its file. One is enough, and its offset can be large.</summary>
    private Reference? _otherHistory;
    private int _otherHistoryIn;

    /// <summary>
    /// Of the files on the way forward and behind it that have failed in their turn, the first one, with its last error, but for the one below. One is enough:
    /// the turns go from the first file to the last. If a file that answers moves the beginning, it lies behind all that have failed so far, and rules them out.
    /// </summary>
    private FilesFault<TError>? _failedAgain;

    /// <summary>
    /// The same for the file that the first look has chosen, if its beginning had come and the rest is missing. Behind the way forward, only that look needs the
    /// rest. If it chooses a later file after all, this error counts no longer (decision 0134, point 1).
    /// </summary>
    private FilesFault<TError>? _chosenFailedAgain;

    /// <summary>Why the file that is open was asked for.</summary>
    private CheckpointAsk _ask;

    /// <summary>
    /// How far each part of the search has come. What lies behind is settled, so a list with many files is gone through once for each part and not once
    /// for each file. If a file answers late, all of it begins anew.
    /// </summary>
    [StructLayout(LayoutKind.Auto)]
    private struct Progress(int files)
    {
        public int FirstLook = files - 1;
        public int AskedAgain = files - 1;
        public int SecondLook = files - 1;
        public int? WayForward;
        public int? Behind;

        /// <summary>A number did not rise on the way forward.</summary>
        public bool HasFallen;

        /// <summary>The first file on the way forward with an event of another history.</summary>
        public int? FirstOtherHistory;

        /// <summary>Of the faults on the way forward, the one that decides.</summary>
        public FilesFault<TError>? Fault;
    }

    private Progress _soFar = new(files);

    /// <summary>The number of the event before, in the file that is open. Null at its first one.</summary>
    private long? _last;

    /// <summary>The file that <see cref="Decide"/> has named is asked for now, from its beginning.</summary>
    public void Asks(int file, CheckpointAsk ask)
    {
        _ask = ask;
        _facts[file] |= ask switch
        {
            CheckpointAsk.AgainGoingBack => Facts.HasGoneBack,
            CheckpointAsk.Turn => Facts.HasHadTurn,
            _ => Facts.Unknown,
        };
    }

    /// <summary>The numbers have to rise inside a file, and not from one to the next.</summary>
    public void BeginFile() => _last = null;

    /// <summary>A block of the file has come. It has an event.</summary>
    /// <param name="file">The place of the file in the list.</param>
    /// <param name="events">The events.</param>
    /// <param name="block">Where it is in the file. It is only carried.</param>
    /// <returns>Whether the search needs the next block of this file. Otherwise <see cref="Decide"/> says what comes.</returns>
    public bool Look<TEvents>(int file, TEvents events, long block)
        where TEvents : struct, IBlockEvents
    {
        if (BeginningOf(file) is Facts.Unknown)
        {
            _facts[file] |= BeginningWith(events[0]);
            HasAnswered(file);
            if (BeginningOf(file) is Facts.UpTo)
            {
                RuleOutBefore(file);
            }
            if (!IsStillNeeded(file))
            {
                return false;
            }
            // The file is needed for more than its beginning, and this block is the first with an event.
        }
        bool hasFallenHere = false;
        for (int place = 0; place < events.Count; place++)
        {
            EventFields found = events[place];
            if (!EventFields.Rises(found.Number, _last) && !(DetailsOf(file)?.HasFallen ?? false))
            {
                EventAtFault fall = new(block, place, found.Number, EventFault.SequenceNumberNotRising);
                NewDetailsOf(file).HasFallen = true;
                hasFallenHere = true;
                Meet(new FilesFault<TError>(file, FailureKind.CannotBeUsed, Error: null, fall));
            }
            if (found.Number >= _number)
            {
                StopAt(file, found, block, place);
                return false;
            }
            if (IsTooLate(found))
            {
                MeetOtherHistory(file, found);
            }
            _last = found.Number;
        }
        if (!hasFallenHere)
        {
            return true;
        }
        // Nobody had known of that, so this block is one that a failed request had left open.
        HasAnswered(file);
        return IsStillNeeded(file);
    }

    /// <summary>Whether the next block of the file that is open is what the search needs now.</summary>
    private bool IsStillNeeded(int file)
    {
        if (Decide() is not { Step: CheckpointStep.AskForFile } next || next.File != file)
        {
            return false;
        }
        if (_ask is CheckpointAsk.FirstLook)
        {
            // From here on, it can be for the way forward. A request that fails then is none of the first look.
            _ask = next.Ask;
        }
        return true;
    }

    /// <summary>
    /// Whether the search, as far as it is worked out now, still needs a byte of this file that has not come. Only then can it be asked for, and only then does it
    /// count that its request has failed (decision 0134, point 1).
    /// </summary>
    private bool IsNeeded(int file)
    {
        if (Has(file, Facts.LookedThrough))
        {
            return false;
        }
        // Each look needs the beginning of a file. What the way forward needs, it asks for by itself.
        if (BeginningOf(file) is Facts.Unknown)
        {
            return true;
        }
        // The first look needs the rest of the file that it chooses. Once a number has fallen there, no event behind that is the checkpoint's.
        return file == _soFar.FirstLook
            && BeginningOf(file) is Facts.UpTo or Facts.UpToButLater
            && DetailsOf(file) is not { HasFallen: true };
    }

    /// <summary>The file has no more blocks.</summary>
    public void EndOfFile(int file)
    {
        if (BeginningOf(file) is Facts.Unknown)
        {
            _facts[file] |= Facts.Empty;
        }
        LooksNoFurther(file);
    }

    /// <summary>The file cannot be opened, or its next block cannot be read. What had come before still counts.</summary>
    public void Fails(FilesFault<TError> fault)
    {
        int file = fault.File;
        if (fault.Kind is FailureKind.RequestFailed)
        {
            FailsForNow(fault);
            return;
        }
        if (BeginningOf(file) is Facts.Unknown)
        {
            // Many files of a list can be in the archive tier. If nothing else was told of them, a byte says it all.
            _facts[file] |= fault switch
            {
                { Kind: FailureKind.ChangedOrGone, Error: null } => Facts.ChangedOrGone,
                { Kind: FailureKind.InArchiveTier, Error: null } => Facts.InArchiveTier,
                _ => Facts.AtFault,
            };
        }
        if (BeginningOf(file) is not (Facts.ChangedOrGone or Facts.InArchiveTier))
        {
            Meet(fault);
        }
        LooksNoFurther(file);
    }

    /// <summary>A request has failed that another try could have helped. The file can still answer when it is asked for again.</summary>
    private void FailsForNow(FilesFault<TError> fault)
    {
        int file = fault.File;
        _facts[file] |= Facts.HasFailed;
        if (_ask is CheckpointAsk.FirstLook)
        {
            _facts[file] |= Facts.HasFailedInFirstLook;
        }
        if (!Has(file, Facts.HasHadTurn))
        {
            return;
        }
        if (file == _soFar.FirstLook)
        {
            _chosenFailedAgain = fault;
        }
        else
        {
            _failedAgain ??= fault;
        }
    }

    private void LooksNoFurther(int file)
    {
        _facts[file] |= Facts.LookedThrough;
        HasAnswered(file);
    }

    /// <summary>
    /// The way forward begins at this file or behind it. What was met before it counts no longer. That is so from this moment on: the same file can fail before it has
    /// brought the rest, or show another history, and then that is the first one.
    /// </summary>
    private void RuleOutBefore(int file)
    {
        _failedAgain = _failedAgain?.File < file ? null : _failedAgain;
        _chosenFailedAgain = _chosenFailedAgain?.File < file ? null : _chosenFailedAgain;
        _otherHistory = _otherHistoryIn < file ? null : _otherHistory;
        // An offset has no limit but that of its block, so none may stay for each file that a late answer rules out.
        foreach (int known in _details.Keys)
        {
            if (known < file)
            {
                _details.Remove(known);
                _facts[known] &= ~Facts.HasDetails;
            }
        }
    }

    /// <summary>The file has brought what a failed request had left open. All that follows from the facts is worked out anew.</summary>
    private void HasAnswered(int file)
    {
        if (!Has(file, Facts.HasFailed))
        {
            return;
        }
        _facts[file] &= ~Facts.HasFailed;
        _soFar = new Progress(files);
    }

    /// <summary>
    /// What follows from what is known. It changes nothing of that, so it gives the same if it is asked twice.
    /// </summary>
    public CheckpointDecision<TError> Decide()
    {
        // The last file that begins up to the checkpoint's number. By the numbers, the event should be there.
        for (; _soFar.FirstLook >= 0; _soFar.FirstLook--)
        {
            Facts begins = BeginningOf(_soFar.FirstLook);
            bool begin = begins is Facts.UpTo or Facts.UpToButLater;
            if (IsNeeded(_soFar.FirstLook) && !Has(_soFar.FirstLook, Facts.HasFailed))
            {
                return Needs(_soFar.FirstLook, CheckpointAsk.FirstLook);
            }
            if (begin)
            {
                if (DetailsOf(_soFar.FirstLook) is { Stop: Stop.Exact, HasFallen: false } found)
                {
                    return new(CheckpointStep.AtCheckpoint, _soFar.FirstLook, found.Block, found.Place)
                    {
                        FoundAt = found.Position,
                    };
                }
                break;
            }
        }
        // It has not found the event. Those whose request failed on that way get another one, from the last file down to that one.
        for (; _soFar.AskedAgain >= Math.Max(_soFar.FirstLook, 0); _soFar.AskedAgain--)
        {
            if (CanGoBackTo(_soFar.AskedAgain))
            {
                return Needs(_soFar.AskedAgain, CheckpointAsk.AgainGoingBack);
            }
        }
        // The last one that does not begin too late for the event either.
        for (; _soFar.SecondLook >= 0; _soFar.SecondLook--)
        {
            Facts begins = BeginningOf(_soFar.SecondLook);
            if (begins is Facts.UpTo)
            {
                break;
            }
            if (begins is Facts.Unknown && !Has(_soFar.SecondLook, Facts.HasFailed))
            {
                return Needs(_soFar.SecondLook, CheckpointAsk.Ordinary);
            }
            if (begins is Facts.Unknown && CanGoBackTo(_soFar.SecondLook))
            {
                return Needs(_soFar.SecondLook, CheckpointAsk.AgainGoingBack);
            }
        }
        return GoForward(Math.Max(_soFar.SecondLook, 0));
    }

    /// <summary>Goes from this file to the first event with the checkpoint's number or a greater one.</summary>
    private CheckpointDecision<TError> GoForward(int from)
    {
        for (int file = _soFar.WayForward ?? from; file < files; file++)
        {
            _soFar.WayForward = file;
            bool isLookedThrough = Has(file, Facts.LookedThrough);
            if (!isLookedThrough && !Has(file, Facts.HasFailed))
            {
                return Needs(file, CheckpointAsk.Ordinary);
            }
            if (!isLookedThrough && !Has(file, Facts.HasHadTurn))
            {
                return Needs(file, CheckpointAsk.Turn);
            }
            Details? details = DetailsOf(file);
            // Each of these stays as it is if the same file is gone through once more.
            _soFar.HasFallen |= details?.HasFallen ?? false;
            _soFar.FirstOtherHistory ??= Has(file, Facts.HasOtherHistory) ? file : null;
            _soFar.Fault = Deciding(_soFar.Fault, details?.Fault ?? FaultOf(file));
            if (!isLookedThrough)
            {
                if (_chosenFailedAgain?.File == file)
                {
                    // Its rest is needed here, whatever the first look chooses later.
                    _failedAgain = FirstOf(_failedAgain, _chosenFailedAgain);
                }
                // If this isn't the first one that has failed in its turn, that one goes before it.
                _soFar.Fault = Deciding(_soFar.Fault, _failedAgain);
            }
            if (details is { Stop: not Stop.None })
            {
                return AskBehind(file, EndAt(file, details));
            }
        }
        _soFar.WayForward = files;
        return EndBehindAll();
    }

    /// <summary>
    /// Before the search says that something is missing, or ends with a fault, each later file that has not answered gets its turn. If one has failed again and
    /// none rules it out, its error comes: the event can be in it.
    /// </summary>
    /// <param name="file">The last file on the way forward.</param>
    /// <param name="end">How the search would end.</param>
    private CheckpointDecision<TError> AskBehind(int file, CheckpointDecision<TError> end)
    {
        if (!end.CanBeUntrue)
        {
            return end;
        }
        for (int behind = _soFar.Behind ?? file + 1; behind < files; behind++)
        {
            _soFar.Behind = behind;
            if (IsNeeded(behind) && Has(behind, Facts.HasFailed) && !Has(behind, Facts.HasHadTurn))
            {
                return Needs(behind, CheckpointAsk.Turn);
            }
        }
        _soFar.Behind = files;
        FilesFault<TError>? failed =
            _chosenFailedAgain is { } chosen && IsNeeded(chosen.File)
                ? FirstOf(_failedAgain, _chosenFailedAgain)
                : _failedAgain;
        return failed is null ? end : new(CheckpointStep.Failed, Fault: Deciding(_soFar.Fault, failed));
    }

    /// <summary>The one of the two whose file comes first in the list.</summary>
    private static FilesFault<TError>? FirstOf(FilesFault<TError>? one, FilesFault<TError>? other) =>
        one is null || other?.File < one.Value.File ? other : one;

    /// <summary>The way forward has come to the end of the list.</summary>
    private CheckpointDecision<TError> EndBehindAll()
    {
        if (EndsAnyway(found: null) is { } end)
        {
            return end;
        }
        if (_soFar.Fault is null)
        {
            return new(CheckpointStep.AtEnd);
        }
        return resume.PastUnreadable
            ? new(CheckpointStep.AtEnd, Gap: GapReason.FileUnreadable)
            : new(CheckpointStep.Failed, Fault: _soFar.Fault) { IsPastUnreadable = true };
    }

    /// <summary>The way forward has come to an event with the checkpoint's number or a greater one. The first line that applies counts.</summary>
    private CheckpointDecision<TError> EndAt(int file, Details found)
    {
        CheckpointDecision<TError> at = new(CheckpointStep.AtLaterEvent, file, found.Block, found.Place)
        {
            FoundAt = found.Position,
            Next = found.Fields,
            // Every other fault ends the search below.
            IsPastUnreadable = _soFar.Fault is not null,
        };
        if (found.Stop is Stop.Exact or Stop.Probable && !_soFar.HasFallen)
        {
            return at with
            {
                Step = CheckpointStep.AtCheckpoint,
                Gap = found.Stop is Stop.Probable ? GapReason.PositionUnproven : null,
            };
        }
        if (EndsAnyway(found) is { } end)
        {
            return end.Step is CheckpointStep.Mismatch ? end with { File = file } : end;
        }
        if (found.Stop is Stop.Next)
        {
            // No number fits between the two events, whatever the files hold that cannot be read. But the read can't begin with an event that can't be used.
            return found.Unusable is { } unusable ? at with { Step = CheckpointStep.Failed, Fault = unusable } : at;
        }
        if (_soFar.Fault is null)
        {
            return at with { Gap = GapReason.FilesPositionMissing };
        }
        return resume.PastUnreadable
            ? at with
            {
                Gap = GapReason.FileUnreadable,
            }
            : at with
            {
                Step = CheckpointStep.Failed,
                Fault = _soFar.Fault,
            };
    }

    /// <summary>Whether something was met that ends every resume without the checkpoint's event.</summary>
    /// <param name="found">What is known of the file with the stop. Null if there is none.</param>
    private CheckpointDecision<TError>? EndsAnyway(Details? found)
    {
        if (_soFar.Fault is { } fault && FaultGroups.Of(fault.Kind) is not FaultGroup.CannotBeRead)
        {
            return new(CheckpointStep.Failed, Fault: fault);
        }
        if (found is { Other: { } other })
        {
            return new(CheckpointStep.Mismatch, Found: other);
        }
        if (found is { Stop: Stop.CannotBeUsed, Unusable: { } unusable })
        {
            return new(CheckpointStep.Failed, Fault: unusable);
        }
        return _soFar.FirstOtherHistory is int file
            ? new(CheckpointStep.OtherHistory, file, Found: file == _otherHistoryIn ? _otherHistory : null)
            : null;
    }

    private static CheckpointDecision<TError> Needs(int file, CheckpointAsk ask) =>
        new(CheckpointStep.AskForFile, file) { Ask = ask };

    /// <summary>Whether an event was met in this file that can't be used.</summary>
    public bool HasMetUnusable(int file) =>
        DetailsOf(file) is { Unusable: not null } or { Fault.Kind: FailureKind.CannotBeUsed };

    private bool Has(int file, Facts fact) => (_facts[file] & fact) is not Facts.Unknown;

    /// <summary>
    /// Its request failed in the first look, and it has not been asked for on a way back since. A file that has had its turn without that lies before all that
    /// a way back still comes to, or has begun.
    /// </summary>
    private bool CanGoBackTo(int file) =>
        (_facts[file] & (Facts.HasFailed | Facts.HasFailedInFirstLook | Facts.HasGoneBack))
            is (Facts.HasFailed | Facts.HasFailedInFirstLook);

    private Facts BeginningOf(int file) => _facts[file] & HowItBegins;

    private Details? DetailsOf(int file) => Has(file, Facts.HasDetails) ? _details[file] : null;

    private Details NewDetailsOf(int file)
    {
        if (DetailsOf(file) is { } known)
        {
            return known;
        }
        Details details = new();
        _details.Add(file, details);
        _facts[file] |= Facts.HasDetails;
        return details;
    }

    private Facts BeginningWith(EventFields first) =>
        first.Number > _number ? Facts.Beyond
        : first.Time > _wanted.Position.EnqueuedTime ? Facts.UpToButLater
        : Facts.UpTo;

    private void StopAt(int file, EventFields found, long block, int place)
    {
        Details details = NewDetailsOf(file);
        details.Block = block;
        details.Place = place;
        details.Position = found.Position;
        details.Fields = found;
        details.Stop = StopOf(found);
        if (details.Stop is Stop.OtherEvent && found.Position is EventPosition position)
        {
            details.Other = new Reference(position, found.Offset);
        }
        else if (details.Stop is Stop.CannotBeUsed or Stop.Next && found.FaultBehind(last: null) is EventFault fault)
        {
            details.Unusable = new FilesFault<TError>(
                file,
                FailureKind.CannotBeUsed,
                Error: null,
                new EventAtFault(block, place, found.Number, fault)
            );
        }
        LooksNoFurther(file);
    }

    private Stop StopOf(EventFields found)
    {
        if (found.Number > _number)
        {
            return _last is null && resume.IsFollowedBy(found.Number) ? Stop.Next : Stop.Later;
        }
        if (found.FaultBehind(last: null) is not null)
        {
            return Stop.CannotBeUsed;
        }
        // Whole milliseconds: a checkpoint can hold a finer time than an event (ITEM-18, "A probable match").
        return found.Time?.ToUnixTimeMilliseconds() != _wanted.Position.EnqueuedTime.ToUnixTimeMilliseconds()
                ? Stop.OtherEvent
            : string.Equals(found.Offset, _wanted.Offset, StringComparison.Ordinal) ? Stop.Exact
            : Stop.Probable;
    }

    /// <summary>Whether an event with a lower number shows another history. A field that cannot be used shows nothing.</summary>
    private bool IsTooLate(EventFields found) =>
        found.Time?.UtcTicks - _wanted.Position.EnqueuedTime.UtcTicks > AnotherHistory && found.Offset.Length > 0;

    /// <summary>
    /// The first such event in the list counts, so the one in the first file is kept. If a late answer moves the beginning behind that file, the first one from
    /// there on can be one that was not kept.
    /// </summary>
    private void MeetOtherHistory(int file, EventFields found)
    {
        _facts[file] |= Facts.HasOtherHistory;
        if ((_otherHistory is null || file < _otherHistoryIn) && found.Position is EventPosition position)
        {
            _otherHistory = new Reference(position, found.Offset);
            _otherHistoryIn = file;
        }
    }

    /// <summary>
    /// The first event of this block that shows another history. Null if none does. The file is known to have one, and it lies before any event with the
    /// checkpoint's number or a greater one.
    /// </summary>
    public Reference? OtherHistoryIn<TEvents>(TEvents events)
        where TEvents : struct, IBlockEvents
    {
        for (int place = 0; place < events.Count; place++)
        {
            EventFields found = events[place];
            if (IsTooLate(found) && found.Position is EventPosition position)
            {
                return new Reference(position, found.Offset);
            }
        }
        return null;
    }

    private void Meet(FilesFault<TError> fault)
    {
        Details details = NewDetailsOf(fault.File);
        details.Fault = Deciding(details.Fault, fault);
    }

    /// <summary>The fault of a file of which nothing but its kind is known. Null if it has none.</summary>
    private FilesFault<TError>? FaultOf(int file) =>
        BeginningOf(file) switch
        {
            Facts.ChangedOrGone => new(file, FailureKind.ChangedOrGone, Error: null, Event: null),
            Facts.InArchiveTier => new(file, FailureKind.InArchiveTier, Error: null, Event: null),
            _ => null,
        };

    /// <summary>Of two faults, the one that decides. The first one was met first, and stays if both are of one group (decision 0076, point 9).</summary>
    private static FilesFault<TError>? Deciding(FilesFault<TError>? known, FilesFault<TError>? later) =>
        known is not { } first ? later
        : later is { } second && FaultGroups.Of(second.Kind) < FaultGroups.Of(first.Kind) ? later
        : known;
}
