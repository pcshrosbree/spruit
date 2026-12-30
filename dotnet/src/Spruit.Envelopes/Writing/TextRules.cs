using System.Buffers;
using System.Text;

namespace Spruit.Envelopes.Writing;

/// <summary>What holds for every text that a program gives: a field, another attribute, or the content type (ENV-8).</summary>
internal static class TextRules
{
    private const int LastOfTheBasicPlane = 0xFFFF;

    /// <summary>Capture writes a text with this end in place of a value that it can't store.</summary>
    private const string EndOfAnError = " cannot be converted to an Avro type";

    // Capture's file has these two times as dates without a value, and a reader drops them.
    private const string FirstTime = "0001-01-01T00:00:00.0000000";
    private const string LastTime = "9999-12-31T23:59:59.9999999";

    /// <summary>The printable characters of ASCII, from the space to the tilde.</summary>
    private static readonly SearchValues<char> s_printable = SearchValues.Create(
        " !\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~"
    );

    /// <summary>The first of the three reasons for every text that applies, or null.</summary>
    internal static RefusalReason? Refuse(string text)
    {
        bool isAbove = false;
        ReadOnlySpan<char> rest = text;
        // Most texts have none but the printable characters of ASCII.
        int start = rest.IndexOfAnyExcept(s_printable);
        rest = start < 0 ? default : rest[start..];
        while (!rest.IsEmpty)
        {
            bool isWhole = Rune.DecodeFromUtf16(rest, out Rune one, out int length) is OperationStatus.Done;
            if (!isWhole || Rune.IsControl(one) || IsNoncharacter(one.Value))
            {
                return RefusalReason.ForbiddenCharacter;
            }
            isAbove |= one.Value > LastOfTheBasicPlane;
            rest = rest[length..];
        }
        return isAbove ? RefusalReason.AboveTheBasicPlane
            : ReadsAsAnError(text) ? RefusalReason.ReadsAsAnError
            : null;
    }

    /// <summary>The last two code points of each plane, and 32 in the middle of the first.</summary>
    private static bool IsNoncharacter(int codePoint) =>
        (codePoint & 0xFFFE) == 0xFFFE || codePoint is >= 0xFDD0 and <= 0xFDEF;

    private static bool ReadsAsAnError(string text) =>
        text.EndsWith(EndOfAnError, StringComparison.Ordinal) || text is FirstTime or LastTime;
}
