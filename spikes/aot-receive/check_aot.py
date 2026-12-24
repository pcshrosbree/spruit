"""Check 1 of decision 0018 on this machine's system: publish the receive loops with native AOT.

Publishes twice, side by side, each from its own fresh copy of the sources. The planted publish must
give every warning in PLANTED, or the check could not see a real one. The clean publish must give no
trim (IL2xxx) or AOT (IL3xxx) warning, must have compiled the receive path of both libraries
(REACHED), and its binary must decode a message with each library. The rule for a warning is in
spikes/results/spike-d.md, "Check 1".

Exit code 0: clean. 1: a warning to classify, or a failed check. The full output of each publish is
kept in artifacts/ beside this file.
"""

import os
import platform
import re
import shutil
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

HERE = Path(__file__).resolve().parent
ARTIFACTS = HERE / "artifacts"
SYSTEMS = {"Linux": "linux", "Windows": "win", "Darwin": "osx"}
MACHINES = {"x86_64": "x64", "amd64": "x64", "arm64": "arm64", "aarch64": "arm64"}

# MSBuild ends a warning's line with the project's path in brackets.
WARNING = re.compile(r"warning (IL[23]\d{3}): (.*?)(?: \[[^\[\]]*\.csproj[^\[\]]*\])?$")

# A code and the start of the message, for each planted call in Plant.cs. The native compiler puts the
# member first, so these are its own reports and not the C# compiler's.
PLANTED = [
    ("IL2057", "Spruit.Spikes.AotReceive.Plant.Run"),
    ("IL2", "Amqp.Serialization."),
    ("IL3", "Amqp.Serialization."),
]

# Compiled methods, as the native compiler's map file names them: connection, token exchange, link
# and message decoding, for each library. The token exchange receives messages too, so each partition
# receiver is named by this program's own ReceiveAsync. AMQP Lite has no token exchange of its own, so
# this program's is named too. A name in the map says that the method was compiled, and so analysed;
# it doesn't say that a live delivery reaches it.
AZURE = "Microsoft_Azure_Amqp_Microsoft_Azure_Amqp_"
LITE = "Amqp_Net_Amqp_"
OWN = "aot_receive_Spruit_Spikes_AotReceive_"
REACHED = [
    AZURE + "Transport_TlsTransport__OpenInternal",
    AZURE + "Sasl_SaslTransport__OpenInternal",
    AZURE + "AmqpCbsLink__SendTokenAsync",
    OWN + "AzureLoop__ReceiveAsync_d__N__MoveNext",
    AZURE + "ReceivingAmqpLink__OnProcessTransfer",
    AZURE + "AmqpMessage_AmqpMessageReader__ReadMessage",
    AZURE + "Encoding_AmqpEncoding__DecodeObject",
    LITE + "ConnectionFactory__CreateAsync",
    LITE + "TcpTransport_SslSocket__Amqp_IAsyncTransport_ReceiveAsync",
    LITE + "Sasl_SaslProfile__OnFrame",
    OWN + "LiteLoop__PutTokenAsync_d__N__MoveNext",
    OWN + "LiteLoop__ReceiveAsync_d__N__MoveNext",
    LITE + "ReceiverLink__OnTransfer",
    LITE + "Message__Decode",
]


def runtime():
    return f"{SYSTEMS[platform.system()]}-{MACHINES[platform.machine().lower()]}"


def publish(name, rid, *properties):
    """Publish a fresh copy of the sources, so that nothing is reused; return the output."""
    source = ARTIFACTS / name / "source"
    source.mkdir(parents=True)
    for file in [*HERE.glob("*.cs"), HERE / "AotReceive.csproj"]:
        shutil.copy(file, source)
    command = ["dotnet", "publish", str(source / "AotReceive.csproj"), "-c", "Release", "-r", rid]
    command += ["-o", str(ARTIFACTS / name / "out"), "-tl:off", "-p:IlcGenerateMapFile=true", *properties]
    # The check reads the compiler's English messages.
    env = os.environ | {"DOTNET_CLI_UI_LANGUAGE": "en"}
    done = subprocess.run(
        command, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, encoding="utf-8", errors="replace"
    )
    (ARTIFACTS / f"{name}.log").write_text(done.stdout, encoding="utf-8")
    if done.returncode != 0 or "Generating native code" not in done.stdout:
        raise RuntimeError(
            f"{done.stdout}\n{name}: the native publish failed (exit code {done.returncode}); no verdict"
        )
    return done.stdout


def warnings(output):
    """Each distinct warning: its code, its message, and the text before them, which says where."""
    found = (WARNING.search(line.strip()) for line in output.splitlines())
    return sorted({(match[1], match[2], match.string[: match.start()]) for match in found if match})


def compiled(name, maps):
    """Whether the map has the method. N stands for the C# compiler's number, and an overload has one after it."""
    pattern = re.escape(name).replace("_d__N__", r"_d__\d+__")
    return re.search(rf'<MethodCode Name="_?{pattern}(_\d+)?"', maps) is not None


def main():
    rid = runtime()
    shutil.rmtree(ARTIFACTS, ignore_errors=True)
    ARTIFACTS.mkdir()
    failures = []

    with ThreadPoolExecutor() as pool:
        runs = [pool.submit(publish, "planted", rid, "-p:PlantWarnings=true"), pool.submit(publish, "clean", rid)]
    planted, clean = (warnings(run.result()) for run in runs)
    print(f"{rid}: planted publish, {len(planted)} distinct warnings")
    for code, text in PLANTED:
        seen = any(c.startswith(code) and message.startswith(text) for c, message, _ in planted)
        print(f"  {'seen' if seen else 'MISSING'}: {code} {text}")
        if not seen:
            failures.append(f"the planted {code} in {text} was not reported")

    print(f"{rid}: clean publish, {len(clean)} distinct warnings")
    for code, message, where in clean:
        print(f"  {where}{code}: {message}")
    if clean:
        failures.append("the clean publish gave warnings; classify each by the rule for check 1")

    maps = "".join(p.read_text(encoding="utf-8") for p in (ARTIFACTS / "clean").rglob("*.map.xml"))
    if not maps:
        failures.append("the native compiler wrote no map file")
    missing = [name for name in REACHED if not compiled(name, maps)]
    failures += [f"the native compiler did not compile {name}" for name in missing]
    print(f"  {len(REACHED) - len(missing)} of {len(REACHED)} receive-path methods were compiled")

    binary = ARTIFACTS / "clean" / "out" / ("aot-receive.exe" if rid.startswith("win") else "aot-receive")
    decode = subprocess.run([binary, "decode"], capture_output=True, text=True)
    print(decode.stdout + decode.stderr, end="")
    if decode.returncode != 0:
        failures.append(f"the published binary's decode failed (exit code {decode.returncode})")

    for failure in failures:
        print(f"FAILED: {failure}")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
