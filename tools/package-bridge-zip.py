#!/usr/bin/env python3
"""Package and/or verify a C3D bridge release zip.

A valid bridge zip has exactly this shape:

    C3DBridge-<version>/                     <- single top folder
        Install-C3DBridge.ps1                <- installer, non-empty
        src/C3DBridge/C3DBridge.csproj       <- project file, non-empty
        src/C3DBridge/Program.cs             <- carries the version constant
        ... everything else ...

where <version> is the full version string (YYYY.MMDD.HHMM-slug, never the
short form) and must match, character for character:
  * the `public const string Version = "...";` in Program.cs,
  * the single top folder name (C3DBridge-<version>),
  * any version token present in the zip file name, and
  * --expected-version, when given.

Usage:
    # Verify an existing zip (exit 0 = pass, 1 = fail):
    package-bridge-zip.py verify <zip> [--expected-version <version>] [--json]

    # Build a zip from a source tree whose root holds Install-C3DBridge.ps1
    # and src/C3DBridge/ (e.g. bridge-machine-update/), then verify it.
    # The zip is only moved into place after verification passes.
    package-bridge-zip.py package <source-dir> <out.zip>
                          [--expected-version <version>] [--force] [--json]

Packaging exclusions (never shipped): *.zip, *.pyc, .git/, __pycache__/,
bin/, obj/, publish*/, staging*/, and old version-tree directories
(C3DBridge-20*/). Everything else under the source dir is included.
"""

import argparse
import json
import re
import sys
import zipfile
from collections import Counter
from pathlib import Path

VERSION_RE = re.compile(r"^\d{4}\.\d{4}\.\d{4}-[a-z0-9][a-z0-9-]*$")
VERSION_IN_NAME_RE = re.compile(r"\d{4}\.\d{4}\.\d{4}-[a-z0-9][a-z0-9-]*")
PROGRAM_VERSION_RE = re.compile(r'const\s+string\s+Version\s*=\s*"([^"]+)"')

INSTALLER = "Install-C3DBridge.ps1"
CSPROJ = "src/C3DBridge/C3DBridge.csproj"
PROGRAM = "src/C3DBridge/Program.cs"

EXCLUDED_DIR_NAMES = {".git", "__pycache__", "bin", "obj", "node_modules"}
EXCLUDED_DIR_PREFIXES = ("publish", "staging", "C3DBridge-20")
EXCLUDED_SUFFIXES = (".zip", ".pyc")


class Check:
    def __init__(self):
        self.results = []  # (ok, label, detail)

    def add(self, ok, label, detail=""):
        self.results.append((bool(ok), label, detail))
        return bool(ok)

    @property
    def ok(self):
        return all(ok for ok, _, _ in self.results)

    def report(self, as_json, extra=None):
        if as_json:
            payload = {
                "ok": self.ok,
                "checks": [
                    {"ok": ok, "check": label, "detail": detail}
                    for ok, label, detail in self.results
                ],
            }
            if extra:
                payload.update(extra)
            print(json.dumps(payload, indent=2))
        else:
            for ok, label, detail in self.results:
                line = f"{'PASS' if ok else 'FAIL'}  {label}"
                if detail:
                    line += f"  ({detail})"
                print(line)
            print("RESULT:", "PASS" if self.ok else "FAIL")


def read_program_version(text):
    """Return (version, error). Exactly one Version constant is required."""
    found = PROGRAM_VERSION_RE.findall(text)
    if not found:
        return None, "no const string Version found"
    if len(set(found)) > 1:
        return None, f"conflicting Version constants: {sorted(set(found))}"
    return found[0], ""


def verify_zip(path, expected_version=None):
    """Verify a bridge zip. Returns (Check, info dict)."""
    check = Check()
    info = {"zip": str(path), "version": None, "top_folder": None, "entries": 0}
    path = Path(path)

    if not check.add(path.is_file(), "zip file exists", str(path)):
        return check, info
    try:
        zf = zipfile.ZipFile(path)
    except zipfile.BadZipFile as exc:
        check.add(False, "readable zip archive", str(exc))
        return check, info

    with zf:
        names = zf.namelist()
        info["entries"] = len(names)
        check.add(bool(names), "zip is not empty", f"{len(names)} entries")

        bad_crc = zf.testzip()
        check.add(bad_crc is None, "CRC check (testzip)",
                  "" if bad_crc is None else f"corrupt entry: {bad_crc}")

        dupes = sorted(n for n, c in Counter(names).items() if c > 1)
        check.add(not dupes, "no duplicate entries", ", ".join(dupes[:5]))

        unsafe = [n for n in names
                  if "\\" in n or n.startswith("/")
                  or ".." in n.split("/") or re.match(r"^[A-Za-z]:", n)]
        check.add(not unsafe, "no unsafe/backslash paths", ", ".join(unsafe[:5]))

        tops = sorted({n.split("/")[0] for n in names if n})
        single_top = check.add(
            len(tops) == 1 and all("/" in n for n in names),
            "single top folder",
            tops[0] if len(tops) == 1 else f"top-level entries: {tops[:6]}",
        )
        if not single_top:
            # Required-path/version checks are meaningless without one top.
            return check, info
        top = tops[0]
        info["top_folder"] = top
        check.add(not any(n.startswith(f"{top}/{top}/") for n in names),
                  "top folder is not nested inside itself")

        sizes = {i.filename: i.file_size for i in zf.infolist()}
        for rel in (INSTALLER, CSPROJ, PROGRAM):
            present = f"{top}/{rel}" in sizes
            check.add(present and sizes.get(f"{top}/{rel}", 0) > 0,
                      f"contains {rel}",
                      f"{sizes[f'{top}/{rel}']} bytes" if present else "missing/empty")

        version = None
        if f"{top}/{PROGRAM}" in sizes:
            text = zf.read(f"{top}/{PROGRAM}").decode("utf-8", "replace")
            version, err = read_program_version(text)
            check.add(version is not None, "Program.cs Version constant", err or version)
        if version is None:
            return check, info
        info["version"] = version

        check.add(bool(VERSION_RE.match(version)),
                  "version is full YYYY.MMDD.HHMM-slug form", version)
        check.add(top == f"C3DBridge-{version}",
                  "top folder matches version", f"{top} vs C3DBridge-{version}")

        name_tokens = VERSION_IN_NAME_RE.findall(path.name)
        # A filename token may carry a trailing artifact suffix (-source,
        # -main) glued onto the slug; it matches if it starts with the
        # version. A token that is a different version fails.
        mismatched = [t for t in name_tokens
                      if t != version and not t.startswith(version + "-")]
        check.add(not mismatched, "zip filename version matches",
                  path.name if not mismatched else f"{mismatched} vs {version}")

        if expected_version:
            check.add(version == expected_version,
                      "version matches --expected-version",
                      f"{version} vs {expected_version}")
    return check, info


def is_excluded(rel):
    parts = rel.parts
    for part in parts[:-1]:
        if part in EXCLUDED_DIR_NAMES or part.startswith(EXCLUDED_DIR_PREFIXES):
            return True
    return rel.name.lower().endswith(EXCLUDED_SUFFIXES)


def package(source_dir, out_zip, expected_version=None, force=False):
    """Build a bridge zip from source_dir, verify it, then move it in place.
    Returns (Check, info dict)."""
    check = Check()
    info = {"source_dir": str(source_dir), "zip": str(out_zip),
            "version": None, "top_folder": None, "entries": 0}
    source_dir = Path(source_dir).resolve()
    out_zip = Path(out_zip).resolve()

    if not check.add(source_dir.is_dir(), "source dir exists", str(source_dir)):
        return check, info
    for rel in (INSTALLER, CSPROJ, PROGRAM):
        f = source_dir / rel
        check.add(f.is_file() and f.stat().st_size > 0,
                  f"source contains {rel}", "" if f.is_file() else "missing/empty")
    if not check.ok:
        return check, info

    text = (source_dir / PROGRAM).read_text(encoding="utf-8", errors="replace")
    version, err = read_program_version(text)
    check.add(version is not None, "Program.cs Version constant", err or version)
    if version is None:
        return check, info
    info["version"] = version
    check.add(bool(VERSION_RE.match(version)),
              "version is full YYYY.MMDD.HHMM-slug form", version)
    if expected_version:
        check.add(version == expected_version,
                  "version matches --expected-version",
                  f"{version} vs {expected_version}")
    if not check.ok:
        return check, info

    if out_zip.exists() and not force:
        check.add(False, "output zip does not already exist (or use --force)",
                  str(out_zip))
        return check, info

    top = f"C3DBridge-{version}"
    info["top_folder"] = top
    files = sorted(
        p for p in source_dir.rglob("*")
        if p.is_file() and not p.is_symlink()
        and p.resolve() != out_zip
        and not is_excluded(p.relative_to(source_dir))
    )
    check.add(bool(files), "files to package", f"{len(files)} files")
    if not files:
        return check, info

    out_zip.parent.mkdir(parents=True, exist_ok=True)
    tmp_zip = out_zip.with_name(out_zip.name + ".tmp")
    try:
        with zipfile.ZipFile(tmp_zip, "w", zipfile.ZIP_DEFLATED) as zf:
            for f in files:
                arc = f"{top}/{f.relative_to(source_dir).as_posix()}"
                zf.write(f, arc)
        vcheck, vinfo = verify_zip(tmp_zip, expected_version=version)
        for ok, label, detail in vcheck.results:
            check.add(ok, f"verify packaged zip: {label}", detail)
        info["entries"] = vinfo["entries"]
        if not check.ok:
            tmp_zip.unlink(missing_ok=True)
            return check, info
        tmp_zip.replace(out_zip)
        check.add(True, "zip written", f"{out_zip} ({out_zip.stat().st_size} bytes)")
    except Exception as exc:  # never leave a half-written artifact behind
        tmp_zip.unlink(missing_ok=True)
        check.add(False, "packaging completed", repr(exc))
    return check, info


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__,
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)

    p_verify = sub.add_parser("verify", help="verify an existing bridge zip")
    p_verify.add_argument("zip")
    p_verify.add_argument("--expected-version")
    p_verify.add_argument("--json", action="store_true")

    p_pkg = sub.add_parser("package", help="build + verify a bridge zip")
    p_pkg.add_argument("source_dir")
    p_pkg.add_argument("out_zip")
    p_pkg.add_argument("--expected-version")
    p_pkg.add_argument("--force", action="store_true")
    p_pkg.add_argument("--json", action="store_true")

    args = parser.parse_args(argv)
    if args.command == "verify":
        check, info = verify_zip(args.zip, args.expected_version)
    else:
        check, info = package(args.source_dir, args.out_zip,
                              args.expected_version, args.force)
    check.report(args.json, extra=info)
    return 0 if check.ok else 1


if __name__ == "__main__":
    sys.exit(main())
