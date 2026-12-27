using System.Globalization;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Azure;
using Shouldly;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>The one thing that is wrong with a server's certificate.</summary>
public enum CertificateFlaw
{
    None,
    IsForAnotherName,
    HasRunOut,
    IsNotValidYet,
    IsForClients,
}

/// <summary>
/// A root, a certificate between, and one for a server. The last two name addresses: where the certificate above them can be fetched, and
/// where somebody can ask whether they were withdrawn.
/// </summary>
internal sealed class MadeUpChain : IDisposable
{
    private static readonly DateTimeOffset s_from = DateTimeOffset.UtcNow.AddDays(-1);
    private static readonly DateTimeOffset s_until = DateTimeOffset.UtcNow.AddDays(1);

    private readonly RSA _rootKey = RSA.Create(2048);
    private readonly RSA _betweenKey = RSA.Create(2048);
    private readonly RSA _serverKey = RSA.Create(2048);

    /// <param name="port">Of the server on this machine that the certificates name.</param>
    /// <param name="flaw">What is wrong with it.</param>
    public MadeUpChain(int port, CertificateFlaw flaw = CertificateFlaw.None)
    {
        Root = Request("CN=Root", _rootKey, isAuthority: true).CreateSelfSigned(s_from, s_until);
        using X509Certificate2 between = Named(Request("CN=Between", _betweenKey, isAuthority: true), port, "root")
            .Create(Root, s_from, s_until, [1]);
        Between = between.CopyWithPrivateKey(_betweenKey);
        CertificateRequest request = Named(Request("CN=localhost", _serverKey, isAuthority: false), port, "between");
        SubjectAlternativeNameBuilder names = new();
        names.AddDnsName(flaw is CertificateFlaw.IsForAnotherName ? "other.example" : "localhost");
        request.CertificateExtensions.Add(names.Build());
        // The purposes "client" and "server".
        Oid purpose = new(flaw is CertificateFlaw.IsForClients ? "1.3.6.1.5.5.7.3.2" : "1.3.6.1.5.5.7.3.1");
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([purpose], critical: false));
        using X509Certificate2 bare = request.Create(
            Between,
            flaw is CertificateFlaw.IsNotValidYet ? DateTimeOffset.UtcNow.AddHours(12) : s_from,
            flaw is CertificateFlaw.HasRunOut ? DateTimeOffset.UtcNow.AddHours(-12) : s_until,
            [2]
        );
        using X509Certificate2 server = bare.CopyWithPrivateKey(_serverKey);
        // Windows takes no key that lives in memory alone.
        Server = X509CertificateLoader.LoadPkcs12(server.Export(X509ContentType.Pfx), password: null);
    }

    public X509Certificate2 Root { get; }

    public X509Certificate2 Between { get; }

    public X509Certificate2 Server { get; }

    private static CertificateRequest Request(string name, RSA key, bool isAuthority)
    {
        CertificateRequest request = new(name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(isAuthority, hasPathLengthConstraint: false, 0, critical: true)
        );
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));
        return request;
    }

    private static CertificateRequest Named(CertificateRequest request, int port, string issuer)
    {
        string address = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}");
        request.CertificateExtensions.Add(
            new X509AuthorityInformationAccessExtension(null, [$"{address}/{issuer}.cer"])
        );
        request.CertificateExtensions.Add(
            CertificateRevocationListBuilder.BuildCrlDistributionPointExtension([$"{address}/{issuer}.crl"])
        );
        return request;
    }

    public void Dispose()
    {
        Server.Dispose();
        Between.Dispose();
        Root.Dispose();
        _serverKey.Dispose();
        _betweenKey.Dispose();
        _rootKey.Dispose();
    }
}

/// <summary>While the certificate of a server is checked, no other host is asked for anything (decision 0106).</summary>
public sealed class CertificateCheckTests
{
    /// <summary>Of real time. What does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromSeconds(60);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>One page over a connection whose policy this test has changed. The root counts as one that the machine trusts.</summary>
    private static async Task<(TryAnswer<StorageAnswer<ListingPage>> Answer, IReadOnlyList<string> Asked)> ListAsync(
        bool isBetweenSent,
        Action<X509ChainPolicy> change,
        CertificateFlaw flaw = CertificateFlaw.None
    )
    {
        await using StorageServer named = new(_ => ServerAnswer.Of(404));
        using MadeUpChain chain = new(named.Port, flaw);
        await using StorageServer server = new(
            _ => ServerAnswer.Of(200, ListingText.Page("")),
            chain.Server,
            isBetweenSent ? [chain.Between] : []
        );
#pragma warning disable CA2000, IDISP001 // The client disposes of it.
        SocketsHttpHandler handler = StorageConnection.CreateHandler(new StorageMemory());
#pragma warning restore CA2000, IDISP001
        X509ChainPolicy policy = handler.SslOptions.CertificateChainPolicy.ShouldNotBeNull();
        policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        policy.CustomTrustStore.Add(chain.Root);
        change(policy);
        using HttpClient connection = StorageConnection.CreateClient(handler);
        Uri address = new(string.Create(CultureInfo.InvariantCulture, $"https://localhost:{server.Port}/files"));
        StorageContainer container = new(address, new ReadyCredential(), connection, TimeProvider.System);

        TryAnswer<StorageAnswer<ListingPage>> answer = await container
            .ListAsync("", null, null, new SilenceCount(), Cancel)
            .WaitAsync(s_longEnough, Cancel);

        return (answer, [.. named.Requests.Select(request => request.Target)]);
    }

    [Fact]
    public async Task Handler_CertificateThatIsMissing_IsNotFetchedAndTheConnectionIsRefused()
    {
        (TryAnswer<StorageAnswer<ListingPage>> answer, IReadOnlyList<string> asked) = await ListAsync(
            isBetweenSent: false,
            _ => { }
        );

        answer.Outcome.ShouldBe(new TryOutcome(RetryFailure.NoConnection));
        ShouldSayThatAPartMayBeMissing(answer.Answer.Certificate);
        asked.ShouldBeEmpty();
    }

    /// <summary>The refusal holds on every system. macOS may name the reason in another way, and then it is only refused.</summary>
    private static void ShouldSayThatAPartMayBeMissing(CertificateRefusal? refusal)
    {
        if (OperatingSystem.IsMacOS())
        {
            refusal.ShouldNotBeNull();
        }
        else
        {
            refusal.ShouldBe(CertificateRefusal.PartMayBeMissing);
        }
    }

    /// <summary>The first is the sound one. Each of the others differs from it in one thing alone.</summary>
    [Theory]
    [InlineData(CertificateFlaw.None, true)]
    [InlineData(CertificateFlaw.IsForAnotherName, false)]
    [InlineData(CertificateFlaw.HasRunOut, false)]
    [InlineData(CertificateFlaw.IsNotValidYet, false)]
    [InlineData(CertificateFlaw.IsForClients, false)]
    public async Task Handler_CertificateWithAFlaw_IsRefused(CertificateFlaw flaw, bool isAccepted)
    {
        (TryAnswer<StorageAnswer<ListingPage>> answer, _) = await ListAsync(isBetweenSent: true, _ => { }, flaw);

        (answer.Answer.Value is not null).ShouldBe(isAccepted);
        answer.Outcome.Failure.ShouldBe(isAccepted ? null : RetryFailure.NoConnection);
        answer.Answer.Certificate.ShouldBe(isAccepted ? null : CertificateRefusal.Refused);
    }

    /// <summary>Two things are wrong. To install the missing one would not help.</summary>
    [Theory]
    [InlineData(CertificateFlaw.IsForAnotherName)]
    [InlineData(CertificateFlaw.HasRunOut)]
    public async Task Handler_PartMissingAndAFlaw_IsOnlyRefused(CertificateFlaw flaw)
    {
        (TryAnswer<StorageAnswer<ListingPage>> answer, _) = await ListAsync(isBetweenSent: false, _ => { }, flaw);

        answer.Outcome.Failure.ShouldBe(RetryFailure.NoConnection);
        if (OperatingSystem.IsMacOS())
        {
            answer.Answer.Certificate.ShouldNotBeNull();
        }
        else
        {
            answer.Answer.Certificate.ShouldBe(CertificateRefusal.Refused);
        }
    }

    /// <summary>A server does not send its root. So one that nobody trusts can look like a chain with a part missing.</summary>
    [Fact]
    public async Task Handler_RootThatTheMachineDoesNotTrust_IsRefused()
    {
        (TryAnswer<StorageAnswer<ListingPage>> answer, IReadOnlyList<string> asked) = await ListAsync(
            isBetweenSent: true,
            policy => policy.CustomTrustStore.Clear()
        );

        answer.Outcome.Failure.ShouldBe(RetryFailure.NoConnection);
        answer.Answer.Certificate.ShouldNotBeNull();
        asked.ShouldBeEmpty();
    }

    public static TheoryData<SslPolicyErrors> AllErrors =>
        [.. Enumerable.Range(0, 8).Select(all => (SslPolicyErrors)all)];

    [Theory]
    [MemberData(nameof(AllErrors))]
    public void IsSound_AnyErrorAtAll_IsNotSound(SslPolicyErrors errors) =>
        CertificateCheck.IsSound(this, null, null, errors).ShouldBe(errors.ToString() is "None");

    /// <summary>Which of these a system finds for one certificate differs. So the rule is tried without one.</summary>
    [Theory]
    [InlineData(true, X509ChainStatusFlags.PartialChain)]
    [InlineData(true, X509ChainStatusFlags.PartialChain, X509ChainStatusFlags.PartialChain)]
    [InlineData(false)]
    [InlineData(false, X509ChainStatusFlags.UntrustedRoot)]
    [InlineData(false, X509ChainStatusFlags.PartialChain, X509ChainStatusFlags.NotTimeValid)]
    [InlineData(false, X509ChainStatusFlags.NotTimeValid, X509ChainStatusFlags.PartialChain)]
    [InlineData(false, X509ChainStatusFlags.PartialChain | X509ChainStatusFlags.NotTimeValid)]
    public void IsOnlyIncomplete_AnyOtherFault_SaysNo(bool isOnlyIncomplete, params X509ChainStatusFlags[] found) =>
        CertificateCheck
            .IsOnlyIncomplete([.. found.Select(status => new X509ChainStatus { Status = status })])
            .ShouldBe(isOnlyIncomplete);

    /// <summary>The client can open a further connection for a try while a kept one brings the answer. Its refusal is then not the reason.</summary>
    [Theory]
    [InlineData(HttpRequestError.SecureConnectionError, true)]
    [InlineData(HttpRequestError.ConnectionError, false)]
    [InlineData(HttpRequestError.ResponseEnded, false)]
    public void Of_FailureAndARefusal_NamesItOnlyIfItIsTheReason(HttpRequestError error, bool isNamed)
    {
        StorageTry current = new(RequestKind.ListFiles, new SilenceCount())
        {
            Certificate = CertificateRefusal.Refused,
        };
        current.Fails(new RequestFailedException("", new HttpRequestException(error)));

        StorageFailure
            .Of<ListingPage>(current)
            .Answer.Certificate.ShouldBe(isNamed ? CertificateRefusal.Refused : null);
    }

    [Fact]
    public void Of_BusyStorageAndARefusal_IsBusyAlone()
    {
        StorageTry current = new(RequestKind.ListFiles, new SilenceCount())
        {
            Certificate = CertificateRefusal.Refused,
        };
        current.Begins(new AnswerHead(503, null, null), null);

        TryAnswer<StorageAnswer<ListingPage>> answer = StorageFailure.Of<ListingPage>(current);

        (answer.Outcome.Failure, answer.Answer.Certificate).ShouldBe((RetryFailure.Busy, null));
    }

    /// <summary>What an earlier check has found must not stand beside a later one.</summary>
    [Fact]
    public async Task IsSound_EachCheck_WritesTheNoteAnew()
    {
        CertificateRefusal? first = CertificateRefusal.PartMayBeMissing;
        CertificateRefusal? second = CertificateRefusal.PartMayBeMissing;
#pragma warning disable CA2000, IDISP004 // The client disposes of its handler.
        using HttpClient connection = new(
            new Checks(() =>
            {
                CertificateCheck.IsSound(this, null, null, SslPolicyErrors.RemoteCertificateNameMismatch);
                first = StorageTry.OnItsWay?.Certificate;
                CertificateCheck.IsSound(this, null, null, SslPolicyErrors.None);
                second = StorageTry.OnItsWay?.Certificate;
            })
        );
#pragma warning restore CA2000, IDISP004
        StorageContainer container = new(
            new Uri("https://account.example/files"),
            new ReadyCredential(),
            connection,
            TimeProvider.System
        );

        await container.ListAsync("", null, null, new SilenceCount(), Cancel);

        first.ShouldBe(CertificateRefusal.Refused);
        second.ShouldBeNull();
    }

    /// <summary>A transport that checks a certificate in the middle of a request, and answers nothing.</summary>
    private sealed class Checks(Action check) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            check();
            return Task.FromException<HttpResponseMessage>(new HttpRequestException());
        }
    }

    /// <summary>The control: with this one setting changed, the test sees the request.</summary>
    [Fact]
    public async Task Handler_CertificateThatIsMissing_WouldBeFetchedIfThatWereAllowed()
    {
        (_, IReadOnlyList<string> asked) = await ListAsync(isBetweenSent: false, policy =>
            policy.DisableCertificateDownloads = false
        );

        asked.ShouldContain("/between.cer", StringComparer.Ordinal);
    }

    [Fact]
    public async Task Handler_NothingMissing_AsksNobodyAboutWithdrawnCertificates()
    {
        (TryAnswer<StorageAnswer<ListingPage>> answer, IReadOnlyList<string> asked) = await ListAsync(
            isBetweenSent: true,
            _ => { }
        );

        answer.Answer.Value.ShouldNotBeNull();
        asked.ShouldBeEmpty();
    }

    /// <summary>The control: with this one setting changed, the test sees the request.</summary>
    [Fact]
    public async Task Handler_NothingMissing_WouldAskAboutWithdrawnCertificatesIfThatWereAllowed()
    {
        (_, IReadOnlyList<string> asked) = await ListAsync(isBetweenSent: true, policy =>
            policy.RevocationMode = X509RevocationMode.Online
        );

        asked.ShouldContain(target => target.EndsWith(".crl", StringComparison.Ordinal));
    }

    /// <summary>The other tests here put a root of their own in its place.</summary>
    [Fact]
    public void Handler_Trust_IsThatOfTheMachine()
    {
        using SocketsHttpHandler handler = StorageConnection.CreateHandler(new StorageMemory());

        X509ChainPolicy policy = handler.SslOptions.CertificateChainPolicy.ShouldNotBeNull();
        policy.TrustMode.ShouldBe(X509ChainTrustMode.System);
        policy.CustomTrustStore.ShouldBeEmpty();
        policy.VerificationFlags.ShouldBe(X509VerificationFlags.NoFlag);
    }
}
