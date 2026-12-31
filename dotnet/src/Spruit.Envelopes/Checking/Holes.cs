using Spruit.Envelopes.Reading;

namespace Spruit.Envelopes.Checking;

/// <summary>
/// The numbers of a run that haven't arrived, as ranges that rise. At least one number lies between two of them. The room for them grows with their
/// number and is kept, up to one more than the limit.
/// </summary>
internal struct Holes(int most)
{
    private NumberRange[] _ranges = [];
    private int _count;

    /// <summary>The holes, valid until the next change.</summary>
    internal readonly ReadOnlySpan<NumberRange> All => _ranges.AsSpan(0, _count);

    /// <summary>Whether there is one more than the limit. No single step adds more than one.</summary>
    internal readonly bool AreTooMany => _count > most;

    internal void Clear() => _count = 0;

    /// <summary>Adds numbers above all holes. If they follow the last hole without a number between, it gets longer instead.</summary>
    internal void AddAbove(long from, long to)
    {
        if (_count > 0 && _ranges[_count - 1].To == from - 1)
        {
            _ranges[_count - 1] = _ranges[_count - 1] with { To = to };
            return;
        }
        Insert(_count, new NumberRange(from, to));
    }

    /// <summary>Takes one number out of the hole in which it lies.</summary>
    /// <returns>Whether it lay in one.</returns>
    internal bool TryTakeOut(long number)
    {
        for (int i = 0; i < _count; i++)
        {
            NumberRange hole = _ranges[i];
            if (number > hole.To)
            {
                continue;
            }
            if (number < hole.From)
            {
                return false;
            }
            // The number lies between the two ends, so neither step can go beyond a long.
            if (hole.From == hole.To)
            {
                RemoveAt(i);
            }
            else if (number == hole.From)
            {
                _ranges[i] = hole with { From = number + 1 };
            }
            else
            {
                _ranges[i] = hole with { To = number - 1 };
                if (number < hole.To)
                {
                    Insert(i + 1, hole with { From = number + 1 });
                }
            }
            return true;
        }
        return false;
    }

    /// <summary>Gives up the lowest hole. There has to be one.</summary>
    internal NumberRange TakeLowest()
    {
        NumberRange lowest = _ranges[0];
        RemoveAt(0);
        return lowest;
    }

    private void Insert(int index, NumberRange hole)
    {
        if (_count == _ranges.Length)
        {
            var larger = new NumberRange[Math.Clamp(2 * _count, 1, most + 1)];
            All.CopyTo(larger);
            _ranges = larger;
        }
        _ranges.AsSpan(index, _count - index).CopyTo(_ranges.AsSpan(index + 1));
        _ranges[index] = hole;
        _count++;
    }

    private void RemoveAt(int index)
    {
        _ranges.AsSpan(index + 1, _count - index - 1).CopyTo(_ranges.AsSpan(index));
        _count--;
    }
}
