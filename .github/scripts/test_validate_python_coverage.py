import importlib.util
import pathlib
import tempfile
import unittest

SCRIPT = pathlib.Path(__file__).with_name("validate-python-coverage.py")
spec = importlib.util.spec_from_file_location("validate_python_coverage", SCRIPT)
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)

VALID = """<?xml version="1.0" ?>
<coverage version="7.18.0" line-rate="0.9">
  <sources><source>.github/scripts</source></sources>
  <packages><package name=".github.scripts" line-rate="0.9"><classes>
    <class name="check-glossary.py" filename="check-glossary.py" line-rate="0.9">
      <methods/><lines><line number="1" hits="1"/></lines>
    </class>
  </classes></package></packages>
</coverage>
"""


class ValidatePythonCoverageTests(unittest.TestCase):
    def write(self, directory, name, text):
        path = pathlib.Path(directory) / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text)
        return path

    def test_valid_report_is_accepted(self):
        with tempfile.TemporaryDirectory() as directory:
            report = self.write(directory, "python-coverage.xml", VALID)
            module.validate(directory)

    def test_extra_artifact_files_are_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            report = self.write(directory, "python-coverage.xml", VALID)
            self.write(directory, "src/evil.cs", "class Evil {}")
            with self.assertRaises(ValueError):
                module.validate(directory)

    def test_doctype_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            report = self.write(
                directory, "python-coverage.xml",
                VALID.replace("<coverage", "<!DOCTYPE coverage [<!ENTITY x 'y'>]>\n<coverage"))
            with self.assertRaises(ValueError):
                module.validate(directory)

    def test_utf16_doctype_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            report = pathlib.Path(directory) / "python-coverage.xml"
            report.write_bytes(VALID.replace(
                "<coverage",
                "<!DOCTYPE coverage [<!ENTITY x 'y'>]>\n<coverage").encode("utf-16"))
            with self.assertRaises(ValueError):
                module.validate(directory)

    def test_class_outside_glossary_scripts_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            report = self.write(
                directory, "python-coverage.xml",
                VALID.replace('filename="check-glossary.py"', 'filename="../../src/Evil.cs"'))
            with self.assertRaises(ValueError):
                module.validate(directory)

    def test_out_of_range_rate_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            report = self.write(
                directory, "python-coverage.xml",
                VALID.replace('line-rate="0.9"', 'line-rate="9"', 1))
            with self.assertRaises(ValueError):
                module.validate(directory)


if __name__ == "__main__":
    unittest.main()
