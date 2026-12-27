using System.Diagnostics;
using Shouldly;
using Xunit;

namespace Spruit.Samples.Tests;

/// <summary>Runs a sample's project as a program of its own.</summary>
internal static class SampleProgram
{
    /// <summary>
    /// Runs it to its end, and gives what it wrote to its output and to its error stream.
    /// </summary>
    /// <param name="name">The project's name.</param>
    /// <param name="arguments">What the program gets.</param>
    /// <param name="exitCode">
    /// The expected exit code. Pass null to accept any nonzero exit code, because the exit code for an unhandled exception depends on
    /// the system.
    /// </param>
    public static async Task<(string Output, string Errors)> RunAsync(string name, string[] arguments, int? exitCode)
    {
        ProcessStartInfo start = new("dotnet", [Path.Combine(AppContext.BaseDirectory, $"{name}.dll"), .. arguments])
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using Process? started = Process.Start(start);
        Process process = started.ShouldNotBeNull();
        Task<string> output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> errors = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        try
        {
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            // After a cancellation, the program would go on, perhaps with the file open.
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }

        if (exitCode is int code)
        {
            process.ExitCode.ShouldBe(code, await errors);
        }
        else
        {
            process.ExitCode.ShouldNotBe(0);
        }

        return ((await output).ReplaceLineEndings("\n"), (await errors).ReplaceLineEndings("\n"));
    }
}
