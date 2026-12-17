using System.Text.RegularExpressions;

namespace Spruit.Docs.Tests;

/// <summary>One entry of a toc.yml: a "- name:" line and the href, topicHref and items lines under it.</summary>
internal sealed class TocEntry(int column, int line)
{
    public int Column { get; } = column;

    public int Line { get; } = line;

    public string? Href { get; set; }

    public string? TopicHref { get; set; }

    public bool HasItems { get; set; }

    public int Children { get; set; }
}

/// <summary>
/// Reads a toc.yml. Only the line forms the site's tables of contents use are accepted, each a
/// YAML form with one meaning: a name in double quotes with no escapes, and a path made of
/// letters, digits, '.', '-', '_' and '/'. Any other line is a problem, so an entry cannot escape
/// the checks by being spelled another way (a comment, a block scalar, a flow mapping, a tab).
/// </summary>
internal static partial class TocFile
{
    public static List<TocEntry> Parse(string file, string label, List<string> problems)
    {
        var entries = new List<TocEntry>();
        var open = new List<TocEntry>(); // The entry being read at each depth, outermost first.
        var lines = File.ReadAllLines(file);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var at = $"{label} line {i + 1}";
            if (line.Length == 0)
            {
                continue;
            }
            if (Name().Match(line) is { Success: true } n)
            {
                var entry = Open(open, n.Groups["indent"].Length, i + 1, at, problems);
                if (entry is not null)
                {
                    entries.Add(entry);
                }
                continue;
            }
            var property = Link().Match(line) is { Success: true } l ? l : Items().Match(line);
            if (!property.Success)
            {
                problems.Add($"{at}: unsupported line \"{line}\"");
                continue;
            }
            var owner = open.FindLastIndex(e => e.Column + 2 == property.Groups["indent"].Length);
            if (owner < 0)
            {
                problems.Add($"{at}: \"{line.Trim()}\" belongs to no entry");
                continue;
            }
            open.RemoveRange(owner + 1, open.Count - owner - 1);
            Set(open[owner], property, at, problems);
        }
        return entries;
    }

    private static TocEntry? Open(List<TocEntry> open, int column, int line, string at, List<string> problems)
    {
        while (open.Count > 0 && open[^1].Column >= column)
        {
            open.RemoveAt(open.Count - 1);
        }
        var parent = open.Count > 0 ? open[^1] : null;
        if (parent is null ? column != 0 : !parent.HasItems || column != parent.Column + 2)
        {
            problems.Add($"{at}: an entry at column {column} is under no items list");
            return null;
        }
        if (parent is not null)
        {
            parent.Children++;
        }
        var entry = new TocEntry(column, line);
        open.Add(entry);
        return entry;
    }

    private static void Set(TocEntry entry, Match property, string at, List<string> problems)
    {
        var key = property.Groups["key"].Success ? property.Groups["key"].Value : "items";
        var repeated = key switch
        {
            "href" => entry.Href is not null,
            "topicHref" => entry.TopicHref is not null,
            _ => entry.HasItems,
        };
        if (repeated)
        {
            problems.Add($"{at}: a second {key} for the entry on line {entry.Line}");
        }
        else if (string.Equals(key, "href", StringComparison.Ordinal))
        {
            entry.Href = property.Groups["value"].Value;
        }
        else if (string.Equals(key, "topicHref", StringComparison.Ordinal))
        {
            entry.TopicHref = property.Groups["value"].Value;
        }
        else
        {
            entry.HasItems = true;
        }
    }

    [GeneratedRegex(@"^(?<indent> *)- name: ""[^""\\]*[^""\\\s][^""\\]*""$", RegexOptions.None, 1000)]
    private static partial Regex Name();

    [GeneratedRegex(
        @"^(?<indent> +)(?<key>href|topicHref): (?<value>[A-Za-z0-9._][A-Za-z0-9._/-]*)$",
        RegexOptions.None,
        1000
    )]
    private static partial Regex Link();

    [GeneratedRegex(@"^(?<indent> +)items:$", RegexOptions.None, 1000)]
    private static partial Regex Items();
}
