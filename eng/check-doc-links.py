#!/usr/bin/env python3
"""Checks the links between the repository's Markdown files: that the files and headings they point to exist.

Relative links and absolute ones to this repository's master branch are checked; other sites aren't. README.md is also
the packages' readme on NuGet.org, where relative links don't work, so it may only have absolute ones.

  python eng/check-doc-links.py
"""

import os
import re
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
REPOSITORY = "https://github.com/0mar-rivero/salesforce-ef/"
LINK = re.compile(r"\]\(([^)\s]+)\)")


def read(path):
    """The file's text without its code blocks (their lines are left empty, to keep the line numbers)."""
    with open(path, encoding="utf-8") as file:
        return re.sub(r"^( *)```.*?^\1```", lambda m: "\n" * m.group(0).count("\n"), file.read(), flags=re.S | re.M)


def anchors(path):
    """The anchors GitHub gives the file's headings; a repeated heading's have a number."""
    seen, found = {}, set()
    for heading in re.findall(r"^#{1,6} +(.*)$", read(path), re.M):
        text = re.sub(r"\[([^\]]*)\]\([^)]*\)", r"\1", heading.strip()).lower()
        anchor = re.sub(r"[^\w\- ]", "", text).replace(" ", "-")
        count = seen.get(anchor, 0)
        seen[anchor] = count + 1
        found.add(f"{anchor}-{count}" if count else anchor)
    return found


def problem(file, link):
    """What's wrong with the link, or None."""
    if link.startswith(REPOSITORY):
        match = re.match(r"(?:blob|tree)/master/([^#]*)#?(.*)", link[len(REPOSITORY):])
        if not match:
            return None
        target, anchor = os.path.join(ROOT, match[1]), match[2]
    elif re.match(r"[a-z]+:", link):
        return None
    elif file == "README.md":
        return "is relative: NuGet.org shows this file, so link to " + REPOSITORY + "blob/master/..."
    else:
        path, _, anchor = link.partition("#")
        source = os.path.join(ROOT, file)
        target = os.path.normpath(os.path.join(os.path.dirname(source), path)) if path else source
    if not os.path.exists(target):
        return "points to a file that doesn't exist"
    if anchor and target.endswith(".md") and anchor not in anchors(target):
        return "points to a heading that doesn't exist"
    return None


def main():
    files = subprocess.check_output(["git", "-C", ROOT, "ls-files", "*.md"], text=True).split()
    errors = checked = 0
    for file in files:
        for number, line in enumerate(read(os.path.join(ROOT, file)).split("\n"), 1):
            for link in LINK.findall(re.sub(r"`[^`]*`", "", line)):
                checked += 1
                if message := problem(file, link):
                    errors += 1
                    text = f"'{link}' {message}"
                    print(f"::error file={file},line={number}::{text}" if os.environ.get("GITHUB_ACTIONS")
                          else f"{file}:{number}: {text}")
    if errors or not checked:
        return 1
    print(f"{checked} links in {len(files)} files checked.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
