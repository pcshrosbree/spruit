using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs;

/// <summary>The fields that the message had beside its application properties. Null is a field that is not set.</summary>
public sealed class MessageFields
{
    /// <summary>
    /// The one that all events without a field share, so that they allocate nothing for it. <see cref="TrySet"/> makes an
    /// instance for the first field of an event, so no field is ever set on this one.
    /// </summary>
    internal static MessageFields None { get; } = new();

    internal MessageFields() { }

    /// <summary>An id that the sender gave the message.</summary>
    public string? MessageId { get; private set; }

    /// <summary>Who sent the message, as the sender says.</summary>
    public ReadOnlyMemory<byte>? UserId { get; private set; }

    /// <summary>Where the sender wants the message to go.</summary>
    public string? To { get; private set; }

    /// <summary>What the message is about. Some clients call it the label.</summary>
    public string? Subject { get; private set; }

    /// <summary>Where an answer is to go.</summary>
    public string? ReplyTo { get; private set; }

    /// <summary>An id that connects the message with others.</summary>
    public string? CorrelationId { get; private set; }

    /// <summary>The type of the body, such as <c>application/json</c>.</summary>
    public string? ContentType { get; private set; }

    /// <summary>How the body is encoded beside its type, such as <c>gzip</c>.</summary>
    public string? ContentEncoding { get; private set; }

    /// <summary>When the message is no longer of use, as the sender says.</summary>
    public DateTimeOffset? AbsoluteExpiryTime { get; private set; }

    /// <summary>When the message was made, as the sender says.</summary>
    public DateTimeOffset? CreationTime { get; private set; }

    /// <summary>The group that the message belongs to.</summary>
    public string? GroupId { get; private set; }

    /// <summary>The message's place in its group.</summary>
    public uint? GroupSequence { get; private set; }

    /// <summary>The group that an answer is to belong to.</summary>
    public string? ReplyToGroupId { get; private set; }

    /// <summary>Whether an annotation with this key is a field.</summary>
    internal static bool Has(string key) =>
        key
            is "message-id"
                or "user-id"
                or "to"
                or "subject"
                or "reply-to"
                or "correlation-id"
                or "content-type"
                or "content-encoding"
                or "absolute-expiry-time"
                or "creation-time"
                or "group-id"
                or "group-sequence"
                or "reply-to-group-id";

    /// <summary>
    /// Sets the field that this entry is, and makes <paramref name="fields"/> for the first one. False if the value does not
    /// fit the field, which then stays unset.
    /// </summary>
    internal static bool TrySet(ref MessageFields? fields, in StoredProperty stored)
    {
        if (stored.IsUnusable)
        {
            return false;
        }
        StoredProperty property = LostValue.Replaced(stored);
        return property.Key switch
        {
            "user-id" => TrySetUserId(ref fields, property),
            "group-sequence" => TrySetGroupSequence(ref fields, property),
            "absolute-expiry-time" or "creation-time" => TrySetTime(ref fields, property),
            _ => TrySetText(ref fields, property),
        };
    }

    private static bool TrySetUserId(ref MessageFields? fields, in StoredProperty property)
    {
        if (property.Kind is not PropertyKind.Bytes)
        {
            return false;
        }
        (fields ??= new MessageFields()).UserId = property.Bytes;
        return true;
    }

    private static bool TrySetGroupSequence(ref MessageFields? fields, in StoredProperty property)
    {
        if (property.Kind is not PropertyKind.Long || property.Long is < 0 or > uint.MaxValue)
        {
            return false;
        }
        (fields ??= new MessageFields()).GroupSequence = (uint)property.Long;
        return true;
    }

    private static bool TrySetTime(ref MessageFields? fields, in StoredProperty property)
    {
        if (property.Kind is not PropertyKind.String || UtcTime.Parse(property.Text) is not DateTimeOffset time)
        {
            return false;
        }
        fields ??= new MessageFields();
        if (property.Key is "creation-time")
        {
            fields.CreationTime = time;
        }
        else
        {
            fields.AbsoluteExpiryTime = time;
        }
        return true;
    }

    private static bool TrySetText(ref MessageFields? fields, in StoredProperty property)
    {
        if (property.Kind is not PropertyKind.String || LostValue.IsIn(property.Text))
        {
            return false;
        }
        (fields ??= new MessageFields()).SetText(property.Key, property.Text);
        return true;
    }

    private void SetText(string key, string text)
    {
        switch (key)
        {
            case "message-id":
                MessageId = text;
                break;
            case "to":
                To = text;
                break;
            case "subject":
                Subject = text;
                break;
            case "reply-to":
                ReplyTo = text;
                break;
            case "correlation-id":
                CorrelationId = text;
                break;
            case "content-type":
                ContentType = text;
                break;
            case "content-encoding":
                ContentEncoding = text;
                break;
            case "group-id":
                GroupId = text;
                break;
            default:
                ReplyToGroupId = text;
                break;
        }
    }
}
