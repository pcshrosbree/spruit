using System.Text.RegularExpressions;

namespace Spruit.Docs.Tests;

/// <summary>
/// The regions of a source file that a page can show. DocFX reads other markers in each language. For a region that it does
/// not find, it shows an empty box, with no error, and <c>just docs-build</c> fails. These rules give the clearer message
/// before that, and they also refuse what the build cannot see: other code than the page asks for, or only a part of it.
/// </summary>
internal static class CodeRegion
{
    private static readonly Regex s_slashes = Tag("//", "");
    private static readonly Regex s_hash = Tag("#", "");
    private static readonly Regex s_markup = Tag("<!--", "-->");
    private static readonly Regex s_css = Tag(@"/\*", @"\*/");
    private static readonly Regex s_directives = WholeLine(@"#\s*(?:(?<end>endregion)\b.*|region\b\s*(?<name>.*?))");

    // The names that DocFX reads: one word, with dots and hyphens.
    private static readonly Regex s_name = WholeLine(@"[\w.-]+");

    // The key is the language that the include names or, if it names none, the file's extension. In a language without a
    // row, no region counts.
    private static readonly Dictionary<string, Regex[]> s_markers = new(StringComparer.Ordinal)
    {
        ["csharp"] = [s_slashes, s_directives],
        ["cs"] = [s_slashes, s_directives],
        ["fsharp"] = [s_slashes],
        ["fs"] = [s_slashes],
        ["rust"] = [s_slashes],
        ["rs"] = [s_slashes],
        ["python"] = [s_hash],
        ["py"] = [s_hash],
        ["xml"] = [s_markup],
        ["css"] = [s_css],
    };

    /// <summary>
    /// Whether a source file opens this region once and closes it behind that, with two markers of one form that DocFX reads
    /// in this language, each alone on its line.
    /// </summary>
    public static bool IsComplete(string source, string language, string name)
    {
        if (!s_markers.TryGetValue(language, out Regex[]? forms))
        {
            return false;
        }
        string[] lines = source.ReplaceLineEndings("\n").Split('\n');
        return forms.Select(form => IsComplete(lines, form, name)).OfType<bool>().ToList() is [true];
    }

    /// <summary>Whether the region is complete in one form of marker, or null if no marker of that form opens it.</summary>
    private static bool? IsComplete(string[] lines, Regex form, string name)
    {
        bool? complete = null;
        int inner = 0; // the regions that are open inside this one
        foreach (Match marker in lines.Select(line => form.Match(line)).Where(m => m.Success))
        {
            Group found = marker.Groups["name"];
            bool isThis = string.Equals(found.Value, name, StringComparison.OrdinalIgnoreCase);
            if (marker.Groups["end"].Length > 0)
            {
                // A closing tag names its region. An #endregion closes the last one that was opened.
                complete = complete is false ? (found.Success ? isThis : inner-- == 0) : complete;
            }
            else if (isThis)
            {
                if (complete is not null)
                {
                    return false; // DocFX shows only one of two regions with the same name.
                }
                complete = false;
            }
            else if (complete is false)
            {
                if (!s_name.IsMatch(found.Value))
                {
                    return false; // DocFX does not count the inner region, so its end would cut this one short.
                }
                inner++;
            }
        }
        return complete;
    }

    /// <summary>A comment that holds only a tag, <c>&lt;name&gt;</c> or <c>&lt;/name&gt;</c>, between these two patterns.</summary>
    private static Regex Tag(string before, string after) =>
        WholeLine($@"{before}\s*<(?<end>/?)(?<name>[\w.-]+)>\s*{after}");

    private static Regex WholeLine(string pattern) =>
        new($@"^\s*{pattern}\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
}
