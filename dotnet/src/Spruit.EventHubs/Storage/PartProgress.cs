using System.Diagnostics.CodeAnalysis;

namespace Spruit.EventHubs.Storage;

/// <summary>What a read of an answer's body has brought to its try.</summary>
internal enum PartRead
{
    /// <summary>Its bytes are in their place. The next read can begin.</summary>
    GoOn,

    /// <summary>All bytes are there, and so is the end of the answer.</summary>
    Whole,

    /// <summary>The answer is over, and bytes are missing.</summary>
    TooShort,

    /// <summary>There is a byte behind the last one that was asked for.</summary>
    TooLong,

    /// <summary>The try is over. What was read is dropped.</summary>
    TooLate,
}

/// <summary>
/// How far one part of a file has come, over all tries of its request. A try that is given up can still be reading. So each reads into a piece of
/// memory of its own, and only the one that is open copies from there.
/// </summary>
/// <remarks>
/// All is decided under one lock: whether a try is open, whether a read may begin, whether a piece is free, and which bytes count. It waits for nothing,
/// and knows neither storage nor a clock.
/// </remarks>
internal sealed class PartProgress : IAsyncDisposable
{
    /// <summary>A piece is no longer than this. A part can be much longer.</summary>
    public const int LongestPiece = 64 * 1024;

    /// <summary>One for the try that is open, and one for a former try whose read has not ended yet.</summary>
    private const int Pieces = 2;

    private readonly Lock _gate = new();
    private readonly int _length;
    private readonly Piece[] _pieces = new Piece[Pieces];

    /// <summary>Where the part goes. Empty once the request is over: a read that has not ended by then must not keep the caller's memory alive.</summary>
    private Memory<byte> _part;

    /// <summary>The bytes from the start that count for good.</summary>
    private int _settled;

    /// <summary>The piece for the next try.</summary>
    private Piece? _prepared;
    private Try? _open;
    private Try? _last;

    /// <summary>Somebody waits for a piece.</summary>
    private TaskCompletionSource? _waits;

    /// <param name="part">Where the part goes, with just its length. Nobody else uses it until the request is over.</param>
    /// <exception cref="ArgumentOutOfRangeException">It has no byte.</exception>
    public PartProgress(Memory<byte> part)
    {
        if (part.IsEmpty)
        {
            throw new ArgumentOutOfRangeException(nameof(part), "A part has at least one byte.");
        }
        _part = part;
        _length = part.Length;
        for (int i = 0; i < Pieces; i++)
        {
            _pieces[i] = new Piece(Math.Min(part.Length, LongestPiece));
        }
    }

    /// <summary>So many bytes from the start count. What stands behind them means nothing.</summary>
    public int BytesFromTheStart
    {
        get
        {
            lock (_gate)
            {
                return _settled;
            }
        }
    }

    /// <summary>The try that began last. It can be over.</summary>
    /// <exception cref="InvalidOperationException">None has begun.</exception>
    public Try Current
    {
        get
        {
            lock (_gate)
            {
                return _last ?? throw new InvalidOperationException("No try has begun.");
            }
        }
    }

    /// <summary>Takes a piece for the next try. If one is held for it already, that one stays.</summary>
    /// <param name="free">If there is none: is over when it is worth asking again.</param>
    public bool TryTakePiece([NotNullWhen(false)] out Task? free)
    {
        lock (_gate)
        {
            _prepared ??= Free();
            if (_prepared is null)
            {
                // Whoever gives a piece back must not go on with the waiting request.
                _waits ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                free = _waits.Task;
                return false;
            }
            _prepared.IsHeld = true;
            free = null;
            return true;
        }
    }

    /// <summary>Opens a try. It goes on behind the bytes that count.</summary>
    /// <exception cref="InvalidOperationException">No piece is held for it, or the try before it is still open.</exception>
    public Try Begin()
    {
        lock (_gate)
        {
            if (_prepared is null || _open is not null)
            {
                throw new InvalidOperationException("A try needs a piece, and there is one at a time.");
            }
            _open = _last = new Try(this, _prepared, _settled);
            _prepared = null;
            return _open;
        }
    }

    /// <summary>
    /// The request has decided about its try. From here on, that try begins no read, copies nothing and counts nothing. It changes nothing if none is open.
    /// </summary>
    /// <param name="counts">What the try has brought counts. False if it was given up: then only the bytes that it has told of are left.</param>
    public void Close(bool counts)
    {
        lock (_gate)
        {
            if (_open is not { } last)
            {
                return;
            }
            _open = null;
            last.IsTaken = counts && last.IsWhole;
            _settled =
                last.IsWrong ? last.From
                : last.IsTaken ? _length
                : last.From + last.Told;
            last.Piece.IsHeld = false;
            TellIfFree();
        }
    }

    /// <summary>The whole part had come, but nobody may use the answer. So the bytes of the last try don't count. Those of earlier ones do.</summary>
    public void DropTheAnswer()
    {
        lock (_gate)
        {
            if (_open is null && _last is { IsTaken: true } last)
            {
                last.IsTaken = false;
                _settled = last.From;
            }
        }
    }

    /// <summary>
    /// The request is over: no try is open, and nobody has the caller's memory any more. If the request has decided about its last try, that stays.
    /// A try that began later would find no memory to write to.
    /// </summary>
    public void End()
    {
        lock (_gate)
        {
            Close(counts: false);
            _part = default;
            if (_prepared is { } piece)
            {
                _prepared = null;
                piece.IsHeld = false;
                TellIfFree();
            }
        }
    }

    /// <summary>
    /// The same, in the form in which a request gives the memory back: that holds also if the request can't even begin to wait. Otherwise a try that is still
    /// under way could write there after the caller has it back.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        End();
        return ValueTask.CompletedTask;
    }

    private Piece? Free() => Array.Find(_pieces, static piece => !piece.IsHeld && !piece.IsRead);

    private void TellIfFree()
    {
        if (_waits is { } waits && Free() is not null)
        {
            _waits = null;
            waits.SetResult();
        }
    }

    /// <summary>
    /// A piece of memory for reads. It is free if no open try and no preparation holds it, and no read into it is under way. That no read is under way is
    /// not enough: a try that was given up between two reads has none, and could begin another one.
    /// </summary>
    internal sealed class Piece(int length)
    {
        public Memory<byte> Bytes { get; } = new byte[length];

        public bool IsHeld { get; set; }

        public bool IsRead { get; set; }
    }

    /// <summary>One try. Its methods can be called at any time, also when it is over: then they change nothing.</summary>
    /// <param name="all">The part.</param>
    /// <param name="piece">What it reads into.</param>
    /// <param name="from">Where in the part it begins.</param>
    internal sealed class Try(PartProgress all, Piece piece, int from)
    {
        /// <summary>So many bytes stand in their place, counted from where it began.</summary>
        private int _copied;
        private bool _hasSeenEnd;
        private bool _isReading;

        /// <summary>Where in the part it began.</summary>
        public int From => from;

        /// <summary>What it reads into.</summary>
        public Piece Piece => piece;

        /// <summary>So many bytes have been told of, counted from where it began. Never the last one of the part, and never more than are there.</summary>
        public int Told { get; private set; }

        /// <summary>The answer is not what was asked for. Then none of its bytes count.</summary>
        public bool IsWrong { get; private set; }

        /// <summary>The whole part and the end of the answer have come, and it was told so.</summary>
        public bool IsWhole { get; private set; }

        /// <summary>The request has taken the whole part from it.</summary>
        public bool IsTaken { get; set; }

        /// <summary>So many bytes may be told of now. The last one is not among them, since only the end of the answer shows that no more come.</summary>
        public int Tellable
        {
            get
            {
                lock (all._gate)
                {
                    return MostTellable;
                }
            }
        }

        private bool IsOpen => ReferenceEquals(all._open, this);

        private int Length => all._length - from;

        private int MostTellable => Math.Min(_copied, Length - 1);

        /// <summary>
        /// Begins a read. Once all bytes are there, it is one for a single byte more: only the end of the answer may come then. Each has to be followed by
        /// <see cref="EndRead"/> or <see cref="ReadFailed"/>.
        /// </summary>
        /// <param name="into">What to read into. Never empty if there is one.</param>
        /// <returns>False if nothing is to be read any more.</returns>
        /// <exception cref="InvalidOperationException">The read before it has not ended.</exception>
        public bool TryBeginRead(out Memory<byte> into)
        {
            lock (all._gate)
            {
                into = default;
                if (!IsOpen || IsWrong || _hasSeenEnd)
                {
                    return false;
                }
                if (_isReading)
                {
                    throw new InvalidOperationException("One read at a time.");
                }
                _isReading = piece.IsRead = true;
                into = piece.Bytes[..Math.Clamp(Length - _copied, 1, piece.Bytes.Length)];
                return true;
            }
        }

        /// <summary>A read has ended. Its bytes go to their place, if the try is still open.</summary>
        /// <param name="count">So many bytes came. Zero at the end of the answer.</param>
        /// <exception cref="InvalidOperationException">No read is under way.</exception>
        public PartRead EndRead(int count)
        {
            lock (all._gate)
            {
                EndOfRead();
                if (!IsOpen)
                {
                    return PartRead.TooLate;
                }
                bool isThere = _copied == Length;
                if (count == 0)
                {
                    _hasSeenEnd = isThere;
                    return isThere ? PartRead.Whole : PartRead.TooShort;
                }
                if (isThere)
                {
                    // Noted at once, and not with the outcome of the try: that can be kept back, or come after the limit.
                    IsWrong = true;
                    return PartRead.TooLong;
                }
                piece.Bytes.Span[..count].CopyTo(all._part.Span[(from + _copied)..]);
                _copied += count;
                return PartRead.GoOn;
            }
        }

        /// <summary>A read has ended without bytes and without the end of the answer.</summary>
        /// <exception cref="InvalidOperationException">No read is under way.</exception>
        public void ReadFailed()
        {
            lock (all._gate)
            {
                EndOfRead();
            }
        }

        /// <summary>So many bytes are there, says the way on which the request hears of it. A layer for faults there can only make it fewer.</summary>
        /// <param name="bytes">Counted from where the try began.</param>
        public void Holds(int bytes)
        {
            lock (all._gate)
            {
                if (IsOpen)
                {
                    Told = Math.Max(Told, Math.Min(bytes, MostTellable));
                }
            }
        }

        /// <summary>A good outcome has come. That is so only if the try has seen the end itself, and all bytes but the last were told of.</summary>
        /// <returns>False if the two contradict each other. Then the answer broke off.</returns>
        public bool TryFinish()
        {
            lock (all._gate)
            {
                IsWhole = IsOpen && !IsWrong && _hasSeenEnd && Told == Length - 1;
                return IsWhole;
            }
        }

        /// <exception cref="InvalidOperationException">No read is under way.</exception>
        private void EndOfRead()
        {
            if (!_isReading)
            {
                // The piece can be the next try's by now, with a read of its own.
                throw new InvalidOperationException("No read is under way.");
            }
            _isReading = piece.IsRead = false;
            all.TellIfFree();
        }
    }
}
