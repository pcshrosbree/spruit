using System.Security.Cryptography.X509Certificates;
using Shouldly;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>
/// Spruit's settings tell .NET to ask no other host while it checks a chain (decision 0106). There is no connection here. So a request can
/// only come from the check, and never from the server whose certificate it is.
/// </summary>
public sealed class CertificateChainTests
{
    /// <summary>Checks a sound chain with the policy of Spruit's own handler, and the root as one that the machine trusts.</summary>
    /// <param name="isBetweenThere">Whether the one in between is there. If not, the server that the certificates name has it.</param>
    /// <param name="change">What this test changes in the policy.</param>
    private static async Task<Checked> CheckAsync(bool isBetweenThere, Action<X509ChainPolicy> change)
    {
        byte[] between = [];
        await using StorageServer named = MadeUpChain.Named(() => between);
        using MadeUpChain made = new(named.Port, namesService: true);
        between = made.Between.RawData;
        using SocketsHttpHandler handler = StorageConnection.CreateHandler(new StorageMemory());
        X509ChainPolicy policy = handler.SslOptions.CertificateChainPolicy.ShouldNotBeNull();
        policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        policy.CustomTrustStore.Add(made.Root);
        if (isBetweenThere)
        {
            policy.ExtraStore.Add(made.Between);
        }
        change(policy);
        using X509Certificate2 server = X509CertificateLoader.LoadCertificate(made.Server.RawData);
        using X509Chain chain = new() { ChainPolicy = policy };

        bool isSound = chain.Build(server);

        string thumbprint = made.Between.Thumbprint;
        return new Checked(
            isSound,
            await MadeUpChain.AskedAsync(named),
            MadeUpChain.Found(chain),
            thumbprint,
            OperatingSystem.IsLinux() ? MadeUpChain.CountInStores(thumbprint) : 0
        );
    }

    /// <summary>What came of a check.</summary>
    /// <param name="IsSound">What the system says of the chain.</param>
    /// <param name="Asked">What the server that the certificates name was asked for.</param>
    /// <param name="Found">What the system has found, for the message of a test that fails.</param>
    /// <param name="Thumbprint">Of the certificate in between.</param>
    /// <param name="InStores">How often that one was in the stores just after the check. Counted on Linux alone.</param>
    private sealed record Checked(
        bool IsSound,
        IReadOnlyList<string> Asked,
        string Found,
        string Thumbprint,
        int InStores
    );

    /// <summary>The other tests see also a request that has only begun, and a connection that the server has not taken yet.</summary>
    [Fact]
    public async Task SeenAsync_ConnectionWithoutARequest_IsSeen()
    {
        TaskCompletionSource begins = new();
        await using StorageServer named = MadeUpChain.Named(() => [], begins.Task);
        using System.Net.Sockets.TcpClient client = new();
        await client.ConnectAsync("127.0.0.1", named.Port, TestContext.Current.CancellationToken);

        Task<IReadOnlyList<string>> seen = MadeUpChain.SeenAsync(named);
        begins.SetResult();

        (await seen).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Policy_CertificateThatIsMissing_AsksNobody()
    {
        Checked result = await CheckAsync(isBetweenThere: false, _ => { });

        result.Asked.ShouldBeEmpty(result.Found);
        result.IsSound.ShouldBeFalse();
    }

    [Fact]
    public async Task Policy_NothingMissing_AsksNobody()
    {
        Checked result = await CheckAsync(isBetweenThere: true, _ => { });

        result.Asked.ShouldBeEmpty(result.Found);
        result.IsSound.ShouldBeTrue(result.Found);
    }

    /// <summary>The control: with this one thing allowed, the test sees the request.</summary>
    [Fact]
    public async Task Policy_CertificateThatIsMissing_WouldBeFetchedIfThatWereAllowed()
    {
        MadeUpChain.LeaveOutOnMacOS();

        Checked result = await CheckAsync(isBetweenThere: false, MadeUpChain.AllowFetching);

        result.Asked.ShouldContain(target => target.EndsWith("/between.cer", StringComparison.Ordinal), result.Found);
    }

    /// <summary>On Linux, .NET keeps a certificate that it has fetched. A test must leave nothing behind on the machine that runs it.</summary>
    [Fact]
    public async Task Dispose_CertificateWasFetched_LeavesNothingInTheStores()
    {
#pragma warning disable RS0030 // The other test of the stores is for Windows.
        Assert.SkipUnless(OperatingSystem.IsLinux(), "This is about how .NET keeps a certificate on Linux.");
#pragma warning restore RS0030
        Checked result = await CheckAsync(isBetweenThere: false, MadeUpChain.AllowFetching);

        result.InStores.ShouldBePositive("the test would show nothing");
        MadeUpChain.CountInStores(result.Thumbprint).ShouldBe(0);
    }

    /// <summary>The control: with this one thing allowed, the test sees the request. Which of the two is asked is up to the system.</summary>
    [Fact]
    public async Task Policy_NothingMissing_WouldAskAboutWithdrawnCertificatesIfThatWereAllowed()
    {
        MadeUpChain.LeaveOutOnMacOS();

        Checked result = await CheckAsync(isBetweenThere: true, MadeUpChain.AllowQuestions);

        result.Asked.ShouldContain(
            target =>
                target.EndsWith(".crl", StringComparison.Ordinal) || target.Contains(".ocsp", StringComparison.Ordinal),
            result.Found
        );
    }
}
