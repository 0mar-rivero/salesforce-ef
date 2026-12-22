#!/usr/bin/env python3
"""Checks that the packed packages depend on each other's exact version ([x.y.z]) in every target framework.

The packages use each other's internals, so a mix of versions restores with a minimum version (NuGet's default for a
ProjectReference) and fails at run time. Directory.Build.targets packs exact versions; this checks the result.
It also checks that each library has its documentation file (.xml) beside it, for IntelliSense.

  dotnet pack salesforce-ef.slnx --configuration Release --output artifacts
  python eng/check-package-versions.py artifacts
"""

import argparse
import glob
import os
import sys
import xml.etree.ElementTree as ET
import zipfile

PREFIX = "sussman."


def local(element):
    return element.tag.rsplit("}", 1)[-1]


def read(path):
    """The package's id, version, and dependencies as (target framework, id, version range)."""
    with zipfile.ZipFile(path) as package:
        name = next(n for n in package.namelist() if "/" not in n and n.endswith(".nuspec"))
        metadata = next(e for e in ET.fromstring(package.read(name)) if local(e) == "metadata")
    values = {local(e): (e.text or "").strip() for e in metadata}
    dependencies = []
    for dependencies_element in (e for e in metadata if local(e) == "dependencies"):
        for entry in dependencies_element:
            framework = entry.get("targetFramework", "any") if local(entry) == "group" else "any"
            for dependency in entry if local(entry) == "group" else [entry]:
                dependencies.append((framework, dependency.get("id"), dependency.get("version", "")))
    return values["id"], values["version"], dependencies


def undocumented(path):
    """The package's own libraries (lib/*/Sussman.*.dll) without a documentation file."""
    with zipfile.ZipFile(path) as package:
        names = {n.lower() for n in package.namelist()}
    return sorted(n for n in names
                  if n.startswith("lib/") and n.rsplit("/", 1)[-1].startswith(PREFIX) and n.endswith(".dll")
                  and n[:-len(".dll")] + ".xml" not in names)


def check(packages):
    """The problems found, and how many dependencies between the packages were checked."""
    errors = []
    checked = 0
    versions = {package_id.lower(): version for package_id, version, _ in packages}
    if len(set(versions.values())) > 1 or len(versions) != len(packages):
        errors.append("The packages don't all have one version; pack into an empty folder: "
                      + ", ".join(f"{package_id} {version}" for package_id, version, _ in packages))
    for package_id, _, dependencies in packages:
        for framework, dependency, version_range in dependencies:
            if dependency.lower() not in versions:
                if dependency.lower().startswith(PREFIX):
                    errors.append(f"{package_id} ({framework}) depends on {dependency}, which isn't packed.")
                continue
            checked += 1
            expected = f"[{versions[dependency.lower()]}]"
            if version_range.replace(" ", "") != expected:
                errors.append(f"{package_id} ({framework}) depends on {dependency} {version_range}, not {expected}: "
                              "see PackExactProjectReferenceVersions in Directory.Build.targets.")
    return errors, checked


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("folder", help="the folder with the .nupkg files")
    folder = parser.parse_args().folder

    paths = sorted(glob.glob(os.path.join(folder, "*.nupkg")))
    packages = [read(path) for path in paths]
    errors, checked = check(packages)
    errors += [f"{os.path.basename(path)}: {library} has no documentation file: see GenerateDocumentationFile in Directory.Build.props."
               for path in paths for library in undocumented(path)]
    if not checked:
        errors.append(f"No dependencies between packages found in '{folder}'.")
    for error in errors:
        print(f"::error::{error}" if os.environ.get("GITHUB_ACTIONS") else f"error: {error}")
    if errors:
        return 1
    print(f"{len(packages)} packages, {checked} dependencies between them, all on the exact version.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
