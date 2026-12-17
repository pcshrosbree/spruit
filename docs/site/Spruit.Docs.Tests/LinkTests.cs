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
/// turns into a link to that file on GitHub. An image must be published with the site. A code
/// include must name a file that exists and, when it names a region, a region in that file.
/// DocFX's own check of file links is lowered to information in docfx.json, because it also
/// flags the links to repository files; this test is the check instead.
/// </summary>
public sealed partial class LinkTests
{
    private static readonly MarkdownPipeline s_pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseAutoIdentifiers(Markdig.Extensions.AutoIdentifiers.AutoIdentifierOptions.GitHub)
        .Build();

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
            var text = ReadIncludes(page, label, problems);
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
    private static string ReadIncludes(string page, string label, List<string> problems)
    {
        var text = File.ReadAllText(page);
        var code = Markdown
            .Parse(text, s_pipeline)
            .Descendants()
            .Where(n => n is CodeBlock or CodeInline)
            .Select(n => n.Span)
            .ToList();
        var blanked = new StringBuilder(text);
        foreach (Match include in CodeInclude().Matches(text))
        {
            if (code.Any(s => s.Start <= include.Index && include.Index <= s.End))
            {
                continue;
            }
            var line = text.AsSpan(0, include.Index).Count('\n') + 1;
            var problem = CheckInclude(page, include.Groups["path"].Value);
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

    private static string? CheckInclude(string page, string target)
    {
        var query = target.IndexOfAny(['#', '?']);
        var path = query < 0 ? target : target[..query];
        var region = query < 0 ? "" : RegionName(target[query..]);
        var file = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(page)!, Uri.UnescapeDataString(path))); // A page path always has a folder.
        if (!File.Exists(file))
        {
            return "the included file does not exist";
        }
        if (region.Length == 0)
        {
            return null;
        }
        var source = File.ReadAllText(file);
        var tagged =
            source.Contains($"<{region}>", StringComparison.Ordinal)
            || Regex.IsMatch(
                source,
                $@"#region\s+{Regex.Escape(region)}\s*$",
                RegexOptions.Multiline,
                TimeSpan.FromSeconds(1)
            );
        return tagged ? null : $"the included file has no region or tag named {region}";
    }

    private static string RegionName(string suffix)
    {
        if (suffix.StartsWith('#'))
        {
            return suffix[1..];
        }
        var name = Regex.Match(suffix, @"[?&]name=(?<name>[^&]+)", RegexOptions.None, TimeSpan.FromSeconds(1));
        return name.Success ? name.Groups["name"].Value : "";
    }

    /// <summary>Every link and image in a page, from Markdown and from HTML, with its line (0-based).</summary>
    private static IEnumerable<(string Url, int Line, bool Image)> Links(MarkdownDocument document)
    {
        foreach (var node in document.Descendants())
        {
            switch (node)
            {
                case LinkInline link when !link.IsAutoLink:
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
            return site.Resources.Contains(target)
                ? null
                : "an image that is not published with the site (add it to a resource group in docfx.json)";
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

    [GeneratedRegex(@"\b(?<attr>href|src)\s*=\s*""(?<url>[^""]*)""", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex HtmlLink();

    [GeneratedRegex(@"\b(?:id|name)\s*=\s*""(?<id>[^""]+)""", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex HtmlId();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.-]*:", RegexOptions.None, 1000)]
    private static partial Regex Scheme();
}
