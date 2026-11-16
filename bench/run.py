"""Times the Fors benchmarks against CPython.

Each program in this folder is run from source (.fors), from a built file
(.istapp) and as its Python twin (.py), and the best and median whole-process
times of a few runs are printed in milliseconds. `big` is generated into
generated/ along with the built files.

    python bench/run.py                  every program, native AOT and Python
    python bench/run.py fib collect      only these programs
    python bench/run.py --jit --runs 3   the JIT build too, fewer runs

Build first: `dotnet publish src/Fors.Cli -c Release` for native AOT, and
`dotnet build src/Fors.Cli -c Release` for --jit.
"""

import argparse
import os
import platform
import statistics
import subprocess
import sys
import time

BENCH = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(BENCH)
GENERATED = os.path.join(BENCH, "generated")
RELEASE = os.path.join(REPO, "src", "Fors.Cli", "bin", "Release", "net10.0")
EXE = ".exe" if os.name == "nt" else ""


def runtime_id():
    system = {"win32": "win", "darwin": "osx"}.get(sys.platform, "linux")
    arch = "arm64" if platform.machine().lower() in ("arm64", "aarch64") else "x64"
    return f"{system}-{arch}"


AOT = os.path.join(RELEASE, runtime_id(), "publish", "Fors.Cli" + EXE)
JIT = os.path.join(RELEASE, "Fors.Cli" + EXE)


def generate_big():
    count = 75000
    fors = ["0 -> v0"]
    fors += [f"v{k - 1} + {k % 100} * 3 - {k % 7} -> v{k}" for k in range(1, count)]
    fors.append(f"v{count - 1} >> print")
    python = ["v0 = 0"]
    python += [f"v{k} = v{k - 1} + {k % 100} * 3 - {k % 7}" for k in range(1, count)]
    python.append(f"print(v{count - 1})")
    for extension, lines in ((".fors", fors), (".py", python)):
        with open(os.path.join(GENERATED, "big" + extension), "w", newline="\n") as file:
            file.write("\n".join(lines) + "\n")


def source(program, extension):
    path = os.path.join(BENCH, program + extension)
    return path if os.path.exists(path) else os.path.join(GENERATED, program + extension)


def output(command):
    result = subprocess.run(command, capture_output=True, text=True)
    if result.returncode != 0:
        sys.exit(f"{' '.join(command)} failed:\n{result.stdout}{result.stderr}")
    return result.stdout


def time_command(command, runs):
    times = []
    for _ in range(runs):
        start = time.perf_counter()
        subprocess.run(command, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        times.append((time.perf_counter() - start) * 1000)
    return f"{min(times):6.0f} ({statistics.median(times):5.0f})"


def main():
    parser = argparse.ArgumentParser(description="Time the Fors benchmarks against CPython.")
    parser.add_argument("programs", nargs="*", help="programs to run (default: all)")
    parser.add_argument("--runs", type=int, default=7, help="runs per measurement (default: 7)")
    parser.add_argument("--jit", action="store_true", help="also time the JIT build")
    args = parser.parse_args()

    builds = [("AOT", AOT)] + ([("JIT", JIT)] if args.jit else [])
    for name, exe in builds:
        if not os.path.exists(exe):
            sys.exit(f"no {name} build at {exe}")

    os.makedirs(GENERATED, exist_ok=True)
    generate_big()
    available = sorted(f[:-5] for f in os.listdir(BENCH) if f.endswith(".fors")) + ["big"]
    programs = args.programs or available
    for program in programs:
        if program not in available:
            sys.exit(f"unknown program '{program}' (have: {', '.join(available)})")

    columns = [f"{name} {kind}" for name, _ in builds for kind in (".fors", ".istapp")] + ["Python"]
    print(f"best (median) of {args.runs} runs, ms")
    print(f"{'program':14}" + "".join(f"{column:>15}" for column in columns))
    for program in programs:
        fors, python = source(program, ".fors"), source(program, ".py")
        built = os.path.join(GENERATED, program + ".istapp")
        output([AOT, "build", fors, "-o", built])
        expected = output([sys.executable, python])
        commands = []
        for _, exe in builds:
            commands += [[exe, "run", fors], [exe, "run", built]]
        for command in commands:
            if output(command) != expected:
                sys.exit(f"{' '.join(command)} printed something other than Python")
        commands.append([sys.executable, python])
        cells = [time_command(command, args.runs) for command in commands]
        print(f"{program:14}" + "".join(f"{cell:>15}" for cell in cells), flush=True)


if __name__ == "__main__":
    main()
