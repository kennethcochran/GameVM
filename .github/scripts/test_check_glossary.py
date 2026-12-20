"""Tests for check-glossary.py: the glossary stays vocabulary only."""
import importlib.util
import pathlib
import tempfile
import unittest

_SPEC = importlib.util.spec_from_file_location(
    "check_glossary", pathlib.Path(__file__).with_name("check-glossary.py")
)
check_glossary = importlib.util.module_from_spec(_SPEC)
_SPEC.loader.exec_module(check_glossary)

CLEAN = [
    "# GameVM",
    "",
    "## Language",
    "",
    "### Pipeline",
    "",
    "**Slice**:",
    "One behavior, end to end.",
]


def problems(*extra):
    return check_glossary.check_lines(CLEAN + list(extra))


class CheckLinesTests(unittest.TestCase):
    def test_clean_glossary_passes(self):
        self.assertEqual([], problems())

    def test_backtick_fence_is_rejected(self):
        self.assertTrue(any("code fence" in p for p in problems("```csharp", "x", "```")))

    def test_tilde_fence_is_rejected(self):
        self.assertTrue(any("code fence" in p for p in problems("~~~", "x", "~~~")))

    def test_hex_value_is_rejected(self):
        self.assertTrue(any("hex byte" in p for p in problems("The opcode is 0xA9.")))

    def test_pipe_table_is_rejected(self):
        self.assertTrue(any("table" in p for p in problems("| Term | Meaning |")))

    def test_table_without_leading_pipe_is_rejected(self):
        found = problems("Term | Meaning", "--- | ---", "Slice | One behavior")
        self.assertTrue(any("table" in p for p in found))

    def test_one_hyphen_table_delimiter_is_rejected(self):
        found = problems("Term | Meaning", "- | -", "Slice | One behavior")
        self.assertTrue(any("table" in p for p in found))

    def test_atx_closing_markers_are_stripped(self):
        lines = ["# GameVM #", "", "## Language ##", "", "### Pipeline ###"]
        self.assertEqual([], check_glossary.check_lines(lines))

    def test_atx_closing_markers_after_a_tab_are_stripped(self):
        lines = ["# GameVM\t#", "", "## Language\t##", "", "### Pipeline\t###"]
        self.assertEqual([], check_glossary.check_lines(lines))

    def test_setext_underline_after_atx_heading_is_a_break(self):
        lines = ["# GameVM", "---", "", "## Language"]
        self.assertEqual([], check_glossary.check_lines(lines))

    def test_disallowed_heading_is_rejected(self):
        self.assertTrue(any("Architecture" in p for p in problems("## Architecture")))

    def test_setext_heading_is_rejected(self):
        found = problems("", "Architecture", "---")
        self.assertTrue(any("Architecture" in p for p in found))

    def test_setext_title_and_language_are_allowed(self):
        lines = ["GameVM", "===", "", "Language", "---", "", "### Pipeline"]
        self.assertEqual([], check_glossary.check_lines(lines))

    def test_thematic_break_is_not_a_heading(self):
        self.assertEqual([], problems("", "---", "", "More prose."))

    def test_second_title_is_rejected(self):
        self.assertTrue(any("heading" in p for p in problems("# Again")))

    def test_empty_atx_heading_is_rejected(self):
        self.assertTrue(any("empty heading" in p for p in problems("", "####")))

    def test_closing_only_hashes_are_an_empty_heading(self):
        self.assertTrue(any("empty heading" in p for p in problems("", "### ###")))

    def test_literal_hash_in_heading_text_is_kept(self):
        lines = ["# GameVM", "", "## Language", "", "### C# terms"]
        self.assertEqual([], check_glossary.check_lines(lines))

    def test_blockquoted_definition_then_break_is_not_setext(self):
        self.assertEqual([], problems("", "> A definition.", "---"))

    def test_prose_then_blockquoted_break_is_not_setext(self):
        self.assertEqual([], problems("", "A definition.", "> ---"))

    def test_list_item_then_break_is_not_setext(self):
        self.assertEqual([], problems("", "- A definition.", "---"))

    def test_list_continuation_then_break_is_not_setext(self):
        self.assertEqual(
            [], problems("", "- A definition", "  continued.", "---"))

    def test_ordered_list_continuation_then_break_is_not_setext(self):
        self.assertEqual(
            [], problems("", "1. A definition", "   continued.", "---"))

    def test_list_continuation_after_blank_then_break_is_not_setext(self):
        self.assertEqual(
            [], problems("", "- A definition", "", "  continued.", "---"))

    def test_indented_setext_inside_list_item_is_rejected(self):
        found = problems("", "- Architecture", "  ---")
        self.assertTrue(any("Architecture" in p for p in found))

    def test_blockquoted_setext_heading_is_rejected(self):
        found = problems("", "> Architecture", "> ---")
        self.assertTrue(any("Architecture" in p for p in found))

    def test_hash_number_is_prose_not_a_heading(self):
        self.assertEqual([], problems("", "See issue #123 for the history."))

    def test_multiline_setext_heading_text_is_validated_whole(self):
        lines = ["# GameVM", "", "Architecture", "Language", "---"]
        found = check_glossary.check_lines(lines)
        self.assertTrue(any("Architecture Language" in p for p in found))

    def test_blockquoted_fence_is_rejected(self):
        found = problems("", "> ```csharp", "> var x = 1;", "> ```")
        self.assertTrue(any("code fence" in p for p in found))

    def test_blockquoted_table_is_rejected(self):
        found = problems("", "> | Term | Meaning |")
        self.assertTrue(any("table" in p for p in found))

    def test_list_item_heading_is_rejected(self):
        found = problems("", "- #### Architecture")
        self.assertTrue(any("Architecture" in p for p in found))

    def test_list_item_fence_is_rejected(self):
        found = problems("", "- ```python", "  x = 1")
        self.assertTrue(any("code fence" in p for p in found))

    def test_lazy_list_continuation_then_break_is_not_setext(self):
        self.assertEqual(
            [], problems("", "- A definition", "continued.", "---"))

    def test_star_break_ends_paragraph_before_dash_break(self):
        self.assertEqual([], problems("", "A definition.", "***", "---"))

    def test_underscore_break_ends_paragraph_before_dash_break(self):
        self.assertEqual([], problems("", "A definition.", "___", "---"))

    def test_blockquoted_list_setext_heading_is_rejected(self):
        found = problems("", "> - Architecture", ">   ---")
        self.assertTrue(any("Architecture" in p for p in found))

    def test_blockquoted_list_continuation_then_break_is_not_setext(self):
        self.assertEqual(
            [], problems("", "> - A definition", ">   continued.", "> ---"))

    def test_list_item_thematic_break_after_definition_is_not_setext(self):
        self.assertEqual([], problems("", "- A definition", "- ---"))

    def test_spaced_star_break_then_setext_heading_is_rejected(self):
        found = problems("", "* * *", "Architecture", "---")
        self.assertTrue(any("Architecture" in p for p in found))

    def test_consecutive_list_items_are_not_setext(self):
        self.assertEqual([], problems("", "- A definition", "- ==="))

    def test_fresh_list_item_starts_a_new_paragraph(self):
        found = problems("", "- A definition", "- Architecture", "  ---")
        self.assertTrue(any("'Architecture'" in p for p in found))
        self.assertFalse(any("A definition" in p for p in found))

    def test_missing_title_and_language_are_reported(self):
        found = check_glossary.check_lines(["Just prose."])
        self.assertTrue(any("title" in p for p in found))
        self.assertTrue(any("Language" in p for p in found))


class PathAndMainTests(unittest.TestCase):
    def test_path_escaping_the_tree_is_refused(self):
        with self.assertRaises(ValueError):
            check_glossary.resolve_path("../outside.md")

    def test_main_accepts_a_clean_glossary(self):
        with tempfile.TemporaryDirectory(dir=".") as tmp:
            target = pathlib.Path(tmp) / "GLOSSARY.md"
            target.write_text("\n".join(CLEAN), encoding="utf-8")
            self.assertEqual(0, check_glossary.main(["check-glossary.py", str(target)]))

    def test_main_rejects_a_dirty_glossary(self):
        with tempfile.TemporaryDirectory(dir=".") as tmp:
            target = pathlib.Path(tmp) / "GLOSSARY.md"
            target.write_text("\n".join(CLEAN + ["~~~"]), encoding="utf-8")
            self.assertEqual(1, check_glossary.main(["check-glossary.py", str(target)]))

    def test_main_refuses_an_escaping_path(self):
        self.assertEqual(2, check_glossary.main(["check-glossary.py", "../outside.md"]))

    def test_main_missing_file_returns_bad_path_status(self):
        self.assertEqual(2, check_glossary.main(["check-glossary.py", "no-such-glossary.md"]))

    def test_main_directory_returns_bad_path_status(self):
        self.assertEqual(2, check_glossary.main(["check-glossary.py", "docs"]))

    def test_main_invalid_utf8_returns_bad_input_status(self):
        with tempfile.TemporaryDirectory(dir=".") as tmp:
            target = pathlib.Path(tmp) / "GLOSSARY.md"
            target.write_bytes(b"# GameVM\n\xff\n")
            self.assertEqual(2, check_glossary.main(["check-glossary.py", str(target)]))

    def test_main_defaults_to_the_repo_glossary(self):
        if pathlib.Path("GLOSSARY.md").exists():
            self.assertEqual(0, check_glossary.main(["check-glossary.py"]))


if __name__ == "__main__":
    unittest.main()
