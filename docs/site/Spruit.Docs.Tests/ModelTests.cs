using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Spruit.Docs.Tests;

/// <summary>
/// The two drawings of the stream say in short what another file says in full. These tests fail when one of the two
/// changes and the other does not: the nine ideas on the home page, and the five states on the page of the reader.
/// They compare names and sentences. Whether a sentence is right is for the review.
/// </summary>
public sealed class ModelTests
{
    private const RegexOptions Options = RegexOptions.Singleline | RegexOptions.CultureInvariant;
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(1);

    [Fact]
    public void HomePage_Ideas_AreTheBrandsNineGlyphs()
    {
        var site = Site.Instance;
        var brand = File.ReadAllText(Path.Combine(site.Repository, "assets", "README.md"));
        var section = Between(brand, "## Documentation icons (`docs-icons/`)", "\n## ");
        var glyphs = Values(section, @"^\| `([a-z-]+)` \|", RegexOptions.Multiline);
        glyphs.Count.ShouldBe(9);

        var page = File.ReadAllText(Path.Combine(site.Source, "index.md"));
        var chips = Values(page, @"<label class=""chip"">.*?</label>", group: 0);
        chips
            .Select(chip => Values(chip, @"docs-icons/([a-z-]+)-24\.svg").ShouldHaveSingleItem())
            .ShouldBe(glyphs, ignoreOrder: true);
        foreach (var chip in chips)
        {
            // The glyph has the idea's name, but for two: "group" is short, and "archive" is the brand's older word.
            var glyph = Value(chip, @"docs-icons/([a-z-]+)-24\.svg");
            Value(chip, @"docs-icons/([a-z-]+)-24-dark\.svg").ShouldBe(glyph);
            var name = Value(chip, @"<span class=""chip-name"">([^<]+)</span>");
            var expected = glyph switch
            {
                "group" => "partition-group",
                "archive" => "files",
                _ => glyph,
            };
            name.Replace(' ', '-').ShouldBe(expected, StringCompareShould.IgnoreCase);
        }

        // Each idea has one text, and the text opens with the idea's name.
        var ideas = chips.Select(chip =>
            (Value(chip, @"value=""([^""]+)"""), Value(chip, @"<span class=""chip-name"">([^<]+)</span>"))
        );
        var texts = Matches(page, @"<p class=""panel"" data-idea=""([^""]+)""><strong>([^<]+)\.</strong>")
            .Select(text => (text.Groups[1].Value, text.Groups[2].Value));
        texts.ShouldBe(ideas);
    }

    [Fact]
    public void ReaderDrawing_States_SayWhatTheListSays()
    {
        var site = Site.Instance;
        var page = File.ReadAllText(Path.Combine(site.Repository, "docs", "design", "reader.md"));
        page.ShouldContain("\n<!-- states-lane -->\n\n1. ");
        var section = Between(page, "<!-- states-lane -->", "\n<div class=\"callout");
        var rules = Matches(section, @"^\d+\. \*\*([^*]+)\.\*\*(.*?)(?=^\d+\. |\z)", RegexOptions.Multiline)
            .Select(rule => (Name: rule.Groups[1].Value, Text: Plain(rule.Groups[2].Value)))
            .ToList();
        rules.Count.ShouldBe(5);

        var drawing = File.ReadAllText(Path.Combine(site.Folder, "template", "states-lane.js"));
        Values(drawing, @"<span class=""chip-name"">([^<]+)</span>").ShouldBe(rules.Select(rule => rule.Name));
        string[] numbers = ["1", "2", "3", "4", "5"];
        Values(drawing, @"name=""state"" value=""(\d)""").ShouldBe(numbers);
        Values(drawing, @"<span class=""num"">(\d)</span>").ShouldBe(numbers);
        Values(drawing, @"data-state=""(\d)""").ShouldBe(numbers);
        var texts = Matches(drawing, @"<p class=""panel"" data-state=""\d""><strong>([^<]+)\.</strong> (.*?)</p>")
            .Select(text => (Name: text.Groups[1].Value, Text: text.Groups[2].Value))
            .ToList();
        texts.Select(text => text.Name).ShouldBe(rules.Select(rule => rule.Name));
        foreach (var (text, rule) in texts.Zip(rules))
        {
            foreach (var sentence in text.Text.TrimEnd('.').Split(". "))
            {
                // A sentence of the drawing is a sentence of the rule, or its beginning up to a comma or a colon.
                Regex
                    .IsMatch(
                        rule.Text,
                        @"(^|[.:] |Then )" + Regex.Escape(sentence) + "(?=[.,:]|$)",
                        Options | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture,
                        s_limit
                    )
                    .ShouldBeTrue($"the drawing's text of {text.Name}: {sentence}");
            }
        }
    }

    /// <summary>A rule's words alone: no references, no links' addresses, no emphasis, and one space between words.</summary>
    private static string Plain(string markdown)
    {
        var text = Regex.Replace(markdown, @"\s+\((?:see )?\[[^\]]+\]\([^)]+\)\)", "", Options, s_limit);
        text = Regex.Replace(text, @"\[(?<words>[^\]]+)\]\([^)]+\)", "${words}", Options, s_limit);
        text = text.Replace("*", "", StringComparison.Ordinal);
        return Regex.Replace(text, @"\s+", " ", Options, s_limit).Trim();
    }

    private static string Between(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        from.ShouldBeGreaterThanOrEqualTo(0, start);
        from += start.Length;
        var to = text.IndexOf(end, from, StringComparison.Ordinal);
        to.ShouldBeGreaterThan(from, end);
        return text[from..to];
    }

    private static List<Match> Matches(string text, string pattern, RegexOptions more = RegexOptions.None)
    {
        var found = Regex.Matches(text, pattern, Options | more, s_limit).ToList();
        found.ShouldNotBeEmpty(pattern);
        return found;
    }

    private static List<string> Values(
        string text,
        string pattern,
        RegexOptions more = RegexOptions.None,
        int group = 1
    ) => [.. Matches(text, pattern, more).Select(match => match.Groups[group].Value)];

    private static string Value(string text, string pattern) => Values(text, pattern).ShouldHaveSingleItem();
}
