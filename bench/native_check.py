"""Checks the native backend against the VM on a corpus of programs.

Record the corpus first: every program the tests run through Pipeline.Run
(without a path, input or arguments) is saved once into a folder when
FORS_RECORD_PROGRAMS names it:

    FORS_RECORD_PROGRAMS=/tmp/corpus dotnet test

Then run each program on the VM and natively (fors run --experimental-llvm,
with the leak check on, each built into a cache of its own that is deleted
right after, FORS_CACHE) and compare what they print to stdout and stderr and
their exit codes:

    python bench/native_check.py /tmp/corpus [--cli path/to/Fors.Cli] [--jobs n]

The CLI is the native AOT build by default (dotnet publish src/Fors.Cli -c
Release). The report lists how many programs gave the same results, which
features the native backend still refuses (by message, with an example), and
the programs whose results differ, written with both outputs to
native_check.report.txt in the corpus folder.
"""

import argparse
import concurrent.futures
import os
import re
import subprocess
import sys
import tempfile
from collections import defaultdict
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DEFAULT_CLI = ROOT / "src" / "Fors.Cli" / "bin" / "Release" / "net10.0" / "linux-x64" / "publish" / "Fors.Cli"
UNSUPPORTED = re.compile(r"--experimental-llvm doesn't support (.+?) yet")


def run(command, timeout, environment=None):
    # in a group of its own, so a timeout can stop the program fors run started too, which would
    # otherwise keep the output pipes open and the check waiting for ever
    group = ({"creationflags": subprocess.CREATE_NEW_PROCESS_GROUP} if os.name == "nt"
             else {"start_new_session": True})
    process = subprocess.Popen(command, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                               env=environment, **group)
    try:
        stdout, stderr = process.communicate(timeout=timeout)
        return (process.returncode, stdout.decode("utf-8", "replace"), stderr.decode("utf-8", "replace"))
    except subprocess.TimeoutExpired:
        if os.name == "nt":
            subprocess.run(["taskkill", "/T", "/F", "/PID", str(process.pid)], capture_output=True)
        else:
            os.killpg(process.pid, 9)
        process.communicate()
        return None


def check(program, cli, timeout):
    vm = run([str(cli), "run", "--error-format", "short", str(program)], timeout)
    # each program's build in a cache of its own, deleted once compared
    with tempfile.TemporaryDirectory(prefix="fors-check-") as cache:
        environment = dict(os.environ, FORS_CHECK_LEAKS="1", FORS_CACHE=cache)
        native = run([str(cli), "run", "--experimental-llvm", "--error-format", "short", str(program)], timeout,
                     environment)
    if vm is None or native is None:
        return "timeout", program, vm, native

    unsupported = UNSUPPORTED.findall(native[2])
    if unsupported:
        return "unsupported", program, unsupported, None

    return ("same" if vm == native else "different"), program, vm, native


def main():
    parser = argparse.ArgumentParser(description="Checks the native backend against the VM.")
    parser.add_argument("corpus", type=Path)
    parser.add_argument("--cli", type=Path, default=DEFAULT_CLI)
    parser.add_argument("--jobs", type=int, default=os.cpu_count())
    parser.add_argument("--timeout", type=float, default=30)
    arguments = parser.parse_args()

    programs = sorted(arguments.corpus.glob("*.fors"))
    results = defaultdict(list)
    refused = defaultdict(list)
    with concurrent.futures.ThreadPoolExecutor(arguments.jobs) as pool:
        futures = [pool.submit(check, program, arguments.cli, arguments.timeout) for program in programs]
        for count, future in enumerate(concurrent.futures.as_completed(futures), 1):
            kind, program, first, second = future.result()
            results[kind].append((program, first, second))
            if kind == "unsupported":
                for message in sorted(set(first)):
                    refused[message].append(program)
            if count % 200 == 0:
                print(f"  {count} of {len(programs)}", file=sys.stderr)

    lines = [f"{len(programs)} programs: " + ", ".join(f"{len(results[k])} {k}"
                                                      for k in ("same", "unsupported", "different", "timeout"))]
    lines.append("")
    lines.append("refused natively (programs, an example):")
    for message, examples in sorted(refused.items(), key=lambda item: -len(item[1])):
        lines.append(f"  {len(examples):5}  {message}  ({examples[0].name})")

    report = [*lines, "", "different:"]
    for program, vm, native in sorted(results["different"]):
        report.append(f"== {program.name}")
        report.append(f"   vm:     exit {vm[0]}, stdout {vm[1]!r}, stderr {vm[2]!r}")
        report.append(f"   native: exit {native[0]}, stdout {native[1]!r}, stderr {native[2]!r}")
    report.append("")
    report.append("timeout:")
    report.extend(f"== {program.name}" for program, _, _ in sorted(results["timeout"]))

    (arguments.corpus / "native_check.report.txt").write_text("\n".join(report) + "\n", encoding="utf-8")
    print("\n".join(lines))
    print(f"\nthe report: {arguments.corpus / 'native_check.report.txt'}")


if __name__ == "__main__":
    main()
