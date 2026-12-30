using Spruit.Envelopes.Reading;

namespace Spruit.Envelopes.Writing;

/// <summary>The properties that an event gets, each with its name and its text.</summary>
/// <remarks>
/// The program's further attributes aren't copied. They must stay as they are from the look at them (<see cref="EventRules"/>) until
/// the last property has been taken.
/// </remarks>
/// <param name="details">What the program says of the event.</param>
/// <param name="place">Where in its run the event stands.</param>
/// <param name="id">The event's identifier.</param>
/// <param name="sequence">The event's number, with leading zeros.</param>
/// <param name="check">The check value.</param>
internal readonly struct WrittenEnvelope(
    EnvelopeDetails details,
    RunPlace place,
    string id,
    string sequence,
    string check
)
{
    /// <summary>Goes through the properties. It allocates only if the program gave further attributes.</summary>
    public Enumerator GetEnumerator() => new(this);

    /// <summary>The text of a field, or null if the event doesn't get it.</summary>
    private string? TextOf(Field field) =>
        field switch
        {
            Field.SpecVersion => Forms.Version1,
            Field.Type => details.Type,
            Field.Source => details.Source,
            Field.Id => id,
            Field.Sequence => sequence,
            Field.PartitionKey => details.PartitionKey,
            Field.Run => place.Run,
            Field.Confirmed => place.Confirmed,
            Field.Check => check,
            Field.Ended => place.Ended,
            Field.Closing => place.IsClosing ? Forms.Closing : null,
            _ => null,
        };

    /// <summary>Goes through the fields in the order of ENV-1, and then through the program's further attributes.</summary>
    internal struct Enumerator(WrittenEnvelope envelope) : IDisposable
    {
        private int _field = -1;
        private IEnumerator<KeyValuePair<string, string>>? _attributes;

        /// <summary>The property's name, with its prefix, and its text.</summary>
        public KeyValuePair<string, string> Current { get; private set; }

        /// <summary>Goes on to the next property. An exception from the program's attributes comes out unchanged.</summary>
        public bool MoveNext()
        {
            while (_field < (int)Field.Closing)
            {
                _field++;
                if (envelope.TextOf((Field)_field) is { } text)
                {
                    Current = new(FieldNames.Of((Field)_field, FieldNames.Written), text);
                    return true;
                }
            }
            _attributes ??= envelope.Attributes?.GetEnumerator();
            if (_attributes?.MoveNext() is not true)
            {
                return false;
            }
            (string name, string value) = _attributes.Current;
            Current = new(FieldNames.WrittenPrefix + name, value);
            return true;
        }

        /// <summary>Lets go of the program's attributes. An exception from them comes out unchanged.</summary>
        public void Dispose()
        {
            IEnumerator<KeyValuePair<string, string>>? attributes = _attributes;
            _attributes = null;
            attributes?.Dispose();
        }
    }

    private IReadOnlyDictionary<string, string>? Attributes => details.Attributes;
}
