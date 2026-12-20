#!/usr/bin/env python3
"""Wait for another job in this workflow run to complete.

The platform test matrix must not carry a job-level `needs` on the
glossary job: only the Ubuntu leg consumes its coverage artifact, and
a needs would hold every leg until the glossary job finishes. The
Ubuntu leg instead waits here, at download time, after its own setup
has already run in parallel. Prints the waited job's conclusion as a
step output (`result=...`) and exits nonzero only on timeout or an
unreadable jobs list, so a failed glossary job is a visible outcome
the caller gates on, not a silent pass.
"""

import argparse
import json
import os
import sys
import time
import urllib.request


def find_job(page, name):
    for job in page.get("jobs", []):
        if job.get("name") == name:
            return job
    return None


def wait(fetch, name, timeout_seconds, interval_seconds,
         sleep=time.sleep, monotonic=time.monotonic):
    deadline = monotonic() + timeout_seconds
    while True:
        job = find_job(fetch(), name)
        if job is not None and job.get("status") == "completed":
            return job.get("conclusion") or "failure"
        if monotonic() >= deadline:
            raise TimeoutError(
                f"job {name!r} did not complete within "
                f"{timeout_seconds}s")
        sleep(interval_seconds)


def fetch_jobs():
    api = os.environ.get("GITHUB_API_URL", "https://api.github.com")
    repo = os.environ["GITHUB_REPOSITORY"]
    run_id = os.environ["GITHUB_RUN_ID"]
    url = f"{api}/repos/{repo}/actions/runs/{run_id}/jobs?per_page=100"
    request = urllib.request.Request(url, headers={
        "Accept": "application/vnd.github+json",
        "Authorization": f"Bearer {os.environ['GH_TOKEN']}",
    })
    with urllib.request.urlopen(request, timeout=30) as response:
        return json.load(response)


def main(argv=None):
    parser = argparse.ArgumentParser()
    parser.add_argument("--job", required=True)
    parser.add_argument("--timeout-seconds", type=int, default=900)
    parser.add_argument("--interval-seconds", type=int, default=15)
    args = parser.parse_args(argv)
    try:
        conclusion = wait(fetch_jobs, args.job, args.timeout_seconds,
                          args.interval_seconds)
    except (TimeoutError, KeyError, OSError, ValueError) as error:
        print(f"wait-for-job: {error}", file=sys.stderr)
        return 1
    print(f"{args.job} completed: {conclusion}")
    output = os.environ.get("GITHUB_OUTPUT")
    if output:
        with open(output, "a", encoding="utf-8") as handle:
            handle.write(f"result={conclusion}\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
