"""Integrity and drift checks for the graphical capability and roadmap catalog."""

from __future__ import annotations

import json
import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "tools"))

import render_roadmap


class RoadmapCatalogTests(unittest.TestCase):
    def test_catalog_validates_against_repository_docs_and_matrix_completeness(
        self,
    ) -> None:
        data = render_roadmap.load_catalog(ROOT / "docs" / "roadmap-data.json")
        errors = render_roadmap.validate_catalog(data, ROOT)
        self.assertEqual(errors, [], "\n".join(errors))

    def test_generated_svg_and_markdown_match_canonical_catalog(self) -> None:
        drift = render_roadmap.check_outputs(ROOT)
        self.assertEqual(
            drift,
            [],
            "Generated roadmap files drifted from docs/roadmap-data.json; run "
            "`python3 tools/render_roadmap.py`:\n" + "\n".join(drift),
        )

    def test_svg_renders_valid_xml_with_accessible_minimum_font_size(self) -> None:
        import xml.etree.ElementTree as ET

        svg = (ROOT / "docs" / "images" / "capability-roadmap.svg").read_text(
            encoding="utf-8"
        )
        root = ET.fromstring(svg)
        width = float(root.attrib["width"])
        height = float(root.attrib["height"])
        for elem in root.iter():
            tag = elem.tag.rsplit("}", 1)[-1]
            if tag == "rect":
                x = float(elem.attrib["x"])
                y = float(elem.attrib["y"])
                w = float(elem.attrib["width"])
                h = float(elem.attrib["height"])
                self.assertGreaterEqual(x, 0.0)
                self.assertGreaterEqual(y, 0.0)
                self.assertLessEqual(x + w, width + 0.1)
                self.assertLessEqual(y + h, height + 0.1)
            elif tag == "text" and "font-size" in elem.attrib:
                self.assertGreaterEqual(float(elem.attrib["font-size"]), 12.0)
        for token in (
            "Built Today",
            "In Flight",
            "Upcoming",
            "Known Unknowns",
            "Unknown Unknowns",
            "Common Core",
            "Natural Gas",
            "Power &amp; Renewables",
            "Crude Oil",
            "LNG",
            "NGLs",
        ):
            self.assertIn(token, svg)

    def test_validate_catalog_catches_missing_doc_and_unknown_preset_id(self) -> None:
        data = json.loads(
            (ROOT / "docs" / "roadmap-data.json").read_text(encoding="utf-8")
        )
        data["capabilities"][0]["doc"] = "docs/does-not-exist.md"
        data["deskPresets"][0]["ids"].append("missing-id")
        errors = render_roadmap.validate_catalog(data, ROOT)
        self.assertTrue(
            any("docs/does-not-exist.md" in e for e in errors),
            errors,
        )
        self.assertTrue(
            any("missing-id" in e for e in errors),
            errors,
        )


if __name__ == "__main__":
    unittest.main()
