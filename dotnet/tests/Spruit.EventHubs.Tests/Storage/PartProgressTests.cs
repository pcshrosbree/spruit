using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>Which bytes of a part count, and who may write where, without storage and without a clock.</summary>
public sealed class PartProgressTests
{
    /// <summary>What a try must never leave in the part.</summary>
    private const byte Wrong = 0xEE;

    /// <summary>The right byte at this place of a part.</summary>
    private static byte Right(int place) => (byte)((place % 199) + 1);

    private static byte[] RightUpTo(int count) => [.. Enumerable.Range(0, count).Select(Right)];

    private static PartProgress.Try Begun(PartProgress progress)
    {
        progress.TryTakePiece(out _).ShouldBeTrue();
        return progress.Begin();
    }

    /// <summary>Begins a read and fills it with the right bytes from this place on.</summary>
    private static void Fill(PartProgress.Try one, int place, int count)
    {
        one.TryBeginRead(out Memory<byte> into).ShouldBeTrue();
        for (int i = 0; i < count; i++)
        {
            into.Span[i] = Right(place + i);
        }
    }

    /// <summary>So many right bytes come from this place on, and are told of.</summary>
    private static void Come(PartProgress.Try one, int place, int count)
    {
        Fill(one, place, count);
        one.EndRead(count).ShouldBe(PartRead.GoOn);
        one.Holds(one.Tellable);
    }

    /// <summary>All that is left comes, with the end behind it.</summary>
    private static void ComeWhole(PartProgress.Try one, int length)
    {
        Come(one, one.From, length - one.From);
        one.TryBeginRead(out _).ShouldBeTrue();
        one.EndRead(0).ShouldBe(PartRead.Whole);
    }

    [Fact]
    public void Close_WholePart_AllCount()
    {
        byte[] part = new byte[10];
        PartProgress progress = new(part);
        PartProgress.Try one = Begun(progress);
        ComeWhole(one, 10);
        one.TryFinish().ShouldBeTrue();

        progress.Close(counts: true);

        progress.BytesFromTheStart.ShouldBe(10);
        part.ShouldBe(RightUpTo(10));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Close_AnswerBrokeOffOrWasGivenUp_TheNextTryGoesOnBehindIt(bool counts)
    {
        byte[] part = new byte[10];
        PartProgress progress = new(part);
        Come(Begun(progress), 0, 4);

        progress.Close(counts);

        progress.BytesFromTheStart.ShouldBe(4);
        PartProgress.Try second = Begun(progress);
        second.From.ShouldBe(4);
        ComeWhole(second, 10);
        second.TryFinish().ShouldBeTrue();
        progress.Close(counts: true);
        progress.BytesFromTheStart.ShouldBe(10);
        part.ShouldBe(RightUpTo(10));
    }

    /// <summary>A layer for faults cuts what the request hears. The bytes behind that are asked for again.</summary>
    [Fact]
    public void Close_LessWasToldThanCame_OnlyThatCounts()
    {
        PartProgress progress = new(new byte[10]);
        PartProgress.Try one = Begun(progress);
        Fill(one, 0, 6);
        one.EndRead(6);
        one.Holds(2);

        progress.Close(counts: true);

        progress.BytesFromTheStart.ShouldBe(2);
    }

    [Fact]
    public void Holds_MoreThanCame_CountsOnlyWhatCame()
    {
        PartProgress progress = new(new byte[10]);
        PartProgress.Try one = Begun(progress);
        Fill(one, 0, 3);
        one.EndRead(3);
        one.Holds(9);

        progress.Close(counts: true);

        progress.BytesFromTheStart.ShouldBe(3);
    }

    [Fact]
    public void Holds_LessThanBefore_ChangesNothing()
    {
        PartProgress progress = new(new byte[10]);
        PartProgress.Try one = Begun(progress);
        Come(one, 0, 5);
        one.Holds(1);

        progress.Close(counts: true);

        progress.BytesFromTheStart.ShouldBe(5);
    }

    /// <summary>All bytes have come, but not the end. So one more could still follow, and the last one is asked for again.</summary>
    [Fact]
    public void Close_AllBytesWithoutTheEnd_TheLastOneIsMissing()
    {
        PartProgress progress = new(new byte[10]);
        PartProgress.Try one = Begun(progress);
        Come(one, 0, 10);
        one.Holds(10);
        one.TryFinish().ShouldBeFalse();

        progress.Close(counts: true);

        progress.BytesFromTheStart.ShouldBe(9);
    }

    [Fact]
    public void Tellable_PartOfOneByte_IsNone()
    {
        PartProgress progress = new(new byte[1]);
        PartProgress.Try one = Begun(progress);
        Fill(one, 0, 1);
        one.EndRead(1);

        one.Tellable.ShouldBe(0);
        one.TryBeginRead(out Memory<byte> rest).ShouldBeTrue();
        rest.Length.ShouldBe(1);
        one.EndRead(0).ShouldBe(PartRead.Whole);
        one.TryFinish().ShouldBeTrue();
        progress.Close(counts: true);
        progress.BytesFromTheStart.ShouldBe(1);
    }

    [Fact]
    public void TryFinish_NotAllWasTold_IsFalse()
    {
        PartProgress progress = new(new byte[10]);
        PartProgress.Try one = Begun(progress);
        Fill(one, 0, 10);
        one.EndRead(10);
        one.Holds(8);
        one.TryBeginRead(out _);
        one.EndRead(0).ShouldBe(PartRead.Whole);

        one.TryFinish().ShouldBeFalse();

        progress.Close(counts: true);
        progress.BytesFromTheStart.ShouldBe(8);
    }

    /// <summary>The outcome came, but after the request had given the try up.</summary>
    [Fact]
    public void Close_WholePartThatWasGivenUp_TheLastByteIsMissing()
    {
        PartProgress progress = new(new byte[10]);
        PartProgress.Try one = Begun(progress);
        ComeWhole(one, 10);
        one.TryFinish().ShouldBeTrue();

        progress.Close(counts: false);

        progress.BytesFromTheStart.ShouldBe(9);
    }

    [Fact]
    public void EndRead_EndBeforeAllBytes_IsTooShort()
    {
        PartProgress progress = new(new byte[10]);
        PartProgress.Try one = Begun(progress);
        Come(one, 0, 9);
        one.TryBeginRead(out _).ShouldBeTrue();

        one.EndRead(0).ShouldBe(PartRead.TooShort);

        one.TryFinish().ShouldBeFalse();
    }

    /// <summary>One byte too many: the answer is not what was asked for, and nothing of it counts, however it ends.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Close_OneByteTooMany_OnlyTheEarlierTryCounts(bool counts)
    {
        PartProgress progress = new(new byte[10]);
        Come(Begun(progress), 0, 3);
        progress.Close(counts: true);
        PartProgress.Try second = Begun(progress);
        Come(second, 3, 7);
        second.TryBeginRead(out Memory<byte> rest).ShouldBeTrue();
        rest.Length.ShouldBe(1);
        second.EndRead(1).ShouldBe(PartRead.TooLong);
        second.TryBeginRead(out _).ShouldBeFalse();

        progress.Close(counts);

        progress.BytesFromTheStart.ShouldBe(3);
    }

    [Fact]
    public void EndRead_AfterTheTryWasGivenUp_WritesNothing()
    {
        byte[] part = new byte[10];
        PartProgress progress = new(part);
        PartProgress.Try one = Begun(progress);
        Come(one, 0, 2);
        one.TryBeginRead(out Memory<byte> into).ShouldBeTrue();
        progress.Close(counts: false);
        into.Span.Fill(Wrong);

        one.EndRead(4).ShouldBe(PartRead.TooLate);
        one.Holds(6);

        progress.BytesFromTheStart.ShouldBe(2);
        part.ShouldBe([Right(0), Right(1), 0, 0, 0, 0, 0, 0, 0, 0]);
    }

    /// <summary>The next try has the place of the former one, and has not told of anything yet.</summary>
    [Fact]
    public void Holds_OfAFormerTry_DoesNotCountForTheNext()
    {
        PartProgress progress = new(new byte[10]);
        PartProgress.Try first = Begun(progress);
        Come(first, 0, 2);
        progress.Close(counts: false);
        PartProgress.Try second = Begun(progress);
        Fill(second, 2, 5);
        second.EndRead(5);

        first.Holds(7);

        progress.Close(counts: false);
        progress.BytesFromTheStart.ShouldBe(2);
    }

    /// <summary>All of its bytes had come, but only a part was told of when the request gave it up.</summary>
    [Fact]
    public void Holds_AfterTheTryWasGivenUp_ChangesNothing()
    {
        PartProgress progress = new(new byte[10]);
        PartProgress.Try one = Begun(progress);
        Fill(one, 0, 5);
        one.EndRead(5);
        one.Holds(2);
        progress.Close(counts: false);

        one.Holds(5);

        (one.Told, progress.BytesFromTheStart).ShouldBe((2, 2));
    }

    /// <summary>The former try was between two reads, or had not begun one. Then it goes on. The next try has its piece by now.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void TryBeginRead_AfterTheTryWasGivenUpWithoutARead_BeginsNone(int came)
    {
        PartProgress progress = new(new byte[10]);
        PartProgress.Try first = Begun(progress);
        if (came > 0)
        {
            Come(first, 0, came);
        }
        progress.Close(counts: false);
        PartProgress.Try second = Begun(progress);
        second.Piece.ShouldBeSameAs(first.Piece);

        first.TryBeginRead(out Memory<byte> into).ShouldBeFalse();

        into.IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public void TryTakePiece_FormerTryStillReads_TheNextGetsTheOther()
    {
        PartProgress progress = new(new byte[10]);
        PartProgress.Try first = Begun(progress);
        first.TryBeginRead(out _).ShouldBeTrue();
        progress.Close(counts: false);

        Begun(progress).Piece.ShouldNotBeSameAs(first.Piece);
    }

    /// <summary>Two former tries still read. The third has to wait until one of these reads has ended, in whichever way.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void TryTakePiece_BothAreStillReadInto_WaitsUntilOneReadHasEnded(bool isFirst, bool fails)
    {
        PartProgress progress = new(new byte[10]);
        PartProgress.Try[] former = [Begun(progress), null!];
        former[0].TryBeginRead(out _).ShouldBeTrue();
        progress.Close(counts: false);
        former[1] = Begun(progress);
        former[1].TryBeginRead(out _).ShouldBeTrue();
        progress.Close(counts: false);
        progress.TryTakePiece(out Task? free).ShouldBeFalse();
        Task waits = free.ShouldNotBeNull();
        waits.IsCompleted.ShouldBeFalse();
        progress.TryTakePiece(out Task? again).ShouldBeFalse();
        again.ShouldBeSameAs(waits);

        PartProgress.Try ends = former[isFirst ? 0 : 1];
        if (fails)
        {
            ends.ReadFailed();
        }
        else
        {
            ends.EndRead(1).ShouldBe(PartRead.TooLate);
        }

        waits.IsCompletedSuccessfully.ShouldBeTrue();
        Begun(progress).Piece.ShouldBeSameAs(ends.Piece);
    }

    /// <summary>The request looks for a token again before the same try. If that took a second piece, none would be left for the try after it.</summary>
    [Fact]
    public void TryTakePiece_Again_KeepsTheOneItHas()
    {
        PartProgress progress = new(new byte[10]);
        progress.TryTakePiece(out _).ShouldBeTrue();
        progress.TryTakePiece(out _).ShouldBeTrue();
        PartProgress.Try first = progress.Begin();
        first.TryBeginRead(out _).ShouldBeTrue();
        progress.Close(counts: false);

        progress.TryTakePiece(out _).ShouldBeTrue();
        progress.Begin().Piece.ShouldNotBeSameAs(first.Piece);
    }

    /// <summary>Nothing is sent after all. The piece of the former try is still read into, so the other one is all there is.</summary>
    [Fact]
    public void End_NothingWasSent_ThePieceIsFree()
    {
        PartProgress progress = new(new byte[10]);
        PartProgress.Try first = Begun(progress);
        first.TryBeginRead(out _).ShouldBeTrue();
        progress.Close(counts: false);
        progress.TryTakePiece(out _).ShouldBeTrue();

        progress.End();

        Should.Throw<InvalidOperationException>(progress.Begin);
        Begun(progress).Piece.ShouldNotBeSameAs(first.Piece);
    }

    /// <summary>The strategy threw when it heard of the answer. Nobody uses that, and the bytes of the try before it are still good.</summary>
    [Fact]
    public void DropTheAnswer_AfterTheWholePart_OnlyTheEarlierTryCounts()
    {
        PartProgress progress = new(new byte[10]);
        Come(Begun(progress), 0, 3);
        progress.Close(counts: true);
        PartProgress.Try second = Begun(progress);
        ComeWhole(second, 10);
        second.TryFinish().ShouldBeTrue();
        progress.Close(counts: true);

        progress.DropTheAnswer();

        progress.BytesFromTheStart.ShouldBe(3);
    }

    /// <summary>The last try broke off, and the strategy threw after that. There is no answer to drop.</summary>
    [Fact]
    public void DropTheAnswer_AfterATryThatBrokeOff_ChangesNothing()
    {
        PartProgress progress = new(new byte[10]);
        Come(Begun(progress), 0, 3);
        progress.Close(counts: true);

        progress.DropTheAnswer();

        progress.BytesFromTheStart.ShouldBe(3);
    }

    /// <summary>The request has failed before it has decided about its try. What the try has told of stays.</summary>
    [Fact]
    public void End_TryIsStillOpen_ClosesIt()
    {
        PartProgress progress = new(new byte[10]);
        PartProgress.Try one = Begun(progress);
        Come(one, 0, 4);

        progress.End();

        one.TryBeginRead(out _).ShouldBeFalse();
        progress.BytesFromTheStart.ShouldBe(4);
    }

    [Fact]
    public void End_WholePartWasTaken_StaysWhole()
    {
        PartProgress progress = new(new byte[10]);
        PartProgress.Try one = Begun(progress);
        ComeWhole(one, 10);
        one.TryFinish().ShouldBeTrue();
        progress.Close(counts: true);

        progress.End();

        progress.BytesFromTheStart.ShouldBe(10);
    }

    /// <summary>The caller has its memory back. A try that begins only then, for whatever reason, can't write there.</summary>
    [Fact]
    public void End_ATryBeginsAfterwards_WritesNothing()
    {
        byte[] part = new byte[10];
        PartProgress progress = new(part);
        progress.End();
        PartProgress.Try late = Begun(progress);
        late.TryBeginRead(out Memory<byte> into).ShouldBeTrue();
        into.Span.Fill(7);

        Should.Throw<ArgumentException>(() => late.EndRead(3));

        part.ShouldAllBe(one => one == 0);
    }

    /// <summary>A part whose request is over, while a read of it has not ended.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (PartProgress.Try StillReads, WeakReference Part) Ended()
    {
        byte[] part = new byte[10];
        PartProgress progress = new(part);
        PartProgress.Try one = Begun(progress);
        one.TryBeginRead(out _).ShouldBeTrue();
        progress.End();
        return (one, new WeakReference(part));
    }

    /// <summary>A read can go on for ever, and has all of this with it. The caller's memory can be many times as long as a piece.</summary>
    [Fact]
    public void End_AReadHasNotEnded_LetsGoOfTheCallersMemory()
    {
        (PartProgress.Try stillReads, WeakReference part) = Ended();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        part.IsAlive.ShouldBeFalse();
        stillReads.EndRead(3).ShouldBe(PartRead.TooLate);
    }

    [Fact]
    public void Close_ForTheSecondTime_ChangesNothing()
    {
        PartProgress progress = new(new byte[10]);
        PartProgress.Try one = Begun(progress);
        ComeWhole(one, 10);
        one.TryFinish().ShouldBeTrue();
        progress.Close(counts: true);

        progress.Close(counts: false);

        progress.BytesFromTheStart.ShouldBe(10);
    }

    [Fact]
    public void Begin_TryBeforeItIsStillOpen_Throws()
    {
        PartProgress progress = new(new byte[10]);
        _ = Begun(progress);
        progress.TryTakePiece(out _).ShouldBeTrue();

        Should.Throw<InvalidOperationException>(progress.Begin);
    }

    [Fact]
    public void TryBeginRead_TheReadBeforeItHasNotEnded_Throws()
    {
        PartProgress progress = new(new byte[10]);
        PartProgress.Try one = Begun(progress);
        one.TryBeginRead(out _).ShouldBeTrue();

        Should.Throw<InvalidOperationException>(() => one.TryBeginRead(out _));
    }

    /// <summary>A former try says once too often that its read has ended. The piece is the next one's by now, and stays in use.</summary>
    [Fact]
    public void ReadFailed_WithoutARead_ThrowsAndLeavesThePieceInUse()
    {
        PartProgress progress = new(new byte[10]);
        PartProgress.Try first = Begun(progress);
        progress.Close(counts: false);
        PartProgress.Try second = Begun(progress);
        second.TryBeginRead(out _).ShouldBeTrue();

        Should.Throw<InvalidOperationException>(first.ReadFailed);

        second.Piece.IsRead.ShouldBeTrue();
    }

    [Fact]
    public void TryBeginRead_LongPart_GoesInPieces()
    {
        const int Length = PartProgress.LongestPiece + 5;
        byte[] part = new byte[Length];
        PartProgress progress = new(part);
        PartProgress.Try one = Begun(progress);
        one.TryBeginRead(out Memory<byte> into).ShouldBeTrue();
        into.Length.ShouldBe(PartProgress.LongestPiece);
        one.ReadFailed();
        Come(one, 0, PartProgress.LongestPiece);

        one.TryBeginRead(out Memory<byte> rest).ShouldBeTrue();

        rest.Length.ShouldBe(5);
    }

    [Fact]
    public void New_PartWithoutAByte_Throws() =>
        Should.Throw<ArgumentOutOfRangeException>(() => new PartProgress(Memory<byte>.Empty));

    /// <summary>One thing that can happen, to the last try or to one of the former ones.</summary>
    /// <param name="What">What.</param>
    /// <param name="Which">Which try, counted back from the last one.</param>
    /// <param name="Number">How many bytes, or how many are told of.</param>
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Move(int What, int Which, int Number);

    /// <summary>Plays the moves, and keeps count beside it of what may count.</summary>
    private sealed class Walk(int length)
    {
        private sealed class Player(PartProgress.Try one)
        {
            public PartProgress.Try One => one;
            public Memory<byte>? Reads { get; set; }
            public int Filled { get; set; }
            public int Came { get; set; }
            public int Told { get; set; }
            public bool HasEnd { get; set; }
            public bool IsWrong { get; set; }
            public bool IsWhole { get; set; }
            public bool IsTaken { get; set; }

            public int Missing(int length) => length - One.From;
        }

        private readonly byte[] _part = new byte[length];
        private readonly List<Player> _players = [];
        private PartProgress? _progress;
        private bool _isOpen;
        private bool _hasPiece;

        /// <summary>What has to count by now.</summary>
        private int _counts;

        private PartProgress Progress => _progress ??= new PartProgress(_part);

        public void Take(Move move)
        {
            Player? player = _players.Count == 0 ? null : _players[^(1 + (move.Which % _players.Count))];
            bool isLast = player is not null && ReferenceEquals(player, _players[^1]);
            switch (move.What)
            {
                case 0 or 1:
                    bool hadPiece = _hasPiece;
                    _hasPiece = Progress.TryTakePiece(out _);
                    // The open try holds its piece between two reads too, and a former one as long as it reads.
                    bool isAnyFree =
                        _players.Count(one => one.Reads is not null || (_isOpen && one == _players[^1])) < 2;
                    _hasPiece.ShouldBe(hadPiece || isAnyFree);
                    break;
                case 2 or 3 when _hasPiece && !_isOpen:
                    _players.Add(new Player(Progress.Begin()));
                    (_isOpen, _hasPiece) = (true, false);
                    break;
                case 4 or 5 or 6 when player is { Reads: null }:
                    if (player.One.TryBeginRead(out Memory<byte> into))
                    {
                        (_isOpen && isLast).ShouldBeTrue("only the open try begins a read");
                        ShouldBeAlone(into);
                        player.Reads = into;
                        Fill(player, isRight: true, move.Number);
                    }
                    break;
                case 7 or 8 or 9 when player is { Reads: not null }:
                    End(player, move.Number, _isOpen && isLast);
                    break;
                case 10 when player is { Reads: not null }:
                    // What a former try still writes is wrong at every place of the next one.
                    Fill(player, isRight: _isOpen && isLast, move.Number);
                    break;
                case 11 or 12 when player is not null:
                    int told = move.Number % 3 == 0 ? move.Number : player.One.Tellable;
                    player.One.Holds(told);
                    if (_isOpen && isLast)
                    {
                        player.Told = Math.Max(
                            player.Told,
                            Math.Min(told, Math.Min(player.Came, player.Missing(length) - 1))
                        );
                    }
                    break;
                case 13 when player is not null:
                    player.IsWhole =
                        _isOpen
                        && isLast
                        && !player.IsWrong
                        && player.HasEnd
                        && player.Told == player.Missing(length) - 1;
                    player.One.TryFinish().ShouldBe(player.IsWhole);
                    break;
                case 15:
                    bool counts = move.Number % 2 == 0;
                    Progress.Close(counts);
                    if (_isOpen)
                    {
                        Player last = _players[^1];
                        last.IsTaken = counts && last.IsWhole;
                        _counts =
                            last.IsWrong ? last.One.From
                            : last.IsTaken ? length
                            : last.One.From + last.Told;
                    }
                    _isOpen = false;
                    break;
                case 17:
                    Progress.DropTheAnswer();
                    if (!_isOpen && _players.Count > 0 && _players[^1].IsTaken)
                    {
                        _players[^1].IsTaken = false;
                        _counts = _players[^1].One.From;
                    }
                    break;
                default:
                    break;
            }
            int now = Progress.BytesFromTheStart;
            now.ShouldBe(_counts);
            _part[..now].ShouldBe(RightUpTo(now));
        }

        private void ShouldBeAlone(ReadOnlyMemory<byte> into)
        {
            MemoryMarshal.TryGetArray(into, out ArraySegment<byte> mine).ShouldBeTrue();
            foreach (Player other in _players.Where(one => one.Reads is not null))
            {
                MemoryMarshal.TryGetArray(other.Reads!.Value, out ArraySegment<byte> theirs).ShouldBeTrue();
                theirs.Array.ShouldNotBeSameAs(mine.Array, "two reads go into one piece");
            }
        }

        private static void Fill(Player player, bool isRight, int number)
        {
            Span<byte> into = player.Reads!.Value.Span;
            player.Filled = number % (into.Length + 1);
            for (int i = 0; i < into.Length; i++)
            {
                into[i] = isRight ? Right(player.One.From + player.Came + i) : Wrong;
            }
        }

        private void End(Player player, int number, bool isOpen)
        {
            player.Reads = null;
            if (number % 7 == 6)
            {
                player.One.ReadFailed();
                return;
            }
            bool isThere = player.Came == player.Missing(length);
            PartRead expected =
                !isOpen ? PartRead.TooLate
                : player.Filled == 0 && isThere ? PartRead.Whole
                : player.Filled == 0 ? PartRead.TooShort
                : isThere ? PartRead.TooLong
                : PartRead.GoOn;
            player.One.EndRead(player.Filled).ShouldBe(expected);
            player.HasEnd |= expected is PartRead.Whole;
            player.IsWrong |= expected is PartRead.TooLong;
            player.Came += expected is PartRead.GoOn ? player.Filled : 0;
        }
    }

    /// <summary>
    /// Any order of tries, reads that end late, reports and ends: the bytes that count are always the right ones, only the answer that was dropped takes any
    /// back, and no two reads go into the same memory.
    /// </summary>
    [Fact]
    public void Part_AnyOrderOfEvents_OnlyRightBytesCount() =>
        Gen.Select(
                Gen.Int[1, 6],
                Gen.Select(Gen.Int[0, 17], Gen.Int[0, 3], Gen.Int[0, 20], (what, which, number) =>
                    new Move(what, which, number)
                ).Array[1, 120]
            )
            .Sample(
                (length, moves) =>
                {
                    Walk walk = new(length);
                    foreach (Move move in moves)
                    {
                        walk.Take(move);
                    }
                },
                iter: 20_000
            );
}
