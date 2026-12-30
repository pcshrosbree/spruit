# .NET recipes. The root justfile imports this file, and every recipe runs from the repository
# root. Each build and test recipe passes the configuration explicitly: the .NET 11 SDK reads a
# Configuration environment variable as the default for -c.
#
# A value is written into a recipe's command line in single quotes, which Bash and PowerShell
# both take literally, so a recipe argument can hold spaces, `$` or `*`. A value that contains a
# single quote is not supported. The paths below are relative to the repository root, so that the
# checkout's own path never enters a command line.

dotnet_solution := "dotnet/Spruit.slnx"
dotnet_results := "dotnet/TestResults"
dotnet_packages := "dotnet/artifacts/packages"

# The restore options of dotnet-audit. NU1901 to NU1904 report an advisory, from low to critical;
# NU1900 a failure to fetch the advisory data; NU1905 an audit source, named in NuGet.Config, that
# serves no advisory data. %3B is MSBuild's escape for the semicolon that separates the codes.
dotnet_audit_restore := "--force --no-http-cache -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=low -p:WarningsAsErrors=NU1900%3BNU1901%3BNU1902%3BNU1903%3BNU1904%3BNU1905"

# Restore the local .NET tools: CSharpier, Fantomas, ReportGenerator and SharpFuzz. And FSharpLint,
# which no recipe runs yet: it is for the F# packages to come.
dotnet-tool-restore:
    dotnet tool restore

# Restore the .NET solution's packages and the local tools.
dotnet-restore: dotnet-tool-restore
    dotnet restore {{ dotnet_solution }}

# Build the .NET solution in Release for every target framework, warnings as errors.
dotnet-build: dotnet-restore
    dotnet build {{ dotnet_solution }} -c Release --no-restore

# Compile the programs in tools/, warnings as errors, so that a change that breaks one fails the
# .NET checks on every platform CI runs, not only when it is run.
dotnet-tasks-build:
    dotnet build tools/tasks.cs -c Release
    dotnet build tools/tool-advisories.cs -c Release
    dotnet build tools/fuzz-dotnet.cs -c Release

# Check that the build reports a use of each entry of the two BannedSymbols.txt lists, and of each
# rule in the list in tools/tasks.cs, which .editorconfig raises to errors for this code. The uses are in two projects that must not build.
[doc('Check that the build reports each forbidden use')]
dotnet-forbidden-uses:
    dotnet run --file tools/tasks.cs -c Release -- forbidden-uses

# Format C# (and the MSBuild files) with CSharpier, and F# with Fantomas.
dotnet-format: dotnet-tool-restore
    dotnet tool run csharpier format .
    dotnet tool run fantomas .

# Check C# and F# formatting without changing files. Fantomas exits 99 when a file needs formatting
# (1 on Windows, where PowerShell reports any failure as 1).
dotnet-format-check: dotnet-tool-restore
    dotnet tool run csharpier check .
    dotnet tool run fantomas check .

# Run every test project of the .NET solution on every target framework. --minimum-expected-tests counts the
# whole run, not each project: it fails a run in which no test ran at all.
[doc('Run every test project of the .NET solution on every target framework')]
dotnet-test: dotnet-build
    dotnet test --solution {{ dotnet_solution }} -c Release --no-build --minimum-expected-tests 1 --report-trx --results-directory '{{ dotnet_results }}'

# Run the .NET tests with coverlet coverage, then write an HTML report and a summary with
# ReportGenerator under dotnet/TestResults/coverage-report. The test modules run one at a time:
# coverlet names each report by its finishing time to the millisecond, so two modules finishing
# together would overwrite one report. The run fails if any test module left no report.
[doc('Run the .NET tests with coverage; write an HTML report and a summary')]
dotnet-coverage: dotnet-build
    @dotnet run --file tools/tasks.cs -c Release -- coverage '{{ dotnet_solution }}' '{{ dotnet_results }}'

# Fuzz a .NET decoder for SECONDS with one target: blocks or header for Capture files, message for live ones, answer for what a hub says
# about a partition, envelope for the fields of a numbered event. Linux only, and needs clang (docs/contributing/dotnet.md, "Fuzzing").
# No other recipe runs it, and CI does not: it runs dotnet-fuzz-seeds.
# Example: just dotnet-fuzz blocks 300
[doc('Fuzz a .NET decoder for SECONDS with one TARGET: answer, blocks, envelope, header or message')]
dotnet-fuzz target seconds: dotnet-tool-restore
    dotnet run --file tools/fuzz-dotnet.cs -c Release -- build
    dotnet run --file tools/fuzz-dotnet.cs -c Release -- run '{{ target }}' '{{ seconds }}'

# Run each .NET fuzz target once over the inputs that a fuzzer would start from. It needs no fuzzer and searches for no new
# inputs, so the result is the same each time.
[doc('Run each .NET fuzz target over its first inputs, without a fuzzer')]
dotnet-fuzz-seeds:
    dotnet run --project dotnet/fuzz/Spruit.EventHubs.Fuzz -c Release -f net11.0 -- replay testdata

# Check .NET formatting, build and test, compile the programs in tools/, and check that each
# forbidden use is reported: what CI runs for .NET, but for coverage and dotnet-fuzz-seeds.
dotnet-check: dotnet-format-check dotnet-build dotnet-tasks-build dotnet-forbidden-uses dotnet-test

# Run one .NET test project's tests whose method name contains FILTER.
# Example: just dotnet-test-method dotnet/tests/Spruit.Core.Tests Smoke
[doc("Run one .NET test project's tests whose method name contains FILTER")]
dotnet-test-method project filter: dotnet-build
    dotnet test --project '{{ project }}' -c Release --no-build -- --filter-method '*{{ filter }}*'

# Run one .NET test project's tests whose class name contains FILTER.
# Example: just dotnet-test-class dotnet/tests/Spruit.Core.Tests SmokeTests
[doc("Run one .NET test project's tests whose class name contains FILTER")]
dotnet-test-class project filter: dotnet-build
    dotnet test --project '{{ project }}' -c Release --no-build -- --filter-class '*{{ filter }}*'

# Check every .NET package and local tool against the advisory databases. Each project's restore
# runs again even if nothing changed (--force), fetches the advisory data afresh rather than from
# NuGet's HTTP cache (--no-http-cache), and audits every package, direct and transitive, at every
# severity; any advisory, or a failure to fetch the advisory data, fails the restore. Packages
# already in the global packages folder are reused. These settings apply to this recipe only. Restore does not audit the local
# tools, so tools/tool-advisories.cs checks both tool manifests against OSV. The scheduled workflow
# runs this daily, because a new advisory can appear while the repository does not change.
[doc('Check every .NET package and local tool against the advisory databases')]
dotnet-audit:
    dotnet restore {{ dotnet_solution }} {{ dotnet_audit_restore }}
    dotnet restore docs/site/Spruit.Docs.Tests {{ dotnet_audit_restore }}
    dotnet restore spikes/dotnet-probe/probe.cs {{ dotnet_audit_restore }}
    dotnet restore spikes/aot-receive -p:PlantWarnings=true {{ dotnet_audit_restore }}
    dotnet restore spikes/load-generator/LoadGenerator.Tests {{ dotnet_audit_restore }}
    dotnet run --file tools/tool-advisories.cs -c Release -- .config/dotnet-tools.json docs/site/.config/dotnet-tools.json

# Pack every packable .NET project into dotnet/artifacts/packages.
dotnet-pack: dotnet-build
    dotnet pack {{ dotnet_solution }} -c Release --no-build -o '{{ dotnet_packages }}'
