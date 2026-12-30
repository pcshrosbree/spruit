namespace Spruit.Envelopes.Writing;

/// <summary>
/// The refusal that counts among names without an order of their own, such as those of a dictionary. Of several with one reason, it is the
/// first by <see cref="NameOrder"/>.
/// </summary>
internal struct FirstByName
{
    private bool _isWhole;

    /// <summary>The refusal so far, or null.</summary>
    internal Refusal? Refusal { get; private set; }

    /// <summary>
    /// Takes in one name with its reason, if there is one. It looks once whether a name is whole, and a comparison goes no further than the
    /// shorter name is long. So the work grows with the length of all names together. A stranger can have chosen them, if a program sends on
    /// what it has read.
    /// </summary>
    internal void Consider(RefusalReason? reason, string name)
    {
        if (reason is not { } next || next > Refusal?.Reason)
        {
            return;
        }
        bool isWhole = NameOrder.IsWhole(name);
        if (next == Refusal?.Reason && !IsBeforeTheFirst(name, isWhole))
        {
            return;
        }
        Refusal = new Refusal(next, name);
        _isWhole = isWhole;
    }

    private readonly bool IsBeforeTheFirst(string name, bool isWhole) =>
        isWhole == _isWhole ? NameOrder.IsBefore(name, Refusal?.Name) : _isWhole;
}
