using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Spruit.Docs.Tests;

/// <summary>
/// The documentation site as docs/site/docfx.json builds it: each page's source file and the URL
/// it is published at, and the files published as resources. Generated content (the .NET API
/// reference and the rustdoc output, both under docs/site/obj/) is not read: it exists only after
/// a build, and the tests run before one.
/// </summary>
internal sealed class Site
{
    private static readonly JsonSerializerOptions s_json = new() { PropertyNameCaseInsensitive = true };

    // What git ignores in the repository, by full path. A folder that is ignored as a whole stands for all that is in it.
    private readonly Lazy<HashSet<string>> _ignored;

    internal Site(string folder)
    {
        Folder = folder;
        Repository = Path.GetFullPath(Path.Combine(folder, "..", ".."));
        _ignored = new(ReadIgnored);
        var config = JsonSerializer.Deserialize<DocfxConfig>(
            File.ReadAllText(Path.Combine(folder, "docfx.json")),
            s_json
        ) ?? throw new InvalidDataException("docfx.json is empty");
        foreach (var group in config.Build.Content)
        {
            var source = GroupFolder(group);
            if (IsGenerated(source))
            {
                continue;
            }
            foreach (var file in Files(group, source))
            {
                var relative = Relative(source, file);
                if (relative.EndsWith(".md", StringComparison.Ordinal))
                {
                    var url = Path.ChangeExtension(relative, ".html");
                    Pages[file] = string.IsNullOrEmpty(group.Dest) ? url : $"{group.Dest}/{url}";
                }
                else if (string.Equals(Path.GetFileName(file), "toc.yml", StringComparison.Ordinal))
                {
                    Tocs.Add(file);
                }
            }
        }
        foreach (var group in config.Build.Resource)
        {
            var source = GroupFolder(group);
            if (!IsGenerated(source))
            {
                Resources.UnionWith(Files(group, source));
            }
        }
    }

    /// <summary>The site, read from the docfx.json found above the test assembly.</summary>
    public static Site Instance { get; } = new(FindFolder());

    /// <summary>The folder holding docfx.json: docs/site.</summary>
    public string Folder { get; }

    /// <summary>The repository root.</summary>
    public string Repository { get; }

    /// <summary>The folder DocFX's navigation starts from: docs/site/src.</summary>
    public string Source => Path.Combine(Folder, "src");

    /// <summary>Every page: its full source path, and its URL relative to the site's root.</summary>
    public Dictionary<string, string> Pages { get; } = new(StringComparer.Ordinal);

    /// <summary>Every toc.yml in the build, by full path.</summary>
    public HashSet<string> Tocs { get; } = new(StringComparer.Ordinal);

    /// <summary>Every file published as a resource, by full path.</summary>
    public HashSet<string> Resources { get; } = new(StringComparer.Ordinal);

    /// <summary>The .NET API reference's table of contents, which DocFX's metadata step writes.</summary>
    public string DotnetApiToc => Path.Combine(Folder, "obj", "api", "dotnet", "toc.yml");

    /// <summary>The folder the site build (just docs-build) has rustdoc write the Rust API reference to.</summary>
    public string RustDoc => Path.Combine(Folder, "obj", "cargo", "doc");

    /// <summary>A path relative to a folder, with forward slashes.</summary>
    public static string Relative(string folder, string path) => Path.GetRelativePath(folder, path).Replace('\\', '/');

    /// <summary>
    /// Whether a path in the rustdoc output names a page of a crate in rust/crates: the output's
    /// top folders are the crates' names with '_' for '-'.
    /// </summary>
    public bool IsRustDocPage(string path, out string problem)
    {
        problem = "";
        var relative = Relative(RustDoc, path);
        var crate = relative.Split('/')[0];
        if (
            relative.StartsWith("../", StringComparison.Ordinal)
            || !relative.EndsWith(".html", StringComparison.Ordinal)
        )
        {
            return false;
        }
        var crates = Directory
            .EnumerateDirectories(Path.Combine(Repository, "rust", "crates"))
            .Select(c => Path.GetFileName(c).Replace('-', '_'));
        if (!crates.Contains(crate, StringComparer.Ordinal))
        {
            problem = $"{relative} is in the rustdoc output of {crate}, which is no crate in rust/crates";
        }
        return true;
    }

    /// <summary>
    /// Whether git ignores a file or folder that exists in the repository, by its own name or with a
    /// folder above it. A file that git tracks is not ignored, and neither is a new one that git
    /// would add.
    /// </summary>
    public bool IsIgnored(string path)
    {
        var current = Path.TrimEndingDirectorySeparator(path);
        while (current is not null && current.Length > Repository.Length)
        {
            if (_ignored.Value.Contains(current))
            {
                return true;
            }
            current = Path.GetDirectoryName(current);
        }
        return false;
    }

    /// <summary>
    /// Runs git in a folder and returns its output. Git runs hooks with GIT_DIR, GIT_INDEX_FILE and the
    /// like set, and the pre-push hook runs these tests: left in place, they could point git at another
    /// repository.
    /// </summary>
    internal static string Git(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo("git", arguments)
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var name in start.Environment.Keys.Where(IsGitVariable).ToList())
        {
            start.Environment.Remove(name);
        }
        using var process = Process.Start(start) ?? throw new InvalidOperationException("could not start git");
        // Both are read at the same time: a process that fills one pipe waits until it is read.
        var error = new StringBuilder();
        process.ErrorDataReceived += (_, line) => error.AppendLine(line.Data);
        process.BeginErrorReadLine();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0
            ? output
            : throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed in {folder}: {error}");
    }

    private static bool IsGitVariable(string name) => name.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase);

    // One run of git for the whole site: a run for each link would be slow.
    private HashSet<string> ReadIgnored() =>
        Git(Repository, "ls-files", "--others", "--ignored", "--exclude-standard", "--directory", "-z")
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(Repository, p))))
            .ToHashSet(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

    private bool IsGenerated(string folder) =>
        !Relative(Path.Combine(Folder, "obj"), folder).StartsWith("..", StringComparison.Ordinal);

    private string GroupFolder(FileGroup group) => Path.GetFullPath(Path.Combine(Folder, group.Src));

    /// <summary>
    /// The files a content or resource group selects. Only the glob forms docfx.json uses are
    /// supported: '**/' for any folders, '*' within one name, and literal paths.
    /// </summary>
    private static IEnumerable<string> Files(FileGroup group, string source)
    {
        var include = group.Files.Select(Glob).ToList();
        var exclude = (group.Exclude ?? []).Select(Glob).ToList();
        return Directory
            .EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .Where(f =>
            {
                var relative = Relative(source, f);
                return include.Any(p => p.IsMatch(relative)) && !exclude.Any(p => p.IsMatch(relative));
            })
            .Order(StringComparer.Ordinal);
    }

    private static Regex Glob(string pattern)
    {
        var regex = Regex
            .Escape(pattern)
            .Replace(@"\*\*/", "(?:.*/)?", StringComparison.Ordinal)
            .Replace(@"\*\*", ".*", StringComparison.Ordinal)
            .Replace(@"\*", "[^/]*", StringComparison.Ordinal);
        return new Regex($"^{regex}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    private static string FindFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (
                File.Exists(Path.Combine(dir.FullName, "docfx.json"))
                && File.Exists(Path.Combine(dir.FullName, "urls.txt"))
            )
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException($"no docfx.json and urls.txt above {AppContext.BaseDirectory}");
    }

    // The parts of docfx.json the tests read.
    internal sealed record DocfxConfig(BuildConfig Build);

    internal sealed record BuildConfig(List<FileGroup> Content, List<FileGroup> Resource);

    internal sealed record FileGroup(string Src, string? Dest, List<string> Files, List<string>? Exclude);
}
