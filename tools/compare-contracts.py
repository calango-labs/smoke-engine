"""Compare two Release builds of the engine using the same target framework."""
import argparse
import json
from pathlib import Path
import subprocess
import sys


def projects(root):
    return {file.stem: file.parent / "bin/Release/net11.0"
            for file in (root / "src").glob("*/*.csproj")}


def dependencies(directory, name):
    manifest = json.loads((directory / f"{name}.deps.json").read_text(encoding="utf-8-sig"))
    target = manifest["targets"][manifest["runtimeTarget"]["name"]]
    own = next(key for key in target if key.split("/")[0] == name)
    direct = set(target[own].get("dependencies", {}))
    # Ignore package version churn. NuGet audit and API checks evaluate version updates.
    closure = {key.split("/")[0] for key in target if key != own}
    return direct, closure


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("reference", type=Path)
    parser.add_argument("apicompat", type=Path)
    args = parser.parse_args()
    previous = projects(args.reference)
    current = projects(Path(__file__).resolve().parents[1])
    if not previous or not current:
        raise SystemExit("Missing source projects")
    failures = []
    for name, left in sorted(previous.items()):
        if name not in current:
            failures.append(f"{name} was removed or renamed")
            continue
        right = current[name]
        before, reachable = dependencies(left, name)
        after, now = dependencies(right, name)
        for addition in sorted(after - before):
            failures.append(f"{name} acquired direct dependency {addition}")
        for addition in sorted(now - reachable - after):
            failures.append(f"{name} acquired transitive dependency {addition}")
        result = subprocess.run([
            args.apicompat, "-l", left / f"{name}.dll", "-r", right / f"{name}.dll",
            "--enable-rule-cannot-change-parameter-name",
        ], check=False)
        if result.returncode:
            failures.append(f"Public API comparison failed for {name}")
    if failures:
        print("\n".join(failures), file=sys.stderr)
        return 1
    print(f"Compared public APIs and dependency graphs of {len(previous)} assemblies")
    return 0


if __name__ == "__main__":
    sys.exit(main())
