using Shouldly;
using Xunit;

namespace Spruit.Docs.Tests;

/// <summary>
/// urls.txt lists the URLs check-site.mjs requires the built site to serve. It must keep every URL
/// the site first published (listed here, so that removing one also means editing this test), and
/// it must list the URL of every page now in the build, so that a new page joins it. A later
/// page's URL is protected only while its page exists: deleting the page and its line together
/// passes.
/// </summary>
public sealed class UrlInventoryTests
{
    /// <summary>The site's first pages, and the rustdoc pages of the first two crates.</summary>
    private static readonly string[] s_firstUrls =
    [
        "404.html",
        "api/index.html",
        "api/rust/spruit_core/index.html",
        "api/rust/spruit_eventhubs/index.html",
        "concepts/README.html",
        "concepts/architecture.html",
        "concepts/coordination.html",
        "concepts/dotnet.html",
        "concepts/groups-and-merge.html",
        "concepts/invariants.html",
        "concepts/other-brokers.html",
        "concepts/overview.html",
        "concepts/performance.html",
        "concepts/platform-facts.html",
        "concepts/reader.html",
        "concepts/rust.html",
        "concepts/testing-strategy.html",
        "decisions/0001-record-decisions.html",
        "decisions/0002-single-repository.html",
        "decisions/0003-licensing.html",
        "decisions/0004-conventions.html",
        "decisions/0005-dotnet-sdk-and-targets.html",
        "decisions/0006-rust-toolchain-and-msrv.html",
        "decisions/0007-connector-interface-stays-internal.html",
        "decisions/0008-pull-based-primary-api.html",
        "decisions/0009-rust-output-is-columnar.html",
        "decisions/0010-amqp-transport.html",
        "decisions/0011-rust-runtime-and-credentials.html",
        "decisions/0012-hand-written-avro-decoder.html",
        "decisions/0013-mixed-broker-groups-through-connectors.html",
        "decisions/0014-chained-sources-not-precluded.html",
        "decisions/0015-fsharp-package-priorities.html",
        "decisions/0016-groups-are-the-unit-of-assignment.html",
        "decisions/0017-checkpoints-per-partition-committed-per-group.html",
        "decisions/0018-dotnet-amqp-transport-microsoft-azure-amqp.html",
        "decisions/0019-event-fidelity-across-capture-and-the-hub.html",
        "decisions/README.html",
        "guide/index.html",
        "index.html",
        "specification/README.html",
    ];

    [Fact]
    public void UrlsTxt_EveryFirstUrlAndEveryPage_Listed()
    {
        var site = Site.Instance;
        var lines = File.ReadAllLines(Path.Combine(site.Folder, "urls.txt"));
        var listed = lines.Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var problems = new List<string>();
        problems.AddRange(
            s_firstUrls
                .Where(u => !listed.Contains(u, StringComparer.Ordinal))
                .Select(u => $"{u} (a first URL) is missing from urls.txt")
        );
        problems.AddRange(
            site.Pages.Where(p => !listed.Contains(p.Value, StringComparer.Ordinal))
                .Select(p => $"{p.Value} (the page {Site.Relative(site.Folder, p.Key)}) is missing from urls.txt")
        );
        problems.AddRange(
            listed
                .GroupBy(u => u, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .Select(g => $"{g.Key} is in urls.txt {g.Count()} times")
        );
        problems.AddRange(
            listed
                .Where(u =>
                    u.StartsWith('/')
                    || u.Contains("://", StringComparison.Ordinal)
                    || u.Contains(' ', StringComparison.Ordinal)
                )
                .Select(u => $"{u} is not a URL relative to the site's root")
        );
        problems.ShouldBeEmpty();
    }
}
