"""Report runtime dependencies that existing projects gained between two Release builds of the engine."""
import argparse
import json
from pathlib import Path
import sys


def projects(root):
    return {file.stem: file.parent / "bin/Release/net11.0"
            for file in (root / "src").glob("*/*.csproj")}


def dependencies(directory, name):
    manifest = json.loads((directory / f"{name}.deps.json").read_text(encoding="utf-8-sig"))
    target = manifest["targets"][manifest["runtimeTarget"]["name"]]
    own = next(key for key in target if key.split("/")[0] == name)
    direct = set(target[own].get("dependencies", {}))
    # Ignore package version churn. NuGet audit evaluates version updates.
    closure = {key.split("/")[0] for key in target if key != own}
    return direct, closure


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("reference", type=Path)
    args = parser.parse_args()
    previous = projects(args.reference)
    current = projects(Path(__file__).resolve().parents[1])
    if not previous or not current:
        raise SystemExit("Missing source projects")
    failures = []
    shared = sorted(previous.keys() & current.keys())
    for name in shared:
        before, reachable = dependencies(previous[name], name)
        after, now = dependencies(current[name], name)
        for addition in sorted(after - before):
            failures.append(f"{name} acquired direct dependency {addition}")
        for addition in sorted(now - reachable - after):
            failures.append(f"{name} acquired transitive dependency {addition}")
    if failures:
        print("\n".join(failures), file=sys.stderr)
        return 1
    print(f"Compared dependency graphs of {len(shared)} assemblies")
    return 0


if __name__ == "__main__":
    sys.exit(main())
