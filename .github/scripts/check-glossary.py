#!/usr/bin/env python3
"""GLOSSARY.md stays a glossary.

The glossary is shared vocabulary only: term definitions and avoided
synonyms, totally devoid of implementation details. This check fails
loudly when implementation detail creeps back in — code fences, hex
byte values, tables, or headings beyond the title, the Language
section, and term-group subheadings.

Usage: check-glossary.py [path]  (default: GLOSSARY.md in the current
directory — run from the repository root, or pass the path explicitly)
Exit 0 = clean, 1 = violations listed on stderr, 2 = bad path.
"""
import pathlib
import re
import sys

_HEADING = re.compile(r"^(#{1,6})(?:[ \t]+(\S.*))?$")
_HEX = re.compile(r"\b0x[0-9a-fA-F]{2,}\b")
def _is_table_separator(stripped):
    """A table separator row, with or without leading/trailing pipes:
    --- | ---, |:---|---:|, - | -, etc. At least two cells."""
    cells = stripped.strip("|").split("|")
    if len(cells) < 2:
        return False
    return all(cell.strip().strip(":").strip("-") == ""
               and "-" in cell for cell in cells)


def _strip_atx_closing(text):
    """Remove an optional ATX closing sequence (hashes after space/tab).

    A closing-only sequence (`### ###`) is an empty heading, so text
    that is nothing but hashes normalizes to empty; hashes attached
    to literal text (`C#`) are kept."""
    stripped = text.strip()
    if stripped and not stripped.strip("#"):
        return ""
    head = stripped.rstrip("#")
    if head != stripped and head and head[-1] in " \t":
        return head.strip()
    return stripped


def _heading_problem(number, level, text, state):
    """Record an allowed heading in state, or return its problem line."""
    if level == 1 and not state["title"]:
        state["title"] = True
    elif level == 2 and text == "Language" and not state["language"]:
        state["language"] = True
    elif level == 3 and state["language"]:
        pass  # term-group subheading
    else:
        return (
            f"{number}: heading {text!r} — only the title, '## Language', "
            "and term-group subheadings are allowed"
        )
    return None


def _content_problems(number, line, stripped):
    """Problems with what a single line contains, heading aside."""
    problems = []
    if stripped.startswith(("```", "~~~")):
        problems.append(
            f"{number}: code fence — implementation detail does not belong in the glossary"
        )
    if _HEX.search(line):
        problems.append(
            f"{number}: hex byte value — implementation detail does not belong in the glossary"
        )
    if stripped.startswith("|") or _is_table_separator(stripped):
        problems.append(f"{number}: table — terms are defined in prose, not tables")
    return problems


def _line_heading_problem(number, stripped, paragraph, state):
    """The heading problem this line raises, if it is or underlines one."""
    heading = _HEADING.match(stripped)
    if heading:
        text = _strip_atx_closing(heading.group(2) or "")
        if not text:
            return f"{number}: empty heading — headings carry their text"
        return _heading_problem(number, len(heading.group(1)), text, state)
    if (stripped and set(stripped) in ({"="}, {"-"}) and paragraph
            and not _is_table_separator(stripped)):
        # A paragraph underlined with === or --- is a heading too, and
        # its text is the whole paragraph, not just its last line; a ---
        # after a blank line is only a thematic break.
        level = 1 if stripped.startswith("=") else 2
        return _heading_problem(
            number - len(paragraph), level, " ".join(paragraph), state)
    return None


_LIST_ITEM = re.compile(r"^([-*+]|\d{1,9}[.)])([ \t]+)\S")
_THEMATIC_BREAK = re.compile(r"^([-*_])(?:[ \t]*\1){2,}[ \t]*$")


def _is_thematic_break(stripped):
    return bool(_THEMATIC_BREAK.match(stripped))


def _unquote(line):
    """(content, quote depth, list offset, indent): markers removed.

    Quoted markup counts, but the container is part of the meaning:
    a Setext underline only underlines a paragraph in the same
    container. Indentation is measured inside the blockquote, so
    `> - Architecture` / `>   ---` is a heading in the quoted list,
    while `> - A definition` / `>   continued.` / `> ---` is a list
    then a thematic break. A list marker is removed so its content
    (`- #### Architecture`, a list-item fence) is checked too."""
    expanded = line.expandtabs(4)
    depth = 0
    while True:
        stripped = expanded.lstrip(" ")
        if not stripped.startswith(">"):
            break
        depth += 1
        expanded = stripped[1:]
        if expanded.startswith(" "):
            expanded = expanded[1:]
    indent = len(expanded) - len(expanded.lstrip(" "))
    stripped = expanded.strip()
    # A thematic break is classified before list markers are stripped:
    # `* * *` (and `- ---`) is a break, not a list item whose content
    # happens to be a marker.
    item = None if _is_thematic_break(stripped) else _LIST_ITEM.match(stripped)
    offset = None
    if item:
        spaces = len(item.group(2).expandtabs(4))
        offset = len(item.group(1)) + (spaces if spaces <= 4 else 1)
        stripped = stripped[item.end() - 1:]
    return stripped, depth, offset, indent


def _container(indent, depth, offset, list_indents, stripped, paragraph_container):
    """This line's container, tracking open list items by indent.

    A list item opens a container at its content indent; a line
    indented at least that far continues the item. An unindented
    line continuing an open list paragraph is a lazy continuation
    and stays in the item, unless it is itself a heading, Setext
    underline, or thematic break."""
    if offset is not None:
        content_indent = indent + offset
        while list_indents and list_indents[-1] > indent:
            list_indents.pop()
        if not list_indents or list_indents[-1] != content_indent:
            list_indents.append(content_indent)
        return depth, ("list", content_indent)
    while list_indents and indent < list_indents[-1]:
        if _is_lazy_continuation(stripped, depth, paragraph_container):
            return paragraph_container
        list_indents.pop()
    if list_indents:
        return depth, ("list", list_indents[-1])
    return depth, None


def _is_lazy_continuation(stripped, depth, paragraph_container):
    if not paragraph_container or paragraph_container[0] != depth:
        return False
    if not isinstance(paragraph_container[1], tuple):
        return False
    return not (_HEADING.match(stripped) or _is_thematic_break(stripped)
                or set(stripped) in ({"="}, {"-"}))


def _advance_paragraph(paragraph, paragraph_container, stripped, container,
                       new_item=False):
    """The open paragraph after this line: extended, replaced, or ended.

    A fresh list item always starts a new paragraph, even in the same
    container as the previous item."""
    if (not stripped or _HEADING.match(stripped) or _is_thematic_break(stripped)
            or set(stripped) in ({"="}, {"-"})):
        return [], None
    if container == paragraph_container and not new_item:
        return paragraph + [stripped], container
    return [stripped], container


def check_lines(lines):
    """Return the list of glossary-format problems in these lines."""
    problems = []
    state = {"title": False, "language": False}
    paragraph = []
    paragraph_container = None
    list_indents = []
    for number, line in enumerate(lines, 1):
        stripped, depth, offset, indent = _unquote(line)
        # A blank line ends the paragraph but not an open list item.
        container = (_container(indent, depth, offset, list_indents,
                                stripped, paragraph_container)
                     if stripped else None)
        problems.extend(_content_problems(number, line, stripped))
        # A fresh list item starts a new paragraph: its content (`- ===`,
        # `- ---`) never underlines the previous item's paragraph.
        same_container = (paragraph if container == paragraph_container
                          and offset is None else [])
        problem = _line_heading_problem(number, stripped, same_container, state)
        if problem:
            problems.append(problem)
        paragraph, paragraph_container = _advance_paragraph(
            paragraph, paragraph_container, stripped, container,
            new_item=offset is not None)

    if not state["title"]:
        problems.append("missing '# {Context Name}' title")
    if not state["language"]:
        problems.append("missing '## Language' section")
    return problems


def resolve_path(argument):
    """The glossary path, confined to the working tree.

    The argument names a file in this repository; anything resolving
    outside the current directory is refused rather than read.
    """
    root = pathlib.Path.cwd().resolve()
    path = (root / argument).resolve()
    if not path.is_relative_to(root):
        raise ValueError(f"path escapes the working tree: {argument}")
    return path


def main(argv):
    try:
        path = resolve_path(argv[1] if len(argv) > 1 else "GLOSSARY.md")
    except ValueError as error:
        print(f"check-glossary: {error}", file=sys.stderr)
        return 2
    try:
        text = path.read_text(encoding="utf-8")
    except (OSError, UnicodeDecodeError) as error:
        print(f"check-glossary: cannot read {path}: {error}", file=sys.stderr)
        return 2
    problems = check_lines(text.splitlines())
    if problems:
        print(f"{path}: not a glossary:", file=sys.stderr)
        for problem in problems:
            print(f"  {problem}", file=sys.stderr)
        return 1
    print(f"{path}: glossary format OK")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
