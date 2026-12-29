using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Spruit.EventHubs.Connecting;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;

namespace Spruit.EventHubs.Live;

/// <summary>What came of an opening: an encrypted stream to the hub, or the reason why there is none.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct HubStreamOpening
{
    /// <summary>It is open.</summary>
    public HubStreamOpening(Stream stream) => Stream = stream;

    /// <summary>It is not.</summary>
    public HubStreamOpening(HubEnding ending) => Ending = ending;

    /// <summary>The bytes in both directions, or null. Whoever gets it disposes of it, and that closes the connection.</summary>
    public Stream? Stream { get; }

    /// <summary>Why there is none, or null.</summary>
    public HubEnding? Ending { get; }

    /// <summary>Whether it is open.</summary>
    [MemberNotNullWhen(true, nameof(Stream))]
    [MemberNotNullWhen(false, nameof(Ending))]
    public bool IsOpen => Stream is not null;
}

/// <summary>
/// Opens the connection to a hub: finds the name, connects over TCP, and agrees on the encryption (decision 0101, point 17). It knows nothing
/// of tokens, of AMQP or of another try.
/// </summary>
internal static class HubStream
{
    /// <summary>The port for AMQP over TLS.</summary>
    public const int Port = 5671;

    /// <summary>
    /// The settings for the encryption with a hub. The certificate has to be one that the machine trusts, for this name: .NET checks that, and
    /// nothing else is accepted. Which versions of TLS there are is up to the system.
    /// </summary>
    /// <param name="certificateName">The namespace's own host name, also if the connection goes to another host.</param>
    public static SslClientAuthenticationOptions CreateOptions(string certificateName) =>
        new()
        {
            TargetHost = certificateName,
            CertificateChainPolicy = CertificateTrust.CreatePolicy(),
            RemoteCertificateValidationCallback = static (_, _, _, errors) => errors == SslPolicyErrors.None,
        };

    /// <summary>Opens a connection. If that fails, there is an ending, and nothing is left open. The task fails for a lack of memory alone.</summary>
    /// <param name="host">The host to connect to.</param>
    /// <param name="port">Its port, usually <see cref="Port"/>.</param>
    /// <param name="options">From <see cref="CreateOptions"/>, made for this opening alone.</param>
    /// <param name="stop">
    /// Fires when the caller gives up. It counts for every step, also while the other side is silent, and is the only limit. A connection that is
    /// there already is given all the same.
    /// </param>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    public static async Task<HubStreamOpening> OpenAsync(
        string host,
        int port,
        SslClientAuthenticationOptions options,
        CancellationToken stop
    )
    {
        HubStep step = HubStep.Name;
        CertificateRefusal? refusal = null;
        Note(options, found => refusal = found);
        Task<Stream>? connecting = null;
        Stream? plain = null;
        try
        {
            IPAddress[] addresses = await FindAsync(host, stop).ConfigureAwait(false);
            step = HubStep.Tcp;
#pragma warning disable CA2000, IDISP001 // The encrypted stream owns it.
            connecting = TcpConnection.ConnectAsync(addresses, port, stop);
            plain = await connecting.ConfigureAwait(false);
#pragma warning restore CA2000, IDISP001
            step = HubStep.Tls;
            return new HubStreamOpening(await EncryptAsync(plain, options, stop).ConfigureAwait(false));
        }
        catch (Exception failure) when (LackOfMemory.IsIn(failure))
        {
            // Memory can be lacking just as this method begins to wait. Then the step that it was to wait for can go on, and nobody gets what comes of it.
            if (plain is not null)
            {
                HubTransport.Close(plain);
            }
            else if (connecting is not null)
            {
                CloseOnceThere(connecting);
            }
#pragma warning disable CA2201, MA0012 // Another exception around the runtime's own one can hold any text, so it goes no further.
            throw failure as OutOfMemoryException ?? new OutOfMemoryException();
#pragma warning restore CA2201, MA0012
        }
        catch (Exception failure)
            when (failure
                    is SocketException
                        or IOException
                        or AuthenticationException
                        or OperationCanceledException
                        or NotSupportedException
                        or SecurityException
                        // A host such as 0.0.0.0, which is none to connect to, or a name that is too long.
                        or ArgumentException
            )
        {
            // Whoever has given up hears that and nothing else, however the step has ended for it.
            HubEndingKind kind =
                stop.IsCancellationRequested ? HubEndingKind.GivenUp
                : step is HubStep.Name ? HubEndingKind.NotFound
                : HubEndingKind.ConnectionFailed;
            return new HubStreamOpening(
                new HubEnding(kind, step, Certificate: kind is HubEndingKind.GivenUp ? null : refusal)
            );
        }
    }

    /// <summary>Closes a stream that nobody waits for any more, once it is there.</summary>
    /// <exception cref="OutOfMemoryException">There was not enough memory for that.</exception>
    internal static void CloseOnceThere(Task<Stream> coming) =>
        coming.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() => CloseWhatCame(coming));

    /// <summary>The same for work that has ended. Nobody hears an exception from here, and it would end the program.</summary>
    internal static void CloseWhatCame(Task<Stream> ended)
    {
        if (!ended.IsCompletedSuccessfully)
        {
            // The program must not hear of a failure that nobody has looked at.
            HubConnection.LookAt(ended);
        }
        else
        {
#pragma warning disable VSTHRD002, Ex0100 // It is there already, so nobody waits, and this throws nothing.
            HubTransport.Close(ended.Result);
#pragma warning restore VSTHRD002, Ex0100
        }
    }

    /// <summary>
    /// Looks the name up. Some systems cannot break off a look-up that has begun, so a caller who gives up does not wait for its end. .NET
    /// can let those for one name follow each other: one that is stuck then holds up the later ones too, until their callers give up.
    /// </summary>
    /// <exception cref="SocketException">It gave no host.</exception>
    /// <exception cref="ArgumentException">This is no host to connect to.</exception>
    /// <exception cref="OperationCanceledException">The caller gave up.</exception>
    private static Task<IPAddress[]> FindAsync(string host, CancellationToken stop)
    {
        Task<IPAddress[]> finding = Dns.GetHostAddressesAsync(host, stop);
        HubConnection.Observe(finding);
        return finding.WaitAsync(stop);
    }

    /// <summary>Agrees on the encryption. If anything here fails, the connection is closed.</summary>
    /// <exception cref="AuthenticationException">The two did not agree, or the certificate was refused.</exception>
    /// <exception cref="IOException">The connection broke.</exception>
    /// <exception cref="OperationCanceledException">The caller gave up.</exception>
    internal static async Task<Stream> EncryptAsync(
        Stream plain,
        SslClientAuthenticationOptions options,
        CancellationToken stop
    )
    {
        // Whoever closes this closes the connection: the plain stream, until there is an encrypted one that owns it.
        Stream open = plain;
        bool isDone = false;
        try
        {
#pragma warning disable CA2000, IDISP001 // The caller gets it. If there is no agreement, it is disposed of here.
            SslStream encrypted = new(plain, leaveInnerStreamOpen: false);
#pragma warning restore CA2000, IDISP001
            open = encrypted;
            await encrypted.AuthenticateAsClientAsync(options, stop).ConfigureAwait(false);
            isDone = true;
            return encrypted;
        }
        finally
        {
            if (!isDone)
            {
#pragma warning disable IDISP007 // The plain stream is handed over to this method, whatever comes of it.
                await open.DisposeAsync().ConfigureAwait(false);
#pragma warning restore IDISP007
            }
        }
    }

    /// <summary>
    /// Has the check of the certificate say what it has refused. .NET tells the reason as a value there alone, and everywhere else only in the
    /// text of an exception.
    /// </summary>
    private static void Note(SslClientAuthenticationOptions options, Action<CertificateRefusal> refused)
    {
        RemoteCertificateValidationCallback? check = options.RemoteCertificateValidationCallback;
        options.RemoteCertificateValidationCallback = (sender, certificate, chain, errors) =>
        {
            bool isAccepted = check is not null && check(sender, certificate, chain, errors);
            if (!isAccepted)
            {
                refused(ReasonOf(chain, errors));
            }
            return isAccepted;
        };
    }

    private static CertificateRefusal ReasonOf(X509Chain? chain, SslPolicyErrors errors) =>
        errors == SslPolicyErrors.RemoteCertificateChainErrors && CertificateCheck.IsOnlyIncomplete(chain?.ChainStatus)
            ? CertificateRefusal.PartMayBeMissing
            : CertificateRefusal.Refused;
}
