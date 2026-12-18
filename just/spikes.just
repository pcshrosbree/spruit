# Spike recipes: the lighter checks of spikes/README.md. The root justfile imports this file, and
# every recipe runs from the repository root. The Python under spikes/ is checked by
# `just lint-python`, part of `just repo-check`, so these recipes cover the C# only.

# Check the C# under spikes/ is formatted, without changing files.
[group('spikes')]
spikes-format-check: dotnet-tool-restore
    dotnet tool run csharpier check spikes

# Compile the .NET spike probe, a file-based program outside the .NET solution.
[group('spikes')]
spikes-build:
    dotnet build spikes/dotnet-probe/probe.cs -c Release

# Every spike check that is not in repo-check: what CI's spikes job runs.
[group('spikes')]
spikes-check: spikes-format-check spikes-build
