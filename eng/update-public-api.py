#!/usr/bin/env python3
"""Records the libraries' public API in their PublicAPI.Unshipped.txt, which the build checks (RS0016, RS0017).

Run it after changing the public API (or after a rebase or merge that touched these files), and commit the result:

  python eng/update-public-api.py

It builds the libraries for every target framework, takes what the build says isn't in PublicAPI.Shipped.txt, and
rewrites PublicAPI.Unshipped.txt with it: additions as they are, removals from the shipped API as "*REMOVED*" lines.

When a stable version is released, move the unshipped API to the shipped files:

  python eng/update-public-api.py --ship

Options after "--" go to dotnet build (e.g. "-- -m:1" on a machine with little memory).
"""

import argparse
import os
import pathlib
import re
import subprocess
import sys
import tempfile

ROOT = pathlib.Path(__file__).resolve().parent.parent
HEADER = "#nullable enable"
REMOVED = "*REMOVED*"
# "...: warning RS0016: Symbol '<API>' is not part of the declared public API (...) [<project>::TargetFramework=<framework>]"
ADDED_API = re.compile(r"\bRS0016: Symbol '(.+)' is not part of the declared public API.*\[(.+?\.csproj)(?:::TargetFramework=(.+?))?\]\s*$")
REMOVED_API = re.compile(r"\bRS0017: Symbol '(.+)' is part of the declared API.*\[(.+?\.csproj)(?:::TargetFramework=(.+?))?\]\s*$")
INTERNAL_TYPE = re.compile(r"^(?:~|\[\w+\]|(?:static|abstract|virtual|override|const|readonly) )*(Sussman\.[\w.]*?\.Internal)\.")


def libraries():
    """The projects whose API is tracked, as Directory.Build.targets decides."""
    for project in sorted(ROOT.glob("src/*/*.csproj")):
        text = project.read_text(encoding="utf-8-sig")
        if "<IsPackable>false</IsPackable>" not in text and "<PackAsTool>true</PackAsTool>" not in text:
            yield project


def read(path):
    if not path.exists():
        return []
    return [line for line in path.read_text(encoding="utf-8-sig").splitlines() if line.strip() and line != HEADER]


def write(path, lines):
    path.write_text("\n".join([HEADER, *sorted(set(lines))]) + "\n", encoding="utf-8", newline="\n")


def files(project):
    return project.parent / "PublicAPI.Shipped.txt", project.parent / "PublicAPI.Unshipped.txt"


def build(projects, arguments):
    """Builds the projects; the analyzers' messages come on standard output, in English."""
    with tempfile.TemporaryDirectory() as folder:
        solution = pathlib.Path(folder) / "libraries.slnx"
        solution.write_text("<Solution>\n" + "".join(f'  <Project Path="{p.as_posix()}" />\n' for p in projects)
                            + "</Solution>\n", encoding="utf-8")
        # Differences are what this asks for: warnings, also where CI makes them errors.
        command = ["dotnet", "build", str(solution), "-p:ContinuousIntegrationBuild=false", *arguments]
        result = subprocess.run(command, cwd=ROOT, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, encoding="utf-8",
                                errors="replace", env={**os.environ, "DOTNET_CLI_UI_LANGUAGE": "en"})
    if result.returncode:
        errors = sorted({line.strip() for line in result.stdout.splitlines() if ": error " in line})
        raise RuntimeError("The build failed:\n" + ("\n".join(errors) or result.stdout[-4000:]))
    return result.stdout.splitlines()


def update(projects, arguments):
    before = {}
    for project in projects:
        shipped, unshipped = files(project)
        for path in (shipped, unshipped):
            before[path] = path.read_bytes() if path.exists() else None
        if not shipped.exists():
            write(shipped, [])
        # Without its unshipped API, the build reports all of it. The changed file also makes the project compile again.
        write(unshipped, [])
    try:
        output = build(projects, arguments)
    except BaseException:
        for path, content in before.items():
            if content is None:
                path.unlink(missing_ok=True)
            else:
                path.write_bytes(content)
        raise

    added = {}
    removed = {}
    for line in output:
        for pattern, changes in ((ADDED_API, added), (REMOVED_API, removed)):
            match = pattern.search(line)
            if match:
                name = pathlib.PureWindowsPath(match[2]).name
                changes.setdefault(name, {}).setdefault(match[3], set()).add(match[1])

    problems = []
    all_frameworks = {f for changes in (added, removed) for found in changes.values() for f in found if f}
    for project in projects:
        # One list for all the target frameworks: a build only warns about what it compiles, so they must agree.
        for change in (added, removed):
            frameworks = change.get(project.name, {})
            if frameworks and "$(SalesforceTargetFrameworks)" in project.read_text(encoding="utf-8-sig"):
                frameworks = {framework: frameworks.get(framework, set()) for framework in all_frameworks}
            if len({frozenset(apis) for apis in frameworks.values()}) > 1:
                common = set.intersection(*frameworks.values())
                problems += [f"{project.stem} has this only in {framework}: {api}"
                             for framework, apis in frameworks.items() for api in sorted(apis - common)]
        additions = set().union(*added.get(project.name, {}).values())
        removals = set().union(*removed.get(project.name, {}).values())
        for namespace in sorted({match[1] for api in additions if (match := INTERNAL_TYPE.match(api))}):
            problems.append(f"{namespace} isn't in eng/PublicApi.globalconfig: add it, so it isn't tracked.")
        write(files(project)[1], additions | {REMOVED + api for api in removals})
        print(f"{project.stem}: {len(additions)} unshipped, {len(removals)} removed")
    return problems


def ship(projects):
    for project in projects:
        shipped, unshipped = files(project)
        changes = read(unshipped)
        removed = {line[len(REMOVED):] for line in changes if line.startswith(REMOVED)}
        write(shipped, (set(read(shipped)) - removed) | {line for line in changes if not line.startswith(REMOVED)})
        write(unshipped, [])


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--ship", action="store_true", help="move the unshipped API to the shipped files, at a release")
    parser.add_argument("arguments", nargs="*", help="options for dotnet build, after --")
    options = parser.parse_args()

    projects = list(libraries())
    if options.ship:
        ship(projects)
        return 0
    try:
        problems = update(projects, options.arguments)
    except RuntimeError as error:
        print(error, file=sys.stderr)
        return 1
    for problem in problems:
        print(f"error: {problem}", file=sys.stderr)
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
