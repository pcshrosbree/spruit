using System.Text.Json;
using System.Text.Json.Serialization;

namespace Spruit.Spikes.LoadGenerator;

/// <summary>
/// What a run sent, and where. Accepted events are the contiguous indexes FirstIndex..LastIndex.
/// Verification is the <see cref="LoadVerification"/> status; when it is <c>sent</c>, the load lies in
/// ExpectedFirstSequence..ExpectedLastSequence. The in-doubt indexes are a batch whose send began and
/// did not finish: the service may or may not have stored them. Seed, GenerationRule, BodyBytes and an
/// index are all that is needed to make an event again.
/// </summary>
internal sealed record LoadManifest(
    string Schema,
    long Seed,
    int GenerationRule,
    int BodyBytes,
    long Requested,
    long Accepted,
    long? FirstIndex,
    long? LastIndex,
    long? InDoubtFirstIndex,
    long? InDoubtLastIndex,
    string Namespace,
    string Hub,
    string Partition,
    long? LastSequenceBefore,
    long? LastSequenceAfter,
    string? LookupFailure,
    string Verification,
    long? ExpectedFirstSequence,
    long? ExpectedLastSequence,
    string? StopReason,
    DateTimeOffset? Expires,
    DateTimeOffset Started,
    DateTimeOffset Finished,
    IReadOnlyList<string> CommandLine,
    IReadOnlyDictionary<string, string> Versions
)
{
    public const string CurrentSchema = "spruit-load-manifest-1";

    public string ToJson() => JsonSerializer.Serialize(this, ManifestJson.Default.LoadManifest);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(LoadManifest))]
internal sealed partial class ManifestJson : JsonSerializerContext;
