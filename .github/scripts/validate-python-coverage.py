#!/usr/bin/env python3
"""Validate the Python coverage report crossing into the Sonar job.

The report is produced in a secret-free job that pip-installs
third-party code, so the artifact is untrusted input to the job that
authenticates to SonarQube Cloud. Enforce the single-report boundary:
the download directory holds exactly this one file, the XML carries
no DOCTYPE/entities, every class names a file under .github/scripts,
and every rate is a proportion. Anything else fails the build rather
than reaching the scanner or the workspace.
"""
import os
import pathlib
import sys
import tempfile
import xml.etree.ElementTree as ElementTree

MAX_BYTES = 5 * 1024 * 1024
ALLOWED_PREFIXES = (".github/scripts/",)


def _resolved_report(directory):
    # The report name is fixed; only its directory is supplied, and
    # that directory must resolve under an allowed root.
    resolved_dir = os.path.realpath(directory)
    roots = [os.path.realpath(pathlib.Path.cwd()),
             os.path.realpath(tempfile.gettempdir())]
    if os.environ.get("RUNNER_TEMP"):
        roots.append(os.path.realpath(os.environ["RUNNER_TEMP"]))
    if not any(resolved_dir == root or resolved_dir.startswith(root + os.sep)
               for root in roots):
        raise ValueError(f"coverage directory escapes allowed roots: {directory}")
    return pathlib.Path(resolved_dir) / "python-coverage.xml"


def _check_rate(element, attribute):
    value = element.get(attribute)
    if value is None:
        return
    try:
        rate = float(value)
    except ValueError:
        raise ValueError(f"{attribute}={value!r} is not a number")
    if not 0.0 <= rate <= 1.0:
        raise ValueError(f"{attribute}={value!r} is outside [0, 1]")


def _check_class(element):
    filename = element.get("filename", "")
    normalized = filename.replace("\\", "/")
    if normalized.startswith("./"):
        normalized = normalized[2:]
    if ".." in pathlib.PurePosixPath(normalized).parts:
        raise ValueError(f"class filename escapes the tree: {filename!r}")
    if "/" in normalized and not normalized.startswith(ALLOWED_PREFIXES):
        raise ValueError(f"class filename outside .github/scripts: {filename!r}")
    if "/" not in normalized and not normalized.endswith(".py"):
        raise ValueError(f"class filename is not a Python file: {filename!r}")


def _read_report(report):
    siblings = [p for p in report.parent.rglob("*") if p.is_file()]
    if siblings != [report]:
        raise ValueError(
            f"coverage artifact must contain exactly {report.name}, "
            f"found {[str(p.relative_to(report.parent)) for p in siblings]}")
    data = report.read_bytes()
    if len(data) > MAX_BYTES:
        raise ValueError(f"coverage report is {len(data)} bytes, over {MAX_BYTES}")
    # coverage.py emits UTF-8. Reject anything else before parsing:
    # a UTF-16 report would slip DOCTYPE/entity declarations past a
    # byte search while the XML parser still expands them. NUL bytes
    # betray UTF-16/32 encodings of ASCII markup, which are valid
    # UTF-8 byte-wise, so decoding alone does not exclude them.
    if b"\x00" in data:
        raise ValueError("coverage report is not UTF-8 text")
    try:
        text = data.decode("utf-8")
    except UnicodeDecodeError as error:
        raise ValueError(f"coverage report is not UTF-8 text: {error}")
    if "<!DOCTYPE" in text or "<!ENTITY" in text:
        raise ValueError("coverage report must not carry a DOCTYPE or entities")
    return data


def validate(report):
    root = ElementTree.fromstring(_read_report(_resolved_report(report)))
    if root.tag != "coverage":
        raise ValueError(f"root element is {root.tag!r}, not 'coverage'")
    for element in root.iter():
        _check_rate(element, "line-rate")
        _check_rate(element, "branch-rate")
        if element.tag == "class":
            _check_class(element)


def main(argv):
    if len(argv) != 2:
        print("usage: validate-python-coverage.py <report-directory>", file=sys.stderr)
        return 2
    try:
        validate(argv[1])
    except (OSError, ValueError, ElementTree.ParseError) as error:
        print(f"invalid Python coverage report: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
