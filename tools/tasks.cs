// Contributor tasks too long for a one-line just recipe, written once for Linux, macOS and Windows.
// The just recipes run it as a .NET file-based program; from the repository root:
//
//   dotnet run --file tools/tasks.cs -- coverage SOLUTION RESULTS   .NET tests with coverlet, then ReportGenerator
//   dotnet run --file tools/tasks.cs -- docs-build                  the documentation site, into docs/site/_site
//   dotnet run --file tools/tasks.cs -- forbidden-uses              that the build reports each forbidden use
//
// --file keeps a project file in the current folder from being run instead, and `--` keeps
// dotnet run from reading the task's arguments as its own options.
//
// Every task runs from the repository root, wherever it is started. It exits 0 on success, 1 on a
// failed check and 2 on a usage error; a step that stops at a failing tool exits with its code.

#:property TreatWarningsAsErrors=true

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

return Tasks.Run(args);

internal static class Tasks
{
    private const string Usage =
        "usage: dotnet run --file tools/tasks.cs -- <coverage SOLUTION RESULTS | docs-build | forbidden-uses>";

    // GitHub Pages serves the site under this path.
    private const string SiteBase = "/spruit/";

    // The 404 page's <head> line, and its two relative paths to the tables of contents. DocFX may
    // end lines with CRLF on Windows: `$` matches before the '\n', so the '\r' is captured to
    // repeat it on the inserted line.
    private static readonly Regex s_headLine = new(
        @"^( *)<head>(\r?)$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant
    );
    private static readonly Regex s_tocMeta = new(
        "<meta name=\"docfx:(navrel|tocrel)\" content=\"toc\\.html\">",
        RegexOptions.CultureInvariant
    );

    // A code box as DocFX writes it, for an include and for a fenced block alike, with its code.
    private static readonly Regex s_codeBox = new(
        "<pre><code\\b[^>]*>(.*?)</code></pre>",
        RegexOptions.Singleline | RegexOptions.CultureInvariant
    );

    public static int Run(string[] args)
    {
        try
        {
            string root = RepositoryRoot();
            Directory.SetCurrentDirectory(root);
            return args switch
            {
                ["coverage", string solution, string results] => Coverage(root, solution, results),
                ["docs-build"] => DocsBuild(root),
                ["forbidden-uses"] => ForbiddenUses(),
                _ => UsageError(Usage),
            };
        }
        // The program's top: any failure, such as a missing tool or an unreadable file, is
        // reported in one line and fails the task, rather than ending in a stack trace.
        catch (Exception e)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            return 1;
        }
    }

    private static int UsageError(string usage)
    {
        Console.Error.WriteLine(usage);
        return 2;
    }

    // ---------------------------------------------------------------------------------------------
    // forbidden-uses: that each entry of a BannedSymbols.txt, and each rule raised to an error, is reported.
    // ---------------------------------------------------------------------------------------------

    // The rules that .editorconfig raises to errors for all of dotnet/, one use each in both projects.
    // Where parts of a rule can be switched off alone, each has its own use; the words name the part.
    private static readonly string[] s_raisedRules =
    [
        "CA1031",
        "IDE0008 built-in type",
        "IDE0008 other type",
        "IDE0044",
        "IDE0250",
        "IDE0251",
        "IDE0300",
        "IDE0301",
        "IDE0303",
        "IDE0305",
        "IDE1006 class",
        "IDE1006 delegate",
        "IDE1006 enum",
        "IDE1006 event",
        "IDE1006 interface",
        "IDE1006 local",
        "IDE1006 local function",
        "IDE1006 method",
        "IDE1006 namespace",
        "IDE1006 parameter",
        "IDE1006 property",
        "IDE1006 struct",
        "IDE1006 type parameter",
        "MA0053",
        "MA0134",
        "MA0168",
    ];

    private static int ForbiddenUses()
    {
        int libraries = ForbiddenUses("dotnet/ForbiddenUses", "dotnet/src/BannedSymbols.txt", "MA0191");
        int tests = ForbiddenUses("dotnet/tests/ForbiddenUses.Tests", "dotnet/tests/BannedSymbols.txt", "xUnit1004");
        return Math.Max(libraries, tests);
    }

    // The project's Uses.cs has a use of each entry, under a comment that names it. A misspelt entry
    // reports nothing, so only a use shows that an entry works. `alone` is the rule that is an error
    // for this kind of project alone.
    private static int ForbiddenUses(string project, string list, string alone)
    {
        string[] rules = [.. s_raisedRules, alone];
        string[] entries = File.ReadLines(list)
            .Where(line => line.Length > 0 && !line.StartsWith("//", StringComparison.Ordinal))
            .Select(line => line.Split(';')[0])
            .ToArray();
        // The project gets the list with each entry's own name as its message. Every entry has the
        // same rule, so without that one entry's report could pass for another's.
        string log = project + "/obj/uses.sarif";
        Remove(log);
        Directory.CreateDirectory(project + "/obj");
        File.WriteAllLines(project + "/obj/BannedSymbols.txt", entries.Select(entry => $"{entry};{entry}"));
        (int code, string output) = CaptureTool("dotnet", ["build", project, "-c", "Release", "--no-incremental"]);
        if (code == 0 || !File.Exists(log))
        {
            Console.Error.WriteLine(output);
            Console.Error.WriteLine($"error: {project} must compile up to its forbidden uses, and fail on them");
            return 1;
        }

        List<(string Claim, int First, int Last)> claims = Claims(project + "/Uses.cs");
        List<(string Claim, string File, int Line)> errors = Errors(log);
        string[] expected = entries.Select(entry => "RS0030 " + entry).Concat(rules).ToArray();
        var faults = new List<string>();
        foreach (string claim in expected)
        {
            int count = claims.Count(c => c.Claim == claim);
            if (count != 1)
            {
                faults.Add($"{project}/Uses.cs: must have one use of {claim}, and has {count}");
            }
        }
        foreach ((string claim, int first, int last) in claims)
        {
            if (!expected.Contains(claim))
            {
                faults.Add($"{project}/Uses.cs({first}): {claim} is not in {list}, nor a rule that is raised");
            }
            else if (!errors.Exists(e => Proves(e, claim, first, last)))
            {
                faults.Add($"{project}/Uses.cs({first}): not reported: {claim}");
            }
        }
        // Every other error is a mistake in the project, or an analyzer that failed.
        foreach ((string Claim, string File, int Line) error in errors)
        {
            if (!claims.Exists(c => Proves(error, c.Claim, c.First, c.Last)))
            {
                faults.Add($"{error.File}({error.Line}): reported, and no comment there says so: {error.Claim}");
            }
        }
        foreach (string fault in faults)
        {
            Console.Error.WriteLine($"error: {fault}");
        }
        if (faults.Count == 0)
        {
            Console.WriteLine(
                $"{list}: all {entries.Length} entries are reported, and {rules.Length} uses of other rules"
            );
        }
        return faults.Count == 0 ? 0 : 1;

        static bool Proves((string Claim, string File, int Line) error, string claim, int first, int last) =>
            (
                error.Claim == claim
                || (!claim.StartsWith("RS0030", StringComparison.Ordinal) && claim.Split(' ')[0] == error.Claim)
            )
            && error.File == "Uses.cs"
            && error.Line >= first
            && error.Line <= last;
    }

    // What each "// proves: " comment claims, and the lines that it is for: from the next one, up to
    // the next such comment. "nothing" ends the lines of the one before.
    private static List<(string Claim, int First, int Last)> Claims(string path)
    {
        const string Mark = "// proves: ";
        string[] lines = File.ReadAllLines(path);
        int[] marks = Enumerable
            .Range(0, lines.Length)
            .Where(i => lines[i].TrimStart().StartsWith(Mark, StringComparison.Ordinal))
            .ToArray();
        // Lines are counted from 1: marks[i] + 2 is the one after the comment, and the next mark's
        // index is the number of the line before it.
        return marks
            .Select(
                (mark, i) =>
                    (lines[mark].Trim()[Mark.Length..], mark + 2, i + 1 < marks.Length ? marks[i + 1] : lines.Length)
            )
            .Where(claim => claim.Item1 != "nothing")
            .ToList();
    }

    // The errors in a compiler's log (SARIF 2.1): the rule, and for RS0030 the entry, which is the
    // message; the file's name; the line, or 0 for an error of the whole compilation.
    private static List<(string Claim, string File, int Line)> Errors(string log)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(log));
        var errors = new List<(string Claim, string File, int Line)>();
        foreach (
            JsonElement result in document.RootElement.GetProperty("runs")[0].GetProperty("results").EnumerateArray()
        )
        {
            // The log keeps an error that a #pragma or an attribute suppresses, and says so.
            bool suppressed = result.TryGetProperty("suppressions", out JsonElement by) && by.GetArrayLength() > 0;
            if (suppressed || result.GetProperty("level").GetString() != "error")
            {
                continue;
            }
            string claim = result.GetProperty("ruleId").GetString() ?? "";
            string message = result.GetProperty("message").GetProperty("text").GetString() ?? "";
            if (claim == "RS0030")
            {
                claim += " " + message[(message.LastIndexOf(": ", StringComparison.Ordinal) + 2)..];
            }
            if (result.TryGetProperty("locations", out JsonElement places) && places.GetArrayLength() > 0)
            {
                JsonElement place = places[0].GetProperty("physicalLocation");
                string file = place.GetProperty("artifactLocation").GetProperty("uri").GetString() ?? "";
                errors.Add(
                    (
                        claim,
                        file[(file.LastIndexOf('/') + 1)..],
                        place.GetProperty("region").GetProperty("startLine").GetInt32()
                    )
                );
            }
            else
            {
                errors.Add(($"{claim} {message}", log, 0));
            }
        }
        return errors;
    }

    // ---------------------------------------------------------------------------------------------
    // coverage: the .NET tests with coverlet, then an HTML report and a summary with ReportGenerator.
    // ---------------------------------------------------------------------------------------------

    private static int Coverage(string root, string solution, string results)
    {
        // The task deletes two folders under RESULTS before the run, so RESULTS must be inside the
        // repository: a mistyped path never removes anything elsewhere.
        string resultsPath = Path.GetFullPath(results);
        if (!IsInside(root, resultsPath))
        {
            return UsageError($"coverage: RESULTS must be a folder inside the repository, not {resultsPath}");
        }
        string raw = Path.GetFullPath(Path.Combine(results, "coverage"));
        string report = Path.GetFullPath(Path.Combine(results, "coverage-report"));
        Remove(raw);
        Remove(report);

        int code = RunTool(
            "dotnet",
            [
                "test",
                "--solution",
                solution,
                "-c",
                "Release",
                "--no-build",
                "--minimum-expected-tests",
                "1",
                "--max-parallel-test-modules",
                "1",
                "--results-directory",
                raw,
                "--coverlet",
                "--coverlet-output-format",
                "cobertura",
                "--coverlet-include",
                "[Spruit.*]*",
                "--coverlet-exclude",
                "[*.Tests]*",
            ]
        );
        if (code != 0)
        {
            return code;
        }

        // Each test module writes one report. ReportGenerator gets exactly the reports counted here.
        int modules = TestModules(solution);
        if (modules == 0)
        {
            Console.Error.WriteLine($"error: found no built test modules for {solution}");
            return 1;
        }
        List<string> reports = Entries(raw)
            .Where(p => IsCoberturaReport(Path.GetFileName(p)) && File.Exists(p))
            .ToList();
        if (reports.Count != modules)
        {
            Console.Error.WriteLine(
                $"error: {modules} test modules ran but {reports.Count} coverage reports were written"
            );
            return 1;
        }

        code = RunTool(
            "dotnet",
            [
                "tool",
                "run",
                "reportgenerator",
                // Relative to the repository root, the current folder, so that a ';', '*' or '?'
                // in the checkout's own path never reaches ReportGenerator's pattern syntax.
                $"-reports:{string.Join(';', reports.Select(p => Path.GetRelativePath(root, p)))}",
                $"-targetdir:{report}",
                "-reporttypes:Html;Cobertura;TextSummary",
            ]
        );
        if (code != 0)
        {
            return code;
        }

        // The summary's bytes as written, as `cat` prints them. The standard output stream stays open.
        using (FileStream summary = File.OpenRead(Path.Combine(report, "Summary.txt")))
        {
            Stream stdout = Console.OpenStandardOutput();
            summary.CopyTo(stdout);
            stdout.Flush();
        }
        Console.WriteLine($".NET coverage report: {Path.Combine(report, "index.html")}");
        return 0;
    }

    // The test modules that `dotnet test --solution` runs: for each test project (named *.Tests)
    // in the solution, one assembly per target framework, at
    // <project folder>/bin/Release/<framework>/<project name>.dll. Output left behind by a project
    // that is no longer in the solution does not count; a framework folder left behind by a
    // framework no longer targeted does, and fails the check until it is removed.
    private static int TestModules(string solution)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(solution)) ?? ".";
        int count = 0;
        foreach (XElement element in XDocument.Load(solution).Descendants("Project"))
        {
            string? relative = (string?)element.Attribute("Path");
            if (relative is null)
            {
                continue;
            }
            string project = Path.Combine(folder, relative.Replace('\\', '/'));
            string name = Path.GetFileNameWithoutExtension(project);
            string bin = Path.Combine(Path.GetDirectoryName(project) ?? ".", "bin", "Release");
            if (!name.EndsWith(".Tests", StringComparison.Ordinal) || !Directory.Exists(bin))
            {
                continue;
            }
            count += Directory
                .EnumerateDirectories(bin)
                .Count(framework => File.Exists(Path.Combine(framework, name + ".dll")));
        }
        return count;
    }

    // A name matching the glob *cobertura*.xml.
    private static bool IsCoberturaReport(string? name) =>
        name is not null
        && name.EndsWith(".xml", StringComparison.Ordinal)
        && name[..^4].Contains("cobertura", StringComparison.Ordinal);

    // ---------------------------------------------------------------------------------------------
    // docs-build: the documentation site, into docs/site/_site.
    //
    //   1. Build the Rust API reference with rustdoc into obj/cargo/doc; any rustdoc warning fails.
    //      DocFX copies it to _site/api/rust/ as a resource. The docs tests check that each link
    //      into it names a crate in rust/crates, not the page within the crate.
    //   2. Generate the .NET API reference from dotnet/src with DocFX's metadata step, and build the
    //      site with DocFX (pinned in docs/site/.config/dotnet-tools.json); any DocFX warning
    //      fails. First, fail if the docs tests' Markdig is not the version inside that DocFX.
    //   3. Remove the elk layout chunk, whose licence terms the site cannot meet: decision 0021.
    //   4. Remove the template's source maps, which no page loads.
    //   5. Fail if a page shows an empty code box: DocFX gives no error for a region that it does not find.
    //   6. Make the 404 page's links work at any address under the site's base, /spruit/.
    //
    // Run the docs tests first (just docs-test): they check the navigation, urls.txt and the links.
    // ---------------------------------------------------------------------------------------------

    private static int DocsBuild(string root)
    {
        string site = Path.Combine(root, "docs", "site");
        string output = Path.Combine(site, "_site");

        // A reused output folder could keep the pages of a crate that no longer exists; start clean.
        Remove(Path.Combine(site, "obj", "cargo", "doc"));
        Remove(Path.Combine(site, "obj", "api"));
        Remove(output);

        int code = RunTool(
            "cargo",
            [
                "doc",
                "--workspace",
                "--all-features",
                "--no-deps",
                "--locked",
                "--target-dir",
                Path.Combine(site, "obj", "cargo"),
                "--config",
                "build.rustdocflags=['-D', 'warnings']",
            ],
            Path.Combine(root, "rust")
        );
        if (code != 0)
        {
            return code;
        }
        code = RestoreDocfx(site);
        if (code != 0)
        {
            return code;
        }
        code = RunTool("dotnet", ["docfx", "docfx.json", "--warningsAsErrors"], site);
        if (code != 0)
        {
            return code;
        }

        RemoveElkChunk(output);
        foreach (string map in Entries(Path.Combine(output, "public")).ToList())
        {
            if (map.EndsWith(".map", StringComparison.Ordinal) && File.Exists(map))
            {
                File.Delete(map);
            }
        }

        if (!ShowsAllCode(output) || !Patch404(Path.Combine(output, "404.html")) || !AddContentHashes(output))
        {
            return 1;
        }
        Console.WriteLine($"Built {output}");
        return 0;
    }

    // Restores DocFX, then checks that the docs tests use the version of Markdig that is inside it:
    // with another one they could read links and heading ids differently from the site. The check is
    // here and not in the docs tests because only the build has DocFX; the .NET checks, which run the
    // docs tests too, do not download it.
    private static int RestoreDocfx(string site)
    {
        int code = RunTool("dotnet", ["tool", "restore"], site);
        if (code != 0)
        {
            return code;
        }

        using JsonDocument manifest = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(site, ".config", "dotnet-tools.json"))
        );
        string docfx = manifest.RootElement.GetProperty("tools").GetProperty("docfx").GetProperty("version").GetString()
            ?? throw new InvalidDataException("dotnet-tools.json gives docfx no version");
        string tests = XDocument
            .Load(Path.Combine(site, "Directory.Packages.props"))
            .Descendants("PackageVersion")
            .Single(e => string.Equals((string?)e.Attribute("Include"), "Markdig", StringComparison.Ordinal))
            .Attribute("Version")
            ?.Value
            ?? throw new InvalidDataException("Directory.Packages.props gives Markdig no version");

        string? problem = MarkdigProblem(site, docfx, tests);
        if (problem is null)
        {
            return 0;
        }
        Console.Error.WriteLine($"docs-build: {problem}");
        return 1;
    }

    // What is wrong with the docs tests' version of Markdig, or null if it is the one inside DocFX.
    // Finding no version is a problem too, so a change in how DocFX is packaged cannot hide a difference.
    private static string? MarkdigProblem(string site, string docfx, string tests)
    {
        string unknown = $"cannot tell which Markdig is inside DocFX {docfx}";
        string tools = Path.Combine(PackagesFolder(site), "docfx", docfx, "tools");

        // The package holds DocFX once for each .NET version it supports, each with its list of parts.
        string[] copies = Directory.Exists(tools) ? Directory.GetDirectories(tools) : [];
        var versions = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string copy in copies.Order(StringComparer.Ordinal))
        {
            string list = Path.Combine(copy, "any", "docfx.deps.json");
            if (!File.Exists(list))
            {
                return $"{unknown}: there is no {list}";
            }
            List<string> inside = MarkdigVersions(list);
            if (inside.Count != 1)
            {
                string found = inside.Count == 0 ? "no Markdig" : $"Markdig {string.Join(" and ", inside)}";
                return $"{unknown}: {list} lists {found}, not one version";
            }
            versions.Add(inside[0]);
        }
        if (versions.Count != 1)
        {
            string found = versions.Count == 0 ? "no DocFX" : $"Markdig {string.Join(" and ", versions)}";
            return $"{unknown}: found {found} under {tools}";
        }
        string wanted = versions.Single();
        return string.Equals(wanted, tests, StringComparison.Ordinal)
            ? null
            : $"the docs tests use Markdig {tests} (docs/site/Directory.Packages.props), but DocFX {docfx} "
                + $"(docs/site/.config/dotnet-tools.json) contains Markdig {wanted}; change the docs tests' "
                + $"version to {wanted}";
    }

    // Every version of Markdig named in a program's list of parts, a .deps.json file.
    private static List<string> MarkdigVersions(string path)
    {
        const string Prefix = "Markdig/";
        using JsonDocument parts = JsonDocument.Parse(File.ReadAllText(path));
        return parts
            .RootElement.GetProperty("libraries")
            .EnumerateObject()
            .Where(p => p.Name.StartsWith(Prefix, StringComparison.Ordinal))
            .Select(p => p.Name[Prefix.Length..])
            .ToList();
    }

    // The folder NuGet restores a folder's packages into, which an environment variable or a NuGet
    // setting can move.
    private static string PackagesFolder(string folder)
    {
        const string Label = "global-packages: ";
        (int code, string output) = CaptureTool("dotnet", ["nuget", "locals", "global-packages", "--list"], folder);
        int start = output.IndexOf(Label, StringComparison.Ordinal);
        if (code != 0 || start < 0)
        {
            throw new InvalidOperationException($"dotnet nuget locals did not name the packages folder: {output}");
        }
        return output[(start + Label.Length)..].Split('\n')[0].Trim();
    }

    // The docs tests check that each region a page includes is in its file, by rules of their own. DocFX decides what a page
    // shows, and leaves the box empty where it finds nothing, so the built pages have the last word.
    private static bool ShowsAllCode(string output)
    {
        int boxes = 0;
        List<string> empty = [];
        foreach (string path in Directory.EnumerateFiles(output, "*.html", SearchOption.AllDirectories))
        {
            string page = Path.GetRelativePath(output, path).Replace('\\', '/');
            if (page.StartsWith("api/rust/", StringComparison.Ordinal))
            {
                continue; // rustdoc's pages, whose code DocFX does not include
            }
            foreach (Match box in s_codeBox.Matches(File.ReadAllText(path)))
            {
                boxes++;
                if (string.IsNullOrWhiteSpace(box.Groups[1].Value))
                {
                    empty.Add(page);
                }
            }
        }
        foreach (string page in empty.Distinct(StringComparer.Ordinal))
        {
            Console.Error.WriteLine(
                $"docs-build: {page} shows an empty code box; DocFX did not find the code to include"
            );
        }
        if (boxes == 0)
        {
            Console.Error.WriteLine(
                $"docs-build: no page has a code box, so DocFX's HTML has changed; see {nameof(s_codeBox)}"
            );
        }
        return boxes > 0 && empty.Count == 0;
    }

    // The template ships elkjs, the layout engine of mermaid's elk layout, as a chunk loaded only
    // when a diagram asks for that layout. Its licence terms are ones the site cannot meet
    // (decision 0021), so every file in public/ whose name starts with elk- is deleted: the
    // chunk's hashed name changes with each DocFX version, and a companion file goes with it.
    // check-site.mjs fails if one is served again. Each deleted file is named in the output.
    private static void RemoveElkChunk(string output)
    {
        foreach (string path in Entries(Path.Combine(output, "public")).ToList())
        {
            if (Path.GetFileName(path).StartsWith("elk-", StringComparison.Ordinal) && File.Exists(path))
            {
                File.Delete(path);
                Console.WriteLine($"Removed {Path.GetRelativePath(output, path)}");
            }
        }
    }

    // GitHub Pages answers every missing address under the site, such as /spruit/concepts/missing.html,
    // with 404.html, so that page's links must not depend on the address. A base fixes the page's own
    // links; the template's script resolves the two contents paths against the address itself, so
    // those become absolute. Fails if the template changed so that an edit does not apply exactly once.
    private static bool Patch404(string path)
    {
        // Latin-1 maps every byte to one character and back, so the bytes the patterns do not
        // touch are written back unchanged, whatever their encoding.
        string html = Encoding.Latin1.GetString(File.ReadAllBytes(path));
        string[] wants =
        [
            $"<base href=\"{SiteBase}\">",
            $"<meta name=\"docfx:navrel\" content=\"{SiteBase}toc.html\">",
            $"<meta name=\"docfx:tocrel\" content=\"{SiteBase}toc.html\">",
        ];

        // Check the template's page before editing it: one <head> line, one navrel and one tocrel
        // meta, and none of the edits already present. The file is written only if every check
        // passes, so a failed build never leaves a half-patched page.
        string[] tocs = s_tocMeta.Matches(html).Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal).ToArray();
        if (
            s_headLine.Count(html) != 1
            || !tocs.SequenceEqual(["navrel", "tocrel"])
            || wants.Any(want => CountOccurrences(html, want) != 0)
        )
        {
            Console.Error.WriteLine(
                "docs-build: the template's 404 page changed; expected one <head> line and one navrel "
                    + "and one tocrel contents link, not yet patched"
            );
            return false;
        }

        html = s_headLine.Replace(html, m =>
        {
            string indent = m.Groups[1].Value;
            string cr = m.Groups[2].Value;
            return $"{indent}<head>{cr}\n{indent}  <base href=\"{SiteBase}\">{cr}";
        });
        html = s_tocMeta.Replace(html, m =>
            $"<meta name=\"docfx:{m.Groups[1].Value}\" content=\"{SiteBase}toc.html\">"
        );
        foreach (string want in wants)
        {
            if (CountOccurrences(html, want) != 1)
            {
                Console.Error.WriteLine(
                    $"docs-build: the template's 404 page changed; could not write {want} into it once"
                );
                return false;
            }
        }
        File.WriteAllBytes(path, Encoding.Latin1.GetBytes(html));
        return true;
    }

    // GitHub Pages lets a browser keep every file for ten minutes. A reader who comes back soon after an update would get the
    // new page with the old styles, and see it without its layout. So each DocFX page asks for these files at an address with a hash of
    // their content. A page has no tag for main.js, which a script of the template loads; an import map gives it its address.
    // The template's other scripts have a hash in their names already, except for the search's, which changes no page's look.
    private static bool AddContentHashes(string output)
    {
        string Address(string name)
        {
            byte[] hash = SHA256.HashData(File.ReadAllBytes(Path.Combine(output, "public", name)));
            return $"public/{name}?v={Convert.ToHexStringLower(hash)[..12]}";
        }

        const string Page = "<meta name=\"docfx:navrel\"";
        const string Script = "public/docfx.min.js\"></script>";
        const string Start = "<script type=\"module\" src=\"./";
        string[] styles = ["docfx.min.css", "main.css"];
        Dictionary<string, string> addresses = styles.ToDictionary(
            name => $"public/{name}\"",
            name => $"{Address(name)}\""
        );
        string main = Address("main.js");
        string script = Address("docfx.min.js");
        int pages = 0;
        foreach (string path in Directory.EnumerateFiles(output, "*.html", SearchOption.AllDirectories))
        {
            // Tables of contents and the Rust reference do not have the mark of a DocFX page. The mark decides which pages
            // count, and not the script's tag, so that a page whose tag has changed fails the build and is not passed over.
            string html = Encoding.Latin1.GetString(File.ReadAllBytes(path));
            if (!html.Contains(Page, StringComparison.Ordinal))
            {
                continue;
            }
            int end = html.IndexOf(Script, StringComparison.Ordinal);
            int start = end < 0 ? -1 : html.LastIndexOf(Start, end, StringComparison.Ordinal);
            if (
                start < 0
                || CountOccurrences(html, Script) != 1
                || addresses.Keys.Any(old => CountOccurrences(html, old) != 1)
            )
            {
                Console.Error.WriteLine(
                    $"docs-build: the template's page changed; could not add content hashes to {path}"
                );
                return false;
            }
            string root = $"./{html[(start + Start.Length)..end]}";
            string map =
                $"<script type=\"importmap\">{{\"imports\":{{\"{root}public/main.js\":\"{root}{main}\"}}}}</script>\n      ";
            html =
                $"{html[..start]}{map}<script type=\"module\" src=\"{root}{script}\"></script>{html[(end + Script.Length)..]}";
            foreach ((string old, string address) in addresses)
            {
                html = html.Replace(old, address, StringComparison.Ordinal);
            }
            File.WriteAllBytes(path, Encoding.Latin1.GetBytes(html));
            pages++;
        }
        if (pages == 0)
        {
            Console.Error.WriteLine("docs-build: no page has the mark of a DocFX page, so no content hash was added");
        }
        return pages > 0;
    }

    // Non-overlapping occurrences, counted left to right.
    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        for (
            int i = text.IndexOf(value, StringComparison.Ordinal);
            i >= 0;
            i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal)
        )
        {
            count++;
        }
        return count;
    }

    // ---------------------------------------------------------------------------------------------
    // Shared helpers: the repository, files, and running tools.
    // ---------------------------------------------------------------------------------------------

    // The folder above tools/, found from this source file's own path as the compiler recorded it,
    // so that the tasks need no git and also run from a source archive. The check catches a build
    // that rewrote source paths, as ContinuousIntegrationBuild does; no props file applies in tools/.
    private static string RepositoryRoot([CallerFilePath] string source = "")
    {
        string? tools = Path.GetDirectoryName(source);
        // Windows and macOS file systems ignore case, so there the folder may be recorded as TOOLS.
        StringComparison comparison = OperatingSystem.IsLinux()
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;
        if (tools is null || !File.Exists(source) || !string.Equals(Path.GetFileName(tools), "tools", comparison))
        {
            throw new InvalidOperationException(
                $"cannot find the repository from this program's source path, '{source}'"
            );
        }
        return Path.GetFullPath(Path.Combine(tools, ".."));
    }

    // Whether a full path lies strictly below a folder. Windows and macOS file systems ignore case.
    private static bool IsInside(string folder, string path)
    {
        StringComparison comparison = OperatingSystem.IsLinux()
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;
        // Trim both: GetFullPath keeps a trailing separator, so the folder itself, given as
        // "./", would otherwise pass as a path below it.
        string prefix = Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar;
        return Path.TrimEndingDirectorySeparator(path).StartsWith(prefix, comparison);
    }

    // Every file and folder under a folder, with '/' between names, as `find` lists them: hidden
    // entries included, links to folders not followed. Fails if the folder does not exist.
    private static IEnumerable<string> Entries(string folder)
    {
        if (!Directory.Exists(folder))
        {
            throw new DirectoryNotFoundException($"{folder}: no such folder");
        }
        var pending = new Stack<string>();
        pending.Push(folder);
        while (pending.Count > 0)
        {
            string current = pending.Pop();
            foreach (FileSystemInfo entry in new DirectoryInfo(current).EnumerateFileSystemInfos())
            {
                string path = current + "/" + entry.Name;
                yield return path;
                if (entry is DirectoryInfo && entry.LinkTarget is null)
                {
                    pending.Push(path);
                }
            }
        }
    }

    // Removes a file or a folder and everything in it, if it exists, as `rm -rf` does. A link is
    // removed itself, never what it points to.
    private static void Remove(string path)
    {
        var info = new FileInfo(path);
        if (info.LinkTarget is not null)
        {
            // A link to a file or a folder, or a broken one. Windows removes a link to a folder, or
            // a junction, only as a folder.
            if (OperatingSystem.IsWindows() && (info.Attributes & FileAttributes.Directory) != 0)
            {
                Directory.Delete(path, recursive: false);
            }
            else
            {
                File.Delete(path);
            }
        }
        else if (Directory.Exists(path))
        {
            // On Windows a read-only file stops a recursive delete, so clear the flag first.
            if (OperatingSystem.IsWindows())
            {
                foreach (string entry in Entries(path).Where(File.Exists))
                {
                    File.SetAttributes(entry, File.GetAttributes(entry) & ~FileAttributes.ReadOnly);
                }
            }
            Directory.Delete(path, recursive: true);
        }
        else if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    // The full path of a tool on PATH, or null. On Windows only a file that starts directly, with
    // the extension .exe or .com, counts, because StartInfo starts it without a shell: a .cmd or
    // .bat wrapper would need cmd.exe and its own quoting. Elsewhere it must be executable. A
    // relative PATH entry is resolved against the current folder, the repository root.
    private static string? FindTool(string name)
    {
        string[] extensions = OperatingSystem.IsWindows() ? [".exe", ".com"] : [""];
        string[] folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(
            Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
        );
        foreach (string entry in folders)
        {
            // An entry that is empty once its quotes are removed names no folder; skip it.
            string folder = entry.Trim('"');
            if (folder.Length == 0)
            {
                continue;
            }
            foreach (string extension in extensions)
            {
                string candidate = Path.GetFullPath(Path.Combine(folder, name + extension));
                if (IsExecutable(candidate))
                {
                    return candidate;
                }
            }
        }
        return null;
    }

    // Any execute bit counts, not the current user's own permission: a file on PATH that only
    // another user may run is found, and then fails to start with a clear error.
    private static bool IsExecutable(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }
        if (OperatingSystem.IsWindows())
        {
            return true;
        }
        const UnixFileMode AnyExecute =
            UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        return (File.GetUnixFileMode(path) & AnyExecute) != 0;
    }

    private static ProcessStartInfo StartInfo(string tool, IEnumerable<string> arguments, string? workingDirectory)
    {
        string path = FindTool(tool) ?? throw new InvalidOperationException($"{tool} not found on PATH");
        // ArgumentList quotes each argument for the platform; never join arguments into one string.
        var start = new ProcessStartInfo(path) { UseShellExecute = false };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        if (workingDirectory is not null)
        {
            start.WorkingDirectory = workingDirectory;
        }
        return start;
    }

    // Runs a tool, and returns its exit code and what it wrote.
    private static (int Code, string Output) CaptureTool(
        string tool,
        IEnumerable<string> arguments,
        string? workingDirectory = null
    )
    {
        ProcessStartInfo start = StartInfo(tool, arguments, workingDirectory);
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using Process process = Process.Start(start) ?? throw new InvalidOperationException($"could not start {tool}");
        // Both are read at the same time: a tool that fills one pipe waits until it is read.
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.GetAwaiter().GetResult());
    }

    // Runs a tool with this program's standard streams, and returns its exit code.
    private static int RunTool(string tool, IEnumerable<string> arguments, string? workingDirectory = null)
    {
        using Process process = Process.Start(StartInfo(tool, arguments, workingDirectory))
            ?? throw new InvalidOperationException($"could not start {tool}");
        process.WaitForExit();
        return process.ExitCode;
    }
}
