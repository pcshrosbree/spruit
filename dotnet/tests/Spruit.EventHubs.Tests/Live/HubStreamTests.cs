using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Shouldly;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>Opening a connection to a hub, against servers on this machine: what each step can fail with, and that nothing stays open then.</summary>
public sealed class HubStreamTests
{
    /// <summary>Of real time. What does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Task<HubStreamOpening> OpenAsync(
        int port,
        CancellationToken? stop = null,
        string host = "localhost",
        SslClientAuthenticationOptions? options = null
    ) =>
        HubStream
            .OpenAsync(host, port, options ?? HubStream.CreateOptions("localhost"), stop ?? Cancel)
            .WaitAsync(s_longEnough, Cancel);

    private static Task SoonAsync(Task task) => task.WaitAsync(s_longEnough, Cancel);

    /// <summary>What came of an opening against a server with a made-up certificate, whose root counts as one that the machine trusts.</summary>
    /// <param name="Ending">Why it did not open, or null.</param>
    /// <param name="Asked">What the server that the certificates name was asked for.</param>
    /// <param name="Echo">What the server gave back of three bytes, or null.</param>
    private sealed record Heard(HubEnding? Ending, IReadOnlyList<string> Asked, byte[]? Echo);

    private static async Task<Heard> OpenAsync(
        bool isBetweenSent,
        Action<X509ChainPolicy>? change = null,
        CertificateFlaw flaw = CertificateFlaw.None,
        string host = "localhost",
        string certificateName = "localhost"
    )
    {
        byte[] between = [];
        await using StorageServer named = MadeUpChain.Named(() => between);
        using MadeUpChain chain = new(named.Port, flaw);
        between = chain.Between.RawData;
        await using RawPeer peer = RawPeer.Echo(chain.Server, isBetweenSent ? [chain.Between] : []);
        SslClientAuthenticationOptions options = HubStream.CreateOptions(certificateName);
        X509ChainPolicy policy = options.CertificateChainPolicy.ShouldNotBeNull();
        policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        policy.CustomTrustStore.Add(chain.Root);
        change?.Invoke(policy);

        HubStreamOpening opening = await OpenAsync(peer.Port, host: host, options: options);

        byte[]? echo = null;
        if (opening.IsOpen)
        {
            await using Stream stream = opening.Stream;
            await stream.WriteAsync(new byte[] { 1, 2, 3 }, Cancel);
            echo = new byte[3];
            await stream.ReadExactlyAsync(echo, Cancel).AsTask().WaitAsync(s_longEnough, Cancel);
        }
        // Whether it has opened and was disposed of, or was refused: the server sees the connection end.
        await SoonAsync(peer.Closed);
        return new Heard(opening.Ending, await MadeUpChain.AskedAsync(named), echo);
    }

    /// <summary>.NET makes no encrypted stream on one that nobody can write to. A lack of memory at the same place would have the same effect.</summary>
    [Fact]
    public async Task Encrypt_NoEncryptedStreamCanBeMade_ClosesTheConnection()
    {
        await using ReadOnlyEnd plain = new();

        await Should.ThrowAsync<ArgumentException>(async () =>
        {
            await using Stream none = await HubStream.EncryptAsync(plain, HubStream.CreateOptions("localhost"), Cancel);
        });

        plain.IsClosed.ShouldBeTrue();
    }

    /// <summary>The opening has ended for a lack of memory, and what it was to wait for has gone on.</summary>
    [Fact]
    public async Task CloseOnceThere_StreamComesLater_ClosesIt()
    {
        await using ReadOnlyEnd late = new();
        TaskCompletionSource<Stream> coming = new();

        HubStream.CloseOnceThere(coming.Task);
        late.IsClosed.ShouldBeFalse();
        coming.SetResult(late);

#pragma warning disable VSTHRD003 // It is a signal, and needs no thread of this one.
        await late.Closed.WaitAsync(s_longEnough, Cancel);
#pragma warning restore VSTHRD003
    }

    /// <summary>The connecting has gone on, and has ended without a stream. An exception here would end the program.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CloseWhatCame_NoStreamHasCome_SaysNothing(bool isCancelled)
    {
        Task<Stream> ended = isCancelled
            ? Task.FromCanceled<Stream>(new CancellationToken(canceled: true))
            : Task.FromException<Stream>(new IOException("made up"));

        Should.NotThrow(() => HubStream.CloseWhatCame(ended));
    }

    /// <summary>A stream that nobody can write to.</summary>
    private sealed class ReadOnlyEnd() : DelegatingStream(new MemoryStream())
    {
        public override bool CanWrite => false;

        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

#pragma warning disable VSTHRD003 // It is a signal, and needs no thread of whoever waits.
        public Task Closed => _closed.Task;
#pragma warning restore VSTHRD003

        public bool IsClosed => _closed.Task.IsCompleted;

        protected override void Dispose(bool disposing)
        {
#pragma warning disable IDISP023 // There is no finalizer. The test disposes of it.
            _closed.TrySetResult();
#pragma warning restore IDISP023
            base.Dispose(disposing);
        }
    }

    private static HubEnding Refused(CertificateRefusal refusal) =>
        new(HubEndingKind.ConnectionFailed, HubStep.Tls, Certificate: refusal);

    [Fact]
    public async Task Open_SoundServer_GivesAStreamForBothDirectionsAndAsksNobodyElse()
    {
        Heard heard = await OpenAsync(isBetweenSent: true);

        heard.Ending.ShouldBeNull();
        heard.Echo.ShouldBe([1, 2, 3]);
        heard.Asked.ShouldBeEmpty();
    }

    /// <summary>Each differs from the sound one in one thing.</summary>
    [Theory]
    [InlineData(CertificateFlaw.IsForAnotherName)]
    [InlineData(CertificateFlaw.HasRunOut)]
    [InlineData(CertificateFlaw.IsNotValidYet)]
    [InlineData(CertificateFlaw.IsForClients)]
    public async Task Open_CertificateWithAFlaw_IsRefused(CertificateFlaw flaw) =>
        (await OpenAsync(isBetweenSent: true, flaw: flaw)).Ending.ShouldBe(Refused(CertificateRefusal.Refused));

    [Fact]
    public async Task Open_PartOfTheCertificateMissing_AsksNobodyAndSaysSo()
    {
        Heard heard = await OpenAsync(isBetweenSent: false);

        heard.Ending.ShouldBe(Refused(CertificateRefusal.PartMayBeMissing));
        heard.Asked.ShouldBeEmpty();
    }

    /// <summary>To install the missing one would not help here.</summary>
    [Fact]
    public async Task Open_PartMissingAndAnotherName_IsOnlyRefused() =>
        (await OpenAsync(isBetweenSent: false, flaw: CertificateFlaw.IsForAnotherName)).Ending.ShouldBe(
            Refused(CertificateRefusal.Refused)
        );

    /// <summary>The control: with this one thing allowed, the test sees the request.</summary>
    [Fact]
    public async Task Open_PartOfTheCertificateMissing_WouldBeFetchedIfThatWereAllowed()
    {
        MadeUpChain.LeaveOutOnMacOS();

        Heard heard = await OpenAsync(isBetweenSent: false, MadeUpChain.AllowFetching);

        heard.Asked.ShouldContain(target => target.EndsWith("/between.cer", StringComparison.Ordinal));
    }

    /// <summary>The control for withdrawn certificates. Which address is asked is up to the system.</summary>
    [Fact]
    public async Task Open_SoundServer_WouldAskAboutWithdrawnCertificatesIfThatWereAllowed()
    {
        MadeUpChain.LeaveOutOnMacOS();

        Heard heard = await OpenAsync(isBetweenSent: true, MadeUpChain.AllowQuestions);

        heard.Asked.ShouldContain(target => target.EndsWith(".crl", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Open_RootThatTheMachineDoesNotTrust_IsRefused()
    {
        Heard heard = await OpenAsync(isBetweenSent: true, policy => policy.CustomTrustStore.Clear());

        HubEnding ending = heard.Ending.ShouldNotBeNull();
        (ending.Kind, ending.Step).ShouldBe((HubEndingKind.ConnectionFailed, HubStep.Tls));
        ending.Certificate.ShouldNotBeNull();
        heard.Asked.ShouldBeEmpty();
    }

    /// <summary>Where the connection goes and whose certificate counts are two things (decision 0101, point 12).</summary>
    [Fact]
    public async Task Open_AnotherHost_ChecksTheCertificateForTheNamespacesName()
    {
        (await OpenAsync(isBetweenSent: true, host: "127.0.0.1")).Ending.ShouldBeNull();
        (await OpenAsync(isBetweenSent: true, certificateName: "other.example")).Ending.ShouldBe(
            Refused(CertificateRefusal.Refused)
        );
    }

    /// <summary>The other tests put a root of their own in its place. And on macOS, none can show that nothing is asked.</summary>
    [Fact]
    public void CreateOptions_Certificates_AreCheckedByTheMachineAloneAndTheSettingsMadeAnew()
    {
        X509ChainPolicy policy = HubStream.CreateOptions("a").CertificateChainPolicy.ShouldNotBeNull();

        policy.TrustMode.ShouldBe(X509ChainTrustMode.System);
        policy.CustomTrustStore.ShouldBeEmpty();
        policy.DisableCertificateDownloads.ShouldBeTrue();
        policy.RevocationMode.ShouldBe(X509RevocationMode.NoCheck);
        policy.VerificationFlags.ShouldBe(X509VerificationFlags.NoFlag);
        HubStream.CreateOptions("a").CertificateChainPolicy.ShouldNotBeSameAs(policy);
    }

    /// <summary>
    /// The first is a name that nobody can have (RFC 6761), as long as this machine's own look-up makes none up. .NET refuses the others before
    /// it asks anybody: two that are no host to connect to, and one that is too long.
    /// </summary>
    [Theory]
    [InlineData("spruit.invalid.")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("a", 300)]
    public async Task Open_HostThatIsNone_IsNotFound(string host, int times = 1) =>
        (await OpenAsync(HubStream.Port, host: string.Concat(Enumerable.Repeat(host, times)))).Ending.ShouldBe(
            new HubEnding(HubEndingKind.NotFound, HubStep.Name)
        );

    [Fact]
    public async Task Open_NobodyListens_FailsAtTcp()
    {
        using TcpListener elsewhere = new(IPAddress.Loopback, 0);
        elsewhere.Start();
        // A port that refuses: its socket is connected to somewhere else, so it does not listen, and nobody else can take it.
        // It is bound first: Linux can give a port that was only connected to the client too, which then connects to itself.
        using Socket holder = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        holder.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await holder.ConnectAsync(elsewhere.LocalEndpoint, Cancel);
        int port = ((IPEndPoint)holder.LocalEndPoint!).Port; // It is connected, so it has one.

        (await OpenAsync(port, host: "127.0.0.1")).Ending.ShouldBe(
            new HubEnding(HubEndingKind.ConnectionFailed, HubStep.Tcp)
        );
    }

    [Fact]
    public async Task Open_ServerThatClosesAtOnce_FailsAtTls()
    {
        Task closedByTheClient;
        await using (
            RawPeer peer = new(
                (stream, _) =>
                {
                    stream.Socket.Close();
                    return Task.CompletedTask;
                }
            )
        )
        {
            closedByTheClient = peer.Closed;
            (await OpenAsync(peer.Port)).Ending.ShouldBe(new HubEnding(HubEndingKind.ConnectionFailed, HubStep.Tls));
        }
        // The other tests rely on this: the server does not take its own closing for the client's.
        closedByTheClient.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task Open_ServerThatSpeaksSomethingElse_FailsAtTlsAndCloses()
    {
        await using RawPeer peer = new(
            async (stream, stop) => await stream.WriteAsync("HTTP/1.1 400 Bad Request\r\n\r\n"u8.ToArray(), stop)
        );

        (await OpenAsync(peer.Port)).Ending.ShouldBe(new HubEnding(HubEndingKind.ConnectionFailed, HubStep.Tls));
        await SoonAsync(peer.Closed);
    }

    /// <summary>The server says nothing at all, or stops in the middle of its first answer. Only the caller ends that.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_ServerThatFallsSilent_EndsWhenTheCallerGivesUpAndCloses(bool beginsAnAnswer)
    {
        await using RawPeer peer = new(
            async (stream, stop) =>
            {
                // The client's first message is on its way, so it has got as far as this step.
                await stream.ReadExactlyAsync(new byte[5], stop);
                if (beginsAnAnswer)
                {
                    // It announces 122 bytes, and two come.
                    await stream.WriteAsync(new byte[] { 0x16, 0x03, 0x03, 0x00, 0x7A, 0x02, 0x00 }, stop);
                }
            }
        );
        using CancellationTokenSource stop = new();
        Task<HubStreamOpening> opening = OpenAsync(peer.Port, stop.Token);
        await SoonAsync(peer.Reached);
        opening.IsCompleted.ShouldBeFalse();

        await stop.CancelAsync();

        (await opening).Ending.ShouldBe(new HubEnding(HubEndingKind.GivenUp, HubStep.Tls));
        await SoonAsync(peer.Closed);
    }

    /// <summary>
    /// A server whose queue is full answers nobody on Linux, so the client stays at this step. The queue has room for one more than it says.
    /// </summary>
    [Fact]
    public async Task Open_ServerThatDoesNotAnswerTheConnection_EndsWhenTheCallerGivesUp()
    {
#pragma warning disable RS0030 // Other systems refuse a connection for which there is no room, or take it.
        Assert.SkipUnless(
            OperatingSystem.IsLinux(),
            "Only Linux leaves a connection without an answer if the queue is full."
        );
#pragma warning restore RS0030
        using Socket full = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        full.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        full.Listen(0);
        int port = ((IPEndPoint)full.LocalEndPoint!).Port; // It is bound, so it has one.
        using Socket first = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await first.ConnectAsync(IPAddress.Loopback, port, Cancel);
        using CancellationTokenSource stop = new();
        // An address needs no look-up, so the connection has begun when this returns.
        Task<HubStreamOpening> opening = OpenAsync(port, stop.Token, host: "127.0.0.1");
        opening.IsCompleted.ShouldBeFalse();

        await stop.CancelAsync();

        (await opening).Ending.ShouldBe(new HubEnding(HubEndingKind.GivenUp, HubStep.Tcp));
    }

    [Fact]
    public async Task Open_GivenUpBefore_ConnectsToNobody()
    {
        await using RawPeer peer = new();

        HubStreamOpening opening = await OpenAsync(peer.Port, new CancellationToken(canceled: true));

        opening.Ending.ShouldBe(new HubEnding(HubEndingKind.GivenUp, HubStep.Name));
        peer.Connections.ShouldBe(0);
    }
}
