using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Tests.Capture;

namespace Spruit.EventHubs.Fuzz;

/// <summary>Takes an input as the beginning of a file, and reads its header.</summary>
/// <remarks>
/// <b>What has to hold:</b> the header is read or refused with a <see cref="CaptureFormatException"/>. In pieces it gives the same as
/// whole. A header that is read ends inside the input. The bytes up to that end give the same one, and without the last of them it is refused.
/// <para>
/// The schema's text is taken from the header and goes no further: .NET's JSON reader would read it, and only our own code is
/// tested here.
/// </para>
/// </remarks>
internal static class HeaderTarget
{
    public static void Run(byte[] input)
    {
        if (Read(input) is not CaptureHeader header)
        {
            return;
        }
        int end = checked((int)header.End);
        end.ShouldBeLessThanOrEqualTo(input.Length);
        Read(input[..end]).ShouldBe(header);
        Read(input[..(end - 1)]).ShouldBeNull();
    }

    /// <summary>The header, or null if it is refused.</summary>
    private static CaptureHeader? Read(byte[] input)
    {
        try
        {
            return Pieces.FromEach(input, source => source.ReadHeader(CaptureLimits.Default), header => $"{header}");
        }
        catch (CaptureFormatException)
        {
            return null;
        }
    }
}
