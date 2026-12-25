using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Shouldly;
using Spruit.Spikes.Amqp.Peer;
using Xunit;

namespace Spruit.Spikes.Amqp.Memory.Tests;

public sealed class HubsTests : IDisposable
{
    private readonly string _pem = Path.GetTempFileName();
    private readonly Dictionary<string, string?> _env;

    public HubsTests()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 made = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddHours(-1),
            DateTimeOffset.UtcNow.AddHours(1)
        );
        File.WriteAllText(_pem, made.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem());
        _env = new Dictionary<string, string?>
        {
            ["SPRUIT_FQNS"] = "some-name.servicebus.windows.net",
            ["SPRUIT_TENANT"] = "00000000-0000-0000-0000-000000000001",
            ["SPRUIT_CLIENT"] = "00000000-0000-0000-0000-000000000002",
            ["SPRUIT_CERT"] = _pem,
        };
    }

    public void Dispose() => File.Delete(_pem);

    private Target Of(params string[] options) =>
        Hubs.Of(new Arguments(["memory", .. options], n => _env.GetValueOrDefault(n)));

    [Fact]
    public void Of_ARealHub_IsReachedOverTlsWithTheServicePrincipal()
    {
        Target target = Of("--hub", "small", "--group", "memory");
        target.Endpoint.ShouldBe(
            new Endpoint("some-name.servicebus.windows.net", "some-name.servicebus.windows.net", 5671, true)
        );
        target.Tokens.Kind.ShouldBe("entra");
        target.Path("3").ShouldBe("small/ConsumerGroups/memory/Partitions/3");
    }

    // One variable missing or empty at a time. None may be filled in from elsewhere, such as the Azure CLI's account.
    [Theory]
    [InlineData("SPRUIT_FQNS", null)]
    [InlineData("SPRUIT_TENANT", null)]
    [InlineData("SPRUIT_CLIENT", null)]
    [InlineData("SPRUIT_CERT", null)]
    [InlineData("SPRUIT_CERT", "")]
    public void Of_AMissingVariable_IsNamed(string name, string? value)
    {
        _env[name] = value;
        Should.Throw<UsageException>(() => Of("--hub", "small", "--group", "memory")).Message.ShouldContain(name);
    }

    [Fact]
    public void Of_NoServicePrincipalAtAll_IsRefused()
    {
        _env["SPRUIT_TENANT"] = _env["SPRUIT_CLIENT"] = _env["SPRUIT_CERT"] = null;
        Should.Throw<UsageException>(() => Of("--hub", "small", "--group", "memory"));
    }

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000003")]
    [InlineData("system")]
    public void Of_AManagedIdentity_IsTaken(string identity)
    {
        _env["SPRUIT_TENANT"] = _env["SPRUIT_CLIENT"] = _env["SPRUIT_CERT"] = null;
        _env["SPRUIT_IDENTITY"] = identity;
        Of("--hub", "small", "--group", "memory").Tokens.Kind.ShouldBe("entra");
    }

    [Theory]
    [InlineData("SPRUIT_TENANT")]
    [InlineData("SPRUIT_CLIENT")]
    [InlineData("SPRUIT_CERT")]
    public void Of_BothWaysOfSigningIn_IsRefused(string kept)
    {
        string? value = _env[kept];
        _env["SPRUIT_TENANT"] = _env["SPRUIT_CLIENT"] = _env["SPRUIT_CERT"] = null;
        _env[kept] = value;
        _env["SPRUIT_IDENTITY"] = "00000000-0000-0000-0000-000000000003";
        Should.Throw<UsageException>(() => Of("--hub", "small", "--group", "memory")).Message.ShouldContain("both");
    }

    [Fact]
    public void Of_AnIdentityThatIsNoClientId_IsRefusedUnrepeated()
    {
        _env["SPRUIT_TENANT"] = _env["SPRUIT_CLIENT"] = _env["SPRUIT_CERT"] = null;
        _env["SPRUIT_IDENTITY"] = "some-name";
        string message = Should.Throw<UsageException>(() => Of("--hub", "small", "--group", "memory")).Message;
        message.ShouldContain("SPRUIT_IDENTITY");
        message.ShouldNotContain("some-name");
    }

    // Refused by the hub, opened, or ended for another reason, which must not pass for a refusal.
    [Theory]
    [InlineData("refuse", 0, "refused")]
    [InlineData("open", 1, "opened")]
    [InlineData("close", 3, "unknown")]
    [InlineData("no token", 3, "unknown")]
    public async Task MaySend_SaysRefusedOnlyForTheHubsOwnRefusal(string peerDoes, int exit, string result)
    {
        var options = new FakePeerOptions
        {
            RefuseSenders = peerDoes == "refuse",
            RefuseTokensAfter = peerDoes == "no token" ? 0 : null,
            ValidityCap = peerDoes == "close" ? TimeSpan.FromSeconds(1) : null,
            CloseOnExpiry = true,
        };
        await using var peer = new FakePeer(options);
        string port = peer.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var output = new StringWriter();
        (await SendProbe.RunAsync(Of("--port", port), TimeSpan.FromSeconds(3), output)).ShouldBe(exit);
        string line = output.ToString();
        JsonDocument
            .Parse(line)
            .RootElement.GetProperty("result")
            .GetString()
            .ShouldNotBeNull()
            .ShouldStartWith(result);
        peer.Sent.ShouldBeEmpty();
    }

    // A token must not go to any other host, and the value isn't repeated.
    [Theory]
    [InlineData("some-name.example")]
    [InlineData("some-name.servicebus.windows.net.example")]
    [InlineData("example/some-name.servicebus.windows.net")]
    [InlineData("some-name.servicebus.windows.net\n")]
    public void Of_AnotherHost_IsRefusedUnrepeated(string fqns)
    {
        _env["SPRUIT_FQNS"] = fqns;
        string message = Should.Throw<UsageException>(() => Of("--hub", "small", "--group", "memory")).Message;
        message.ShouldContain("SPRUIT_FQNS");
        message.ShouldNotContain("some-name");
    }

    [Theory]
    [InlineData("--group", "$Default")]
    [InlineData("--group", "a/b")]
    [InlineData("--group", "a\n")]
    [InlineData("--hub", "$management")]
    public void Of_ANameThatIsNone_IsRefused(string option, string value)
    {
        string[] options = option == "--hub" ? ["--hub", value, "--group", "g"] : ["--hub", "h", "--group", value];
        Should.Throw<UsageException>(() => Of(options)).Message.ShouldContain(option);
    }

    // Azure's own limits.
    [Theory]
    [InlineData("--hub", 256)]
    [InlineData("--group", 50)]
    public void Of_ANameOneCharacterTooLong_IsRefused(string option, int longest)
    {
        string[] With(int length) =>
            option == "--hub"
                ? ["--hub", new string('a', length), "--group", "g"]
                : ["--hub", "h", "--group", new string('a', length)];

        Should.NotThrow(() => Of(With(longest)));
        Should.Throw<UsageException>(() => Of(With(longest + 1))).Message.ShouldContain(option);
    }

    [Fact]
    public void Of_APort_IsTheFakePeerOnLoopback()
    {
        Target target = Of("--port", "5");
        target.Endpoint.ShouldBe(new Endpoint("fake.example", "127.0.0.1", 5, false));
        target.Tokens.Kind.ShouldBe("sas");
    }

    // Whatever fails, no name, path or id leaves the program: here a certificate's file that isn't there.
    [Theory]
    [InlineData("memory")]
    [InlineData("list")]
    [InlineData("window")]
    [InlineData("may-send")]
    public async Task Run_AFailureOutsideTheLog_LeavesOnlyItsType(string command)
    {
        _env["SPRUIT_CERT"] = "/nowhere/a-telling-name.pem";
        var error = new StringWriter();
        string[] args =
        [
            command,
            "--hub",
            "small",
            "--group",
            "memory",
            "--library",
            "azure",
            "--dispose-delivery",
            "yes",
        ];
        (await MemoryProgram.RunAsync(args, n => _env.GetValueOrDefault(n), error)).ShouldBe(3);
        error.ToString().ShouldStartWith("the command failed: ");
        error.ToString().ShouldNotContain("telling");
        error.ToString().ShouldNotContain("some-name");
    }

    // The fake peer keeps to the client's window, as AMQP asks of a hub.
    [Theory]
    [InlineData(true, 6000, "all")]
    [InlineData(false, 5000, "quiet")]
    public async Task Window_PastFiveThousandTransfers_GoesOnOnlyWithDisposeDelivery(
        bool dispose,
        long received,
        string stopped
    )
    {
        await using var peer = new FakePeer(new FakePeerOptions { Repeat = Messages.Event(0) });
        var output = new StringWriter();
        await WindowRun.RunAsync(
            Of("--port", peer.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            "0",
            dispose,
            6000,
            TimeSpan.FromSeconds(3),
            output
        );
        JsonElement line = JsonDocument.Parse(output.ToString()).RootElement;
        line.GetProperty("disposeDelivery").GetBoolean().ShouldBe(dispose);
        line.GetProperty("stopped").GetString().ShouldBe(stopped);
        line.GetProperty("received").GetInt64().ShouldBe(received);
    }
}
