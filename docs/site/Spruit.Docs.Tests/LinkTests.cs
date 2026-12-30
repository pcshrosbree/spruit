using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Shouldly;
using Xunit;

namespace Spruit.Docs.Tests;

/// <summary>
/// Every relative link, image, anchor and code include on every page of the site resolves. A link
/// may name another page of the site (and a heading on it), a page of the rustdoc output for a
/// crate in rust/crates, or any other file or folder in the repository, which the site's template
/// turns into a link to that file on GitHub. A file that git ignores is on one machine only, so it
/// counts as missing. An image must be published with the site. A code
/// include must name a file that exists and, when it names a region, a region in that file. A
/// DocFX tab marker, such as <c># [C#](#tab/csharp)</c>, is not a link and is not checked.
/// DocFX's own check of file links is lowered to information in docfx.json, because it also
/// flags the links to repository files; this test is the check instead.
/// </summary>
public sealed partial class LinkTests
{
    internal static readonly MarkdownPipeline s_pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseAutoIdentifiers(Markdig.Extensions.AutoIdentifiers.AutoIdentifierOptions.GitHub)
        .Build();

    private const string Ignored = "git ignores it, so it is not in the repository on GitHub";

    private readonly Dictionary<string, HashSet<string>> _anchors = new(StringComparer.Ordinal);

    [Fact]
    public void Links_EveryPage_Resolve()
    {
        var site = Site.Instance;
        var problems = new List<string>();
        var checkedLinks = 0;
        foreach (var page in site.Pages.Keys.Order(StringComparer.Ordinal))
        {
            var label = Site.Relative(site.Folder, page);
            var text = ReadIncludes(site.Repository, page, label, problems);
            var document = Markdown.Parse(text, s_pipeline);
            foreach (var (url, line, image) in Links(document))
            {
                checkedLinks++;
                var problem = Check(site, page, url, image);
                if (problem is not null)
                {
                    problems.Add($"{label} line {line + 1}: {url}: {problem}");
                }
            }
        }
        problems.ShouldBeEmpty();
        checkedLinks.ShouldBeGreaterThan(100, "too few links were found for this check to prove anything");
    }

    /// <summary>
    /// Checks the page's code includes and returns its text with each one blanked out, so that
    /// Markdown does not read its path as a link. Includes inside code are examples, not includes.
    /// </summary>
    private static string ReadIncludes(string repository, string page, string label, List<string> problems)
    {
        var text = File.ReadAllText(page);
        var blanked = new StringBuilder(text);
        foreach (var include in CodeIncludes(text))
        {
            var line = text.AsSpan(0, include.Index).Count('\n') + 1;
            var problem = CheckInclude(
                repository,
                page,
                include.Groups["language"].Value,
                include.Groups["path"].Value
            );
            if (problem is not null)
            {
                problems.Add($"{label} line {line}: {include.Value}: {problem}");
            }
            for (var i = include.Index; i < include.Index + include.Length; i++)
            {
                blanked[i] = ' ';
            }
        }
        return blanked.ToString();
    }

    /// <summary>The page's code includes, without those that stand in code as an example.</summary>
    internal static IEnumerable<Match> CodeIncludes(string text)
    {
        var code = Markdown
            .Parse(text, s_pipeline)
            .Descendants()
            .Where(n => n is CodeBlock or CodeInline)
            .Select(n => n.Span)
            .ToList();
        return CodeInclude()
            .Matches(text)
            .Where(include => !code.Any(s => s.Start <= include.Index && include.Index <= s.End));
    }

    /// <summary>The full path of an included file, and the region in it, or an empty name for the whole file.</summary>
    internal static (string File, string Region) IncludeTarget(string page, string target)
    {
        var query = target.IndexOfAny(['#', '?']);
        var path = query < 0 ? target : target[..query];
        var region = query < 0 ? "" : RegionName(target[query..]);
        return (Path.GetFullPath(Path.Combine(Path.GetDirectoryName(page)!, Uri.UnescapeDataString(path))), region); // A page path always has a folder.
    }

    /// <summary>
    /// The problem with one code include, or null if it resolves. The language is the one that the include names, or empty.
    /// </summary>
    internal static string? CheckInclude(string repository, string page, string language, string target)
    {
        var (file, region) = IncludeTarget(page, target);
        if (!IsInRepository(repository, file))
        {
            return "the included file is outside the repository, so a clean checkout cannot build it";
        }
        if (!File.Exists(file))
        {
            return "the included file does not exist";
        }
        if (region.Length == 0)
        {
            return null;
        }
        var effectiveLanguage = language.Length > 0 ? language : Path.GetExtension(file).TrimStart('.');
        return CodeRegion.IsComplete(File.ReadAllText(file), effectiveLanguage, region)
            ? null
            : $"the included file does not hold one complete region named {region}, in a form that DocFX reads in {effectiveLanguage}";
    }

    /// <summary>
    /// Whether a full path lies strictly below the repository root. Windows and macOS file systems
    /// ignore case.
    /// </summary>
    internal static bool IsInRepository(string repository, string file)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var prefix = Path.TrimEndingDirectorySeparator(repository) + Path.DirectorySeparatorChar;
        return Path.TrimEndingDirectorySeparator(file).StartsWith(prefix, comparison);
    }

    private static string RegionName(string suffix)
    {
        var hash = suffix.IndexOf('#', StringComparison.Ordinal);
        if (hash >= 0)
        {
            return suffix[(hash + 1)..]; // DocFX takes this name also if a query stands before it.
        }
        var name = Regex.Match(suffix, @"[?&]name=(?<name>[^&]+)", RegexOptions.None, TimeSpan.FromSeconds(1));
        return name.Success ? name.Groups["name"].Value : "";
    }

    [Fact]
    public void Links_DocFxTabMarkers_AreNotChecked()
    {
        var page = """
            # [C#](#tab/csharp)

            C# text.

            # [Rust](#tab/rust/linux)

            Rust text.

            ---

            See [the heading](#tab/csharp) and [another page](other.md).
            """;

        var urls = Links(Markdown.Parse(page, s_pipeline)).Select(l => l.Url).ToList();

        urls.ShouldBe(["#tab/csharp", "other.md"]);
    }

    // Each case breaks exactly one condition of a tab marker, so it stays a link to check.
    [Theory]
    [InlineData("[C#](#tab/csharp)", "#tab/csharp")] // not in a heading
    [InlineData("# [C#](#tab/csharp) and more", "#tab/csharp")] // not the heading's only content
    [InlineData("# Text [C#](#tab/csharp)", "#tab/csharp")] // not the heading's first content
    [InlineData("# [Other](other.md)", "other.md")] // not a #tab/ address
    [InlineData("# ![C#](#tab/csharp)", "#tab/csharp")] // an image, not a link
    public void Links_NearTabMarkers_AreChecked(string page, string url)
    {
        var urls = Links(Markdown.Parse(page, s_pipeline)).Select(l => l.Url).ToList();

        urls.ShouldBe([url]);
    }

    // Each case uses one quote form in one kind of HTML: a block or an inline tag.
    [Theory]
    [InlineData("<p><a href=\"double.md\">x</a></p>", "double.md")]
    [InlineData("<p><a href='single.md'>x</a></p>", "single.md")]
    [InlineData("Text <img src=\"double.svg\"> text.", "double.svg")]
    [InlineData("Text <img src='single.svg'> text.", "single.svg")]
    [InlineData("<p>Say = \"see <a href='quoted.md'>x</a>\"</p>", "quoted.md")] // quoted text, not an attribute's value
    public void Links_HtmlAttributes_EitherQuote_AreChecked(string page, string url)
    {
        var urls = Links(Markdown.Parse(page, s_pipeline)).Select(l => l.Url).ToList();

        urls.ShouldBe([url]);
    }

    // DocFX runs the template, not these tests, so they try the expression with which it finds the links to rewrite.
    // A form that the check above reads and the template does not would pass here and lead nowhere on the site.
    [Theory]
    [InlineData("<a href=\"../../AGENTS.md\">x</a>")]
    [InlineData("<a href='../../AGENTS.md'>x</a>")]
    [InlineData("<a class=\"c\" href = '../../AGENTS.md'>x</a>")]
    [InlineData("<A HREF='../../AGENTS.md'>x</A>")]
    public void Template_LinkInEitherQuote_IsFound(string html)
    {
        var address = TemplateLink(html);

        address.ShouldBe("../../AGENTS.md");
        HtmlLinks(html).ShouldBe([(address, false)]);
    }

    // The text of a title is no address, in either quote form. The template and the check above both find the one behind it.
    [Theory]
    [InlineData("<a title=\"write href='x.md' here\" href=\"../../AGENTS.md\">x</a>")]
    [InlineData("<a title='write href=\"x.md\" here' href='../../AGENTS.md'>x</a>")]
    public void Template_AddressInATitle_IsPassedOver(string html)
    {
        TemplateLink(html).ShouldBe("../../AGENTS.md");
        HtmlLinks(html).ShouldBe([("../../AGENTS.md", false)]);
    }

    /// <summary>The address that the template's own expression finds in a link.</summary>
    private static string TemplateLink(string html)
    {
        var script = File.ReadAllText(Path.Combine(Site.Instance.Folder, "template", "conceptual.extension.js"));
        var expression = Regex
            .Match(script, @"^var linkAddress = /(?<it>.+)/gi;$", RegexOptions.Multiline, TimeSpan.FromSeconds(1))
            .Groups["it"]
            .Value;
        expression.ShouldNotBeEmpty();
        return Regex.Match(html, expression, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)).Groups[3].Value;
    }

    // Every target exists on disk; only git tells them apart. The site is one of its own in a scratch
    // repository, so that the test does not depend on what the checkout holds.
    [Theory]
    [InlineData("../../notes/tracked.md", false, false)]
    [InlineData("../../notes/new.md", false, false)] // a new file in the same change
    [InlineData("../../notes/forced.log", false, false)] // git tracks it although a pattern matches
    [InlineData("../../notes", false, false)]
    [InlineData("../../notes/local.log", false, true)]
    [InlineData("../../notes/local.log#part", false, true)]
    [InlineData("../../notes/d\u00e9j\u00e0%20vu.log", false, true)]
    [InlineData("../../out", false, true)]
    [InlineData("../../out/", false, true)]
    [InlineData("../../out/deep/page.md", false, true)] // ignored with a folder above it
    [InlineData("new.svg", true, false)]
    [InlineData("local.log.svg", true, true)]
    public void Links_ToWhatGitIgnores_AreProblems(string url, bool image, bool ignored)
    {
        var repository = Path.Combine(Path.GetTempPath(), $"spruit-ignored-{Guid.NewGuid():N}");
        var folder = Path.Combine(repository, "docs", "site");
        try
        {
            Write(
                "docs/site/docfx.json",
                """{ "build": { "content": [], "resource": [{ "src": ".", "files": ["*.svg"] }] } }"""
            );
            Write("docs/site/new.svg", "");
            Write("docs/site/local.log.svg", "");
            Write("notes/tracked.md", "");
            Write("notes/new.md", "");
            Write("notes/forced.log", "");
            Write("notes/local.log", "");
            Write("notes/d\u00e9j\u00e0 vu.log", "");
            Write("out/deep/page.md", "");
            Write(".gitignore", "*.log\n*.log.svg\nout/\n");
            Site.Git(repository, "init", "--quiet");
            // The contributor's own excludes must not decide the cases.
            Site.Git(repository, "config", "core.excludesFile", "no-such-file");
            Site.Git(repository, "add", "--force", "notes/tracked.md", "notes/forced.log");

            var problem = Check(new Site(folder), Path.Combine(folder, "page.md"), url, image);

            problem.ShouldBe(ignored ? Ignored : null);
        }
        finally
        {
            // Git makes the files of its database read-only, and Windows does not delete such a file.
            foreach (var file in Directory.EnumerateFiles(repository, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            Directory.Delete(repository, recursive: true);
        }

        void Write(string path, string text)
        {
            var file = Path.Combine(repository, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!); // The file is always in a folder.
            File.WriteAllText(file, text);
        }
    }

    // Each case breaks or completes one form of region.
    [Theory]
    [InlineData("csharp", "// <snippet>\ncode\n// </snippet>\n", true)]
    [InlineData("csharp", "// <snippet>\ncode\n", false)] // tag opened, never closed
    [InlineData("csharp", "// </snippet>\ncode\n// <snippet>\n", false)] // closed before it opens
    [InlineData("python", "    # <snippet>\ncode\n    # </snippet>\n", true)]
    [InlineData("xml", "<!-- <snippet> -->\ncode\n<!-- </snippet> -->\n", true)]
    [InlineData("css", "/* <snippet> */\ncode\n/* </snippet> */\n", true)]
    [InlineData("csharp", "// <snippet>\ncode\n// </other>\n", false)] // the end names another region
    [InlineData("csharp", "// <Snippet>\ncode\n// </Snippet>\n", true)] // DocFX ignores case
    [InlineData("csharp", "var open = \"<snippet>\";\n// </snippet>\n", false)] // opened only in a string
    [InlineData("csharp", "// <snippet>\nvar close = \"</snippet>\";\n", false)] // closed only in a string
    [InlineData("csharp", "// Put <snippet> first\n// and </snippet> last.\n", false)] // tags in prose
    [InlineData("csharp", "#region snippet\ncode\n#endregion\n", true)]
    [InlineData("csharp", "#region snippet\ncode\n", false)] // region opened, never closed
    [InlineData("csharp", "#endregion\n#region snippet\ncode\n", false)] // the only end comes before it
    [InlineData("csharp", "// Begin with #region snippet\ncode\n#endregion\n", false)] // the start is prose
    [InlineData("csharp", "#region snippet\ncode\n// #endregion\n", false)] // the end is commented out
    public void Includes_Regions_MustBeComplete(string language, string source, bool complete)
    {
        CodeRegion.IsComplete(source, language, "snippet").ShouldBe(complete);
    }

    // Each region is complete, in a form that DocFX reads in another language.
    [Theory]
    [InlineData("fsharp", "#region snippet\ncode\n#endregion\n")]
    [InlineData("rust", "#region snippet\ncode\n#endregion\n")]
    [InlineData("rust", "# <snippet>\ncode\n# </snippet>\n")]
    [InlineData("python", "// <snippet>\ncode\n// </snippet>\n")]
    [InlineData("text", "// <snippet>\ncode\n// </snippet>\n")] // a language that has no row in the table
    public void Includes_MarkersOfAnotherLanguage_DoNotCount(string language, string source)
    {
        CodeRegion.IsComplete(source, language, "snippet").ShouldBeFalse();
    }

    // Each case has both markers, and DocFX shows nothing, a region that is cut short, or only one of two.
    [Theory]
    [InlineData("// <snippet>\ncode\n# </snippet>\n")] // the end is in another form of comment
    [InlineData("// <snippet>\ncode\n#endregion\n")] // the end is that of a #region
    [InlineData("// <snippet>\ncode\n#region snippet\ncode\n#endregion\n")] // only the second form is complete
    [InlineData("#region snippet\ncode\n#endregion\n// <snippet>\ncode\n// </snippet>\n")] // both forms are complete
    [InlineData("// <snippet>\ncode\n// </snippet>\n// <snippet>\ncode\n")] // opened again, never closed
    [InlineData("// <snippet>\ncode\n// </snippet>\n// <snippet>\ncode\n// </snippet>\n")] // two of the same name
    [InlineData("#region snippet\n#region two words\ncode\n#endregion\ncode\n#endregion\n")] // the inner end cuts it short
    [InlineData("#region snippet\n#region\ncode\n#endregion\ncode\n#endregion\n")] // the same, without a name
    [InlineData("#region snippet\n# region two words\ncode\n#endregion\ncode\n#endregion\n")] // C# allows this space
    public void Includes_RegionsThatDocFxReadsOtherwise_AreRejected(string source)
    {
        CodeRegion.IsComplete(source, "csharp", "snippet").ShouldBeFalse();
    }

    // A nested region's #endregion must not close the outer one.
    [Theory]
    [InlineData("#region snippet\n#region inner\ncode\n#endregion\n#endregion\n", true)]
    [InlineData("#region snippet\n#region inner\ncode\n#endregion\n", false)]
    [InlineData("#region two words\n#region snippet\ncode\n#endregion\n#endregion\n", true)] // the outer name does no harm
    public void Includes_NestedRegions_AreCounted(string source, bool complete)
    {
        CodeRegion.IsComplete(source, "csharp", "snippet").ShouldBe(complete);
    }

    // The language that the include names comes first, then the file's extension.
    [Theory]
    [InlineData("[!code-csharp[](x.fs#snippet)]", true)]
    [InlineData("[!code-fsharp[](x.cs#snippet)]", false)]
    [InlineData("[!code[](x.cs#snippet)]", true)]
    [InlineData("[!code-fsharp[](x.cs?highlight=1#snippet)]", false)] // the name behind a query counts too
    [InlineData("[!code[](x.fs#snippet)]", false)]
    public void Includes_Language_DecidesOnTheMarkers(string page, bool resolves)
    {
        var folder = Path.Combine(Path.GetTempPath(), $"spruit-language-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var name in new[] { "x.cs", "x.fs" })
            {
                File.WriteAllText(Path.Combine(folder, name), "#region snippet\ncode\n#endregion\n");
            }
            var file = Path.Combine(folder, "page.md");
            File.WriteAllText(file, page);
            var problems = new List<string>();

            ReadIncludes(folder, file, "page.md", problems).ShouldBeNullOrWhiteSpace("the include was not read as one");

            problems
                .Count(p => p.Contains("one complete region named snippet", StringComparison.Ordinal))
                .ShouldBe(resolves ? 0 : 1);
            problems.Count.ShouldBe(resolves ? 0 : 1);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // Each case puts the included file in one place relative to a repository root at <base>/repo.
    // Paths are built with the platform's separator, so the cases hold on Windows too.
    [Theory]
    [InlineData("repo/docs/sample.cs", true)]
    [InlineData("repo-other/sample.cs", false)] // shares the root's name as a prefix
    [InlineData("elsewhere/sample.cs", false)]
    [InlineData("repo", false)] // the root itself is no file in it
    public void Includes_OutsideTheRepository_AreRejected(string file, bool inside)
    {
        var parent = Path.GetTempPath();
        var repository = Path.GetFullPath(Path.Combine(parent, "repo"));

        IsInRepository(repository, Path.GetFullPath(Path.Combine(parent, file))).ShouldBe(inside);
    }

    // The include check itself, on a file that exists but lies outside the repository: without the
    // containment check it would pass, because the file exists.
    [Fact]
    public void Includes_ExistingFileOutsideTheRepository_IsAProblem()
    {
        var outside = Path.Combine(Path.GetTempPath(), $"spruit-include-{Guid.NewGuid():N}.cs");
        File.WriteAllText(outside, "// sample\n");
        try
        {
            var repository = Path.Combine(Path.GetTempPath(), $"spruit-repo-{Guid.NewGuid():N}");
            var page = Path.Combine(repository, "docs", "page.md");
            var target = Path.GetRelativePath(Path.GetDirectoryName(page)!, outside).Replace('\\', '/');

            CheckInclude(repository, page, "csharp", target).ShouldNotBeNull().ShouldContain("outside the repository");
        }
        finally
        {
            File.Delete(outside);
        }
    }

    /// <summary>
    /// Every link and image in a page, from Markdown and from HTML, with its line (0-based). A DocFX
    /// tab marker, a heading that is only a link to <c>#tab/id</c>, is not a link: DocFX turns it
    /// into a tab.
    /// </summary>
    internal static IEnumerable<(string Url, int Line, bool Image)> Links(MarkdownDocument document)
    {
        foreach (var node in document.Descendants())
        {
            switch (node)
            {
                case LinkInline link when !link.IsAutoLink && !IsTabMarker(link):
                    yield return (link.Url ?? "", link.Line, link.IsImage);
                    break;
                case HtmlBlock html:
                    foreach (var (url, image) in HtmlLinks(html.Lines.ToString()))
                    {
                        yield return (url, html.Line, image);
                    }
                    break;
                case HtmlInline html:
                    foreach (var (url, image) in HtmlLinks(html.Tag))
                    {
                        yield return (url, html.Line, image);
                    }
                    break;
            }
        }
    }

    /// <summary>The addresses in a piece of HTML, and whether each is an image's.</summary>
    private static IEnumerable<(string Url, bool Image)> HtmlLinks(string html) =>
        HtmlLink()
            .Matches(html)
            .Where(m => m.Groups["url"].Success)
            .Select(m =>
                (
                    m.Groups["url"].Value,
                    string.Equals(m.Groups["attr"].Value, "src", StringComparison.OrdinalIgnoreCase)
                )
            );

    /// <summary>
    /// Whether a link is a DocFX tab marker: the only content of a heading, linking to
    /// <c>#tab/id</c> or <c>#tab/id/condition</c>.
    /// </summary>
    private static bool IsTabMarker(LinkInline link) =>
        !link.IsImage
        && link.Parent is { ParentBlock: HeadingBlock } container
        && container.FirstChild == link
        && link.NextSibling is null
        && TabMarker().IsMatch(link.Url ?? "");

    /// <summary>The problem with one link from a page, or null if it resolves.</summary>
    private string? Check(Site site, string page, string url, bool image)
    {
        if (url.Length == 0)
        {
            return "an empty link";
        }
        if (Scheme().IsMatch(url) || url.StartsWith("//", StringComparison.Ordinal))
        {
            return null; // An external link: `just links online` checks those.
        }
        if (url.StartsWith('/'))
        {
            return "a link from the root, which breaks under the site's base path; make it relative";
        }
        var hash = url.IndexOf('#', StringComparison.Ordinal);
        var path = hash < 0 ? url : url[..hash];
        var fragment = hash < 0 ? null : url[(hash + 1)..];
        var target =
            path.Length == 0
                ? page
                : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(page)!, Uri.UnescapeDataString(path))); // A page path always has a folder.
        if (image)
        {
            if (!site.Resources.Contains(target))
            {
                return "an image that is not published with the site (add it to a resource group in docfx.json)";
            }
            return site.IsIgnored(target) ? Ignored : null;
        }
        if (site.IsRustDocPage(target, out var rustProblem))
        {
            return rustProblem.Length == 0 ? null : rustProblem;
        }
        var inRepository = !Site.Relative(site.Repository, target).StartsWith("..", StringComparison.Ordinal);
        if (!inRepository || !(File.Exists(target) || Directory.Exists(target)))
        {
            return "names no file or folder in the repository";
        }
        if (site.IsIgnored(target))
        {
            return Ignored;
        }
        if (fragment is null || !target.EndsWith(".md", StringComparison.Ordinal))
        {
            return null;
        }
        return Anchors(target).Contains(fragment)
            ? null
            : $"no heading or element in {Path.GetFileName(target)} has the id {fragment}";
    }

    /// <summary>The ids a Markdown file's headings get (as DocFX and GitHub make them), and the ids and names in its HTML.</summary>
    private HashSet<string> Anchors(string file)
    {
        if (_anchors.TryGetValue(file, out var known))
        {
            return known;
        }
        var document = Markdown.Parse(File.ReadAllText(file), s_pipeline);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in document.Descendants())
        {
            var html = node switch
            {
                HtmlBlock block => block.Lines.ToString(),
                HtmlInline inline => inline.Tag,
                _ => null,
            };
            if (node is HeadingBlock heading && heading.GetAttributes().Id is { } id)
            {
                ids.Add(id);
            }
            foreach (Match m in HtmlId().Matches(html ?? ""))
            {
                ids.Add(m.Groups["id"].Value);
            }
        }
        _anchors[file] = ids;
        return ids;
    }

    [GeneratedRegex(
        @"\[!(?:code(?:-(?<language>[\w+#.-]+))?|INCLUDE)\s*\[[^\]]*\]\(\s*<?(?<path>[^)\s>""]+)>?[^)]*\)\]",
        RegexOptions.IgnoreCase,
        1000
    )]
    private static partial Regex CodeInclude();

    // Either quote form: HTML allows both.
    // The second half takes the value of any other attribute whole, so that a title's text is not read as an address. A value
    // with a "<" in it is not taken, because in a block of HTML it can be quoted text around a link.
    [GeneratedRegex(
        @"\b(?<attr>href|src)\s*=\s*(?:""(?<url>[^""]*)""|'(?<url>[^']*)')|=\s*(?:""[^""<]*""|'[^'<]*')",
        RegexOptions.IgnoreCase,
        1000
    )]
    private static partial Regex HtmlLink();

    [GeneratedRegex(@"\b(?:id|name)\s*=\s*(?:""(?<id>[^""]+)""|'(?<id>[^']+)')", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex HtmlId();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.-]*:", RegexOptions.None, 1000)]
    private static partial Regex Scheme();

    [GeneratedRegex(@"^#tab/[A-Za-z0-9_-]+(?:/[A-Za-z0-9_-]+)?$", RegexOptions.None, 1000)]
    private static partial Regex TabMarker();
}
