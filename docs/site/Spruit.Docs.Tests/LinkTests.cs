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
            var problem = CheckInclude(repository, page, include.Groups["path"].Value);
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

    internal static string? CheckInclude(string repository, string page, string target)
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
        return HasRegion(File.ReadAllText(file), region)
            ? null
            : $"the included file has no complete region or tag named {region}";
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

    /// <summary>
    /// Whether a source file holds a complete region that DocFX can include: a comment line with only
    /// the tag <c>&lt;name&gt;</c>, followed later by one with only <c>&lt;/name&gt;</c>, or a
    /// <c>#region name</c> line closed by its own <c>#endregion</c>, counting nested regions. An
    /// opening marker alone does not count, and neither does a nested region's <c>#endregion</c>. A
    /// marker counts only where DocFX reads it, at the start of a line: not in a string, in prose or
    /// after <c>//</c>.
    /// </summary>
    internal static bool HasRegion(string source, string region)
    {
        var lines = source.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var open = lines.FindIndex(l => IsTagLine(l, region));
        if (open >= 0 && lines.FindIndex(open, l => IsTagLine(l, $"/{region}")) > open)
        {
            return true;
        }
        var start = $@"^\s*#region\s+{Regex.Escape(region)}\s*$";
        int? depth = null; // null until the region opens; then the depth of regions nested in it
        foreach (var line in lines)
        {
            if (depth is null)
            {
                if (Regex.IsMatch(line, start, RegexOptions.None, TimeSpan.FromSeconds(1)))
                {
                    depth = 0;
                }
            }
            else if (Regex.IsMatch(line, @"^\s*#region\b", RegexOptions.None, TimeSpan.FromSeconds(1)))
            {
                depth++;
            }
            else if (Regex.IsMatch(line, @"^\s*#endregion\b", RegexOptions.None, TimeSpan.FromSeconds(1)))
            {
                if (depth == 0)
                {
                    return true;
                }
                depth--;
            }
        }
        return false;
    }

    /// <summary>Whether a line is a comment that holds only this tag, in one of the comment forms DocFX reads tags in.</summary>
    private static bool IsTagLine(string line, string tag) =>
        Regex.IsMatch(
            line,
            $@"^\s*(?:(?://|#|--|'|%|;|rem)\s*<{Regex.Escape(tag)}>|<!--\s*<{Regex.Escape(tag)}>\s*-->)\s*$",
            RegexOptions.IgnoreCase,
            TimeSpan.FromSeconds(1)
        );

    private static string RegionName(string suffix)
    {
        if (suffix.StartsWith('#'))
        {
            return suffix[1..];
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
    public void Template_LinkInEitherQuote_IsRewritten(string html)
    {
        var script = File.ReadAllText(Path.Combine(Site.Instance.Folder, "template", "conceptual.extension.js"));
        var expression = Regex
            .Match(script, @"^var linkAddress = /(?<it>.+)/gi;$", RegexOptions.Multiline, TimeSpan.FromSeconds(1))
            .Groups["it"]
            .Value;
        expression.ShouldNotBeEmpty();

        var link = Regex.Match(html, expression, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

        link.Groups[3].Value.ShouldBe(HtmlLink().Match(html).Groups["url"].Value);
        link.Groups[3].Value.ShouldBe("../../AGENTS.md");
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
    [InlineData("// <snippet>\ncode\n// </snippet>\n", true)]
    [InlineData("// <snippet>\ncode\n", false)] // tag opened, never closed
    [InlineData("// </snippet>\ncode\n// <snippet>\n", false)] // closed before it opens
    [InlineData("    # <snippet>\ncode\n    # </snippet>\n", true)]
    [InlineData("<!-- <snippet> -->\ncode\n<!-- </snippet> -->\n", true)]
    [InlineData("var open = \"<snippet>\";\n// </snippet>\n", false)] // opened only in a string
    [InlineData("// <snippet>\nvar close = \"</snippet>\";\n", false)] // closed only in a string
    [InlineData("// Put <snippet> first\n// and </snippet> last.\n", false)] // tags in prose
    [InlineData("#region snippet\ncode\n#endregion\n", true)]
    [InlineData("#region snippet\ncode\n", false)] // region opened, never closed
    [InlineData("#endregion\n#region snippet\ncode\n", false)] // the only end comes before it
    [InlineData("// Begin with #region snippet\ncode\n#endregion\n", false)] // the start is prose
    [InlineData("#region snippet\ncode\n// #endregion\n", false)] // the end is commented out
    public void Includes_Regions_MustBeComplete(string source, bool complete)
    {
        HasRegion(source, "snippet").ShouldBe(complete);
    }

    // A nested region's #endregion must not close the outer one.
    [Theory]
    [InlineData("#region snippet\n#region inner\ncode\n#endregion\n#endregion\n", true)]
    [InlineData("#region snippet\n#region inner\ncode\n#endregion\n", false)]
    public void Includes_NestedRegions_AreCounted(string source, bool complete)
    {
        HasRegion(source, "snippet").ShouldBe(complete);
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

            CheckInclude(repository, page, target).ShouldNotBeNull().ShouldContain("outside the repository");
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
                    foreach (Match m in HtmlLink().Matches(html.Lines.ToString()))
                    {
                        yield return (
                            m.Groups["url"].Value,
                            html.Line,
                            string.Equals(m.Groups["attr"].Value, "src", StringComparison.OrdinalIgnoreCase)
                        );
                    }
                    break;
                case HtmlInline html:
                    foreach (Match m in HtmlLink().Matches(html.Tag))
                    {
                        yield return (
                            m.Groups["url"].Value,
                            html.Line,
                            string.Equals(m.Groups["attr"].Value, "src", StringComparison.OrdinalIgnoreCase)
                        );
                    }
                    break;
            }
        }
    }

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
        @"\[!(?:code(?:-[\w+#.-]+)?|INCLUDE)\s*\[[^\]]*\]\(\s*<?(?<path>[^)\s>""]+)>?[^)]*\)\]",
        RegexOptions.IgnoreCase,
        1000
    )]
    private static partial Regex CodeInclude();

    // Either quote form: HTML allows both.
    [GeneratedRegex(@"\b(?<attr>href|src)\s*=\s*(?:""(?<url>[^""]*)""|'(?<url>[^']*)')", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex HtmlLink();

    [GeneratedRegex(@"\b(?:id|name)\s*=\s*(?:""(?<id>[^""]+)""|'(?<id>[^']+)')", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex HtmlId();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.-]*:", RegexOptions.None, 1000)]
    private static partial Regex Scheme();

    [GeneratedRegex(@"^#tab/[A-Za-z0-9_-]+(?:/[A-Za-z0-9_-]+)?$", RegexOptions.None, 1000)]
    private static partial Regex TabMarker();
}
