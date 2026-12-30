using CsCheck;

namespace Spruit.Envelopes.Tests.Writing;

/// <summary>Draws one of a few given texts. A text that stands there twice comes twice as often.</summary>
internal static class One
{
    internal static Gen<string> Of(params string[] texts) => Gen.Int[0, texts.Length - 1].Select(at => texts[at]);
}
