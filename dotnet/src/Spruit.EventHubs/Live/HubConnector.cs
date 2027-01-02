using Azure.Core;
using Spruit.EventHubs.Connecting;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tokens;

namespace Spruit.EventHubs.Live;

/// <summary>
/// Opens receivers at a real hub. Each one has a connection and a sign-in of its own, which end with it. So a connection that the caller avoids is never
/// used again.
/// </summary>
internal sealed class HubConnector : IHubConnector
{
    /// <summary>The number of the last connection of this process.</summary>
    private static long s_connections;

    private readonly TokenCredential _credential;
    private readonly IRetryStrategy _strategy;
    private readonly TimeProvider _clock;
    private readonly Func<string, CancellationToken, Task<HubStreamOpening>> _connect;

    /// <param name="credential">The program's. It stays the program's.</param>
    /// <param name="strategy">Is asked before each call of the credential, and for nothing else here.</param>
    /// <param name="clock">The clock.</param>
    public HubConnector(TokenCredential credential, IRetryStrategy strategy, TimeProvider clock)
        : this(credential, strategy, clock, ConnectAsync) { }

    /// <summary>For the tests: their hub is on this machine, and has no certificate.</summary>
    /// <param name="credential">The program's.</param>
    /// <param name="strategy">Is asked before each call of the credential.</param>
    /// <param name="clock">The clock.</param>
    /// <param name="connect">Gives the stream to the namespace with this host name.</param>
    internal HubConnector(
        TokenCredential credential,
        IRetryStrategy strategy,
        TimeProvider clock,
        Func<string, CancellationToken, Task<HubStreamOpening>> connect
    )
    {
        _credential = credential;
        _strategy = strategy;
        _clock = clock;
        _connect = connect;
    }

    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private static Task<HubStreamOpening> ConnectAsync(string host, CancellationToken stop) =>
        HubStream.OpenAsync(host, HubStream.Port, HubStream.CreateOptions(host), stop);

    /// <inheritdoc/>
    public async Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop)
    {
        HubSource source = HubSource.Of(request, out HubEnding? refusal);
        if (refusal is { } refused)
        {
            return new HubOpening(refused);
        }
        Opening opening = new(this, request, source);
        HubEnding ending;
        try
        {
            if (await opening.RunAsync(stop).ConfigureAwait(false) is not { } failed)
            {
                return new HubOpening(opening.Receiver!); // Without an ending, there is one.
            }
            ending = failed;
        }
#pragma warning disable CA1031 // No call here fails. An exception's text goes no further.
        catch (Exception failure)
#pragma warning restore CA1031
        {
            ending = opening.EndingOf(failure);
        }
        opening.Close();
        return new HubOpening(ending, opening.Thrown);
    }

    /// <summary>One opening, and all that it has opened by now.</summary>
    private sealed class Opening(HubConnector connector, ReceiverRequest request, HubSource source) : IOpeningTime
    {
        private HubStep _step = HubStep.SignIn;
        private long? _number;
        private HubSignIn? _signIn;
        private Task<HubStreamOpening>? _connecting;
        private Task<HubConnectionOpening>? _greeting;
        private HubConnection? _connection;

        /// <summary>A token is being fetched or handed over. A lack of memory there ends the read, and is no connection that broke.</summary>
        private bool _isAtTheToken;

        /// <summary>The receiver. Null until all before it is there.</summary>
        public HubReceiver? Receiver { get; private set; }

        /// <inheritdoc cref="HubOpening.Thrown"/>
        public RequestEnd? Thrown { get; private set; }

        /// <summary>The token comes first: a hub does not keep a connection for long on which nobody signs in.</summary>
        /// <returns>Why there is no open receiver. Null if there is one.</returns>
        /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
        public async Task<HubEnding?> RunAsync(CancellationToken stop)
        {
            _signIn = new HubSignIn(
                connector._credential,
                request.Hub,
                new StorageMemory(),
                connector._strategy,
                connector._clock
            );
            HubTokenUse use = new();
            _isAtTheToken = true;
            TokenFetch fetch = await _signIn.EnsureAsync(use, left: null, stop).ConfigureAwait(false);
            if (!fetch.IsThere)
            {
                // The fetch has settled already what counts if the caller gives up in the same moment.
                Thrown = fetch.End is { Reason: RequestEndReason.StrategyThrew } end ? end : null;
                return Ending(
                    fetch.LacksMemory ? HubEndingKind.TokenLacksMemory
                    : Thrown is null && stop.IsCancellationRequested ? HubEndingKind.GivenUp
                    : HubEndingKind.NoToken
                );
            }
            _isAtTheToken = false;
            if (await ConnectAsync(stop).ConfigureAwait(false) is { } none)
            {
                return none;
            }
            HubConnection connection = _connection!; // Without an ending, there is one.
            HubSeat seat = _signIn.On(connection, new HubTokenLink(connection, request.Namespace));
            _isAtTheToken = true;
            HubTokenResult result = await seat.SignInAsync(use, this, stop).ConfigureAwait(false);
            if (!result.IsTaken)
            {
                return result.Ending ?? Ending(HubEndingKind.TokenLacksMemory);
            }
            _isAtTheToken = false;
            _step = HubStep.OpeningLink;
            Receiver = new HubReceiver(connection, _signIn, seat, source, request.Limits, request.Epoch);
            return await Receiver.OpenAsync(stop).ConfigureAwait(false);
        }

        /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
        private async Task<HubEnding?> ConnectAsync(CancellationToken stop)
        {
            _step = HubStep.Name;
            _connecting = connector._connect(request.Namespace, stop);
            HubStreamOpening stream = await _connecting.ConfigureAwait(false);
            if (!stream.IsOpen)
            {
                return stream.Ending;
            }
            _step = HubStep.SignIn;
            long number = Interlocked.Increment(ref s_connections);
            _number = number;
            _greeting = HubConnection.OpenAsync(stream.Stream, request.Namespace, number, connector._clock, stop);
            HubConnectionOpening greeted = await _greeting.ConfigureAwait(false);
            _connection = greeted.Connection;
            return greeted.Ending;
        }

        private HubEnding Ending(HubEndingKind kind) => new(kind, _step, Connection: _number);

        /// <summary>What an exception means.</summary>
        public HubEnding EndingOf(Exception failure) =>
            Ending(
                !LackOfMemory.IsIn(failure) ? HubEndingKind.Other
                : _isAtTheToken ? HubEndingKind.TokenLacksMemory
                : HubEndingKind.ConnectionLacksMemory
            );

        /// <summary>
        /// Closes what has been opened. If memory was lacking just as a wait began, the step that it was for can go on. What comes of it is closed then.
        /// </summary>
        public void Close()
        {
            if (Receiver is not null)
            {
                Receiver.Close();
                return;
            }
            HubReceiver.CloseAll(receiving: null, _signIn, _connection);
            if (_connection is null && _greeting is { } greeting)
            {
                OnceOver(greeting, static late => HubReceiver.CloseAll(receiving: null, signIn: null, late.Connection));
            }
            else if (_greeting is null && _connecting is { } connecting)
            {
                OnceOver(connecting, static late => LeftBehind.Close(late.Stream ?? Stream.Null));
            }
        }

        private static void OnceOver<T>(Task<T> step, Action<T> close)
        {
            try
            {
                step.ConfigureAwait(false)
                    .GetAwaiter()
                    .UnsafeOnCompleted(() =>
                    {
                        if (step.IsCompletedSuccessfully)
                        {
#pragma warning disable VSTHRD002, Ex0100 // It is there already, so nobody waits, and this throws nothing.
                            close(step.Result);
#pragma warning restore VSTHRD002, Ex0100
                        }
                        else
                        {
                            LeftBehind.LookAt(step);
                        }
                    });
            }
            catch (Exception failure) when (LackOfMemory.IsIn(failure))
            {
                // The caller hears why the opening has failed, and not this.
            }
        }

        /// <summary>The caller's token is the opening's only limit, and it does not stand still.</summary>
        void IOpeningTime.StandStill() { }

        /// <summary>See <see cref="IOpeningTime.StandStill"/>.</summary>
        void IOpeningTime.GoOn() { }
    }
}
