using System.Net;
using System.Net.Http.Headers;
using Shouldly;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>What a place for faults costs a request for a part of a file (decision 0117, point 3).</summary>
[Collection(MeasuringTests.Name)]
public sealed class PartRequestAllocationTests
{
    private const int Count = 1_000;
    private static readonly byte[] s_bytes = new byte[Count];

    /// <summary>Answers at once with the bytes that are asked for, on the thread that asks.</summary>
    private sealed class AtOnce : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
#pragma warning disable CA2000 // Whoever gets the answer disposes of it.
            HttpResponseMessage answer = new(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(s_bytes) };
#pragma warning restore CA2000
            answer.Headers.ETag = new EntityTagHeaderValue("\"0x8D\"");
            answer.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, Count - 1, Count);
            return Task.FromResult(answer);
        }
    }

    /// <summary>Allows a second try at once.</summary>
    private sealed class Twice : IRetryStrategy
    {
        public TimeSpan? WaitBefore(RetryContext next) => next.FailedTries < 2 ? TimeSpan.Zero : null;
    }

    /// <summary>
    /// A layer that makes no fault costs a request two small objects at most: itself, and what decides. This is one part that comes in one read. One that refuses a try costs
    /// that try, and no event.
    /// </summary>
    [Fact]
    public async Task RunAsync_LayerThatMakesNoFault_CostsTheLayerAlone()
    {
        const int Rounds = 50;
        const int LayerAlone = 400;
        using AtOnce network = new();
        using HttpClient connection = StorageConnection.CreateClient(network);
        StorageContainer container = await SignedIn.ContainerAsync(
            new Uri("https://account.example/files"),
            connection
        );
        FilePart part = new(container.AddressOf("a.avro").ShouldNotBeNull(), "0x8D", Count, From: 0, Count);
        StorageMemory hub = new();
        Twice strategy = new();
        byte[] into = new byte[Count];
        void Run(Func<StorageWork<int>, IRequestWork<StorageAnswer<int>>>? around)
        {
            Task<PartResult> run = PartRequest.RunAsync(
                container,
                part,
                into,
                strategy,
                hub,
                limit: null,
                TimeProvider.System,
                CancellationToken.None,
                around
            );
            // On another thread, nobody would count it.
            run.IsCompletedSuccessfully.ShouldBeTrue();
#pragma warning disable VSTHRD002, CA1849, VSTHRD103 // It is over.
            run.Result.BytesFromTheStart.ShouldBe(Count);
#pragma warning restore VSTHRD002, CA1849, VSTHRD103
        }

        long without = Allocations.InRounds(Rounds, () => Run(around: null)) / Rounds;
        long off = Allocations.InRounds(Rounds, () => Run(work => new RequestFaultLayer<int>(work))) / Rounds;
        long refused =
            Allocations.InRounds(Rounds, () => Run(work => new RequestFaultLayer<int>(work, RequestFault.Refuse)))
            / Rounds;

        TestContext.Current.TestOutputHelper?.WriteLine($"bytes: {without}, {off}, {refused}");
        off.ShouldBeInRange(without, without + LayerAlone);
        refused.ShouldBeGreaterThan(off);
    }
}
