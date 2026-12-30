using System.Diagnostics;
using CsCheck;
using Microsoft.Win32.SafeHandles;
using Shouldly;
using Xunit;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>What a link leads to, compared with what the system opens.</summary>
public sealed class LinkEndTests : IDisposable
{
    /// <summary>Names that no other program uses, since a link can lead out of the test's own folder.</summary>
    private static readonly string[] s_names = ["spruit-a", "spruit-b", "spruit-c"];

    /// <summary>What a part of a text can be that aims at nothing.</summary>
    private static readonly string[] s_parts = [.. s_names, "..", "."];

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("spruit-");
    private int _trees;

    public void Dispose() => _folder.Delete(recursive: true);

    private enum Kind
    {
        Folder,
        File,
        Link,
        Pipe,
    }

    private enum Found
    {
        Nothing,
        Folder,
        File,
        Pipe,
    }

    /// <summary>What a link's text is made of.</summary>
    private enum Text
    {
        /// <summary>The way to a folder.</summary>
        ToFolder,

        /// <summary>The way to anything that is in the tree already, also to another link.</summary>
        ToAnything,

        /// <summary>
        /// The way into a folder by a link to it, then out of it again to something beside it. By the text alone, this leads to a name
        /// beside the link.
        /// </summary>
        ThroughALink,

        /// <summary>Any parts. Mostly it leads to nothing, and sometimes back to itself.</summary>
        Any,
    }

    /// <summary>One thing in a tree. The numbers choose from what there is by then.</summary>
    private sealed record Entry(int Folder, string Name, Kind Kind, Aim Aim);

    private sealed record Aim(Text Text, int Path, int Beside, string[] Parts, bool IsAbsolute);

    /// <summary>Links are what the test is about.</summary>
    private static readonly Kind[] s_kinds =
    [
        Kind.Folder,
        Kind.Folder,
        Kind.File,
        Kind.File,
        Kind.Link,
        Kind.Link,
        Kind.Link,
        Kind.Pipe,
        Kind.Pipe,
        Kind.Pipe,
    ];

    private static Gen<T> Any<T>(T[] list) => Gen.Int[0, list.Length - 1].Select(index => list[index]);

    private static readonly Gen<Aim> s_aim = Gen.Select(
        Any([
            Text.ToFolder,
            Text.ToFolder,
            Text.ToAnything,
            Text.ThroughALink,
            Text.ThroughALink,
            Text.ThroughALink,
            Text.Any,
        ]),
        Gen.Int[0, 100],
        Gen.Int[0, 100],
        Any(s_parts).Array[1, 3],
        Gen.Bool,
        (text, path, beside, parts, isAbsolute) => new Aim(text, path, beside, parts, isAbsolute)
    );

    private static readonly Gen<Entry> s_entry = Gen.Select(
        Gen.Int[0, 100],
        Any(s_names),
        Any(s_kinds),
        s_aim,
        (folder, name, kind, aim) => new Entry(folder, name, kind, aim)
    );

    /// <summary>What the system opens. A pipe that is opened for writing too has both its ends, so this does not wait.</summary>
    private static Found OpenedBySystem(string path)
    {
        try
        {
            using SafeFileHandle file = File.OpenHandle(
                path,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete
            );
            _ = RandomAccess.GetLength(file);
            return Found.File;
        }
        catch (NotSupportedException)
        {
            return Found.Pipe;
        }
        catch (Exception fault) when (fault is IOException or UnauthorizedAccessException)
        {
            return Directory.Exists(path) ? Found.Folder : Found.Nothing;
        }
    }

    /// <summary>What .NET's own search for the end of a link leads to, which goes by the texts of the links alone.</summary>
    private static Found FoundByText(string path)
    {
        try
        {
            return OpenedBySystem(File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path);
        }
        catch (Exception fault) when (fault is IOException or UnauthorizedAccessException)
        {
            return Found.Nothing;
        }
    }

    internal static void MakePipe(string path)
    {
        using Process made = Process.Start("mkfifo", [path]);
        made.WaitForExit();
        made.ExitCode.ShouldBe(0);
    }

    /// <summary>A tree on the disk. All its paths are those below the root, and begin with a slash.</summary>
    private sealed class Tree(string root)
    {
        private readonly List<string> _folders = [""];
        private readonly List<string> _paths = [];
        private readonly List<(string Link, string Folder)> _toFolders = [];

        /// <summary>The whole paths of the links.</summary>
        public List<string> Links { get; } = [];

        /// <summary>
        /// What every tree begins with: a link to a folder in another place. Chance alone brings one too rarely, with something beside
        /// it.
        /// </summary>
        public void AddLinkedFolder()
        {
            string[] folders = ["/spruit-a", "/spruit-b", "/spruit-b/spruit-c"];
            foreach (string folder in folders)
            {
                Directory.CreateDirectory(root + folder);
            }
            const string Link = "/spruit-a/spruit-b";
            File.CreateSymbolicLink(root + Link, "../spruit-b/spruit-c");
            Links.Add(root + Link);
            _folders.AddRange(folders);
            _paths.AddRange([.. folders, Link]);
            _toFolders.Add((Link, folders[^1]));
        }

        /// <summary>Makes what the entry says, unless there is something with that name. Some files are empty.</summary>
        public void Add(Entry entry)
        {
            string folder = _folders[entry.Folder % _folders.Count];
            string name = $"{folder}/{entry.Name}";
            string path = root + name;
            if (_paths.Contains(name))
            {
                return;
            }
            switch (entry.Kind)
            {
                case Kind.Folder:
                    Directory.CreateDirectory(path);
                    _folders.Add(name);
                    break;
                case Kind.File:
                    File.WriteAllText(path, entry.Aim.IsAbsolute ? "" : "no Capture file");
                    break;
                case Kind.Pipe:
                    MakePipe(path);
                    break;
                default:
                    // Out of the folder to the root, or from the root of the disk.
                    string start = entry.Aim.IsAbsolute
                        ? root
                        : $".{string.Concat(folder.Where(c => c == '/').Select(_ => "/.."))}";
                    File.CreateSymbolicLink(path, TextOf(entry.Aim, start, name));
                    Links.Add(path);
                    break;
            }
            _paths.Add(name);
        }

        private static string ParentOf(string name) => Path.GetDirectoryName(name)?.TrimEnd('/') ?? "";

        private string TextOf(Aim aim, string start, string name)
        {
            if (aim.Text is Text.ThroughALink && _toFolders.Count > 0)
            {
                (string link, string target) = _toFolders[aim.Path % _toFolders.Count];
                string parent = ParentOf(target);
                string[] beside =
                [
                    .. _paths.Where(path => string.Equals(ParentOf(path), parent, StringComparison.Ordinal)),
                ];
                return $"{start}{link}/..{beside[aim.Beside % beside.Length][parent.Length..]}";
            }
            if (aim.Text is Text.ToFolder or Text.ThroughALink && _folders.Count > 1)
            {
                string folder = _folders[1 + (aim.Path % (_folders.Count - 1))];
                // From side by side, the way in and out again ends at the same place by the text too.
                if (!string.Equals(ParentOf(name), ParentOf(folder), StringComparison.Ordinal))
                {
                    _toFolders.Add((name, folder));
                }
                return start + folder;
            }
            return aim.Text is Text.ToAnything && _paths.Count > 0
                ? start + _paths[aim.Path % _paths.Count]
                : (aim.IsAbsolute ? $"{start}/" : "") + string.Join('/', aim.Parts);
        }
    }

    /// <summary>What the cases have been so far. The trees are looked at side by side.</summary>
    private sealed class Counts
    {
        private readonly int[] _opened = new int[Enum.GetValues<Found>().Length];
        private int _telling;

        /// <summary>The telling cases are those in which a search by the text would refuse a file, or would not tell that there is a pipe.</summary>
        public int Telling => _telling;

        /// <summary>How often the system opened what it opened least.</summary>
        public int Fewest => _opened.Min();

        public void Add(Found opened, Found byText)
        {
            Interlocked.Increment(ref _opened[(int)opened]);
            if ((opened, byText) is (Found.File, Found.Pipe) or (Found.Pipe, not Found.Pipe))
            {
                Interlocked.Increment(ref _telling);
            }
        }

        public override string ToString() => $"{string.Join(", ", _opened)}, telling {_telling}";
    }

    /// <summary>Makes a tree of the entries, and looks at each of its links, and at each name behind it as if it led to a folder.</summary>
    private void Check(Entry[] entries, Counts counts)
    {
        string root = Path.Join(_folder.FullName, $"{Interlocked.Increment(ref _trees)}", "in", "it");
        Directory.CreateDirectory(root);
        Tree tree = new(root);
        tree.AddLinkedFolder();
        foreach (Entry entry in entries)
        {
            tree.Add(entry);
        }
        foreach (string link in tree.Links)
        {
            foreach (string path in s_names.Select(name => $"{link}/{name}").Prepend(link))
            {
                Found expected = OpenedBySystem(path);
                counts.Add(expected, FoundByText(path));

                Exception error = Loop.Run(CaptureFile.ReadEventsFromFile(path), Loop.AllOf).Error.ShouldNotBeNull();

                switch (expected)
                {
                    case Found.File:
                        error.ShouldBeOfType<CaptureFormatException>(path);
                        break;
                    case Found.Folder or Found.Pipe:
                        error.ShouldBeOfType<IOException>(path).Message.ShouldBe("The path leads to no regular file.");
                        break;
                    default:
                        (error is IOException or UnauthorizedAccessException).ShouldBeTrue($"{path}: {error}");
                        break;
                }
            }
        }
    }

    /// <summary>Another thread does it, and the test has a limit: a pipe that is not refused makes the call wait.</summary>
    private static Task InTimeAsync(Action check) =>
        Task.Run(check, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken);

    private static void SkipOnWindows()
    {
#pragma warning disable RS0030 // A precondition of the test: the kind of system.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows finds the end of a link by itself.");
#pragma warning restore RS0030
    }

    /// <summary>
    /// A small tree with one telling case. The link <c>spruit-a/spruit-c</c> leads through <c>spruit-a/spruit-b</c>, which is a link
    /// to the folder <c>spruit-b/spruit-c</c>, and out of that folder again. So the system opens <c>spruit-b/spruit-a</c>, and by the
    /// text alone it would be <c>spruit-a/spruit-a</c>. One of the two is a file and the other a pipe.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ReadEventsFromFile_ALinkThroughALinkedFolder_GoesByWhatTheSystemOpens(
        bool opensFile,
        bool isAbsolute
    )
    {
        SkipOnWindows();
        // The places in the lists of the tree: its folders are the root, "spruit-a", "spruit-b" and "spruit-b/spruit-c".
        const int A = 1;
        const int B = 2;
        // Beside the linked folder's target stand the target itself and then the first entry.
        Aim aim = new(Text.ThroughALink, Path: 0, Beside: 1, Parts: [], isAbsolute);
        Entry[] entries =
        [
            new(B, "spruit-a", opensFile ? Kind.File : Kind.Pipe, aim),
            new(A, "spruit-a", opensFile ? Kind.Pipe : Kind.File, aim),
            new(A, "spruit-c", Kind.Link, aim),
        ];
        Counts counts = new();

        await InTimeAsync(() => Check(entries, counts));

        counts.Telling.ShouldBe(1, $"{counts}");
    }

    /// <summary>A file that the system opens is never refused, and a pipe or a folder always is.</summary>
    /// <remarks>
    /// <para>
    /// <b>What this checks:</b> for each link of a tree, and for each name behind it, as if it led to a folder: if the system opens
    /// a file, <see cref="CaptureFile.ReadEventsFromFile(string)"/> reads its bytes, which are no Capture file. If it opens a
    /// pipe, the call says that this is no regular file, and does not wait. If it opens nothing, the call
    /// ends with an error of the system.
    /// </para>
    /// <para>
    /// <b>Why random inputs matter:</b> a link can lead through others, out of a folder that was itself reached by a link, or
    /// back to itself. An order of steps that is right for one of them can be wrong for another.
    /// </para>
    /// <para>
    /// <b>Parameters:</b> 6 to 20 folders, files, pipes and links with one of three names, in any folder of the tree. One whose name
    /// is taken there is left out. Most links
    /// lead to something that is there. Many of them go into a folder by another link, and out of it again to something beside
    /// it. Some have any text. The texts are relative or absolute. How many telling cases they have is up to chance, so there are
    /// further rounds until there are enough. By a count of 24,000 trees, five rounds have too few less than once in 10 to the power of
    /// 25 runs.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task ReadEventsFromFile_AnyTreeOfLinks_ReadsFilesAndRefusesPipes()
    {
        SkipOnWindows();
        // Otherwise the trees would say nothing.
        const int AtLeast = 20;
        const int FewestTelling = 10;
        const int MostRounds = 5;
        Counts counts = new();
        bool isEnough = false;

        await InTimeAsync(() =>
        {
            for (int round = 0; round < MostRounds && !isEnough; round++)
            {
                s_entry.Array[6, 20].Sample(entries => Check(entries, counts), iter: 400);
                isEnough = counts.Fewest > AtLeast && counts.Telling > FewestTelling;
            }
        });

        isEnough.ShouldBeTrue($"{counts}");
    }
}
