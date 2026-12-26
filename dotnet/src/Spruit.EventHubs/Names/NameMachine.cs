namespace Spruit.EventHubs.Names;

/// <summary>What a name can have right behind its second.</summary>
internal enum BehindSecond
{
    /// <summary>What the format says, and nothing else.</summary>
    Nothing,

    /// <summary><c>_</c> and a whole number from 1 on, without a leading zero.</summary>
    Number,

    /// <summary><c>_</c> and one or more digits.</summary>
    Digits,
}

/// <summary>
/// All names of a source, up to <c>.avro</c>, as a machine that reads one character at a time. It can be in several states at once,
/// so the time that a name takes grows with the name's length times the number of states, whatever the name is.
/// </summary>
internal sealed class NameMachine
{
    /// <summary>The state in which a name begins.</summary>
    private const int Start = 0;

    /// <summary>The steps from each state. There are two at most.</summary>
    private readonly List<Step[]> _states = [];

    /// <summary>The states in which a name can end.</summary>
    private readonly List<int> _ends = [];

    /// <summary>The machine for the names of one source, or of all sources of one kind.</summary>
    /// <param name="format">The format.</param>
    /// <param name="hub">The hub's name. Null stands for any.</param>
    /// <param name="partition">The partition's number. Null stands for any.</param>
    /// <param name="behind">What stands behind the second.</param>
    /// <param name="endsWithNumber">Whether <c>_</c> and a number can come last.</param>
    public NameMachine(NameFormat format, string? hub, string? partition, BehindSecond behind, bool endsWithNumber)
    {
        foreach (NamePart part in format.Parts)
        {
            switch (part.Field)
            {
                case null:
                    AddText(part.Text, Border.None);
                    break;
                case NameField.Namespace:
                    AddText(format.Namespace, Border.None);
                    break;
                case NameField.EventHub when hub is null:
                    AddAny(Characters.HubEnd, Characters.Hub, Characters.HubEnd, Characters.HubEnd, Border.Hub);
                    break;
                case NameField.EventHub:
                    AddText(hub, Border.Hub);
                    break;
                case NameField.PartitionId when partition is null:
                    AddNumber(alone: Characters.Digit, Border.Partition);
                    break;
                case NameField.PartitionId:
                    AddText(partition, Border.Partition);
                    break;
                case { } time:
                    for (int digit = 0; digit < NameFormat.DigitsOf(time); digit++)
                    {
                        Add(Characters.Digit, Border.None);
                    }
                    if (time is NameField.Second)
                    {
                        AddBehindSecond(behind);
                    }
                    break;
            }
        }
        _ends.Add(_states.Count);
        if (endsWithNumber)
        {
            Add(Characters.Of('_'), Border.None);
            Add(Characters.DigitFrom1, Border.None);
            _ends.Add(_states.Count);
            _states.Add([new Step(Characters.Digit, _states.Count, Border.None)]);
        }
        else
        {
            _states.Add([]);
        }
    }

    /// <summary>What ends with a step: the name of a hub or the number of a partition.</summary>
    private enum Border
    {
        None,
        Hub,
        Partition,
    }

    /// <summary>Whether this is the whole of such a name.</summary>
    public bool Fits(ReadOnlySpan<char> name)
    {
        List<int> now = [Start];
        List<int> next = [];
        // For each state, the last place at which it was added, so that none is there twice.
        int[] addedAt = new int[_states.Count];
        for (int place = 1; place <= name.Length && now.Count > 0; place++)
        {
            next.Clear();
            foreach (int state in now)
            {
                foreach (Step step in _states[state])
                {
                    if (step.On.Contains(name[place - 1]) && addedAt[step.Next] != place)
                    {
                        addedAt[step.Next] = place;
                        next.Add(step.Next);
                    }
                }
            }
            (now, next) = (next, now);
        }
        return now.Exists(_ends.Contains);
    }

    /// <summary>
    /// Whether a name of <paramref name="mine"/> can also be one of <paramref name="others"/> and stand for another source there.
    /// </summary>
    /// <remarks>
    /// Both read the same name side by side. If both have the number of a further file in the same place, they stand for the same
    /// source as long as the hub's name and the partition's number end at the same places in both.
    /// </remarks>
    /// <param name="mine">The names of this hub.</param>
    /// <param name="others">The names of any hub.</param>
    /// <param name="areApart">Whether the two stand for different sources in any case.</param>
    /// <param name="hubsOnly">Whether only another hub counts as another source.</param>
    public static bool CanShare(NameMachine mine, NameMachine others, bool areApart, bool hubsOnly)
    {
        (int Mine, int Other, bool AreApart) start = (Start, Start, areApart);
        HashSet<(int, int, bool)> seen = [start];
        Stack<(int Mine, int Other, bool AreApart)> open = new([start]);
        while (open.TryPop(out (int Mine, int Other, bool AreApart) at))
        {
            if (at.AreApart && mine._ends.Contains(at.Mine) && others._ends.Contains(at.Other))
            {
                return true;
            }
            foreach (Step step in mine._states[at.Mine])
            {
                foreach (Step other in others._states[at.Other])
                {
                    bool part = hubsOnly
                        ? step.Ends is Border.Hub != other.Ends is Border.Hub
                        : step.Ends != other.Ends;
                    (int, int, bool) following = (step.Next, other.Next, at.AreApart || part);
                    if (step.On.Meets(other.On) && seen.Add(following))
                    {
                        open.Push(following);
                    }
                }
            }
        }
        return false;
    }

    private void AddBehindSecond(BehindSecond behind)
    {
        if (behind is BehindSecond.Nothing)
        {
            return;
        }
        Add(Characters.Of('_'), Border.None);
        if (behind is BehindSecond.Number)
        {
            AddNumber(alone: Characters.DigitFrom1, Border.None);
        }
        else
        {
            AddAny(Characters.Digit, Characters.Digit, Characters.Digit, Characters.Digit, Border.None);
        }
    }

    /// <summary>A number without a leading zero. <paramref name="alone"/> says which ones of a single digit there are.</summary>
    private void AddNumber(Characters alone, Border ends) =>
        AddAny(Characters.DigitFrom1, Characters.Digit, Characters.Digit, alone, ends);

    /// <summary>One character of <paramref name="alone"/>, or a first one, any number in the middle and a last one.</summary>
    private void AddAny(Characters first, Characters middle, Characters last, Characters alone, Border ends)
    {
        int start = _states.Count;
        _states.Add([new Step(alone, start + 2, ends), new Step(first, start + 1, Border.None)]);
        _states.Add([new Step(middle, start + 1, Border.None), new Step(last, start + 2, ends)]);
    }

    private void AddText(string text, Border ends)
    {
        for (int place = 0; place < text.Length; place++)
        {
            Add(Characters.Of(text[place]), place == text.Length - 1 ? ends : Border.None);
        }
    }

    private void Add(Characters on, Border ends) => _states.Add([new Step(on, _states.Count + 1, ends)]);

    /// <summary>One way to go on from a state.</summary>
    /// <param name="On">The characters with which it goes on.</param>
    /// <param name="Next">The state after it.</param>
    /// <param name="Ends">What ends with this character.</param>
    private readonly record struct Step(Characters On, int Next, Border Ends);
}
