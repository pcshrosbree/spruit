using Azure.Core;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Tests.Reading;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>A connection whose receivers cannot be counted once. That stands for a mistake of Spruit's own in the middle of a step.</summary>
internal sealed class MiscountedSeat : HubSeatState
{
    public const string Miscounted = "The receivers were not counted.";

    /// <summary>So often they have been counted.</summary>
    public int Counts { get; private set; }

    /// <summary>The count with this number fails. The first one has the number 1.</summary>
    public int FailsAt { get; set; }

    /// <summary>Only what is counted in the method with this name has a number. Null for all.</summary>
    public string? CountsIn { get; init; }

    /// <summary>That has happened.</summary>
    public bool HasFailed { get; private set; }

    public override int Receivers
    {
        get
        {
            if ((CountsIn is { } method && !SetClock.IsIn(method)) || ++Counts != FailsAt)
            {
                return base.Receivers;
            }
            HasFailed = true;
            throw new InvalidOperationException(Miscounted);
        }
    }
}

/// <summary>The rules as most tests ask them: whose receiver it is, and which renewal, does not matter there.</summary>
internal static class HubRulesInTests
{
#pragma warning disable IDISP004 // It holds nothing here: to dispose of it only calls back, and these call nobody.
    /// <summary>A receiver opens.</summary>
    public static bool AddReceiver(this HubTokenRules rules, HubSeatState seat, HubMoment now) =>
        rules.AddReceiver(seat, new HubReceiving(static _ => { }), now);

    /// <summary>The one that came last is over. If there is none, the rules only look at the time.</summary>
    public static void RemoveReceiver(this HubTokenRules rules, HubSeatState seat, HubMoment now)
    {
        if (seat.Receiving.Count > 0)
        {
            rules.RemoveReceiver(seat, seat.Receiving[^1], now);
        }
        else
        {
            rules.Settle(now);
        }
    }

#pragma warning restore IDISP004

    /// <summary>A renewal begins.</summary>
    public static void FetchBegins(this HubTokenRules rules) => rules.RenewalBegins(new HubRenewal());

    /// <summary>The one that is under way is over.</summary>
    public static void FetchIsOver(this HubTokenRules rules, HubMoment now)
    {
        if (rules.Renewal is { } renewal)
        {
            rules.RenewalIsOver(renewal, now);
        }
    }

    /// <summary>A token comes, for the renewal or for openings alone. If no renewal is under way, one is for this moment.</summary>
    public static HubToken TokenCame(
        this HubTokenRules rules,
        AccessToken given,
        TimeSpan deliverBy,
        HubMoment now,
        bool isRenewal
    )
    {
        if (!isRenewal || rules.Renewal is not null)
        {
            return rules.TokenCame(given, deliverBy, now, isRenewal ? rules.Renewal : null);
        }
        HubRenewal renewal = new();
        rules.RenewalBegins(renewal);
        HubToken token = rules.TokenCame(given, deliverBy, now, renewal);
        rules.RenewalIsOver(renewal, now);
        return token;
    }
}
