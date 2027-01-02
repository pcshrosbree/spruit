using Shouldly;
using Spruit.EventHubs.Live;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>After which endings the hub is opened again, and what the strategy hears of them.</summary>
public sealed class HubTryFailureTests
{
    private static string? Of(string kind, string step, string condition = nameof(HubCondition.None)) =>
        HubTryFailure
            .Of(
                new HubEnding(
                    Enum.Parse<HubEndingKind>(kind),
                    Enum.Parse<HubStep>(step),
                    Enum.Parse<HubCondition>(condition)
                )
            )
            ?.ToString();

    [Theory]
    [InlineData("AnotherReader", "Receiving")]
    [InlineData("RightRefused", "SignIn")]
    [InlineData("TokenRefused", "SignIn")]
    [InlineData("PlaceRefused", "OpeningLink")]
    [InlineData("NotFound", "OpeningLink")]
    [InlineData("BadAnswer", "Receiving")]
    public void Of_WhatOnlyAPersonCanMend_IsNoFailureToTryAgainAfter(string kind, string step) =>
        Of(kind, step).ShouldBeNull();

    /// <summary>The read ends with the lack of memory (decision 0132, point 7). A connection that lacks memory for itself has broken: see below.</summary>
    [Theory]
    [InlineData("SignIn")]
    [InlineData("Receiving")]
    public void Of_ALackOfMemoryForAToken_IsNoFailureToTryAgainAfter(string step) =>
        Of(nameof(HubEndingKind.TokenLacksMemory), step).ShouldBeNull();

    [Theory]
    [InlineData("NotFound", "Name", "HostNotFound")]
    [InlineData("NoToken", "SignIn", "NoToken")]
    [InlineData("GivenUp", "OpeningLink", "NoAnswer")]
    [InlineData("TooManyReaders", "OpeningLink", "TooManyReaders")]
    [InlineData("Busy", "OpeningLink", "Busy")]
    [InlineData("Busy", "Receiving", "Busy")]
    [InlineData("TokenRanOut", "Receiving", "BrokenOff")]
    [InlineData("TokenRanOut", "OpeningLink", "NoToken")]
    [InlineData("ConnectionFailed", "Tcp", "NoConnection")]
    [InlineData("ConnectionFailed", "Tls", "NoConnection")]
    [InlineData("ConnectionFailed", "SignIn", "BrokenOff")]
    [InlineData("ConnectionFailed", "Receiving", "BrokenOff")]
    [InlineData("ConnectionLacksMemory", "Receiving", "BrokenOff")]
    [InlineData("ClosedWithoutError", "Receiving", "BrokenOff")]
    [InlineData("ClosedWithoutError", "OpeningLink", "Unknown")]
    public void Of_EachOtherKind_IsWhatTheStrategyHears(string kind, string step, string failure) =>
        Of(kind, step).ShouldBe(failure);

    [Theory]
    [InlineData("InternalError", "ServerError", "ServerError")]
    [InlineData("Timeout", "ServerError", "ServerError")]
    [InlineData("ServerBusy", "Busy", "Busy")]
    [InlineData("ConnectionForced", "BrokenOff", "BrokenOff")]
    [InlineData("DetachForced", "BrokenOff", "Unknown")]
    [InlineData("EntityUpdated", "BrokenOff", "Unknown")]
    [InlineData("None", "BrokenOff", "Unknown")]
    [InlineData("ResourceLimitExceeded", "Unknown", "Unknown")]
    [InlineData("Unknown", "Unknown", "Unknown")]
    public void Of_AnotherKind_GoesByTheConditionAndTheStep(string condition, string whenOpen, string atAnOpening)
    {
        Of("Other", "Receiving", condition).ShouldBe(whenOpen);
        Of("Other", "OpeningLink", condition).ShouldBe(atAnOpening);
    }
}
