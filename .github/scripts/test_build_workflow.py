import os
import unittest

WORKFLOW = os.path.join(os.path.dirname(__file__), "..", "workflows",
                        "build.yml")


class BuildWorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        with open(WORKFLOW, encoding="utf-8") as handle:
            cls.text = handle.read()

    def test_platform_tests_do_not_wait_for_the_glossary_job(self):
        # Only the Ubuntu leg consumes the coverage artifact, and it
        # waits at download time; a job-level needs would hold every
        # platform leg until the glossary job finishes.
        self.assertNotIn("needs: glossary", self.text)
        self.assertIn("wait-for-job.py", self.text)

    def test_sonar_coverage_requires_the_validated_copy(self):
        # A checkout-supplied python-coverage.xml must never reach
        # Sonar: the report path is passed only when the validated
        # copy step itself succeeded, and any file the checkout
        # brought in is removed before the handoff.
        self.assertIn("steps.python-coverage-copy.outcome", self.text)
        self.assertIn('"$PYTHON_COVERAGE_PROMOTED" = "success"',
                      self.text)
        self.assertIn("rm -f python-coverage.xml", self.text)


if __name__ == "__main__":
    unittest.main()
