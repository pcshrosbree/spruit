using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Framing;
using Microsoft.Azure.Amqp.Sasl;
using Microsoft.Azure.Amqp.Transport;
using Spruit.EventHubs.Connecting;
using Spruit.EventHubs.Retries;
using CloseCommand = Microsoft.Azure.Amqp.Framing.Close;
using OpenCommand = Microsoft.Azure.Amqp.Framing.Open;

namespace Spruit.EventHubs.Live;

/// <summary>What came of greeting a hub: a connection, or the reason why there is none.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct HubConnectionOpening
{
    /// <summary>It is open.</summary>
    public HubConnectionOpening(HubConnection connection) => Connection = connection;

    /// <summary>It is not.</summary>
    public HubConnectionOpening(HubEnding ending) => Ending = ending;

    /// <summary>The connection, or null. Whoever gets it closes it.</summary>
    public HubConnection? Connection { get; }

    /// <summary>Why there is none, or null.</summary>
    public HubEnding? Ending { get; }

    /// <summary>Whether it is open.</summary>
    [MemberNotNullWhen(true, nameof(Connection))]
    [MemberNotNullWhen(false, nameof(Ending))]
    public bool IsOpen => Connection is not null;
}

/// <summary>Why a connection is over. How far whoever uses it had got, only they know.</summary>
/// <param name="Kind">Why.</param>
/// <param name="Condition">What the hub said, if the hub ended it and said something.</param>
/// <param name="Lack">For <see cref="HubEndingKind.ConnectionLacksMemory"/>, what whoever opens the connection gets. Otherwise null.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct HubConnectionEnd(
    HubEndingKind Kind,
    HubCondition Condition = HubCondition.None,
    OutOfMemoryException? Lack = null
);

/// <summary>
/// An AMQP connection to a namespace, on a stream from <see cref="HubStream"/>. It knows nothing of tokens, of who shares it, or of another try.
/// </summary>
/// <remarks>
/// Several things can end it at the same time. Whoever learns of an end first says so, at that moment, and nothing that comes later changes it.
/// </remarks>
internal sealed class HubConnection : IAsyncDisposable
{
    /// <summary>
    /// The hub is asked to send something at least this often. It is half of <see cref="HubSilence.Limit"/>, so that one sign of life can come
    /// late.
    /// </summary>
    public static readonly TimeSpan SignOfLife = TimeSpan.FromSeconds(60);

    /// <summary>The largest frame that Spruit takes. The library refuses a larger one by its length, before it makes room for it.</summary>
    public const uint LargestFrame = 64 * 1024;

    /// <summary>So long a close waits for the hub's answer.</summary>
    public static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(5);

    /// <summary>The way to log in that says: the token comes later. Azure's own client uses it too.</summary>
    private const string Mechanism = "MSSBCBS";

    private readonly Stream _stream;
    private readonly HubSilence _silence;
    private readonly TimeProvider _clock;
    private readonly TaskCompletionSource<HubConnectionEnd> _ended = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
#pragma warning disable CA2201 // It stands for one that is only inside another exception. When it is needed, there may be no memory for it.
    private readonly OutOfMemoryException _lack = new();
#pragma warning restore CA2201
    private Greeted? _connection;

    private HubConnection(Stream stream, long number, TimeProvider clock)
    {
        _stream = stream;
        _clock = clock;
        Number = number;
        _silence = new HubSilence(clock, () => EndAndClose(HubEndingKind.ConnectionFailed));
    }

    /// <summary>Its number in this process. See <see cref="IHubReceiver.Connection"/>.</summary>
    public long Number { get; }

    /// <summary>
    /// Ends when the connection does, and says why. The task does not fail. After a close from this side it ends too, and then says nothing
    /// that counts.
    /// </summary>
#pragma warning disable VSTHRD003 // It needs no thread of whoever waits: the library's reading ends it.
    public Task<HubConnectionEnd> Ended => _ended.Task;
#pragma warning restore VSTHRD003

    /// <summary>Why it is over, or null while it is not. This is there before the library hears of the end.</summary>
#pragma warning disable VSTHRD002, Ex0101 // It is there already, so nobody waits, and the task never fails.
    public HubConnectionEnd? HowItEnded => _ended.Task.IsCompleted ? _ended.Task.GetAwaiter().GetResult() : null;
#pragma warning restore VSTHRD002, Ex0101

    /// <summary>
    /// Greets the hub on a stream. If that fails, there is an ending, and the stream is closed. The task fails for a lack of memory, and if the clock's timer can't be let
    /// go of or the library can't abort its connection.
    /// </summary>
    /// <param name="stream">The connection. It belongs to what comes of this.</param>
    /// <param name="hostName">The namespace's own host name, also if the stream goes to another host.</param>
    /// <param name="number">Its number in this process.</param>
    /// <param name="clock">The clock, for the silence.</param>
    /// <param name="stop">Fires when the caller gives up. It is the only limit, beside the silence.</param>
    /// <param name="signOfLife">
    /// How often the hub is asked to send something: <see cref="SignOfLife"/>, but for the test that shows that the library does not end a
    /// connection by it.
    /// </param>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    public static async Task<HubConnectionOpening> OpenAsync(
        Stream stream,
        string hostName,
        long number,
        TimeProvider clock,
        CancellationToken stop,
        TimeSpan? signOfLife = null
    )
    {
        HubConnection? opening = null;
        bool isOpen = false;
        bool isClosed = false;
        try
        {
#pragma warning disable CA2000, IDISP001 // The caller gets it. If the greeting fails, it is closed here.
            opening = new HubConnection(stream, number, clock);
#pragma warning restore CA2000, IDISP001
            // The library does not get the token: while bytes keep coming, it can go on reading without a look at it.
            CancellationTokenRegistration givingUp = stop.UnsafeRegister(
                static state => ((HubConnection)state!).EndAndClose(HubEndingKind.GivenUp), // It gets the connection.
                opening
            );
            await using (givingUp.ConfigureAwait(false))
            {
                await opening.GreetAsync(hostName, signOfLife ?? SignOfLife).ConfigureAwait(false);
            }
            // Something else that waits for the same token can hold up the call from it, and then it does not come any more.
            if (stop.IsCancellationRequested)
            {
                opening.End(HubEndingKind.GivenUp);
            }
            isOpen = !opening.Ended.IsCompleted;
        }
#pragma warning disable CA1031 // The library reads the hub's bytes here, and does not say which exceptions it throws at those that are wrong.
        catch (Exception failure) when (!LackOfMemory.IsIn(failure))
        {
            opening?.End(KindOf(failure));
        }
        catch (Exception lack)
#pragma warning restore CA1031
        {
            // If memory is lacking just as this method begins to wait, the finally below may not run, and the greeting may go on. It must not leave a connection behind.
            isClosed = true;
            CloseNow(opening, stream, lack);
            if (opening is null)
            {
#pragma warning disable CA2201, MA0012 // Another exception around the runtime's own one can hold any text, so it goes no further.
                throw lack as OutOfMemoryException ?? new OutOfMemoryException();
#pragma warning restore CA2201, MA0012
            }
            // Below, it comes out, unless something else had ended the connection before.
        }
        finally
        {
            if (!isOpen && !isClosed)
            {
                CloseNow(opening, stream);
            }
        }
        if (isOpen && opening is not null)
        {
            return new HubConnectionOpening(opening);
        }
        HubConnectionEnd end = opening is null
            ? new HubConnectionEnd(HubEndingKind.Other) // The clock gave no timer.
            : await opening.Ended.ConfigureAwait(false);
        if (end.Lack is not null)
        {
            ExceptionDispatchInfo.Throw(end.Lack);
        }
        return new HubConnectionOpening(new HubEnding(end.Kind, HubStep.SignIn, end.Condition, number));
    }

    /// <summary>Closes what there is of a connection that nobody gets.</summary>
    private static void CloseNow(HubConnection? opening, Stream stream, Exception? lack = null)
    {
        try
        {
            if (lack is not null)
            {
                // Whoever calls this has asked the exception already. Another look could find something else.
                opening?.End(HubEndingKind.ConnectionLacksMemory, lack: opening.OwnOf(lack));
            }
        }
        finally
        {
            // This closes the stream too, also if it fails.
            opening?.Abort();
            LeftBehind.Close(stream);
        }
    }

    /// <summary>Logs in without a token, and opens the connection. It comes back too if the connection has ended meanwhile.</summary>
    private async Task GreetAsync(string hostName, TimeSpan signOfLife)
    {
        AmqpVersion version = new(1, 0, 0);
        SaslTransportProvider login = new() { Versions = { version } };
        login.AddHandler(new SaslAnonymousHandler(Mechanism));
        AmqpSettings settings = new()
        {
            TransportProviders =
            {
                login,
                new AmqpTransportProvider { Versions = { version } },
            },
        };
#pragma warning disable CA2000 // It closes the stream and nothing else, and the stream is closed here.
        HubTransport plain = new(_stream, _silence, HasBroken);
#pragma warning restore CA2000
        AmqpTransportInitiator initiator = new(settings, new HubTransportSettings(plain));
        Task<TransportBase> loggingIn = initiator.ConnectAsync(CancellationToken.None);
        if (!await IsFirstAsync(loggingIn).ConfigureAwait(false))
        {
            return;
        }
        AmqpConnectionSettings open = new()
        {
            ContainerId = Guid.NewGuid().ToString(),
            HostName = hostName,
            MaxFrameSize = LargestFrame,
            // The library tells the hub half of this.
            IdleTimeOut = (uint)signOfLife.TotalMilliseconds * 2,
            // The caller's token and the silence are the only limits. The library's go by the machine's clock.
            OperationTimeout = TimeSpan.MaxValue,
        };
        Greeted connection = new(this, await loggingIn.ConfigureAwait(false), settings, open);
        _connection = connection;
        await IsFirstAsync(connection.OpenAsync(CancellationToken.None)).ConfigureAwait(false);
    }

    /// <summary>A session that nobody has opened yet. It ends with the connection.</summary>
    /// <exception cref="InvalidOperationException">The connection is not open.</exception>
    public AmqpSession NewSession() =>
        (_connection ?? throw new InvalidOperationException("The connection is not open.")).CreateSession(
            new AmqpSessionSettings()
        );

    /// <summary>Waits until a step of the greeting is done, or the connection is over.</summary>
    /// <returns>Whether the step was done first. If it has failed, this fails too.</returns>
    private async Task<bool> IsFirstAsync(Task step)
    {
        LeftBehind.Observe(step);
#pragma warning disable VSTHRD003 // None of them needs the caller's thread.
        bool isFirst = await Task.WhenAny(step, _ended.Task).ConfigureAwait(false) == step;
        if (isFirst)
        {
            await step.ConfigureAwait(false);
        }
#pragma warning restore VSTHRD003
        return isFirst;
    }

    /// <summary>The first call says why the connection is over. Each later one changes nothing.</summary>
    /// <param name="kind">Why.</param>
    /// <param name="said">What the hub itself has said, and nothing that the library has found.</param>
    /// <param name="lack">The lack of memory that is the reason, or null.</param>
    private void End(HubEndingKind kind, HubCondition said = HubCondition.None, OutOfMemoryException? lack = null) =>
        _ended.TrySetResult(new HubConnectionEnd(kind, said, lack));

    /// <summary>The library has ended with this.</summary>
    /// <param name="failure">It, or null.</param>
    /// <param name="otherwise">What it means if memory was not lacking. Null if the exception says it.</param>
    private void EndBy(Exception? failure, HubEndingKind? otherwise = null)
    {
        OutOfMemoryException? lack = LackIn(failure);
        End(lack is null ? otherwise ?? KindOf(failure) : HubEndingKind.ConnectionLacksMemory, lack: lack);
    }

    /// <summary>
    /// The lack of memory in this, or null if there is none. Another exception around it can hold any text, and several reads can hear of the end. So the
    /// connection's own one goes to them then.
    /// </summary>
    private OutOfMemoryException? LackIn(Exception? failure) =>
        failure is not null && LackOfMemory.IsIn(failure) ? OwnOf(failure) : null;

    private OutOfMemoryException OwnOf(Exception? failure) => failure as OutOfMemoryException ?? _lack;

    /// <summary>Nobody can say whether a read or a write is over. So the connection ends, and closes.</summary>
    /// <param name="failure">What has failed, or null.</param>
    /// <param name="lacksMemory">It is a lack of memory. Whoever found it has looked, and nobody looks again.</param>
    private void HasBroken(Exception? failure, bool lacksMemory)
    {
        if (lacksMemory)
        {
            EndAndClose(HubEndingKind.ConnectionLacksMemory, OwnOf(failure));
        }
        else
        {
            EndAndClose(HubEndingKind.ConnectionFailed);
        }
    }

    /// <summary>Ends it from this side. What waits for bytes then ends too.</summary>
    private void EndAndClose(HubEndingKind kind, OutOfMemoryException? lack = null)
    {
        try
        {
            End(kind, lack: lack);
        }
        finally
        {
            LeftBehind.Close(_stream);
        }
    }

    /// <summary>What it means if the library ends with this, and the hub has said nothing.</summary>
    private static HubEndingKind KindOf(Exception? failure) =>
        failure switch
        {
            null or IOException or SocketException or ObjectDisposedException or OperationCanceledException =>
                HubEndingKind.ConnectionFailed,
            // So the library calls it if the other side has hung up without a word.
            AmqpException { Error.Condition: var made } when made.Equals(AmqpErrorCode.ConnectionForced) =>
                HubEndingKind.ConnectionFailed,
            // The hub did not let it log in. No token has been asked for yet, so it says nothing about one or about a right.
            UnauthorizedAccessException => HubEndingKind.Other,
            _ => HubEndingKind.BadAnswer,
        };

    /// <summary>What it means that the hub ends a whole connection with this, or a link that is not a receiver's.</summary>
    internal static HubEndingKind KindOf(HubCondition condition) =>
        condition switch
        {
            HubCondition.None => HubEndingKind.ClosedWithoutError,
            HubCondition.ConnectionForced => HubEndingKind.ConnectionFailed,
            HubCondition.UnauthorizedAccess => HubEndingKind.RightRefused,
            HubCondition.NotFound => HubEndingKind.NotFound,
            HubCondition.ServerBusy => HubEndingKind.Busy,
            _ => HubEndingKind.Other,
        };

    /// <summary>
    /// Tells the hub that it is over, waits a moment for its answer, and closes the connection. If that has ended already, there is nobody to
    /// tell, and it is closed at once.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        bool isClosed = false;
        try
        {
            if (_connection is { } connection && !_ended.Task.IsCompleted)
            {
                Task closing = connection.CloseAsync(CancellationToken.None);
                LeftBehind.Observe(closing);
                // If the connection breaks meanwhile, the library may never hear of it.
                await Task.WhenAny(closing, _ended.Task).WaitAsync(CloseLimit, _clock).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // The hub does not answer, or the connection is broken. It is closed in any case, and nobody asks why.
        catch (Exception failure) when (failure is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            // It sees the connection close.
        }
        catch (OutOfMemoryException)
        {
            // If memory is lacking just as this method begins to wait, the finally below may not run.
            isClosed = true;
            Abort();
            throw;
        }
        finally
        {
            if (!isClosed)
            {
                Abort();
            }
        }
    }

    /// <summary>
    /// Closes the connection without telling the hub. It tries to let go of the timer for the silence, to abort the library's connection if there is one, and to
    /// close the stream, each of them even if an earlier step fails. If one of the first two throws, the caller gets that exception, and if both do, the second
    /// one. Exceptions from closing the stream are ignored.
    /// </summary>
    private void Abort()
    {
        try
        {
            _silence.Dispose();
        }
        finally
        {
            try
            {
                _connection?.Abort();
            }
            finally
            {
                LeftBehind.Close(_stream);
            }
        }
    }

    /// <summary>
    /// The library's connection, which tells us at once what it gets from the hub. Afterwards the two can't be told apart: the library gives
    /// what it has found itself in the same form, and also with the same conditions, as what the hub has sent. And a later failure takes the
    /// place of an earlier one.
    /// </summary>
    private sealed class Greeted : AmqpConnection, IAmqpUsageMeter
    {
        private const string OpenError = "com.microsoft:open-error";
        private const ulong OpenCode = 0x10;
        private const ulong CloseCode = 0x18;

        private readonly HubConnection _owner;

        /// <summary>The frame that the library reads now.</summary>
        private ArraySegment<byte> _frame;

        public Greeted(HubConnection owner, TransportBase transport, AmqpSettings settings, AmqpConnectionSettings open)
            : base(transport, settings, open)
        {
            _owner = owner;
            UsageMeter = this;
            // The hub has been told. Without this, the library would look for silence too, by the machine's clock. Its own signs of life to the
            // hub go on.
            Opening += (_, _) => open.IdleTimeOut = null;
        }

        private void HasSaid(Error? error)
        {
            HubCondition said = HubConditions.Of(error);
            _owner.End(KindOf(said), said);
        }

        /// <summary>The hub says which protocol it speaks. If that is another one, the library reads on before it says so.</summary>
        protected override void OnProtocolHeader(ProtocolHeader header)
        {
            if (!header.Equals(ProtocolHeader.Amqp100))
            {
                _owner.End(HubEndingKind.BadAnswer);
            }
            base.OnProtocolHeader(header);
        }

        /// <inheritdoc/>
        protected override void OnFrameBuffer(ByteBuffer buffer)
        {
            _frame = new ArraySegment<byte>(buffer.Buffer, buffer.Offset, buffer.Length);
            try
            {
                base.OnFrameBuffer(buffer);
            }
            catch (Exception failure) when (HasBroken(failure))
            {
                // Never: the library has to hear of it too.
                throw;
            }
        }

        /// <summary>
        /// The library begins to close. If it has a reason of its own, that comes before the hub's answer to its goodbye. After a goodbye of Spruit's own there is none.
        /// </summary>
        protected override bool CloseInternal()
        {
            bool isClosed;
            try
            {
                if (TerminalException is { } reason)
                {
                    _owner.EndBy(reason);
                }
            }
            finally
            {
                // Memory can be lacking to tell the end. The library does its part all the same.
                isClosed = base.CloseInternal();
            }
            return isClosed;
        }

        /// <summary>The library gives up. What it gives as the reason can change while it does.</summary>
        protected override void AbortInternal()
        {
            try
            {
                _owner.EndBy(TerminalException);
            }
            finally
            {
                base.AbortInternal();
            }
        }

        /// <summary>The library can't go on after this frame.</summary>
        /// <returns>False, so that the exception goes on as if nobody had seen it.</returns>
        private bool HasBroken(Exception failure)
        {
            _owner.EndBy(failure, HubEndingKind.BadAnswer);
            return false;
        }

        /// <summary>The library has read a frame, and has not acted on it yet.</summary>
        /// <exception cref="InvalidDataException">
        /// The hub has taken back a message. The connection ends with that, as with a bad frame, and nobody acts on this one. So nothing of the message goes on, also if the
        /// connection was over before for another reason.
        /// </exception>
        /// <exception cref="MessageFormatException">It can't be told where a field of the frame ends.</exception>
        void IAmqpUsageMeter.OnRead(AmqpConnection connection, ulong frameCode, int numberOfBytes)
        {
            if (frameCode is TransferFrame.Code && TransferFrame.IsAborted(_frame))
            {
                throw new InvalidDataException("The hub has taken back a message that it had begun to send.");
            }
            if (frameCode is not (OpenCode or CloseCode))
            {
                return;
            }
            using Frame frame = new();
#pragma warning disable CA2000, IDISP004 // It only shows the frame's bytes, which belong to the library.
            frame.Decode(new ByteBuffer(_frame.Array, _frame.Offset, _frame.Count));
#pragma warning restore CA2000, IDISP004
            if (frame.Command is CloseCommand close)
            {
                HasSaid(close.Error);
            }
            else if (frame.Command is OpenCommand open)
            {
                Hear(open);
            }
        }

        /// <summary>The hub's greeting can hold the reason why it ends the connection at once.</summary>
        private void Hear(OpenCommand open)
        {
            if (open.Properties is { } properties && properties.TryGetValue(OpenError, out Error error))
            {
                HasSaid(error);
            }
            else if (open.IdleTimeOut is > 0 and { } often && often < Settings.MinIdleTimeout)
            {
                // It wants to hear from us more often than the library allows, which then reads on before it says so.
                _owner.End(HubEndingKind.BadAnswer);
            }
        }

        /// <summary>Not needed.</summary>
        void IAmqpUsageMeter.OnWrite(AmqpConnection connection, ulong frameCode, int numberOfBytes) { }

        /// <summary>Not needed.</summary>
        void ITransportMonitor.OnTransportWrite(int bufferSize, int writeSize, long queueSize, long latencyTicks) { }

        /// <summary>Not needed.</summary>
        void ITransportMonitor.OnTransportRead(int bufferSize, int readSize, int cacheHits, long latencyTicks) { }
    }
}
