// Fuzzes the .NET decoders of Capture files, of live messages, of a hub's answers and of the fields of numbered events, on Linux.
// The just recipe dotnet-fuzz runs it; from the repository root:
//
//   dotnet run --file tools/fuzz-dotnet.cs -- build                 the targets, the fuzzer and the first inputs
//   dotnet run --file tools/fuzz-dotnet.cs -- run TARGET SECONDS    one target: answer, blocks, envelope, header or message
//
// `build` needs clang, and SharpFuzz's command from `dotnet tool restore`, which the recipe runs first. Both commands work in the same folder, so run one at a
// time in a checkout.
//
// Everything lands in dotnet/fuzz/Spruit.EventHubs.Fuzz/bin/fuzz. The inputs that reached something new stay in corpus/ there
// from run to run, and an input that broke the target is a file in crashes/. Such an input can show a fault that is not
// mended yet, so SECURITY.md says where to report it.
//
// The fuzzer is libFuzzer, which comes with clang. SharpFuzz changes copies of Spruit.EventHubs and
// Spruit.Envelopes, so that libFuzzer sees which of their code an input reaches. libfuzzer-dotnet, a small C++ program (MIT), connects the two. It is built from its source at one commit,
// which `build` downloads and checks; `run` needs no network.
//
// It exits 0 on success, 1 on a failure and 2 on a usage error; a step that stops at a failing tool, or at an input that
// broke the target, exits with that tool's code.

#:property TreatWarningsAsErrors=true

using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

return Fuzz.Run(args);

internal static class Fuzz
{
    private const string Usage =
        "usage: dotnet run --file tools/fuzz-dotnet.cs -- <build | run <answer | blocks | envelope | header | message> SECONDS>";

    private const string Project = "dotnet/fuzz/Spruit.EventHubs.Fuzz";
    private const string Output = Project + "/bin/fuzz";
    private const string ProgramFolder = Output + "/program";
    private const string ProgramName = "Spruit.EventHubs.Fuzz.dll";
    private const string Program = ProgramFolder + "/" + ProgramName;
    private const string Fuzzer = Output + "/libfuzzer-dotnet";

    private const string FuzzerSource =
        "https://raw.githubusercontent.com/Metalnem/libfuzzer-dotnet/bd39d4e88d715ab460a929943645be2a186cde52/libfuzzer-dotnet.cc";
    private const string FuzzerSha256 = "90f019e2e9ad3a0b93c7ecc2c5afb2fbfc8b5aab6aac51c7e0d349ec79354f36";

    // The longest input. libfuzzer-dotnet takes up to 1 MiB, and short ones are quicker.
    private const int MaxInputBytes = 64 * 1024;

    // An input that takes longer counts as one that never ends.
    private const int InputSeconds = 10;

    public static int Run(string[] args)
    {
        try
        {
            Directory.SetCurrentDirectory(RepositoryRoot());
            return args switch
            {
                ["build"] => Build(),
                ["run", "answer" or "blocks" or "envelope" or "header" or "message", string seconds]
                    when int.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out int count)
                        && count > 0 => RunTarget(args[1], count),
                _ => UsageError(),
            };
        }
        // The program's top: any failure, such as a missing tool, is reported in one line and fails the run.
        catch (Exception e)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            return 1;
        }
    }

    private static int UsageError()
    {
        Console.Error.WriteLine(Usage);
        return 2;
    }

    private static int Build()
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("the .NET fuzz targets run on Linux only");
        }
        // The program gets its own name when it is complete. With an assembly that SharpFuzz has not changed, the fuzzer
        // would run without seeing any code, and would not say so.
        const string Unfinished = Output + "/unfinished";
        // It is the first to go: a clean-up that breaks off must not leave a program that seems complete.
        if (File.Exists(Program))
        {
            File.Delete(Program);
        }
        Clear(ProgramFolder);
        Clear(Unfinished);
        Clear(Output + "/seeds");
        FetchFuzzerSource(Fuzzer + ".cc");
        // The seeds come before the change: without the fuzzer, the changed assembly has no memory to count in.
        int code = FirstFailure(
            () => Tool("clang", ["-O2", "-fsanitize=fuzzer", Fuzzer + ".cc", "-o", Fuzzer]),
            () => Tool("dotnet", ["publish", Project, "-c", "Release", "-f", "net11.0", "-o", Unfinished]),
            () => Tool("dotnet", ["exec", Unfinished + "/" + ProgramName, "seeds", "testdata", Output + "/seeds"]),
            () => Tool("dotnet", ["tool", "run", "sharpfuzz", Unfinished + "/Spruit.EventHubs.dll"]),
            () => Tool("dotnet", ["tool", "run", "sharpfuzz", Unfinished + "/Spruit.Envelopes.dll"])
        );
        if (code == 0)
        {
            Directory.Move(Unfinished, ProgramFolder);
        }
        return code;
    }

    private static int RunTarget(string target, int seconds)
    {
        if (!File.Exists(Fuzzer) || !File.Exists(Program))
        {
            throw new InvalidOperationException("the targets are not built: run this program with `build` first");
        }
        string corpus = Directory.CreateDirectory($"{Output}/corpus/{target}").FullName;
        string crashes = Directory.CreateDirectory(Output + "/crashes").FullName;
        int code = Tool(
            Fuzzer,
            [
                $"-max_total_time={seconds}",
                $"-timeout={InputSeconds}",
                $"-max_len={MaxInputBytes}",
                $"-dict={Output}/seeds/{target}.dict",
                $"-artifact_prefix={crashes}/{target}-",
                "-print_final_stats=1",
                "--target_path=dotnet",
                $"--target_arg={Program}",
                corpus,
                $"{Output}/seeds/{target}",
            ],
            target
        );
        if (code != 0)
        {
            Console.Error.WriteLine(
                $"error: the target {target} failed. If the lines above name a file in {crashes}, this runs it again:\n"
                    + $"  SPRUIT_FUZZ_TARGET={target} dotnet {Program} FILE"
            );
        }
        return code;
    }

    private static void FetchFuzzerSource(string path)
    {
        if (!File.Exists(path) || Sha256(File.ReadAllBytes(path)) != FuzzerSha256)
        {
            using var client = new HttpClient();
            byte[] source = client.GetByteArrayAsync(new Uri(FuzzerSource)).GetAwaiter().GetResult();
            if (Sha256(source) != FuzzerSha256)
            {
                throw new InvalidDataException($"{FuzzerSource} is not the file that this program expects");
            }
            Directory.CreateDirectory(Output);
            File.WriteAllBytes(path, source);
        }
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static void Clear(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // Runs the steps in order, up to the first that fails.
    private static int FirstFailure(params Func<int>[] steps) =>
        steps.Select(step => step()).FirstOrDefault(code => code != 0);

    // Runs a program with this one's standard streams, and returns its exit code. `target` is for the fuzz program.
    private static int Tool(string name, IEnumerable<string> arguments, string? target = null)
    {
        var start = new ProcessStartInfo(name, arguments) { UseShellExecute = false };
        start.Environment["SPRUIT_FUZZ_TARGET"] = target;
        using Process process = Process.Start(start) ?? throw new InvalidOperationException($"could not start {name}");
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            Console.Error.WriteLine($"error: {name} {start.ArgumentList[0]} exited with code {process.ExitCode}");
        }
        return process.ExitCode;
    }

    // The folder above tools/, found from this source file's own path as the compiler recorded it.
    private static string RepositoryRoot([CallerFilePath] string source = "")
    {
        string? tools = Path.GetDirectoryName(source);
        return tools is not null && File.Exists(source)
            ? Path.GetFullPath(Path.Combine(tools, ".."))
            : throw new InvalidOperationException(
                $"cannot find the repository from this program's source path, '{source}'"
            );
    }
}
