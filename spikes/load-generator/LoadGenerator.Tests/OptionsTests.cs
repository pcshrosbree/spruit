using Shouldly;
using Xunit;

namespace Spruit.Spikes.LoadGenerator.Tests;

public sealed class OptionsTests : IDisposable
{
    private readonly List<string> _folders = [];

    private static readonly Dictionary<string, string> s_none = new(StringComparer.Ordinal);

    private static readonly Dictionary<string, string> s_servicePrincipal = new(StringComparer.Ordinal)
    {
        ["SPRUIT_TENANT"] = "tenant",
        ["SPRUIT_CLIENT"] = "client",
        ["SPRUIT_CERT"] = "/path/cert.pem",
    };

    public void Dispose()
    {
        foreach (string folder in _folders)
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("managed", "ManagedIdentity")]
    [InlineData("cli", "AzureCli")]
    public void Identity_NoVariables_Chosen(string flag, string kind) =>
        IdentityChoice.Parse(flag, Env(s_none)).Kind.ShouldBe(Enum.Parse<IdentityKind>(kind));

    [Fact]
    public void Identity_ServicePrincipalWithAllThree_Chosen()
    {
        IdentityChoice choice = IdentityChoice.Parse("service-principal", Env(s_servicePrincipal));

        choice.Kind.ShouldBe(IdentityKind.ServicePrincipal);
        choice.CertificatePath.ShouldBe("/path/cert.pem");
    }

    [Fact]
    public void Identity_NoFlag_Refused()
    {
        // No flag with no variables, so the only reason to refuse is the missing flag.
        Should.Throw<UsageException>(() => IdentityChoice.Parse(null, Env(s_none)));
    }

    [Fact]
    public void Identity_UnknownFlag_Refused() =>
        Should.Throw<UsageException>(() => IdentityChoice.Parse("default", Env(s_none)));

    [Theory]
    [InlineData("managed", "SPRUIT_TENANT")]
    [InlineData("managed", "SPRUIT_CLIENT")]
    [InlineData("managed", "SPRUIT_CERT")]
    [InlineData("cli", "SPRUIT_CERT")]
    public void Identity_StrayServicePrincipalVariable_Refused(string flag, string variable) =>
        Should.Throw<UsageException>(() =>
            IdentityChoice.Parse(flag, Env(new Dictionary<string, string>(StringComparer.Ordinal) { [variable] = "x" }))
        );

    [Theory]
    [InlineData("SPRUIT_TENANT")]
    [InlineData("SPRUIT_CLIENT")]
    [InlineData("SPRUIT_CERT")]
    public void Identity_ServicePrincipalMissingOne_Refused(string missing)
    {
        var partial = new Dictionary<string, string>(s_servicePrincipal, StringComparer.Ordinal) { [missing] = "" };

        Should.Throw<UsageException>(() => IdentityChoice.Parse("service-principal", Env(partial)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Expiry_Unset_IsNone(string? text) => Expiry.Parse(text).ShouldBeNull();

    [Theory]
    [InlineData("2027-01-05T00:00:00Z", 0)]
    [InlineData("2027-01-05T08:00:00+08:00", 0)]
    [InlineData("2027-01-05 00:00:00+00:00", 0)]
    public void Expiry_WithOffset_Parsed(string text, int hoursAfterMidnightUtc) =>
        Expiry.Parse(text).ShouldBe(new DateTimeOffset(2027, 1, 5, hoursAfterMidnightUtc, 0, 0, TimeSpan.Zero));

    [Theory]
    [InlineData("2027-01-05")]
    [InlineData("2027-01-05T00:00:00")]
    public void Expiry_NoOffset_Refused(string text) => Should.Throw<UsageException>(() => Expiry.Parse(text));

    [Theory]
    [InlineData("next tuesday Z")]
    [InlineData("01/05/2027 00:00 +00:00")]
    public void Expiry_NotIso_Refused(string text) => Should.Throw<UsageException>(() => Expiry.Parse(text));

    [Fact]
    public void HasPassed_AtTheTime_True()
    {
        var at = new DateTimeOffset(2027, 1, 5, 0, 0, 0, TimeSpan.Zero);

        Expiry.HasPassed(at, at).ShouldBeTrue();
        Expiry.HasPassed(at, at.AddTicks(-1)).ShouldBeFalse();
        Expiry.HasPassed(null, at).ShouldBeFalse();
    }

    [Fact]
    public void OutputGuard_InsideACheckout_Refused()
    {
        string root = NewFolder();
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        Directory.CreateDirectory(Path.Combine(root, "sub"));

        Should.Throw<UsageException>(() => OutputGuard.Check(Path.Combine(root, "sub", "manifest.json")));
    }

    [Fact]
    public void OutputGuard_InsideAWorktree_Refused()
    {
        // A linked worktree has a .git file, not a folder.
        string root = NewFolder();
        File.WriteAllText(Path.Combine(root, ".git"), "gitdir: elsewhere");

        Should.Throw<UsageException>(() => OutputGuard.Check(Path.Combine(root, "manifest.json")));
    }

    [Fact]
    public void OutputGuard_ExistingFile_Refused()
    {
        string path = Path.Combine(NewFolder(), "manifest.json");
        File.WriteAllText(path, "{}");

        Should.Throw<UsageException>(() => OutputGuard.Check(path));
    }

    [Fact]
    public void OutputGuard_NewFileOutsideACheckout_Accepted()
    {
        string path = Path.Combine(NewFolder(), "manifest.json");

        OutputGuard.Check(path).ShouldBe(Path.GetFullPath(path));
    }

    [Fact]
    public void Flags_UnknownFlag_Refused() =>
        Should.Throw<UsageException>(() => Flags.Parse(["--hubb", "x"], ["hub"]));

    [Fact]
    public void Flags_GivenTwice_Refused() =>
        Should.Throw<UsageException>(() => Flags.Parse(["--hub", "x", "--hub", "y"], ["hub"]));

    [Fact]
    public void Flags_NoValue_Refused() => Should.Throw<UsageException>(() => Flags.Parse(["--hub"], ["hub"]));

    [Fact]
    public void Flags_AFlagInPlaceOfAValue_Refused() =>
        Should
            .Throw<UsageException>(() => Flags.Parse(["--manifest", "--dry-run"], ["manifest"]))
            .Message.ShouldContain("--manifest needs a value");

    [Fact]
    public void Flags_NegativeNumber_Taken() =>
        Flags.Parse(["--seed", "-5"], ["seed"]).RequiredLong("seed").ShouldBe(-5);

    [Fact]
    public void Flags_NotAFlag_Refused() => Should.Throw<UsageException>(() => Flags.Parse(["xxhub", "x"], ["hub"]));

    [Theory]
    [InlineData("many")]
    [InlineData("4294967297")] // 1 once cut to 32 bits
    [InlineData("-4294967295")] // the same
    public void Flags_IntNotA32BitNumber_Refused(string value) =>
        Should.Throw<UsageException>(() => Flags.Parse(["--n", value], ["n"]).Int("n", 1));

    [Theory]
    [InlineData("a/b")]
    [InlineData("-a")]
    public void Flags_NotAHubName_Refused(string hub) =>
        Should.Throw<UsageException>(() => Flags.Parse(["--hub", hub], ["hub"]).Hub());

    [Fact]
    public void Flags_NoNamespace_Refused() =>
        Should.Throw<UsageException>(() => Flags.Parse([], ["namespace"]).Namespace());

    [Fact]
    public void Flags_NamespaceNotAHostName_Refused() =>
        Should.Throw<UsageException>(() => Flags.Parse(["--namespace", "myspace"], ["namespace"]).Namespace());

    [Fact]
    public void Flags_Namespace_GivesHostAndName() =>
        Flags
            .Parse(["--namespace", "Example-1.servicebus.windows.net"], ["namespace"])
            .Namespace()
            .ShouldBe(("example-1.servicebus.windows.net", "example-1"));

    [Fact]
    public void Flags_NoHub_Refused() => Should.Throw<UsageException>(() => Flags.Parse([], ["hub"]).Hub());

    [Fact]
    public void OutputGuard_ThroughALinkIntoACheckout_Refused()
    {
        // The path as written has no .git above it; its physical path does.
        string checkout = NewFolder();
        Directory.CreateDirectory(Path.Combine(checkout, ".git"));
        Directory.CreateDirectory(Path.Combine(checkout, "sub"));
        string outside = NewFolder();
        string link = Path.Combine(outside, "link");
        Directory.CreateSymbolicLink(link, Path.Combine(checkout, "sub"));

        Should.Throw<UsageException>(() => OutputGuard.Check(Path.Combine(link, "manifest.json")));
    }

    [Fact]
    public void OutputGuard_ThroughALinkInACheckout_Refused()
    {
        // The physical path has no .git above it; the path as written does.
        string checkout = NewFolder();
        Directory.CreateDirectory(Path.Combine(checkout, ".git"));
        string link = Path.Combine(checkout, "link");
        Directory.CreateSymbolicLink(link, NewFolder());

        Should.Throw<UsageException>(() => OutputGuard.Check(Path.Combine(link, "manifest.json")));
    }

    [Fact]
    public void OutputGuard_ExistingFolder_Refused() =>
        Should.Throw<UsageException>(() => OutputGuard.Check(NewFolder()));

    [Fact]
    public void OutputGuard_FolderDoesNotExist_Refused() =>
        Should
            .Throw<UsageException>(() => OutputGuard.Check(Path.Combine(NewFolder(), "missing", "manifest.json")))
            .Message.ShouldContain("does not exist");

    [Fact]
    public void OutputGuard_EmptyName_Refused() => Should.Throw<UsageException>(() => OutputGuard.Check(""));

    [Fact]
    public void OutputGuard_LinksInACircle_Refused()
    {
        string folder = NewFolder();
        string one = Path.Combine(folder, "one");
        string two = Path.Combine(folder, "two");
        Directory.CreateSymbolicLink(one, Path.Combine(two, "x"));
        Directory.CreateSymbolicLink(two, Path.Combine(one, "x"));

        Should
            .Throw<UsageException>(() => OutputGuard.Check(Path.Combine(one, "manifest.json")))
            .Message.ShouldContain("too many symbolic links");
    }

    [Fact]
    public void Reserve_OnUnix_OnlyTheOwnerCanReadOrWrite()
    {
        string path = Path.Combine(NewFolder(), "manifest.json");

        OutputGuard.Reserve(path).Dispose();

        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(path).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void Reserve_CreatesTheFileAtOnce()
    {
        string path = Path.Combine(NewFolder(), "manifest.json");

        using (ReservedFile file = OutputGuard.Reserve(path))
        {
            File.Exists(path).ShouldBeTrue();
            file.Write("{}");
            // Before it is closed: a full disk has to fail the write.
            new FileInfo(path).Length.ShouldBe(2);
        }

        File.ReadAllText(path).ShouldBe("{}");
    }

    [Fact]
    public void Write_FolderRemovedMeanwhile_Throws()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows doesn't remove a file that is open.");
        string folder = NewFolder();
        using ReservedFile file = OutputGuard.Reserve(Path.Combine(folder, "manifest.json"));
        Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(folder);

        Should.Throw<IOException>(() => file.Write("{}"));
    }

    [Fact]
    public void Reserve_ExistingFile_Refused()
    {
        string path = Path.Combine(NewFolder(), "manifest.json");
        File.WriteAllText(path, "keep");

        Should.Throw<UsageException>(() => OutputGuard.Reserve(path).Dispose());
        File.ReadAllText(path).ShouldBe("keep");
    }

    private static Func<string, string?> Env(Dictionary<string, string> values) =>
        name => values.GetValueOrDefault(name);

    private string NewFolder()
    {
        string path = Directory.CreateTempSubdirectory("spruit-load-generator-").FullName;
        _folders.Add(path);
        return path;
    }
}
