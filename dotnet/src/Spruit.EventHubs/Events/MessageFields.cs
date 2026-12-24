using Spruit.EventHubs.Capture;

namespace Spruit.EventHubs.Events;

/// <summary>The fields of a message's properties section (EVENT-10). Null is a field that is not set.</summary>
internal sealed class MessageFields
{
    public string? MessageId { get; private set; }

    public ReadOnlyMemory<byte>? UserId { get; private set; }

    public string? To { get; private set; }

    public string? Subject { get; private set; }

    public string? ReplyTo { get; private set; }

    public string? CorrelationId { get; private set; }

    public string? ContentType { get; private set; }

    public string? ContentEncoding { get; private set; }

    public DateTimeOffset? AbsoluteExpiryTime { get; private set; }

    public DateTimeOffset? CreationTime { get; private set; }

    public string? GroupId { get; private set; }

    public uint? GroupSequence { get; private set; }

    public string? ReplyToGroupId { get; private set; }

    /// <summary>Whether an entry of <c>SystemProperties</c> with this key is a field.</summary>
    public static bool Has(string key) =>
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
    public static bool TrySet(ref MessageFields? fields, in StoredProperty stored)
    {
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
