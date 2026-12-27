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
/// where somebody can ask whether they were withdrawn, by a list and by a service. .NET's own tests leave out a list alone on macOS.
/// Each chain has names of its own. Windows looks for a missing certificate by its name, and could take that of another test.
/// </summary>
internal sealed class MadeUpChain : IDisposable
{
    private static readonly DateTimeOffset s_from = DateTimeOffset.UtcNow.AddDays(-1);
    private static readonly DateTimeOffset s_until = DateTimeOffset.UtcNow.AddDays(1);

    private readonly RSA _rootKey = RSA.Create(2048);
    private readonly RSA _betweenKey = RSA.Create(2048);
    private readonly RSA _serverKey = RSA.Create(2048);
    private readonly string _own = Guid.NewGuid().ToString("N");

    /// <param name="port">Of the server on this machine that the certificates name.</param>
    /// <param name="flaw">What is wrong with it.</param>
    public MadeUpChain(int port, CertificateFlaw flaw = CertificateFlaw.None)
    {
        Root = Request($"CN=Root {_own}", _rootKey, isAuthority: true).CreateSelfSigned(s_from, s_until);
        using X509Certificate2 between = Named(
                Request($"CN=Between {_own}", _betweenKey, isAuthority: true),
                port,
                "root",
                Root
            )
            .Create(Root, s_from, s_until, [1]);
        Between = between.CopyWithPrivateKey(_betweenKey);
        CertificateRequest request = Named(
            Request("CN=localhost", _serverKey, isAuthority: false),
            port,
            "between",
            Between
        );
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
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                isAuthority
                    ? X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign
                    : X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                critical: true
            )
        );
        return request;
    }

    private CertificateRequest Named(CertificateRequest request, int port, string issuer, X509Certificate2 above)
    {
        // A system can remember what an address has answered. So no two chains share one.
        string address = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/{_own}");
        request.CertificateExtensions.Add(
            X509AuthorityKeyIdentifierExtension.CreateFromCertificate(
                above,
                includeKeyIdentifier: true,
                includeIssuerAndSerial: false
            )
        );
        request.CertificateExtensions.Add(
            new X509AuthorityInformationAccessExtension([$"{address}/{issuer}.ocsp"], [$"{address}/{issuer}.cer"])
        );
        request.CertificateExtensions.Add(
            CertificateRevocationListBuilder.BuildCrlDistributionPointExtension([$"{address}/{issuer}.crl"])
        );
        return request;
    }

    /// <summary>How often a certificate is in Windows' stores for those in between. The user's also shows what is in the machine's.</summary>
    public static int CountInStores(string thumbprint) => InStores(thumbprint, OpenFlags.ReadOnly, (_, _) => { });

    /// <summary>
    /// To send a certificate in between, .NET puts it into a store of the machine, or else of the user, and leaves it there. One that was
    /// fetched can stay too.
    /// </summary>
    private static void TakeOutOfStores(string thumbprint) =>
        InStores(thumbprint, OpenFlags.ReadWrite, (store, found) => store.RemoveRange(found));

    private static int InStores(string thumbprint, OpenFlags how, Action<X509Store, X509Certificate2Collection> use)
    {
        int count = 0;
        foreach (StoreLocation place in (StoreLocation[])[StoreLocation.LocalMachine, StoreLocation.CurrentUser])
        {
            using X509Store store = new(StoreName.CertificateAuthority, place);
            try
            {
                store.Open(how);
            }
            catch (CryptographicException) when (how is OpenFlags.ReadWrite && place is StoreLocation.LocalMachine)
            {
                // Only an administrator can write there. So this test cannot have put one in either.
                continue;
            }
            X509Certificate2Collection found = store.Certificates.Find(
                X509FindType.FindByThumbprint,
                thumbprint,
                validOnly: false
            );
            use(store, found);
            count += found.Count;
            foreach (X509Certificate2 one in found)
            {
                one.Dispose();
            }
        }
        return count;
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
        {
            TakeOutOfStores(Between.Thumbprint);
        }
        Server.Dispose();
        Between.Dispose();
        Root.Dispose();
        _serverKey.Dispose();
        _betweenKey.Dispose();
        _rootKey.Dispose();
    }
}

/// <summary>What a test sees of one page over a connection with a made-up chain.</summary>
/// <param name="Answer">What the caller gets.</param>
/// <param name="Asked">What the server that the certificates name was asked for.</param>
/// <param name="Found">What the system said of the chain, for the message of a test that fails.</param>
internal sealed record Heard(TryAnswer<StorageAnswer<ListingPage>> Answer, IReadOnlyList<string> Asked, string Found);

/// <summary>While the certificate of a server is checked, no other host is asked for anything (decision 0106).</summary>
public sealed class CertificateCheckTests
{
    /// <summary>Of real time. What does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromSeconds(60);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>One page over a connection whose policy this test has changed. The root counts as one that the machine trusts.</summary>
    private static async Task<Heard> ListAsync(
        bool isBetweenSent,
        Action<X509ChainPolicy> change,
        CertificateFlaw flaw = CertificateFlaw.None
    )
    {
        byte[] between = [];
        // It has the missing certificate. So only the settings stand between it and the client.
        await using StorageServer named = new(request =>
            request.Target.EndsWith("/between.cer", StringComparison.Ordinal)
                ? new ServerAnswer(200, [between], "Content-Type: application/pkix-cert\r\n")
                : ServerAnswer.Of(404)
        );
        using MadeUpChain chain = new(named.Port, flaw);
        between = chain.Between.RawData;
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
        string found = "The certificate was not checked.";
        RemoteCertificateValidationCallback check =
            handler.SslOptions.RemoteCertificateValidationCallback.ShouldNotBeNull();
        handler.SslOptions.RemoteCertificateValidationCallback = (sender, certificate, built, errors) =>
        {
            IEnumerable<string> all = built?.ChainStatus.Select(one => $"{one.Status} ({one.StatusInformation})") ?? [];
            found = $"{errors}: {string.Join(", ", all)}";
            return check(sender, certificate, built, errors);
        };
        using HttpClient connection = StorageConnection.CreateClient(handler);
        Uri address = new(string.Create(CultureInfo.InvariantCulture, $"https://localhost:{server.Port}/files"));
        StorageContainer container = new(address, new ReadyCredential(), connection, TimeProvider.System);

        TryAnswer<StorageAnswer<ListingPage>> answer = await container
            .ListAsync("", null, null, new SilenceCount(), Cancel)
            .WaitAsync(s_longEnough, Cancel);

        return new Heard(answer, [.. named.Requests.Select(request => request.Target)], found);
    }

    [Fact]
    public async Task Handler_CertificateThatIsMissing_IsNotFetchedAndTheConnectionIsRefused()
    {
        Heard heard = await ListAsync(isBetweenSent: false, _ => { });

        heard.Asked.ShouldBeEmpty(heard.Found);
        heard.Answer.Outcome.ShouldBe(new TryOutcome(RetryFailure.NoConnection), heard.Found);
    }

    [Fact]
    public async Task Handler_CertificateThatIsMissing_IsNamedAsTheReason()
    {
        Heard heard = await ListAsync(isBetweenSent: false, _ => { });

        ShouldSayThatAPartMayBeMissing(heard);
    }

    /// <summary>The refusal holds on every system. macOS may name the reason in another way, and then it is only refused.</summary>
    private static void ShouldSayThatAPartMayBeMissing(Heard heard)
    {
        CertificateRefusal? refusal = heard.Answer.Answer.Certificate;
        if (OperatingSystem.IsMacOS())
        {
            refusal.ShouldNotBeNull(heard.Found);
        }
        else
        {
            refusal.ShouldBe(CertificateRefusal.PartMayBeMissing, heard.Found);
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
        Heard heard = await ListAsync(isBetweenSent: true, _ => { }, flaw);

        (heard.Answer.Answer.Value is not null).ShouldBe(isAccepted, heard.Found);
        heard.Answer.Outcome.Failure.ShouldBe(isAccepted ? null : RetryFailure.NoConnection, heard.Found);
        heard.Answer.Answer.Certificate.ShouldBe(isAccepted ? null : CertificateRefusal.Refused, heard.Found);
    }

    /// <summary>Two things are wrong. To install the missing one would not help.</summary>
    [Theory]
    [InlineData(CertificateFlaw.IsForAnotherName)]
    [InlineData(CertificateFlaw.HasRunOut)]
    public async Task Handler_PartMissingAndAFlaw_IsOnlyRefused(CertificateFlaw flaw)
    {
        Heard heard = await ListAsync(isBetweenSent: false, _ => { }, flaw);

        heard.Answer.Outcome.Failure.ShouldBe(RetryFailure.NoConnection, heard.Found);
        if (OperatingSystem.IsMacOS())
        {
            heard.Answer.Answer.Certificate.ShouldNotBeNull(heard.Found);
        }
        else
        {
            heard.Answer.Answer.Certificate.ShouldBe(CertificateRefusal.Refused, heard.Found);
        }
    }

    /// <summary>A server does not send its root. So one that nobody trusts can look like a chain with a part missing.</summary>
    [Fact]
    public async Task Handler_RootThatTheMachineDoesNotTrust_IsRefused()
    {
        Heard heard = await ListAsync(isBetweenSent: true, policy => policy.CustomTrustStore.Clear());

        heard.Asked.ShouldBeEmpty(heard.Found);
        heard.Answer.Outcome.Failure.ShouldBe(RetryFailure.NoConnection, heard.Found);
        heard.Answer.Answer.Certificate.ShouldNotBeNull(heard.Found);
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
        Heard heard = await ListAsync(isBetweenSent: false, policy => policy.DisableCertificateDownloads = false);

        heard.Asked.ShouldContain(target => target.EndsWith("/between.cer", StringComparison.Ordinal), heard.Found);
    }

    [Fact]
    public async Task Handler_NothingMissing_AsksNobodyAboutWithdrawnCertificates()
    {
        Heard heard = await ListAsync(isBetweenSent: true, _ => { });

        heard.Asked.ShouldBeEmpty(heard.Found);
        heard.Answer.Answer.Value.ShouldNotBeNull(heard.Found);
    }

    /// <summary>The control: with this one setting changed, the test sees the request. Which of the two is asked is up to the system.</summary>
    [Fact]
    public async Task Handler_NothingMissing_WouldAskAboutWithdrawnCertificatesIfThatWereAllowed()
    {
        Heard heard = await ListAsync(isBetweenSent: true, policy => policy.RevocationMode = X509RevocationMode.Online);

        heard.Asked.ShouldContain(
            target =>
                target.EndsWith(".crl", StringComparison.Ordinal) || target.Contains(".ocsp", StringComparison.Ordinal),
            heard.Found
        );
    }

    /// <summary>What a test leaves in a store of the machine can change what a later one finds.</summary>
    [Fact]
    public async Task Dispose_ServerHasSentTheChain_LeavesNothingInWindowsStores()
    {
#pragma warning disable RS0030 // Only Windows has such stores.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Other systems send a chain without a store.");
#pragma warning restore RS0030
        string thumbprint;
        using (MadeUpChain chain = new(port: 1))
        {
            thumbprint = chain.Between.Thumbprint;
            await using StorageServer server = new(_ => null, chain.Server, [chain.Between]);
            MadeUpChain.CountInStores(thumbprint).ShouldBePositive("the test would show nothing");
        }

        MadeUpChain.CountInStores(thumbprint).ShouldBe(0);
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
