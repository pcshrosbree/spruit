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
/// where somebody can ask whether they were withdrawn. Each chain has names of its own. Windows looks for a missing certificate by its name, and could take that of another test.
/// </summary>
internal sealed class MadeUpChain : IDisposable
{
    private static readonly DateTimeOffset s_from = DateTimeOffset.UtcNow.AddDays(-1);
    private static readonly DateTimeOffset s_until = DateTimeOffset.UtcNow.AddDays(1);
    private static readonly StoreLocation[] s_places = [StoreLocation.LocalMachine, StoreLocation.CurrentUser];

    private readonly RSA _rootKey = RSA.Create(2048);
    private readonly RSA _betweenKey = RSA.Create(2048);
    private readonly RSA _serverKey = RSA.Create(2048);
    private readonly string _own = Guid.NewGuid().ToString("N");
    private readonly bool _namesService;

    /// <param name="port">Of the server on this machine that the certificates name.</param>
    /// <param name="flaw">What is wrong with it.</param>
    /// <param name="namesService">
    /// Whether they name a service for withdrawn certificates beside a list. Windows' TLS asks such a service about the certificate of its own
    /// server, and in a test that looks like a request of the client. A list it does not ask for.
    /// </param>
    public MadeUpChain(int port, CertificateFlaw flaw = CertificateFlaw.None, bool namesService = false)
    {
        _namesService = namesService;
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
        // A system can remember what an address has answered. So no two chains share one. The server knows a call by its key.
        string address = string.Create(
            CultureInfo.InvariantCulture,
            $"http://127.0.0.1:{port}/{StorageServer.KeyOf(port) ?? "nobody"}/{_own}"
        );
        request.CertificateExtensions.Add(
            X509AuthorityKeyIdentifierExtension.CreateFromCertificate(
                above,
                includeKeyIdentifier: true,
                includeIssuerAndSerial: false
            )
        );
        request.CertificateExtensions.Add(
            new X509AuthorityInformationAccessExtension(
                _namesService ? [$"{address}/{issuer}.ocsp"] : null,
                [$"{address}/{issuer}.cer"]
            )
        );
        request.CertificateExtensions.Add(
            CertificateRevocationListBuilder.BuildCrlDistributionPointExtension([$"{address}/{issuer}.crl"])
        );
        return request;
    }

    /// <summary>The server that the certificates name. It has the one in between, so only the settings keep a client from it.</summary>
    /// <param name="between">Gives the certificate. The chain can only be made once the server has a port.</param>
    /// <param name="begins">It takes no connection until this is over. Null for at once.</param>
    public static StorageServer Named(Func<byte[]> between, Task? begins = null) =>
        new(begins: begins, answer: request =>
            request.Target.EndsWith("/between.cer", StringComparison.Ordinal)
                ? new ServerAnswer(200, [between()], "Content-Type: application/pkix-cert\r\n")
                : ServerAnswer.Of(404)
        );

    /// <summary>For a test that allows a request and has to see it (decision 0115, point 4). Those with Spruit's settings run everywhere.</summary>
    public static void LeaveOutOnMacOS()
    {
#pragma warning disable RS0030 // Decision 0115 leaves these cases out on macOS alone.
        Assert.SkipWhen(
            OperatingSystem.IsMacOS(),
            "On macOS, we haven't been able to confirm that nothing is fetched while a certificate is checked, "
                + "and the documentation doesn't promise it there. On macOS 15 and 26, no request came even with everything allowed, "
                + "so the test can't show there what the settings do."
        );
#pragma warning restore RS0030
    }

    /// <summary>Lets the check fetch a missing certificate, with time enough. .NET's own 15 seconds can pass on a busy machine.</summary>
    public static void AllowFetching(X509ChainPolicy policy)
    {
        policy.DisableCertificateDownloads = false;
        policy.UrlRetrievalTimeout = TimeSpan.FromMinutes(2);
    }

    /// <summary>Lets the check ask about withdrawn certificates, with as much time.</summary>
    public static void AllowQuestions(X509ChainPolicy policy)
    {
        policy.RevocationMode = X509RevocationMode.Online;
        policy.UrlRetrievalTimeout = TimeSpan.FromMinutes(2);
    }

    /// <summary>What was asked for within a second: a system can ask from another process.</summary>
    public static async Task<IReadOnlyList<string>> AskedAsync(StorageServer named)
    {
#pragma warning disable RS0030 // Nothing tells a test that no request will come.
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
#pragma warning restore RS0030
        return await SeenAsync(named);
    }

    /// <summary>
    /// What was asked for until now. A connection whose request is not there yet counts too, also if the server has not taken it yet: it
    /// takes them in order, so all earlier ones are counted when the request that is sent here has its answer.
    /// </summary>
    public static async Task<IReadOnlyList<string>> SeenAsync(StorageServer named)
    {
        const string Last = "/last";
        using HttpClient client = ToServer.UsualClient(named.Port);
        using HttpResponseMessage answer = await client.GetAsync(
            new Uri("http://named.example" + Last),
            TestContext.Current.CancellationToken
        );
        IReadOnlyList<ServerRequest> requests = named.Requests;
        int others = named.Connections - requests.Select(request => request.Connection).Distinct().Count();
        return
        [
            .. requests
                .Select(request => request.Target)
                .Where(target => !string.Equals(target, Last, StringComparison.Ordinal)),
            .. Enumerable.Repeat("(a connection without a request)", others),
        ];
    }

    /// <summary>What a system has found, for the message of a test that fails.</summary>
    public static string Found(X509Chain? chain) =>
        string.Join(", ", chain?.ChainStatus.Select(one => $"{one.Status} ({one.StatusInformation})") ?? []);

    /// <summary>How often a certificate is in the stores for those in between. On Windows, the user's also shows what is in the machine's.</summary>
    public static int CountInStores(string thumbprint) =>
        InStores(thumbprint, s_places, OpenFlags.ReadOnly, (_, _) => { });

    /// <summary>
    /// On Windows, .NET puts a certificate in between into a store of the machine, or else of the user, to send it, and leaves it there. On
    /// Linux, it keeps one that it has fetched in a store of the user.
    /// </summary>
    private static void TakeOutOfStores(string thumbprint) =>
        InStores(thumbprint, s_places, OpenFlags.ReadWrite, (store, found) => store.RemoveRange(found));

    private static int InStores(
        string thumbprint,
        StoreLocation[] places,
        OpenFlags how,
        Action<X509Store, X509Certificate2Collection> use
    )
    {
        int count = 0;
        foreach (StoreLocation place in places)
        {
            using X509Store store = new(StoreName.CertificateAuthority, place);
            try
            {
                store.Open(how);
            }
            catch (CryptographicException)
                when (how is OpenFlags.ReadWrite
                    && place is StoreLocation.LocalMachine
                    && InStores(thumbprint, [place], OpenFlags.ReadOnly, (_, _) => { }) == 0
                )
            {
                // Only an administrator of Windows can write there, and nothing of this test is in it.
                continue;
            }
            X509Certificate2Collection all = store.Certificates;
            X509Certificate2Collection found = [];
            try
            {
                found = all.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
                use(store, found);
                count += found.Count;
            }
            finally
            {
                foreach (X509Certificate2 one in all.Concat(found))
                {
                    one.Dispose();
                }
            }
        }
        return count;
    }

    public void Dispose()
    {
        try
        {
            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            {
                TakeOutOfStores(Between.Thumbprint);
            }
        }
        finally
        {
            Server.Dispose();
            Between.Dispose();
            Root.Dispose();
            _serverKey.Dispose();
            _betweenKey.Dispose();
            _rootKey.Dispose();
        }
    }
}

/// <summary>What a test sees of one page over a connection with a made-up chain.</summary>
/// <param name="Answer">What the caller gets.</param>
/// <param name="Asked">What the server that the certificates name was asked for.</param>
/// <param name="Found">What the system said of the chain, for the message of a test that fails.</param>
/// <param name="IsOnlyIncomplete">The system said that a part of the chain is missing, and nothing else.</param>
internal sealed record Heard(
    TryAnswer<StorageAnswer<ListingPage>> Answer,
    IReadOnlyList<string> Asked,
    string Found,
    bool IsOnlyIncomplete
);

/// <summary>
/// Spruit's settings tell .NET to ask no other host while it checks the certificate of a server (decision 0106). Here over a connection,
/// which shows the name, the purpose and the note. <see cref="CertificateChainTests"/> has the check alone.
/// </summary>
public sealed class CertificateCheckTests
{
    /// <summary>Of real time. What does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(5);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>One page over a connection whose policy this test has changed. The root counts as one that the machine trusts.</summary>
    private static async Task<Heard> ListAsync(
        bool isBetweenSent,
        Action<X509ChainPolicy> change,
        CertificateFlaw flaw = CertificateFlaw.None
    )
    {
        byte[] between = [];
        await using StorageServer named = MadeUpChain.Named(() => between);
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
        bool isOnlyIncomplete = false;
        RemoteCertificateValidationCallback check =
            handler.SslOptions.RemoteCertificateValidationCallback.ShouldNotBeNull();
        handler.SslOptions.RemoteCertificateValidationCallback = (sender, certificate, built, errors) =>
        {
            found = $"{errors}: {MadeUpChain.Found(built)}";
            isOnlyIncomplete =
                errors == SslPolicyErrors.RemoteCertificateChainErrors
                && built?.ChainStatus is { Length: > 0 } all
                && all.All(one => one.Status == X509ChainStatusFlags.PartialChain);
            return check(sender, certificate, built, errors);
        };
        using HttpClient connection = StorageConnection.CreateClient(handler);
        Uri address = new(string.Create(CultureInfo.InvariantCulture, $"https://localhost:{server.Port}/files"));
        StorageContainer container = await SignedIn.ContainerAsync(address, connection);

        TryAnswer<StorageAnswer<ListingPage>> answer = await container
            .ListAsync("", null, null, new SilenceCount(), Cancel)
            .WaitAsync(s_longEnough, Cancel);

        return new Heard(answer, await MadeUpChain.AskedAsync(named), found, isOnlyIncomplete);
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

        heard.Answer.Answer.Certificate.ShouldBe(CertificateRefusal.PartMayBeMissing, heard.Found);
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

        (heard.Answer.Answer.Value() is not null).ShouldBe(isAccepted, heard.Found);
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
        // A system need not tell of both. On macOS, the note has to fit what the system tells. A wrong name is found apart from the chain.
        bool canMissOne = OperatingSystem.IsMacOS() && flaw is CertificateFlaw.HasRunOut;
        heard.Answer.Answer.Certificate.ShouldBe(
            canMissOne && heard.IsOnlyIncomplete ? CertificateRefusal.PartMayBeMissing : CertificateRefusal.Refused,
            heard.Found
        );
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

    /// <summary>A demand to sign in can bring a second request in one try. What was known of a connection of the first is not its reason.</summary>
    [Fact]
    public void Of_SecondRequestFailsWithoutACheck_SaysNothingOfTheFirst()
    {
        StorageTry current = new(RequestKind.ListFiles, new SilenceCount());
        current.GoesOut();
        current.Certificate = CertificateRefusal.PartMayBeMissing;
        current.Begins(new AnswerHead(401, null, null), null);

        current.GoesOut();
        current.Fails(new RequestFailedException("", new HttpRequestException(HttpRequestError.SecureConnectionError)));

        TryAnswer<StorageAnswer<ListingPage>> answer = StorageFailure.Of<ListingPage>(current);
        (answer.Outcome.Failure, answer.Answer.Certificate).ShouldBe((RetryFailure.NoConnection, null));
    }

    /// <summary>A connection of the first request can still be checked while the second is on its way over another one.</summary>
    [Fact]
    public void Of_LateCheckForTheFirstRequest_SaysNothingOfTheSecond()
    {
        StorageTry current = new(RequestKind.ListFiles, new SilenceCount());
        current.GoesOut();
        ExecutionContext first = ExecutionContext.Capture().ShouldNotBeNull();
        current.Begins(new AnswerHead(401, null, null), null);
        current.GoesOut();

        ExecutionContext.Run(
            first,
            _ => CertificateCheck.IsSound(this, null, null, SslPolicyErrors.RemoteCertificateNameMismatch),
            null
        );
        current.Fails(new RequestFailedException("", new HttpRequestException(HttpRequestError.SecureConnectionError)));

        StorageFailure.Of<ListingPage>(current).Answer.Certificate.ShouldBeNull();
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
        StorageContainer container = await SignedIn.ContainerAsync(
            new Uri("https://account.example/files"),
            connection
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

    /// <summary>The control: with this one thing allowed, the test sees the request.</summary>
    [Fact]
    public async Task Handler_CertificateThatIsMissing_WouldBeFetchedIfThatWereAllowed()
    {
        MadeUpChain.LeaveOutOnMacOS();

        Heard heard = await ListAsync(isBetweenSent: false, MadeUpChain.AllowFetching);

        heard.Asked.ShouldContain(target => target.EndsWith("/between.cer", StringComparison.Ordinal), heard.Found);
    }

    [Fact]
    public async Task Handler_NothingMissing_AsksNobodyAboutWithdrawnCertificates()
    {
        Heard heard = await ListAsync(isBetweenSent: true, _ => { });

        heard.Asked.ShouldBeEmpty(heard.Found);
        heard.Answer.Answer.Value().ShouldNotBeNull(heard.Found);
    }

    /// <summary>The control: with this one thing allowed, the test sees the request. So the connection goes by Spruit's policy.</summary>
    [Fact]
    public async Task Handler_NothingMissing_WouldAskAboutWithdrawnCertificatesIfThatWereAllowed()
    {
        MadeUpChain.LeaveOutOnMacOS();

        Heard heard = await ListAsync(isBetweenSent: true, MadeUpChain.AllowQuestions);

        heard.Asked.ShouldContain(target => target.EndsWith(".crl", StringComparison.Ordinal), heard.Found);
    }

    /// <summary>What a test leaves in a store of the machine can change what a later one finds.</summary>
    [Fact]
    public async Task Dispose_ServerWasGivenTheChain_LeavesNothingInWindowsStores()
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

    /// <summary>The tests with a server see what follows from these settings, but not on every system.</summary>
    [Fact]
    public void Handler_Policy_FetchesNoCertificateAndAsksAboutNone()
    {
        using SocketsHttpHandler handler = StorageConnection.CreateHandler(new StorageMemory());

        X509ChainPolicy policy = handler.SslOptions.CertificateChainPolicy.ShouldNotBeNull();
        policy.DisableCertificateDownloads.ShouldBeTrue();
        policy.RevocationMode.ShouldBe(X509RevocationMode.NoCheck);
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
