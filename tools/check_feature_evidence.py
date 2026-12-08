"""Require a recording or a stated reason when a pull request changes the GUI."""

import json
import os
import re
import sys
import urllib.error
import urllib.request
from collections.abc import Callable, Mapping
from pathlib import Path
from typing import Any

# One opener for GitHub API calls with a token: it never follows a redirect.
from ci_impact import _open, changed_paths

GUI = "web/src/"
WORKFLOW = ".github/workflows/feature-video.yml"
# Markdown as GitHub renders it: fences and headings may be indented by up to
# three spaces; four make an indented code block.
FENCE = re.compile(r" {0,3}(`{3,}|~{3,})(.*)")
HEADING = re.compile(r" {0,3}(#{1,6})(?:[ \t]+(.*))?")
CLOSING_HASHES = re.compile(r"(?:^|[ \t]+)#+[ \t]*$")
COMMENT = re.compile(r"<!--.*?-->")
REASON = re.compile(
    r"^[ \t]*(?:>[ \t]*)*"  # block quotes
    r"(?:(?:[-*+]|\d{1,9}[.)])[ \t]+)?"  # a list item
    r"(?:\[[ xX]\][ \t]+)?"  # a task list box
    r"(?:Not applicable:|(?P<bold>\*\*|__|\*|_)Not applicable(?:(?P=bold):|:(?P=bold)))"
    r"[ \t]*\S",
    re.IGNORECASE | re.MULTILINE,
)


class RunLookupError(Exception):
    """GitHub could not say whether a linked run recorded the pull request."""


def rendered_lines(body: str) -> list[str]:
    """Return the body's lines with comments and fenced code blanked out.

    Neither is a statement in the rendered description: GitHub hides comments,
    an unclosed comment hides the rest of the body, and fenced code is shown as
    code until its closing fence or the end of the body.
    """
    lines: list[str] = []
    fence: tuple[str, int] | None = None
    in_comment = False
    for line in body.replace("\r\n", "\n").replace("\r", "\n").split("\n"):
        if fence is not None:
            closing = FENCE.fullmatch(line)
            if (
                closing
                and closing[1][0] == fence[0]
                and len(closing[1]) >= fence[1]
                and not closing[2].strip()
            ):
                fence = None
            lines.append("")
            continue
        if in_comment:
            end = line.find("-->")
            if end < 0:
                lines.append("")
                continue
            line, in_comment = line[end + 3 :], False
        elif (opening := FENCE.fullmatch(line)) and (
            # A backtick fence's info string cannot contain a backtick.
            opening[1][0] == "~" or "`" not in opening[2]
        ):
            fence = (opening[1][0], len(opening[1]))
            lines.append("")
            continue
        line = COMMENT.sub("", line)
        if (start := line.find("<!--")) >= 0:
            line, in_comment = line[:start], True
        lines.append(line)
    return lines


def evidence_sections(body: str) -> list[str]:
    """Return the rendered text under each Feature evidence heading of the body."""
    lines = rendered_lines(body)
    headings = [
        (index, len(heading[1]), CLOSING_HASHES.sub("", heading[2] or "").strip())
        for index, line in enumerate(lines)
        if (heading := HEADING.fullmatch(line))
    ]
    sections = []
    for position, (start, level, title) in enumerate(headings):
        if title.casefold() != "feature evidence":
            continue
        end = next(
            (index for index, later, _ in headings[position + 1 :] if later <= level),
            len(lines),
        )
        sections.append("\n".join(lines[start + 1 : end]))
    return sections


def missing_evidence(
    paths: list[str] | None,
    body: str,
    repository: str,
    confirmed: Callable[[str], bool],
) -> str | None:
    """Explain what a pull request still needs, or return None when nothing is missing.

    Args:
        paths: Files the pull request changes, or None when they could not be listed.
        body: The pull request description.
        repository: The ``owner/name`` whose workflow runs hold its recordings.
        confirmed: Whether a linked run ID is a recording of this pull request.
    """
    if paths is not None and not any(path.startswith(GUI) for path in paths):
        return None
    sections = evidence_sections(body)
    if any(REASON.search(section) for section in sections):
        return None
    link = re.compile(
        rf"https://github\.com/{re.escape(repository)}/actions/runs/([0-9]+)",
        re.IGNORECASE,
    )
    runs = list(
        dict.fromkeys(run for section in sections for run in link.findall(section))
    )
    if any(confirmed(run) for run in runs):
        return None
    scope = (
        f"changes {GUI}"
        if paths is not None
        else "has changes that could not be listed"
    )
    found = (
        f" None of the linked runs ({', '.join(runs)}) is a successful Feature video "
        "run of this branch that still keeps its video."
        if runs
        else ""
    )
    return (
        f"This pull request {scope}.{found} Under a 'Feature evidence' heading, link "
        f"the Feature video run that recorded it (https://github.com/{repository}/"
        "actions/runs/...) or start a line with 'Not applicable:' and the reason. "
        "See docs/feature-evidence.md."
    )


def recording_run(
    run: str,
    *,
    repository: str,
    head: Mapping[str, Any],
    environ: Mapping[str, str] = os.environ,
    opener: Callable[..., Any] = _open,
) -> bool:
    """Return whether a linked run is a Feature video recording of the head branch.

    The run must be a completed, successful run of the Feature video workflow
    in ``repository``, on the pull request's head branch and head repository,
    that still keeps a video. An earlier recording of the branch counts.

    Args:
        run: The workflow run ID from the link.
        repository: The ``owner/name`` the pull request targets.
        head: The pull request's ``head`` from the event payload.
        environ: Supplies ``GH_TOKEN`` and, on GitHub Enterprise, ``GITHUB_API_URL``.
        opener: Opens an API request without following redirects.

    Returns:
        False when the run is unknown to ``repository`` or is not such a recording.

    Raises:
        RunLookupError: GitHub could not be asked or gave no readable answer.
    """
    token = environ.get("GH_TOKEN") or environ.get("GITHUB_TOKEN")
    if not token:
        raise RunLookupError("GH_TOKEN is not set, so the run cannot be read")
    if not (
        re.fullmatch(r"[\w.-]+/[\w.-]+", repository) and re.fullmatch(r"[0-9]+", run)
    ):
        raise ValueError(f"Not a repository and run ID: {repository!r}, {run!r}")
    api = environ.get("GITHUB_API_URL", "https://api.github.com")
    url = f"{api}/repos/{repository}/actions/runs/{run}"

    def read(address: str) -> Any:
        request = urllib.request.Request(
            address,
            headers={
                "Authorization": "Bearer " + token,
                "Accept": "application/vnd.github+json",
            },
        )
        with opener(request, timeout=20) as response:
            return json.loads(response.read())

    head_repository = (head.get("repo") or {}).get("full_name")
    try:
        details = read(url)
        if not (
            isinstance(head_repository, str)
            and details.get("path") == WORKFLOW
            and details.get("status") == "completed"
            and details.get("conclusion") == "success"
            and details.get("head_branch") == head.get("ref")
            and (details.get("head_repository") or {}).get("full_name")
            == head_repository
            and (details.get("repository") or {}).get("full_name") == repository
        ):
            return False
        artifacts = read(url + "/artifacts?per_page=100")["artifacts"]
        return any(
            str(artifact.get("name", "")).endswith(".mp4")
            and artifact.get("expired") is False
            for artifact in artifacts
        )
    except urllib.error.HTTPError as error:
        if error.code == 404:
            return False
        raise RunLookupError(f"GitHub answered {error.code} for run {run}") from error
    except (OSError, ValueError, KeyError, TypeError, AttributeError) as error:
        raise RunLookupError(f"Run {run} could not be read: {error}") from error


def main() -> int:
    """Check the pull request whose event started this job."""
    event = os.environ["GITHUB_EVENT_NAME"]
    if event != "pull_request":
        raise SystemExit(
            f"Feature evidence is checked on pull requests, not {event} events"
        )
    payload = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text())
    request = payload["pull_request"]
    repository = os.environ["GITHUB_REPOSITORY"]
    try:
        problem = missing_evidence(
            # Editing the description or changing the target runs this check
            # again, so the tested merge can be compared with any target.
            changed_paths(Path.cwd(), event, payload, any_base=True),
            request["body"] or "",
            repository,
            lambda run: recording_run(run, repository=repository, head=request["head"]),
        )
    except RunLookupError as error:
        problem = f"Could not confirm the linked recording: {error}. Rerun this check."
    if problem:
        print("::error title=Feature evidence::" + problem, flush=True)
        return 1
    print("Feature evidence is complete or not required.", flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
