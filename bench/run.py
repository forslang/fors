"""Times the Fors benchmarks against CPython, or one Fors build against another.

Each program is run on the VM from source (.fors), as a native executable
built in release, and as its Python twin (.py), and the best and median
whole-process times of a few runs are printed in milliseconds; a program the
native backend refuses shows "-" there. A program is a file here (`fib.fors`
next to `fib.py`) or a project folder (`calculator/` with its fors.project,
`main.fors` and `main.py`). `big` is generated into generated/ along with the
executables.

    python bench/run.py                  every program, native AOT and Python
    python bench/run.py fib collect      only these programs
    python bench/run.py --jit --runs 3   the JIT build too, fewer runs
    python bench/run.py --compare old/Fors.Cli.exe
                                         this AOT build against another one

--compare builds each program natively (release) with both builds and runs
the two executables in turns, so a slower machine or a busy moment affects
both alike, and prints how much this build changes each program; keep a copy
of the old build (the executable with its Std and runtime folders) before
publishing the new one.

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


# Every program by name, with its Fors and Python files.
def find_programs():
    programs = {}
    for entry in os.listdir(BENCH):
        path = os.path.join(BENCH, entry)
        if entry.endswith(".fors"):
            programs[entry[:-5]] = (path, path[:-5] + ".py")
        elif os.path.exists(os.path.join(path, "fors.project")):
            programs[entry] = (os.path.join(path, "main.fors"), os.path.join(path, "main.py"))
    programs = dict(sorted(programs.items()))
    programs["big"] = (os.path.join(GENERATED, "big.fors"), os.path.join(GENERATED, "big.py"))
    return programs


def output(command):
    result = subprocess.run(command, capture_output=True, text=True)
    if result.returncode != 0:
        sys.exit(f"{' '.join(command)} failed:\n{result.stdout}{result.stderr}")
    return result.stdout


# The program as a native executable built in release, or None when the
# native backend refuses it or no toolchain is there.
def build_native(fors, name, exe=AOT):
    executable = os.path.join(GENERATED, name + "-native" + EXE)
    result = subprocess.run([exe, "build", fors, "-c", "release", "-o", executable], capture_output=True, text=True)
    return executable if result.returncode == 0 else None


def check(commands, expected):
    for command in commands:
        if output(command) != expected:
            sys.exit(f"{' '.join(command)} printed something other than Python")


def time_once(command):
    start = time.perf_counter()
    subprocess.run(command, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    return (time.perf_counter() - start) * 1000


def summary(times):
    return f"{min(times):6.0f} ({statistics.median(times):5.0f})"


def compare(programs, other, runs):
    print(f"best (median) of {runs} runs of each native executable, ms; this build is {AOT}")
    print(f"{'program':14}{'other':>15}{'this':>15}{'change':>9}")
    for name, (fors, python) in programs.items():
        expected = output([sys.executable, python])
        commands = []
        for exe, suffix in ((other, "-other"), (AOT, "")):
            executable = build_native(fors, name + suffix, exe)
            if executable is None:
                break
            commands.append([executable])
        if len(commands) < 2:
            print(f"{name:14}{'-':>15}{'-':>15}", flush=True)
            continue
        check(commands, expected)
        times = ([], [])
        for run in range(runs):
            order = (0, 1) if run % 2 == 0 else (1, 0)
            for which in order:
                times[which].append(time_once(commands[which]))
        change = (min(times[1]) / min(times[0]) - 1) * 100
        print(f"{name:14}{summary(times[0]):>15}{summary(times[1]):>15}{change:8.1f}%", flush=True)


def main():
    parser = argparse.ArgumentParser(description="Time the Fors benchmarks against CPython.")
    parser.add_argument("programs", nargs="*", help="programs to run (default: all)")
    parser.add_argument("--runs", type=int, default=7, help="runs per measurement (default: 7)")
    parser.add_argument("--jit", action="store_true", help="also time the JIT build")
    parser.add_argument("--compare", metavar="EXE", help="compare this AOT build with another Fors.Cli")
    args = parser.parse_args()

    builds = [("AOT", AOT)] + ([("JIT", JIT)] if args.jit else [])
    if args.compare:
        builds.append(("other", args.compare))
    for name, exe in builds:
        if not os.path.exists(exe):
            sys.exit(f"no {name} build at {exe}")

    os.makedirs(GENERATED, exist_ok=True)
    generate_big()
    available = find_programs()
    for program in args.programs:
        if program not in available:
            sys.exit(f"unknown program '{program}' (have: {', '.join(available)})")
    programs = {name: available[name] for name in args.programs} if args.programs else available

    if args.compare:
        compare(programs, args.compare, args.runs)
        return

    columns = [f"{name} vm" for name, _ in builds] + ["native", "Python"]
    print(f"best (median) of {args.runs} runs, ms")
    print(f"{'program':14}" + "".join(f"{column:>15}" for column in columns))
    for name, (fors, python) in programs.items():
        native = build_native(fors, name)
        expected = output([sys.executable, python])
        commands = [[exe, "run", "--vm", fors] for _, exe in builds]
        if native:
            commands.append([native])
        check(commands, expected)
        commands.append([sys.executable, python])
        cells = [summary([time_once(command) for _ in range(args.runs)]) for command in commands]
        if not native:
            cells.insert(len(cells) - 1, "-")
        print(f"{name:14}" + "".join(f"{cell:>15}" for cell in cells), flush=True)


if __name__ == "__main__":
    main()
