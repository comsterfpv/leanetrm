"""Evidence packaging checks independent of Chrome and FFmpeg."""

import argparse
import os
import sys
import tempfile
import unittest
from collections.abc import Callable
from pathlib import Path
from typing import cast
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
from record_feature_video import Timeline, capture, require_node, timeline_inputs


class TimelineTests(unittest.TestCase):
    def test_recording_requires_the_exact_repository_node_version(self) -> None:
        expected = (
            "v"
            + (Path(__file__).resolve().parents[1] / ".node-version")
            .read_text()
            .strip()
        )
        with patch(
            "record_feature_video.subprocess.check_output", return_value=expected
        ):
            self.assertEqual(require_node(), expected)
        with (
            patch(
                "record_feature_video.subprocess.check_output", return_value="v0.0.0"
            ),
            self.assertRaisesRegex(ValueError, "Use Node"),
        ):
            require_node()

    def test_elapsed_time_and_captions_are_preserved(self) -> None:
        concat, captions = timeline_inputs(
            {
                "duration": 32.5,
                "frames": [
                    {"file": "frame-0000.jpg", "at": 0},
                    {"file": "frame-0001.jpg", "at": 12.25},
                ],
                "captions": [
                    {"text": "Create an entity.", "at": 0},
                    {"text": "Saved.", "at": 20.5},
                ],
            }
        )
        self.assertIn("duration 12.250000", concat)
        self.assertIn("duration 20.250000", concat)
        self.assertIn("00:00:00.000 --> 00:00:20.500\nCreate an entity.", captions)
        self.assertIn("00:00:20.500 --> 00:00:32.500\nSaved.", captions)
        self.assertTrue(concat.endswith("file 'frame-0001.jpg'\n"))

    def test_invalid_or_incomplete_recordings_are_refused(self) -> None:
        valid = {
            "duration": 31,
            "frames": [{"file": "frame-0000.jpg", "at": 0}],
            "captions": [{"text": "Saved.", "at": 0}],
        }
        for change in (
            {"duration": 29},
            {"duration": 91},
            {"duration": float("nan")},
            {"frames": []},
            {"captions": []},
            {"frames": [{"file": "../private.jpg", "at": 0}]},
            {"frames": [{"file": "frame-0000.jpg", "at": -1}]},
            {"captions": [{"text": "<script>", "at": 0}]},
            {"captions": [{"text": "Saved.", "at": 32}]},
        ):
            with self.subTest(change=change), self.assertRaises(ValueError):
                timeline_inputs(cast(Timeline, {**valid, **change}))

    def test_unconfirmed_shutdown_retains_frames_with_the_owned_database(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            args = argparse.Namespace(
                dotnet=root / "dotnet", browser=root / "chrome", pg_bin=root
            )

            def unresolved(*arguments: object, **_keywords: object) -> None:
                frames = Path(cast(dict[str, str], arguments[5])["frames"])
                (frames / "frame-0000.jpg").write_bytes(b"synthetic capture")
                cast(list[object], arguments[4]).append(object())
                raise RuntimeError("Owned process cleanup is incomplete")

            def owned(
                checks: Callable[[Callable[[str], str], dict[str, object]], None],
                cleanup_ready: Callable[[], bool],
                **_keywords: object,
            ) -> None:
                try:
                    checks(lambda _sql: str(root), {"catalogId": "synthetic"})
                finally:
                    self.assertFalse(cleanup_ready())

            with (
                patch.dict(os.environ),
                patch("record_feature_video.subprocess.run"),
                patch("owned_lifecycle_browser.build_assets"),
                patch("preview_fixture.trading_fixture", return_value="fixture"),
                patch("preview_fixture.catalogue_fixture", return_value="fixture"),
                patch("owned_lifecycle_browser.run", side_effect=unresolved),
                patch("check_reference_editing.main", side_effect=owned),
                self.assertRaisesRegex(RuntimeError, "cleanup is incomplete"),
            ):
                capture(args, root / "output")
            self.assertEqual(
                (root / "feature-frames/frame-0000.jpg").read_bytes(),
                b"synthetic capture",
            )
            self.assertFalse((root / "output").exists())


if __name__ == "__main__":
    unittest.main()
