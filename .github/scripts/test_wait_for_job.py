import importlib.util
import os
import unittest

SCRIPT = os.path.join(os.path.dirname(__file__), "wait-for-job.py")
spec = importlib.util.spec_from_file_location("wait_for_job", SCRIPT)
wait_for_job = importlib.util.module_from_spec(spec)
spec.loader.exec_module(wait_for_job)


def jobs(*entries):
    return {"jobs": [{"name": name, "status": status,
                      "conclusion": conclusion}
                     for name, status, conclusion in entries]}


class WaitForJobTests(unittest.TestCase):
    def test_completed_job_returns_its_conclusion(self):
        fetch = lambda: jobs(("Glossary checker", "completed", "success"))
        result = wait_for_job.wait(fetch, "Glossary checker", 60, 5,
                                   sleep=lambda s: None,
                                   monotonic=lambda: 0.0)
        self.assertEqual("success", result)

    def test_polls_until_the_job_completes(self):
        pages = [jobs(("Glossary checker", "in_progress", None)),
                 jobs(("Glossary checker", "completed", "failure"))]
        result = wait_for_job.wait(lambda: pages.pop(0),
                                   "Glossary checker", 60, 5,
                                   sleep=lambda s: None,
                                   monotonic=lambda: 0.0)
        self.assertEqual("failure", result)

    def test_other_jobs_do_not_satisfy_the_wait(self):
        pages = [jobs(("Test on ubuntu-latest", "completed", "success")),
                 jobs(("Glossary checker", "completed", "success"))]
        result = wait_for_job.wait(lambda: pages.pop(0),
                                   "Glossary checker", 60, 5,
                                   sleep=lambda s: None,
                                   monotonic=lambda: 0.0)
        self.assertEqual("success", result)

    def test_timeout_raises_instead_of_waiting_forever(self):
        clock = iter([0.0, 0.0, 61.0])
        fetch = lambda: jobs(("Glossary checker", "queued", None))
        with self.assertRaises(TimeoutError):
            wait_for_job.wait(fetch, "Glossary checker", 60, 5,
                              sleep=lambda s: None,
                              monotonic=lambda: next(clock))


class MainTests(unittest.TestCase):
    def test_main_writes_the_conclusion_as_a_step_output(self):
        import tempfile
        original = wait_for_job.fetch_jobs
        wait_for_job.fetch_jobs = lambda: jobs(
            ("Glossary checker", "completed", "success"))
        try:
            with tempfile.NamedTemporaryFile(
                    "r", suffix=".txt", delete=False) as handle:
                output_path = handle.name
            os.environ["GITHUB_OUTPUT"] = output_path
            try:
                code = wait_for_job.main(
                    ["--job", "Glossary checker",
                     "--timeout-seconds", "60"])
            finally:
                del os.environ["GITHUB_OUTPUT"]
        finally:
            wait_for_job.fetch_jobs = original
        self.assertEqual(0, code)
        with open(output_path, encoding="utf-8") as handle:
            self.assertEqual("result=success\n", handle.read())
        os.unlink(output_path)

    def test_main_fails_visibly_when_the_jobs_list_is_unreadable(self):
        original = wait_for_job.fetch_jobs

        def unreadable():
            raise OSError("api unavailable")

        wait_for_job.fetch_jobs = unreadable
        try:
            code = wait_for_job.main(["--job", "Glossary checker"])
        finally:
            wait_for_job.fetch_jobs = original
        self.assertEqual(1, code)


if __name__ == "__main__":
    unittest.main()
