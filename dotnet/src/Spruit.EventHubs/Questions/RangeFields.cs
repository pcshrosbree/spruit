using System.Text;
using System.Xml;

namespace Spruit.EventHubs.Questions;

/// <summary>
/// Collects the texts of the six elements that count, while somebody goes through the answer. Each of them can be there once, in its place.
/// Elements that Spruit does not know are passed over.
/// </summary>
internal sealed class RangeFields
{
    private const string Atom = "http://www.w3.org/2005/Atom";
    private const string ServiceBus = "http://schemas.microsoft.com/netservices/2010/10/servicebus/connect";

    /// <summary>The elements around the values, from the outside in.</summary>
    private static readonly (string Name, string Space)[] s_around =
    [
        ("entry", Atom),
        ("content", Atom),
        ("PartitionDescription", ServiceBus),
    ];

    /// <summary>The elements that count, each with its depth.</summary>
    private static readonly (string Name, string Space, int Depth)[] s_wanted =
    [
        ("id", Atom, 1),
        ("title", Atom, 1),
        ("BeginSequenceNumber", ServiceBus, 3),
        ("EndSequenceNumber", ServiceBus, 3),
        ("LastEnqueuedOffset", ServiceBus, 3),
        ("LastEnqueuedTimeUtc", ServiceBus, 3),
    ];

    private readonly string?[] _texts = new string?[s_wanted.Length];

    /// <summary>The text of the element that is open. Comments can cut it into many pieces.</summary>
    private readonly StringBuilder _text = new();

    /// <summary>How many of the elements around the values are open here, one inside the other.</summary>
    private int _around;

    /// <summary>How many of them there have been. Each comes once.</summary>
    private int _seen;

    /// <summary>The element whose text comes now, or -1.</summary>
    private int _current = -1;

    /// <summary>The entry's id, an address.</summary>
    public string? Id => _texts[0];

    /// <summary>The entry's title, which is the partition.</summary>
    public string? Title => _texts[1];

    /// <summary>The oldest event's number.</summary>
    public string? Oldest => _texts[2];

    /// <summary>The newest event's number.</summary>
    public string? Newest => _texts[3];

    /// <summary>The newest event's offset.</summary>
    public string? Offset => _texts[4];

    /// <summary>The newest event's time.</summary>
    public string? Time => _texts[5];

    /// <summary>Takes in where the reader stands.</summary>
    /// <returns>False if it can be no answer: something is there twice, a value is empty, or an element is inside one.</returns>
    /// <exception cref="XmlException">The answer is no XML.</exception>
    public bool TryTake(XmlReader reader)
    {
        switch (reader.NodeType)
        {
            case XmlNodeType.Element:
                return TryStart(reader);
            case XmlNodeType.EndElement when _current >= 0:
                _texts[_current] = _text.ToString();
                _text.Clear();
                _current = -1;
                return true;
            case XmlNodeType.EndElement when reader.Depth < _around:
                _around = reader.Depth;
                return true;
            case XmlNodeType.Text
            or XmlNodeType.CDATA
            or XmlNodeType.SignificantWhitespace
            or XmlNodeType.Whitespace when _current >= 0:
                _text.Append(reader.Value);
                return true;
            default:
                return true;
        }
    }

    /// <exception cref="XmlException">The answer is no XML.</exception>
    private bool TryStart(XmlReader reader)
    {
        if (_current >= 0)
        {
            return false;
        }
        int depth = reader.Depth;
        if (depth < s_around.Length && depth == _around && Is(reader, s_around[depth].Name, s_around[depth].Space))
        {
            if (_seen > depth)
            {
                return false;
            }
            _seen++;
            _around += reader.IsEmptyElement ? 0 : 1;
            return true;
        }
        if (depth != _around)
        {
            // Inside something that Spruit does not know.
            return true;
        }
        for (int i = 0; i < s_wanted.Length; i++)
        {
            if (s_wanted[i].Depth == depth && Is(reader, s_wanted[i].Name, s_wanted[i].Space))
            {
                _current = i;
                return _texts[i] is null && !reader.IsEmptyElement;
            }
        }
        return true;
    }

    private static bool Is(XmlReader reader, string name, string space) =>
        string.Equals(reader.LocalName, name, StringComparison.Ordinal)
        && string.Equals(reader.NamespaceURI, space, StringComparison.Ordinal);
}
