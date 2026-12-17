using Shouldly;
using Xunit;

namespace Spruit.Docs.Tests;

/// <summary>
/// The navigation, read from the top bar (src/toc.yml) through the folder entries that open each
/// sidebar, lists every page of the site exactly once, and every entry names a page, a folder, the
/// generated .NET API contents or a rustdoc page that exists. DocFX builds every Markdown file it
/// is given, listed or not, so without this a page could be published but unreachable.
/// </summary>
public sealed class NavigationTests
{
    // The pages kept out of the navigation on purpose: the home page, which the logo links, and
    // the 404 page.
    private static readonly string[] s_offNavigation = ["index.md", "404.md"];

    [Fact]
    public void Navigation_EveryPage_ListedOnceAndEveryEntryExists()
    {
        var site = Site.Instance;
        var problems = new List<string>();
        var listed = new List<string>();
        var listedBy = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var topics = new List<(string Where, string Page, string Toc)>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>([Path.Combine(site.Source, "toc.yml")]);
        while (queue.Count > 0)
        {
            var toc = queue.Dequeue();
            var label = Site.Relative(site.Folder, toc);
            if (!visited.Add(toc))
            {
                problems.Add($"{label} is opened twice");
                continue;
            }
            var here = listedBy[toc] = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in TocFile.Parse(toc, label, problems))
            {
                var where = $"{label} line {entry.Line}";
                var page = Check(site, toc, entry, where, queue, topics, problems);
                if (page is not null)
                {
                    listed.Add(page);
                    here.Add(page);
                }
            }
        }
        // The page a folder entry opens must be one its sidebar lists, so the sidebar shows where the reader is.
        foreach (var (where, page, toc) in topics)
        {
            if (listedBy.TryGetValue(toc, out var inSidebar) && !inSidebar.Contains(page))
            {
                problems.Add(
                    $"{where}: topicHref {Site.Relative(site.Folder, page)} is not listed in {Site.Relative(site.Folder, toc)}"
                );
            }
        }
        problems.AddRange(
            site.Tocs.Where(t => !visited.Contains(t))
                .Select(t => $"{Site.Relative(site.Folder, t)} is not reached from src/toc.yml")
        );

        var off = s_offNavigation.Select(p => Path.Combine(site.Source, p)).ToList();
        var articles = site.Pages.Keys.Where(p => !off.Contains(p, StringComparer.Ordinal)).ToList();
        string Name(string page) => Site.Relative(site.Folder, page);
        problems.AddRange(
            listed
                .GroupBy(p => p, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .Select(g => $"{Name(g.Key)} is in the navigation {g.Count()} times")
        );
        problems.AddRange(
            listed
                .Where(p => off.Contains(p, StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .Select(p => $"{Name(p)} is in the navigation but is kept out of it on purpose")
        );
        problems.AddRange(off.Where(p => !site.Pages.ContainsKey(p)).Select(p => $"{Name(p)} is missing"));
        problems.AddRange(
            articles
                .Where(p => !listed.Contains(p, StringComparer.Ordinal))
                .Select(p => $"{Name(p)} is not in the navigation")
        );
        problems.ShouldBeEmpty();
        articles.Count.ShouldBeGreaterThan(
            30,
            $"only {articles.Count} pages found; the content groups in docfx.json were not read"
        );
    }

    /// <summary>
    /// Checks one entry. Returns the page it lists, if it lists one; queues the toc.yml a folder
    /// entry opens.
    /// </summary>
    private static string? Check(
        Site site,
        string toc,
        TocEntry entry,
        string where,
        Queue<string> queue,
        List<(string Where, string Page, string Toc)> topics,
        List<string> problems
    )
    {
        var dir = Path.GetDirectoryName(toc)!; // A toc.yml path always has a folder.
        if (entry.HasItems && entry.Children == 0)
        {
            problems.Add($"{where}: an items list with no entries");
        }
        if (entry.Href is null)
        {
            if (!entry.HasItems)
            {
                problems.Add($"{where}: an entry with no href and no items");
            }
            if (entry.TopicHref is not null)
            {
                problems.Add($"{where}: a topicHref without a folder href");
            }
            return null;
        }
        var target = Path.GetFullPath(Path.Combine(dir, entry.Href));
        if (entry.Href.EndsWith('/'))
        {
            // A folder entry opens that folder's own toc.yml (its sidebar) and shows its topicHref page.
            var sub = Path.Combine(target, "toc.yml");
            if (!site.Tocs.Contains(sub))
            {
                problems.Add($"{where}: {entry.Href} names no folder with a toc.yml in the build");
                return null;
            }
            queue.Enqueue(sub);
            var topic = entry.TopicHref is null ? null : Path.GetFullPath(Path.Combine(dir, entry.TopicHref));
            if (topic is null || !site.Pages.ContainsKey(topic))
            {
                problems.Add($"{where}: the folder entry {entry.Href} has no topicHref that names a page");
            }
            else
            {
                topics.Add((where, topic, sub));
            }
            return null;
        }
        if (entry.TopicHref is not null)
        {
            problems.Add($"{where}: a topicHref without a folder href");
        }
        if (site.Pages.ContainsKey(target))
        {
            return target;
        }
        if (
            string.Equals(target, site.DotnetApiToc, StringComparison.Ordinal)
            || site.IsRustDocPage(target, out var problem) && problem.Length == 0
        )
        {
            // The generated .NET contents, included as they are, or a rustdoc page of a crate that exists.
            return null;
        }
        problems.Add(
            site.IsRustDocPage(target, out problem)
                ? $"{where}: {problem}"
                : $"{where}: {entry.Href} names no page of the site"
        );
        return null;
    }
}
