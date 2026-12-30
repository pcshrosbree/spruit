using Shouldly;
using Xunit;

namespace Spruit.Samples.Tests;

/// <summary>
/// The README of a package shows a program and what it prints. Nothing else compiles that code, so a change of the library could make it
/// untrue without a word.
/// </summary>
public sealed class ReadmeTests
{
    [Theory]
    [InlineData("Spruit.EventHubs", 0, "Spruit.Samples.Readme", "Program.cs")]
    [InlineData("Spruit.Envelopes", 0, "Spruit.Samples.Envelopes", "Program.cs")]
    [InlineData("Spruit.Envelopes", 1, "Spruit.Samples.Envelopes.EventHubs", "ReadingSender.cs")]
    public async Task Example_InTheReadme_IsTheProgramThatRuns(string package, int at, string sample, string file) =>
        (await BlocksAsync(package, "csharp"))[at]
            .ShouldBe(await ReadAsync(package, file), $"change the README and samples/{sample}/{file} together");

    /// <summary>Each block of code needs a line in the test above.</summary>
    [Theory]
    [InlineData("Spruit.EventHubs", 1)]
    [InlineData("Spruit.Envelopes", 2)]
    public async Task Readme_BlocksOfCode_AreThoseThatAreCompared(string package, int count) =>
        (await BlocksAsync(package, "csharp")).Count.ShouldBe(count);

    [Theory]
    [InlineData("Spruit.EventHubs", "Spruit.Samples.Readme", "readings.avro")]
    [InlineData("Spruit.Envelopes", "Spruit.Samples.Envelopes", "numbered.avro")]
    public async Task Example_SoundFile_PrintsWhatTheReadmeShows(string package, string sample, string file)
    {
        (string output, string errors) = await RunAsync(sample, file, exitCode: 0);

        errors.ShouldBeEmpty();
        output.ShouldBe((await BlocksAsync(package, "text")).ShouldHaveSingleItem());
    }

    /// <summary>The comment in the example says so.</summary>
    [Fact]
    public async Task Example_CutFile_PrintsTheEventsBeforeTheFaultAndThrows()
    {
        string shown = (await BlocksAsync("Spruit.EventHubs", "text")).ShouldHaveSingleItem();

        (string output, string errors) = await RunAsync("Spruit.Samples.Readme", "readings-cut.avro", exitCode: null);

        output.ShouldBe(string.Join('\n', shown.Split('\n')[..4]) + "\n");
        errors.ShouldContain("Spruit.EventHubs.CaptureFormatException");
    }

    private static Task<(string Output, string Errors)> RunAsync(string sample, string file, int? exitCode) =>
        SampleProgram.RunAsync(sample, [Path.Combine(AppContext.BaseDirectory, "testdata", "samples", file)], exitCode);

    /// <summary>The README's blocks of this language. Each ends at a line that has the fence alone, as in Markdown.</summary>
    private static async Task<IReadOnlyList<string>> BlocksAsync(string package, string language)
    {
        string[] lines = (await ReadAsync(package, "README.md")).Split('\n');
        List<string> blocks = [];
        for (int at = 0; at < lines.Length; at++)
        {
            if (string.Equals(lines[at], $"```{language}", StringComparison.Ordinal))
            {
                int end = Array.IndexOf(lines, "```", at);
                end.ShouldBeGreaterThan(at + 1);
                blocks.Add(string.Concat(lines[(at + 1)..end].Select(line => $"{line}\n")));
                at = end;
            }
        }
        return blocks;
    }

    private static async Task<string> ReadAsync(string package, string name) =>
        (
            await File.ReadAllTextAsync(
                Path.Combine(AppContext.BaseDirectory, "readme", package, name),
                TestContext.Current.CancellationToken
            )
        ).ReplaceLineEndings("\n");
}
