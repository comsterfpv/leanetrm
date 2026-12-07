"""Pull requests that change the GUI carry a recording or a stated reason."""

import email.message
import io
import json
import os
import sys
import tempfile
import unittest
import urllib.error
import urllib.request
from collections.abc import Callable, Mapping, Sequence
from pathlib import Path
from typing import Any
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "tools"))
from check_feature_evidence import (
    RunLookupError,
    main,
    missing_evidence,
    recording_run,
)

REPOSITORY = "example/openetrm"
RUN_ID = "123456789"
RUN = f"https://github.com/{REPOSITORY}/actions/runs/{RUN_ID}"
GUI_CHANGE = ["web/src/parties.ts", "tests/browser/record-party-revision.mjs"]
HEAD = {"ref": "topic", "repo": {"full_name": REPOSITORY}}
API = f"https://api.github.com/repos/{REPOSITORY}/actions/runs/{RUN_ID}"
VIDEO = {"name": "party-revision-0123abc-1.mp4", "expired": False}
BUNDLE = {"name": "party-revision-0123abc-1", "expired": False}


def recorded(run: str) -> bool:
    """Confirm only the synthetic recording run."""
    return run == RUN_ID


def body(evidence: str) -> str:
    """Return a pull request body whose Feature evidence section holds ``evidence``."""
    return (
        "## Change\n\nSynthetic change.\n\n"
        f"## Feature evidence\n\n{evidence}\n\n"
        "## Documentation\n\nNone needed.\n"
    )


def check(description: str, confirmed: Callable[[str], bool] = recorded) -> str | None:
    """Check a description for a GUI change."""
    return missing_evidence(GUI_CHANGE, description, REPOSITORY, confirmed)


def successful_run(**changes: object) -> dict[str, object]:
    """Return a completed Feature video run of the synthetic branch."""
    return {
        "path": ".github/workflows/feature-video.yml",
        "status": "completed",
        "conclusion": "success",
        "head_branch": "topic",
        "head_repository": {"full_name": REPOSITORY},
        "repository": {"full_name": REPOSITORY},
        **changes,
    }


def http_error(code: int) -> urllib.error.HTTPError:
    """Return the error urllib raises for an HTTP status."""
    return urllib.error.HTTPError(API, code, "synthetic", email.message.Message(), None)


class FakeGitHub:
    """Answer workflow run requests from canned responses and keep each request."""

    def __init__(
        self,
        run: object,
        artifacts: Exception | Sequence[Mapping[str, object]] = (VIDEO,),
    ) -> None:
        """Serve ``run`` and its ``artifacts``; an exception is raised instead."""
        listing = (
            artifacts
            if isinstance(artifacts, Exception)
            else {"artifacts": list(artifacts)}
        )
        self.answers: dict[str, object] = {
            API: run,
            API + "/artifacts?per_page=100": listing,
        }
        self.requests: list[urllib.request.Request] = []

    def __call__(self, request: urllib.request.Request, timeout: float) -> io.BytesIO:
        """Answer one request as an opener does."""
        self.requests.append(request)
        answer = self.answers[request.full_url]
        if isinstance(answer, Exception):
            raise answer
        if isinstance(answer, bytes):
            return io.BytesIO(answer)
        return io.BytesIO(json.dumps(answer).encode())


def lookup(opener: FakeGitHub, **changes: Any) -> bool:
    """Ask whether the synthetic run recorded the synthetic branch."""
    arguments: dict[str, Any] = {
        "repository": REPOSITORY,
        "head": HEAD,
        "environ": {"GH_TOKEN": "synthetic-token"},
        "opener": opener,
        **changes,
    }
    return recording_run(RUN_ID, **arguments)


class FeatureEvidenceTests(unittest.TestCase):
    def test_changes_outside_the_gui_need_no_evidence(self) -> None:
        paths = [
            "src/OpenEtrm.Api/Program.cs",
            "docs/plan.md",
            "web/tests/app.test.mjs",
        ]
        self.assertIsNone(missing_evidence(paths, "", REPOSITORY, self.fail))

    def test_a_recording_run_or_a_stated_reason_satisfies_a_gui_change(self) -> None:
        for evidence in (
            f"[Party revision recording]({RUN}) of merge `13b1096`.",
            f"- {RUN}/artifacts/16069075452",
            "Not applicable: renames a private helper; nothing visible changes.",
            "not applicable: spacing only.",
            "- Not applicable: spacing only.",
            "+ Not applicable: spacing only.",
            "1. Not applicable: spacing only.",
            "2) Not applicable: spacing only.",
            "> Not applicable: spacing only.",
            "- [x] Not applicable: spacing only.",
            "* [ ] Not applicable: spacing only.",
            "**Not applicable:** spacing only.",
            "**Not applicable**: spacing only.",
            "- __Not applicable:__ spacing only.",
            "<!-- guidance -->Not applicable: shown after a comment.",
        ):
            with self.subTest(evidence=evidence):
                self.assertIsNone(check(body(evidence)))

    def test_a_gui_change_without_evidence_is_refused(self) -> None:
        for evidence in (
            "",
            "Video to follow.",
            "Not applicable:",
            "**Not applicable:**",
            "- [x] **Not applicable:**  ",
            "The change is not applicable to recording.",
            "<!-- Not applicable: hidden from the rendered description -->",
            "<!--\nNot applicable: hidden across lines\n-->",
            "<!-- unclosed guidance\n\nNot applicable: hidden to the end",
            f"<!-- {RUN} -->",
            "```\nNot applicable: shown as code, not stated\n```",
            f"~~~text\n{RUN}\n~~~",
            "```\nNot applicable: an unclosed fence runs to the end",
            RUN.replace(REPOSITORY, "elsewhere/openetrm"),
            RUN.replace(RUN_ID, "\u0661\u0662\u0663"),
            "https://video.example.invalid/party-revision.mp4",
        ):
            with self.subTest(evidence=evidence):
                self.assertIsNotNone(check(body(evidence), self.fail))

    def test_a_linked_run_must_be_a_confirmed_recording(self) -> None:
        asked: list[str] = []

        def unconfirmed(run: str) -> bool:
            asked.append(run)
            return False

        other = RUN.replace(RUN_ID, "42")
        problem = check(body(f"{RUN}\n\n{RUN}/job/7\n\n{other}"), unconfirmed)
        self.assertEqual(asked, [RUN_ID, "42"])
        self.assertIn(f"linked runs ({RUN_ID}, 42)", problem or "")
        self.assertIsNone(check(body(f"{other}\n\n{RUN}")))

    def test_evidence_must_be_under_the_feature_evidence_heading(self) -> None:
        elsewhere = f"## Verification\n\n{RUN}\n\n## Feature evidence\n\nTo do.\n"
        self.assertIsNotNone(check(elsewhere))
        self.assertIsNotNone(check(f"{RUN}\n"))
        nested = (
            f"## Feature evidence\n\n### Party revision\n\n{RUN}\n\n## Documentation\n"
        )
        self.assertIsNone(check(nested))
        sample = (
            "## Change\n\n```markdown\n## Feature evidence\n\n"
            "Not applicable: a sample description\n```\n\n"
            "## Feature evidence\n\nTo do.\n"
        )
        self.assertIsNotNone(check(sample))
        fenced_heading = body("```\n## Documentation\n```\n\nNot applicable: wording.")
        self.assertIsNone(check(fenced_heading))
        later = body("To do.") + "\n## Feature evidence\n\nNot applicable: wording.\n"
        self.assertIsNone(check(later))

    def test_headings_follow_the_rendered_markdown(self) -> None:
        reason = "\n\nNot applicable: wording only.\n"
        for heading in ("## Feature evidence", "   ## Feature evidence"):
            with self.subTest(heading=heading):
                self.assertIsNone(check(heading + reason))
        for heading in ("    ## Feature evidence", "##Feature evidence"):
            with self.subTest(heading=heading):
                self.assertIsNotNone(check(heading + reason))

    def test_descriptions_edited_in_the_browser_keep_their_sections(self) -> None:
        def edited(evidence: str) -> str:
            closed = body(evidence).replace(
                "## Feature evidence", "## Feature evidence ##"
            )
            return closed.replace("\n", "\r\n")

        self.assertIsNone(check(edited("Not applicable: wording only.")))
        self.assertIsNotNone(check(edited("To do.")))

    def test_the_unedited_template_is_not_evidence(self) -> None:
        template = (ROOT / ".github" / "pull_request_template.md").read_text()
        self.assertIsNotNone(check(template, self.fail))

    def test_an_unreadable_diff_requires_evidence(self) -> None:
        self.assertIsNotNone(
            missing_evidence(None, body("To do."), REPOSITORY, recorded)
        )
        self.assertIsNone(missing_evidence(None, body(RUN), REPOSITORY, recorded))


class RecordingRunTests(unittest.TestCase):
    def test_a_successful_recording_of_the_branch_is_confirmed(self) -> None:
        github = FakeGitHub(successful_run(), [BUNDLE, VIDEO])
        self.assertTrue(lookup(github))
        self.assertEqual(
            [request.full_url for request in github.requests],
            [API, API + "/artifacts?per_page=100"],
        )
        for request in github.requests:
            self.assertEqual(
                request.get_header("Authorization"), "Bearer synthetic-token"
            )

    def test_other_runs_are_not_confirmed(self) -> None:
        for changes in (
            {"path": ".github/workflows/ci.yml"},
            {"status": "in_progress", "conclusion": None},
            {"conclusion": "failure"},
            {"head_branch": "another-topic"},
            {"head_repository": {"full_name": "fork/openetrm"}},
            {"head_repository": None},
            {"repository": {"full_name": "elsewhere/openetrm"}},
        ):
            with self.subTest(changes=changes):
                self.assertFalse(lookup(FakeGitHub(successful_run(**changes))))

    def test_a_run_that_kept_no_video_is_not_confirmed(self) -> None:
        for artifacts in ([], [BUNDLE], [{**VIDEO, "expired": True}]):
            with self.subTest(artifacts=artifacts):
                self.assertFalse(lookup(FakeGitHub(successful_run(), artifacts)))

    def test_a_head_without_a_repository_is_not_confirmed(self) -> None:
        self.assertFalse(
            lookup(FakeGitHub(successful_run()), head={"ref": "topic", "repo": None})
        )

    def test_a_run_unknown_to_this_repository_is_not_confirmed(self) -> None:
        self.assertFalse(lookup(FakeGitHub(http_error(404))))

    def test_an_unanswered_lookup_is_an_error_not_a_refusal(self) -> None:
        for github in (
            FakeGitHub(http_error(500)),
            FakeGitHub(http_error(302)),
            FakeGitHub(urllib.error.URLError("synthetic outage")),
            FakeGitHub(b"not json"),
            FakeGitHub(successful_run(), http_error(503)),
        ):
            with self.subTest(answer=github.answers), self.assertRaises(RunLookupError):
                lookup(github)
        with self.assertRaisesRegex(RunLookupError, "GH_TOKEN"):
            lookup(FakeGitHub(successful_run()), environ={})

    def test_requests_use_the_configured_api(self) -> None:
        github = FakeGitHub(successful_run())
        github.answers = {
            url.replace(
                "https://api.github.com", "https://ghe.example.invalid/api/v3"
            ): answer
            for url, answer in github.answers.items()
        }
        environ = {
            "GH_TOKEN": "t",
            "GITHUB_API_URL": "https://ghe.example.invalid/api/v3",
        }
        self.assertTrue(lookup(github, environ=environ))


class JobTests(unittest.TestCase):
    def run_job(
        self,
        event: str,
        pull_request: dict[str, object],
        confirmed: Callable[..., bool] = lambda *_a, **_k: True,
    ) -> tuple[int, str]:
        """Run the check against a synthetic event payload; return status and output."""
        with tempfile.TemporaryDirectory() as temporary:
            payload = Path(temporary) / "event.json"
            payload.write_text(
                json.dumps({"pull_request": {"head": HEAD, **pull_request}})
            )
            environ = {
                "GITHUB_EVENT_NAME": event,
                "GITHUB_EVENT_PATH": str(payload),
                "GITHUB_REPOSITORY": REPOSITORY,
            }
            with (
                patch.dict(os.environ, environ),
                patch(
                    "check_feature_evidence.changed_paths", return_value=GUI_CHANGE
                ) as changed,
                patch("check_feature_evidence.recording_run", side_effect=confirmed),
                patch("builtins.print") as printed,
            ):
                status = main()
        # Editing the description or changing the target runs this check again,
        # so it compares the tested merge with any target branch.
        self.assertEqual(changed.call_args.kwargs, {"any_base": True})
        return status, printed.call_args.args[0]

    def test_missing_evidence_fails_the_job_with_an_annotation(self) -> None:
        status, output = self.run_job("pull_request", {"body": None})
        self.assertEqual(status, 1)
        self.assertTrue(output.startswith("::error title=Feature evidence::"))
        self.assertIn("Not applicable:", output)

    def test_a_confirmed_recording_passes_the_job(self) -> None:
        asked: list[tuple[str, dict[str, object]]] = []

        def confirmed(run: str, **keywords: object) -> bool:
            asked.append((run, keywords))
            return True

        status, _output = self.run_job("pull_request", {"body": body(RUN)}, confirmed)
        self.assertEqual(status, 0)
        self.assertEqual(asked, [(RUN_ID, {"repository": REPOSITORY, "head": HEAD})])

    def test_an_unanswered_lookup_fails_the_job_with_a_rerun_hint(self) -> None:
        def unanswered(run: str, **_keywords: object) -> bool:
            raise RunLookupError(f"GitHub answered 502 for run {run}")

        status, output = self.run_job("pull_request", {"body": body(RUN)}, unanswered)
        self.assertEqual(status, 1)
        self.assertTrue(output.startswith("::error title=Feature evidence::"))
        self.assertIn("502", output)
        self.assertIn("Rerun this check", output)

    def test_only_pull_requests_are_checked(self) -> None:
        with self.assertRaisesRegex(SystemExit, "pull requests"):
            self.run_job("push", {"body": body(RUN)})

    def test_the_job_reads_runs_only_for_open_pull_requests(self) -> None:
        workflow = (ROOT / ".github" / "workflows" / "feature-evidence.yml").read_text()
        self.assertIn("  actions: read\n", workflow)
        self.assertIn("GH_TOKEN: ${{ github.token }}", workflow)
        self.assertIn("if: github.event.pull_request.state == 'open'", workflow)


if __name__ == "__main__":
    unittest.main()
