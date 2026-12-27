using System.Text.RegularExpressions;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Shouldly;
using Xunit;

namespace Spruit.Docs.Tests;

/// <summary>
/// Every sample's page has the section that says what the sample leaves out for production, in the form that
/// docs/contributing/documentation.md asks for, and the code that the page shows points back to it. Whether the points are the
/// right ones is for the review. That each include and each link resolves is what <see cref="LinkTests"/> checks.
/// </summary>
public sealed partial class SampleListTests
{
    private const string Heading = "Before you use this in production";
    private const string Address = "https://pcshrosbree.github.io/spruit/";
    private const int MostPoints = 4;

    [Fact]
    public void EverySample_SaysWhatItLeavesOut()
    {
        var samples = Site
            .Instance.Pages.Where(p =>
                p.Value.StartsWith("samples/", StringComparison.Ordinal)
                && p.Value is not ("samples/index.html" or "samples/production.html" or "samples/act-safely.html")
            )
            .ToList();

        samples.Count.ShouldBeGreaterThan(6, "too few samples were found for this check to prove anything");
        samples.SelectMany(p => Problems(p.Key, p.Value, File.ReadAllText(p.Key), Read)).ShouldBeEmpty();
    }

    // Each case changes one thing on a page, or in the code that it shows, where all is right.
    [Theory]
    [InlineData("", "", null)]
    [InlineData(
        "## Before you use this in production\n",
        "```markdown\n## Before you use this in production\n```\n",
        "has no section"
    )]
    [InlineData("## Before you use this in production\n", "### Before you use this in production\n", "has no section")]
    [InlineData("## Next\n", "## Before you use this in production\n", "has more than one section")]
    [InlineData("- **a.** x\n", "", "has 0 points")]
    [InlineData("- **a.** x\n", "1. a\n2. b\n3. c\n4. d\n", null)]
    [InlineData("- **a.** x\n", "1. a\n2. b\n3. c\n4. d\n5. e\n", "has 5 points")]
    [InlineData("[more](./production.md#a)", "`[more](production.md)`", "has no link to production.md")]
    [InlineData("[more](./production.md#a)", "![more](production.md)", "has no link to production.md")]
    [InlineData("[more](./production.md#a)", "[more](./index.md#a)", "has no link to production.md")]
    [InlineData("[more](./production.md#a)\n\n- **a.** x\n", "- **a.** x [more](production.md)\n", null)]
    [InlineData(
        "[more](./production.md#a)\n\n- **a.** x\n\n## Next\n",
        "- **a.** x\n\n## Next\n\n[more](production.md)\n",
        "has no link to production.md"
    )]
    [InlineData("A.cs#show", "A.cs?name=show", null)]
    [InlineData("A.cs#show", "A.cs?name=bare", "in A.cs?name=bare does not begin with")]
    [InlineData("A.cs#show", "A.cs#other", "in A.cs#other does not begin with")]
    [InlineData("A.cs#show", "A.cs#second", "in A.cs#second does not begin with")]
    [InlineData("B.fs#show", "B.fs#bare", "in B.fs#bare does not begin with")]
    [InlineData(
        "[!code-csharp[](A.cs#show)]\n\n[!code-fsharp[](B.fs#show)]",
        "[!code-text[](expected.txt)]\n\n[!code-fsharp[](B.fs#bare)]",
        "in B.fs#bare does not begin with"
    )]
    [InlineData("A.cs#show", "../dotnet/samples/Spruit.Samples.ApacheAvro/A.cs#bare", null)]
    [InlineData("- b\n", "```markdown\n[!code-csharp[](A.cs#bare)]\n```\n", null)]
    [InlineData("- b\n", "[!code-text[](expected.txt)]\n", null)]
    public void Problems_OneThingChanged_NamesIt(string old, string changed, string? problem)
    {
        const string Page =
            "[!code-csharp[](A.cs#show)]\n\n[!code-fsharp[](B.fs#show)]\n\n## Before you use this in production\n\n[more](./production.md#a)\n\n- **a.** x\n\n## Next\n\n- b\n";
        const string Note = "// Before you use this in production: https://pcshrosbree.github.io/spruit/samples/";
        // The first line names a region and does not open one. Of the regions, only this one begins as it has to.
        const string CSharp =
            $"// See <show>.\n#region show\n{Note}name.html\nx\n#endregion\n#region bare\nx\n#endregion\n#region other\n{Note}other.html\n#endregion\n#region second\nx\n{Note}name.html\n#endregion\n";
        const string FSharp = $"// <show>\n{Note}name.html\nx\n// </show>\n// <bare>\nx\n// </bare>\n";
        string page = old.Length > 0 ? Page.Replace(old, changed, StringComparison.Ordinal) : Page;
        string.Equals(page, Page, StringComparison.Ordinal).ShouldBe(old.Length == 0);

        var found = Problems(Path.GetFullPath("samples/name.md"), "samples/name.html", page, file =>
                file.EndsWith(".fs", StringComparison.Ordinal) ? FSharp : CSharp
            )
            .ToList();

        if (problem is null)
        {
            found.ShouldBeEmpty();
        }
        else
        {
            found.ShouldHaveSingleItem().ShouldContain(problem);
        }
    }

    /// <summary>What an include names, or nothing: that the file is there is for <see cref="LinkTests"/>.</summary>
    private static string Read(string file) => File.Exists(file) ? File.ReadAllText(file) : "";

    private static IEnumerable<string> Problems(string page, string url, string text, Func<string, string> read)
    {
        MarkdownDocument document = Markdown.Parse(text, LinkTests.s_pipeline);
        var headings = document
            .OfType<HeadingBlock>()
            .Where(h => h.Level == 2 && string.Equals(Text(h), Heading, StringComparison.Ordinal))
            .ToList();
        if (headings.Count != 1)
        {
            yield return $"{url} has {(headings.Count == 0 ? "no" : "more than one")} section '## {Heading}'";
            yield break;
        }

        var section = document
            .SkipWhile(b => b != headings[0])
            .Skip(1)
            .TakeWhile(b => b is not HeadingBlock { Level: 2 })
            .ToList();
        int points = section.OfType<ListBlock>().Sum(list => list.Count);
        if (points is 0 or > MostPoints)
        {
            yield return $"{url} has {points} points under '{Heading}', and not 1 to {MostPoints}";
        }

        string folder = Path.GetDirectoryName(page)!; // A page path always has a folder.
        string shared = Path.Combine(folder, "production.md");
        if (
            !section
                .SelectMany(b =>
                    b is LeafBlock leaf
                        ? leaf.Inline?.Descendants<LinkInline>() ?? []
                        : b.Descendants().OfType<LinkInline>()
                )
                .Any(l =>
                    !l.IsImage
                    && string.Equals(
                        Path.GetFullPath(Path.Combine(folder, (l.Url ?? "").Split('#')[0])),
                        shared,
                        StringComparison.Ordinal
                    )
                )
        )
        {
            yield return $"{url} has no link to production.md under '{Heading}'";
        }

        string note = $"// {Heading}: {Address}{url}";
        foreach (Match include in LinkTests.CodeIncludes(text))
        {
            string target = include.Groups["path"].Value;
            (string file, string region) = LinkTests.IncludeTarget(page, target);
            // What the page shows without Spruit, and what a program prints, need no comment.
            if (Comparison().IsMatch(file) || file.EndsWith(".txt", StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(FirstLine(read(file), region), note, StringComparison.Ordinal))
            {
                yield return $"{url}: the region in {target} does not begin with '{note}'";
            }
        }
    }

    private static string Text(HeadingBlock heading) =>
        string.Concat(heading.Inline?.Descendants<LiteralInline>().Select(l => l.Content.ToString()) ?? []);

    /// <summary>The line behind the one that opens the region, or an empty one.</summary>
    private static string FirstLine(string source, string region)
    {
        string opens = $@"^\s*(?:#region\s+{Regex.Escape(region)}|//\s*<{Regex.Escape(region)}>)\s*$";
        return source
            .ReplaceLineEndings("\n")
            .Split('\n')
            .SkipWhile(line => !Regex.IsMatch(line, opens, RegexOptions.None, TimeSpan.FromSeconds(1)))
            .Skip(1)
            .FirstOrDefault()
            ?.Trim()
            ?? "";
    }

    /// <summary>A file of one of the comparisons with Apache Avro.</summary>
    [GeneratedRegex(
        @"[\\/](?:dotnet[\\/]samples[\\/]Spruit\.Samples\.(?:FSharp\.)?ApacheAvro|rust[\\/]samples[\\/]apache-avro)[\\/]",
        RegexOptions.None,
        1000
    )]
    private static partial Regex Comparison();
}
