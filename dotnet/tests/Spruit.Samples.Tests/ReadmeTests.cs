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
    [InlineData("Spruit.EventHubs", "Spruit.Samples.Readme")]
    [InlineData("Spruit.Envelopes", "Spruit.Samples.Envelopes")]
    public async Task Example_InTheReadme_IsTheProgramThatRuns(string package, string sample) =>
        (await BlockAsync(package, "csharp")).ShouldBe(
            await ReadAsync(package, "Program.cs"),
            $"change the README and samples/{sample}/Program.cs together"
        );

    [Theory]
    [InlineData("Spruit.EventHubs", "Spruit.Samples.Readme", "readings.avro")]
    [InlineData("Spruit.Envelopes", "Spruit.Samples.Envelopes", "numbered.avro")]
    public async Task Example_SoundFile_PrintsWhatTheReadmeShows(string package, string sample, string file)
    {
        (string output, string errors) = await RunAsync(sample, file, exitCode: 0);

        errors.ShouldBeEmpty();
        output.ShouldBe(await BlockAsync(package, "text"));
    }

    /// <summary>The comment in the example says so.</summary>
    [Fact]
    public async Task Example_CutFile_PrintsTheEventsBeforeTheFaultAndThrows()
    {
        string shown = await BlockAsync("Spruit.EventHubs", "text");

        (string output, string errors) = await RunAsync("Spruit.Samples.Readme", "readings-cut.avro", exitCode: null);

        output.ShouldBe(string.Join('\n', shown.Split('\n')[..4]) + "\n");
        errors.ShouldContain("Spruit.EventHubs.CaptureFormatException");
    }

    private static Task<(string Output, string Errors)> RunAsync(string sample, string file, int? exitCode) =>
        SampleProgram.RunAsync(sample, [Path.Combine(AppContext.BaseDirectory, "testdata", "samples", file)], exitCode);

    /// <summary>The README's one block of this language. It ends at a line that has the fence alone, as in Markdown.</summary>
    private static async Task<string> BlockAsync(string package, string language)
    {
        string[] lines = (await ReadAsync(package, "README.md")).Split('\n');
        string opening = $"```{language}";
        lines
            .Count(line => string.Equals(line, opening, StringComparison.Ordinal))
            .ShouldBe(1, $"the README has to have one block of {language}");
        int start = Array.IndexOf(lines, opening) + 1;
        int end = Array.IndexOf(lines, "```", start);
        end.ShouldBeGreaterThan(start);
        return string.Concat(lines[start..end].Select(line => $"{line}\n"));
    }

    private static async Task<string> ReadAsync(string package, string name) =>
        (
            await File.ReadAllTextAsync(
                Path.Combine(AppContext.BaseDirectory, "readme", package, name),
                TestContext.Current.CancellationToken
            )
        ).ReplaceLineEndings("\n");
}
