#!/usr/bin/env python3
"""Writes the release text (Markdown, German) from the commits since the previous release tag.

Usage: release-notes.py <version> [<repository, e.g. Jniklas2/sip-intercom>] [<ref, default HEAD>]

Commits are grouped by the part they change (Windows-App, Android-App, Admin-Tool); a commit that changes several
parts is listed under each of them, one that changes only shared code under "Alle Apps". The first line of each commit message is the entry; a release of a stable
version lists everything since the last stable version, a pre-release everything since the previous tag.
"""
import re
import subprocess
import sys

AREAS = [
    ("src/SipIntercom.App/", "Windows-App"),
    ("src/SipIntercom.Android/", "Android-App"),
    ("src/SipIntercom.Admin/", "Admin-Tool"),
]
SHARED = ("src/SipIntercom.Core/",)
SECTION_ORDER = ["Windows-App", "Android-App", "Admin-Tool", "Alle Apps", "Build und Doku"]
# "Windows: …" under "Windows-App" says the same twice.
SUBJECT_PREFIXES = {"Windows-App": ("Windows",), "Android-App": ("Android",), "Admin-Tool": ("Admin-Tool",)}
VERSION_TAG = re.compile(r"^v(\d+)\.(\d+)\.(\d+)(-[0-9A-Za-z.-]+)?$")


def git(*args):
    return subprocess.run(["git", *args], check=True, capture_output=True, text=True).stdout


def previous_tag(version, ref):
    """The newest release tag before this version that is part of ref's history."""
    stable = "-" not in version
    current = f"v{version}"
    for tag in git("tag", "--list", "v*", "--sort=-v:refname", "--merged", ref).split():
        match = VERSION_TAG.match(tag)
        if not match or tag == current:
            continue
        if stable and match.group(4):
            continue  # a stable release lists everything since the last stable one
        return tag
    return None


def sections_of(files):
    areas = [name for prefix, name in AREAS if any(f.startswith(prefix) for f in files)]
    if areas:
        return areas
    if any(f.startswith(SHARED) for f in files):
        return ["Alle Apps"]
    return ["Build und Doku"]


def entry_text(section, subject):
    for prefix in SUBJECT_PREFIXES.get(section, ()):
        if subject.startswith(prefix + ": "):
            subject = subject[len(prefix) + 2:]
            return subject[:1].upper() + subject[1:]
    return subject


def main():
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    version = sys.argv[1].lstrip("v")
    repo = sys.argv[2] if len(sys.argv) > 2 else None
    ref = sys.argv[3] if len(sys.argv) > 3 else "HEAD"

    since = previous_tag(version, ref)
    revs = f"{since}..{ref}" if since else ref
    log = git("log", "--no-merges", "--format=%x1e%H%x1f%s", "--name-only", revs)

    sections = {}
    for entry in log.split("\x1e")[1:]:
        head, _, names = entry.partition("\n")
        sha, subject = head.split("\x1f", 1)
        files = [n for n in names.splitlines() if n.strip()]
        link = f"[{sha[:7]}](https://github.com/{repo}/commit/{sha})" if repo else sha[:7]
        for section in sections_of(files):
            sections.setdefault(section, []).append(f"- {entry_text(section, subject.strip())} ({link})")

    out = [f"## Änderungen in {version}", ""]
    if not sections:
        out += ["Keine Änderungen seit dem letzten Release.", ""]
    for name in SECTION_ORDER:
        if name in sections:
            out += [f"### {name}", *sections[name], ""]

    out += [
        "## Dateien",
        "",
        "- **SipIntercom.exe**: Windows-App (eine Datei, installiert sich beim ersten Start selbst)",
        "- **SipIntercom.apk**: Android-App für die Wandtablets (falls der Signierschlüssel hinterlegt ist)",
        "- **SipIntercomAdmin.exe**: Admin-Tool zum Einrichten der Tablets und zum Erstellen der Windows-Vorgaben",
        "- **version.json**: mit EXE und APK in den Update-Ordner legen; danach ggf. die EXE im Admin-Tool "
        "mit Vorgaben versehen",
        "",
    ]
    if since and repo:
        out.append(f"Alle Änderungen: https://github.com/{repo}/compare/{since}...v{version}")
    print("\n".join(out).rstrip() + "\n")


if __name__ == "__main__":
    main()
