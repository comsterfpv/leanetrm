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
from record_feature_video import Timeline, capture, main, require_node, timeline_inputs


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


class PublicationTests(unittest.TestCase):
    def setUp(self) -> None:
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.output = self.root / "evidence"
        executable = str(Path(sys.executable).resolve())
        arguments = ["record_feature_video.py", "--output", str(self.output)]
        for name in ("dotnet", "browser", "ffmpeg", "ffprobe", "pg-bin"):
            arguments.extend(["--" + name, executable])
        self.enterContext(patch.object(sys, "argv", arguments))
        self.enterContext(
            patch("record_feature_video.require_node", return_value="synthetic")
        )
        self.source = self.enterContext(patch("record_feature_video.source_identity"))
        self.source.return_value = {
            "commit": "synthetic",
            "dirty": False,
            "sourceSha256": "before",
        }
        self.versions = self.enterContext(
            patch("record_feature_video.subprocess.check_output")
        )
        self.versions.return_value = b"synthetic version\n"
        self.capture = self.enterContext(patch("record_feature_video.capture"))
        self.capture.side_effect = self.captured

    def captured(self, _args: argparse.Namespace, output: Path) -> None:
        """Model completed capture so tests exercise the real publication boundary."""
        (output / "duration.json").write_text("31")
        (output / "feature.mp4").write_bytes(b"synthetic media")

    def test_source_change_prevents_publication(self) -> None:
        before = self.source.return_value
        self.source.side_effect = [before, {**before, "sourceSha256": "after"}]
        with self.assertRaisesRegex(RuntimeError, "Source changed during recording"):
            main()
        self.capture.assert_called_once()
        self.assertEqual(list(self.root.iterdir()), [])

    def test_capture_failure_discards_staged_evidence(self) -> None:
        def incomplete(args: argparse.Namespace, output: Path) -> None:
            self.captured(args, output)
            raise RuntimeError("Owned process cleanup is incomplete")

        self.capture.side_effect = incomplete
        with self.assertRaisesRegex(RuntimeError, "cleanup is incomplete"):
            main()
        self.assertEqual(list(self.root.iterdir()), [])

    def test_missing_tool_provenance_prevents_publication(self) -> None:
        self.versions.side_effect = OSError("Tool version unavailable")
        with self.assertRaisesRegex(OSError, "Tool version unavailable"):
            main()
        self.capture.assert_called_once()
        self.assertEqual(list(self.root.iterdir()), [])

    def test_existing_evidence_is_preserved_without_starting_capture(self) -> None:
        self.output.mkdir()
        evidence = self.output / "feature.mp4"
        evidence.write_bytes(b"previously verified evidence")
        with patch("sys.stderr"), self.assertRaises(SystemExit) as refused:
            main()
        self.assertEqual(refused.exception.code, 2)
        self.capture.assert_not_called()
        self.assertEqual(evidence.read_bytes(), b"previously verified evidence")
        self.assertEqual(list(self.root.iterdir()), [self.output])
        self.assertEqual(list(self.output.iterdir()), [evidence])


if __name__ == "__main__":
    unittest.main()
