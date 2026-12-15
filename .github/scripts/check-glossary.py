#!/usr/bin/env python3
"""GLOSSARY.md stays a glossary.

The glossary is shared vocabulary only: term definitions and avoided
synonyms, totally devoid of implementation details. This check fails
loudly when implementation detail creeps back in — code fences, hex
byte values, tables, or headings beyond the title, the Language
section, and term-group subheadings.

Usage: check-glossary.py [path]  (default: GLOSSARY.md at repo root)
Exit 0 = clean, 1 = violations listed on stderr.
"""
import pathlib
import re
import sys

path = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else pathlib.Path("GLOSSARY.md")
lines = path.read_text(encoding="utf-8").splitlines()

problems = []
seen_title = False
seen_language = False
for number, line in enumerate(lines, 1):
    stripped = line.strip()
    if stripped.startswith("```"):
        problems.append(f"{number}: code fence — implementation detail does not belong in the glossary")
    if re.search(r"\b0x[0-9a-fA-F]{2,}\b", line):
        problems.append(f"{number}: hex byte value — implementation detail does not belong in the glossary")
    if stripped.startswith("|"):
        problems.append(f"{number}: table — terms are defined in prose, not tables")
    heading = re.match(r"^(#{1,6})\s+(.*)$", stripped)
    if heading:
        level, text = len(heading.group(1)), heading.group(2)
        if level == 1 and not seen_title:
            seen_title = True
        elif level == 2 and text == "Language" and not seen_language:
            seen_language = True
        elif level == 3 and seen_language:
            pass  # term-group subheading
        else:
            problems.append(
                f"{number}: heading {text!r} — only the title, '## Language', "
                "and term-group subheadings are allowed")

if not seen_title:
    problems.append("missing '# {Context Name}' title")
if not seen_language:
    problems.append("missing '## Language' section")

if problems:
    print(f"{path}: not a glossary:", file=sys.stderr)
    for problem in problems:
        print(f"  {problem}", file=sys.stderr)
    sys.exit(1)
print(f"{path}: glossary format OK")
