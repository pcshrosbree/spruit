using System.Diagnostics.CodeAnalysis;
using Spruit.Envelopes.Reading;
using Spruit.Envelopes.Writing;

namespace Spruit.Envelopes;

/// <summary>The properties that an event gets, each with its name and its text. Set all of them on the event, and change none.</summary>
/// <remarks>A name has its prefix already. The texts can hold what the program gave, such as a key, so don't print them.</remarks>
// It is no record: the text of a record holds all its public values, and a key can name a person.
[SuppressMessage(
    "Performance",
    "CA1815:Override equals and operator equals on value types",
    Justification = "Nobody compares two of them: the properties are set and it is forgotten."
)]
public readonly struct WrittenEnvelope
{
    private readonly EnvelopeDetails _details;
    private readonly RunPlace _place;
    private readonly string _id;
    private readonly string _number;
    private readonly string _check;

    /// <param name="details">What the program says of the event. Nobody but Spruit has its attributes, so they stay as they are.</param>
    /// <param name="place">Where in its run the event stands.</param>
    /// <param name="id">The event's identifier.</param>
    /// <param name="number">The event's number, with leading zeros.</param>
    /// <param name="check">The check value.</param>
    internal WrittenEnvelope(EnvelopeDetails details, RunPlace place, string id, string number, string check)
    {
        _details = details;
        _place = place;
        _id = id;
        _number = number;
        _check = check;
    }

    /// <summary>Goes through the properties. It allocates only if you gave further attributes.</summary>
    /// <returns>What a <c>foreach</c> needs.</returns>
    /// <exception cref="InvalidOperationException">It is a <c>default</c> one, and not from Spruit.</exception>
    public Enumerator GetEnumerator() =>
        _id is null
            ? throw new InvalidOperationException("This envelope is empty. Take the one that Spruit gives.")
            : new(this);

    /// <summary>The text of a field, or null if the event doesn't get it.</summary>
    private string? TextOf(Field field) =>
        field switch
        {
            Field.SpecVersion => Forms.Version1,
            Field.Type => _details.Type,
            Field.Source => _details.Source,
            Field.Id => _id,
            Field.PartitionKey => _details.PartitionKey,
            Field.Number => _number,
            Field.Run => _place.Run,
            Field.Confirmed => _place.Confirmed,
            Field.Check => _check,
            Field.Ended => _place.Ended,
            Field.Closing => _place.IsClosing ? Forms.Closing : null,
            _ => null,
        };

    /// <summary>Goes through the fields in the order of ENV-1, and then through the program's further attributes.</summary>
#pragma warning disable CA1034, CA1815 // It is what a foreach needs, as with .NET's own lists. Nobody names or compares it.
    public struct Enumerator : IDisposable
#pragma warning restore CA1034, CA1815
    {
        private readonly WrittenEnvelope _envelope;
        private int _field = -1;
        private IEnumerator<KeyValuePair<string, string>>? _attributes;

        internal Enumerator(WrittenEnvelope envelope) => _envelope = envelope;

        /// <summary>The property's name, with its prefix, and its text.</summary>
        public KeyValuePair<string, string> Current { get; private set; }

        /// <summary>Goes on to the next property.</summary>
        /// <returns>Whether there is one.</returns>
        public bool MoveNext()
        {
            while (_field < (int)Field.Closing)
            {
                _field++;
                if (_envelope.TextOf((Field)_field) is { } text)
                {
                    Current = new(FieldNames.Of((Field)_field, FieldNames.Written), text);
                    return true;
                }
            }
            _attributes ??= _envelope.Attributes?.GetEnumerator();
            if (_attributes?.MoveNext() is not true)
            {
                return false;
            }
            (string name, string value) = _attributes.Current;
            Current = new(FieldNames.WrittenPrefix + name, value);
            return true;
        }

        /// <summary>Lets go of the attributes. A <c>foreach</c> does it by itself.</summary>
        public void Dispose()
        {
            IEnumerator<KeyValuePair<string, string>>? attributes = _attributes;
            _attributes = null;
            attributes?.Dispose();
        }
    }

    private IReadOnlyDictionary<string, string>? Attributes => _details.Attributes;
}
