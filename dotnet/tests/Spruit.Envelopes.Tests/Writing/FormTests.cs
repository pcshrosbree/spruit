using System.Text.RegularExpressions;
using CsCheck;
using Shouldly;
using Spruit.Envelopes.Writing;
using Xunit;

namespace Spruit.Envelopes.Tests.Writing;

/// <summary>The forms of the RFCs, compared with patterns that stand close to their grammars, over texts that are nearly right.</summary>
public sealed class FormTests
{
    private const int Texts = 200_000;

    private static readonly string[] s_ofUris =
    [
        "a",
        "Z",
        "7",
        "-",
        ".",
        "_",
        "~",
        "!",
        "$",
        "&",
        "'",
        "(",
        ")",
        "*",
        "+",
        ",",
        ";",
        "=",
        ":",
        ":",
        ":",
        "@",
        "/",
        "/",
        "//",
        "?",
        "#",
        "%C3",
        "%a9",
        "%",
        "%0",
        "%zz",
        " ",
        "\"",
        "<",
        "\\",
        "^",
        "`",
        "{",
        "|",
        "\u00e9",
        "http:",
        "urn:",
        "1a:",
        "[",
        "]",
        "[::1]",
        "[v1.a:b]",
        "[1:2:3:4:5:6:7:8]",
        "::",
        "1:",
        ":1",
        "abcd",
        "12345",
        "1.2.3.4",
        "255",
        "256",
        "01.2.3.4",
        "80",
    ];

    private static readonly string[] s_ofAddresses =
    [
        "0",
        "1",
        "ab",
        "ABCD",
        "12345",
        "g",
        ":",
        ":",
        ":",
        "::",
        "1:2:3:4:5:6:",
        "1.2.3.4",
        "1.2.3",
        "255.255.255.255",
        "256.1.1.1",
        "1.2.3.04",
        ".",
        "v1.",
        "V",
        "%25",
    ];

    private static readonly string[] s_ofMediaTypes =
    [
        "a",
        "Z",
        "7",
        "text",
        "/",
        "/",
        ";",
        ";",
        "=",
        "=",
        " ",
        "  ",
        "\"",
        "\"",
        "\\",
        "\\\"",
        "+",
        "-",
        ".",
        "!",
        "|",
        "~",
        "(",
        ")",
        "<",
        ",",
        ":",
        "@",
        "[",
        "?",
        "\u00e9",
        "\\\u00e9",
        "\u20ac",
        "\ud83d\ude00",
        "charset=utf-8",
        "a=\"b c\"",
        "text/plain",
    ];

    [Fact]
    public void IsReference_AnyPieces_IsAsTheGrammarSays() =>
        Compare(Pieces(s_ofUris, 8), text => UriForm.IsReference(text), SecondWay.UriReference);

    [Fact]
    public void IsReference_AnyAddress_IsAsTheGrammarSays() =>
        Compare(
            Pieces(s_ofAddresses, 9).Select(text => $"//[{text}]"),
            text => UriForm.IsReference(text),
            SecondWay.UriReference
        );

    [Fact]
    public void IsAbsolute_AnyPieces_IsAsTheGrammarSays() =>
        Compare(
            Gen.Select(One.Of("", "a:", "http:", "a+-.1:", "1:"), Pieces(s_ofUris, 6), string.Concat),
            text => UriForm.IsAbsolute(text),
            SecondWay.AbsoluteUri
        );

    [Fact]
    public void IsRight_AnyPiecesOfAMediaType_IsAsTheGrammarSays() =>
        Compare(
            Gen.Select(One.Of("", "text/plain", "text/plain;a="), Pieces(s_ofMediaTypes, 7), string.Concat),
            text => MediaTypeForm.IsRight(text),
            SecondWay.MediaType
        );

    /// <summary>A possible time, optionally shortened or changed at one position.</summary>
    [Fact]
    public void IsRight_AnyTimeWithAFewChanges_IsAsTheGrammarSays()
    {
        Gen<string> time = Gen.Select(
            Gen.Select(Gen.Int[0, 9999], Gen.Int[0, 13], Gen.Int[0, 32]),
            Gen.Select(Gen.Int[0, 24], Gen.Int[0, 60], Gen.Int[0, 60]),
            One.Of("", "", ".5", ".123456789012", ".", ",5"),
            One.Of("Z", "Z", "z", "+00:00", "-23:59", "+24:00", "-00:60", "+0000", "", "ZZ"),
            (date, clock, fraction, offset) =>
                $"{date.Item1:0000}-{date.Item2:00}-{date.Item3:00}T{clock.Item1:00}:{clock.Item2:00}:{clock.Item3:00}{fraction}{offset}"
        );
        Compare(
            Gen.Select(
                time,
                Gen.Int[0, 30],
                One.Of("", "", "", "t", " ", "0", "9", "\u0661", "-", ":"),
                Gen.Bool,
                Change
            ),
            text => TimeForm.IsRight(text),
            SecondWay.Time
        );
    }

    [Theory]
    [InlineData("2026-04-30T10:00:00Z", true)]
    [InlineData("2026-04-30t10:00:00Z", false)]
    [InlineData("2026-04-30T10:00:00z", false)]
    public void IsRight_ASmallLetter_IsRefused(string text, bool isRight) => TimeForm.IsRight(text).ShouldBe(isRight);

    /// <summary>Every day from the year 0 on that a leap rule could get wrong.</summary>
    [Fact]
    public void IsRight_The29thOfFebruary_OnlyInLeapYears()
    {
        for (int year = 0; year <= 9999; year++)
        {
            string text = $"{year:0000}-02-29T00:00:00Z";
            TimeForm.IsRight(text).ShouldBe(SecondWay.Time.IsMatch(text), text);
        }
    }

    private static string Change(string text, int at, string other, bool isCut)
    {
        int place = Math.Min(at, text.Length);
        return isCut && other.Length == 0 ? text[..place]
            : place == text.Length || other.Length == 0 ? text
            : $"{text[..place]}{other}{text[(place + 1)..]}";
    }

    private static Gen<string> Pieces(string[] pieces, int most) =>
        One.Of(pieces).Array[0, most].Select(some => string.Concat(some));

    /// <summary>Both ways have to agree on every text. Both answers have to come often enough, or the texts would show little.</summary>
    private static void Compare(Gen<string> texts, Func<string, bool> form, Regex pattern)
    {
        int right = 0;
        texts.Sample(
            text =>
            {
                bool isRight = form(text);
                isRight.ShouldBe(pattern.IsMatch(text), text);
                if (isRight)
                {
                    Interlocked.Increment(ref right);
                }
            },
            iter: Texts
        );
        right.ShouldBeInRange(Texts / 200, Texts - (Texts / 200));
    }
}
