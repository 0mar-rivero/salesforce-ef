#!/usr/bin/env python3
"""Records the libraries' public API in their PublicAPI.Unshipped.txt, which the build checks (RS0016, RS0017).

Run it after changing the public API (or after a rebase or merge that touched these files), and commit the result:

  python eng/update-public-api.py

It builds the libraries for every target framework, takes what the build says isn't in PublicAPI.Shipped.txt, and
rewrites PublicAPI.Unshipped.txt with it: additions as they are, removals from the shipped API as "*REMOVED*" lines.

When a stable version is released, move the unshipped API to the shipped files:

  python eng/update-public-api.py --ship

One list covers all the target frameworks, so an API that only some of them have isn't supported: the command says which
one it is, and fails. It changes no file when it fails.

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


def target_frameworks(project):
    """The frameworks a project builds for: its own, or the shared ones of Directory.Build.props."""
    text = project.read_text(encoding="utf-8-sig")
    value = re.search(r"<TargetFrameworks?>(.+?)</TargetFrameworks?>", text)[1]
    if value == "$(SalesforceTargetFrameworks)":
        shared = (ROOT / "Directory.Build.props").read_text(encoding="utf-8-sig")
        value = re.search(r"<SalesforceTargetFrameworks>(.+?)</SalesforceTargetFrameworks>", shared)[1]
    if "$" in value:
        raise RuntimeError(f"{project.name}: can't tell the target frameworks from '{value}'.")
    return [framework.strip() for framework in value.split(";") if framework.strip()]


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
    frameworks = {project: target_frameworks(project) for project in projects}
    for project in projects:
        shipped, unshipped = files(project)
        for path in (shipped, unshipped):
            before[path] = path.read_bytes() if path.exists() else None
        if not shipped.exists():
            write(shipped, [])
        # Without its unshipped API, the build reports all of it. The changed file also makes the project compile again.
        write(unshipped, [])
    try:
        record(projects, frameworks, build(projects, arguments))
    except BaseException:
        for path, content in before.items():
            if content is None:
                path.unlink(missing_ok=True)
            else:
                path.write_bytes(content)
        raise


def record(projects, frameworks, output):
    """Writes the unshipped API from a build's output, or raises without writing any."""
    added = {}
    removed = {}
    for line in output:
        for pattern, changes in ((ADDED_API, added), (REMOVED_API, removed)):
            match = pattern.search(line)
            if match:
                name = pathlib.PureWindowsPath(match[2]).name
                changes.setdefault(name, {}).setdefault(match[3], set()).add(match[1])

    problems = []
    results = {}
    for project in projects:
        for changes, change in ((added, "is new"), (removed, "is gone")):
            found = changes.get(project.name, {})
            # A project with one target framework doesn't name it. One that reported nothing has no such change.
            expected = frameworks[project] if len(frameworks[project]) > 1 else [None]
            for api in sorted(set().union(*found.values())):
                having = [framework for framework in expected if api in found.get(framework, ())]
                if len(having) != len(expected):
                    problems.append(f"{project.stem}: this {change} only in {', '.join(having)}, not in all of "
                                    f"{', '.join(expected)}: {api}")
        additions = set().union(*added.get(project.name, {}).values())
        removals = set().union(*removed.get(project.name, {}).values())
        for namespace in sorted({match[1] for api in additions if (match := INTERNAL_TYPE.match(api))}):
            problems.append(f"{namespace} isn't in eng/PublicApi.globalconfig: add it, so it isn't tracked.")
        results[project] = additions, removals

    if any(": this is " in problem for problem in problems):
        problems.append("A public API that differs between target frameworks isn't supported: give every framework the same "
                        "API (one that can't work there can throw), or make it internal (docs/development.md).")
    if problems:
        raise RuntimeError("Nothing was recorded:\n" + "\n".join(problems))
    for project, (additions, removals) in results.items():
        write(files(project)[1], additions | {REMOVED + api for api in removals})
        print(f"{project.stem}: {len(additions)} unshipped, {len(removals)} removed")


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
        update(projects, options.arguments)
    except RuntimeError as error:
        print(error, file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
