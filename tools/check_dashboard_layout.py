"""Account-owned dashboard layouts against a disposable synthetic preview."""

from collections.abc import Callable, Sequence
from copy import deepcopy
from typing import NotRequired, TypedDict
from uuid import uuid4

from preview_client import PreviewClient


class WidgetFixture(TypedDict):
    """Widget test input, including an intentionally forbidden field."""

    id: str
    kind: str
    config: dict[str, str | list[str]]
    board: dict[str, int]
    morning: dict[str, str | int]
    title: NotRequired[str]


class DockGroupFixture(TypedDict):
    """The single-group dock used by this HTTP scenario."""

    kind: str
    tabs: list[str]
    active: str


class DockFixture(TypedDict):
    """A saved group and its explicitly collapsed widgets."""

    layout: DockGroupFixture
    collapsed: list[str]


class LayoutFixture(TypedDict):
    """Layout test inputs, including an intentionally forbidden date."""

    version: int
    arrangement: str
    widgets: list[WidgetFixture]
    dock: NotRequired[DockFixture]
    asOf: NotRequired[str]


class LayoutReceipt(TypedDict, total=False):
    """Fields asserted from a saved layout or a structured refusal."""

    version: str
    layout: LayoutFixture
    code: str


def widget(
    kind: str, config: dict[str, str | list[str]], x: int, y: int
) -> WidgetFixture:
    """Create one explicit synthetic widget configuration."""
    return {
        "id": str(uuid4()),
        "kind": kind,
        "config": config,
        "board": {"x": x, "y": y, "w": 4, "h": 3},
        "morning": {"section": "prices_positions", "order": x + y},
    }


def run_checks(
    url: str, query: Callable[[str], str], browsers: Sequence[PreviewClient]
) -> None:
    """Check owner isolation and widget commands in two synthetic sessions."""
    passed = 0

    def check(name: str, condition: bool = True) -> None:
        """Assert a behavior and count its completed check."""
        nonlocal passed
        assert condition, name
        passed += 1
        print("PASS " + name, flush=True)

    trader, other_browser = browsers
    for session in browsers:
        session.call("profile", {"profile": "trader"})
    layout: LayoutFixture = {
        "version": 1,
        "arrangement": "board",
        "widgets": [
            widget(
                "latest_levels", {"curves": ["ng_henry_hub", "power_ercot_north"]}, 0, 0
            ),
            widget(
                "price_chart",
                {"curve": "ng_henry_hub", "contractId": str(uuid4())},
                4,
                0,
            ),
            widget("positions", {"definitionId": str(uuid4())}, 8, 0),
        ],
    }

    def save(
        session: PreviewClient,
        body: LayoutFixture,
        request_id: str | None = None,
        expected: str | None = None,
        status: int = 200,
    ) -> LayoutReceipt:
        """Send a layout command through ordinary account transport."""
        return session.call(
            "dashboard/layout",
            {
                "requestId": request_id or str(uuid4()),
                "layout": body,
                "expectedVersion": expected,
            },
            expected=status,
        )

    def refused(body: LayoutFixture, code: str = "dashboard_layout") -> bool:
        """Require the exact validation refusal for malformed input."""
        response = trader.call(
            "dashboard/layout",
            {"requestId": str(uuid4()), "layout": body, "expectedVersion": None},
            expected=422,
        )
        return response["code"] == code

    check(
        "account starts without a dashboard",
        trader.call("dashboard/layout") == {"version": None, "layout": None},
    )
    request_id = str(uuid4())
    saved = save(trader, layout, request_id)
    check(
        "layout follows the account into another browser session",
        other_browser.call("dashboard/layout") == saved and saved["layout"] == layout,
    )

    retried = save(trader, layout, request_id)
    check(
        "a retried save returns its first outcome",
        retried == saved and other_browser.call("dashboard/layout") == saved,
    )
    changed: LayoutFixture = {**layout, "arrangement": "morning"}
    conflict = save(trader, changed, request_id, status=409)
    check(
        "a request id reused for a different layout is a conflict",
        conflict["code"] == "dashboard_request_conflict"
        and other_browser.call("dashboard/layout") == saved,
    )

    stale = save(other_browser, changed, expected=None, status=409)
    stale_version = save(other_browser, changed, expected=str(uuid4()), status=409)
    check(
        "a stale expected version is refused and loses nothing",
        stale["code"] == stale_version["code"] == "dashboard_layout_conflict"
        and trader.call("dashboard/layout") == saved,
    )

    unknown_kind = deepcopy(layout)
    unknown_kind["widgets"][0]["kind"] = "news"
    unknown_section = deepcopy(layout)
    unknown_section["widgets"][0]["morning"]["section"] = "lunch"
    unknown_field = deepcopy(layout)
    unknown_field["widgets"][0]["title"] = "Gas"
    unknown_layout_field: LayoutFixture = {**layout, "asOf": "2026-10-30"}
    duplicate_id = deepcopy(layout)
    duplicate_id["widgets"][1]["id"] = duplicate_id["widgets"][0]["id"]
    no_curves = deepcopy(layout)
    no_curves["widgets"][0]["config"] = {"curves": []}
    repeated_curve = deepcopy(layout)
    repeated_curve["widgets"][0]["config"] = {
        "curves": ["ng_henry_hub", "ng_henry_hub"]
    }
    off_board = deepcopy(layout)
    off_board["widgets"][0]["board"]["x"] = 12
    crowded: LayoutFixture = {
        **layout,
        "widgets": [
            widget("positions", {"definitionId": str(uuid4())}, i % 12, i // 12)
            for i in range(33)
        ],
    }
    oversize: LayoutFixture = {
        **layout,
        "widgets": [
            widget(
                "latest_levels",
                {"curves": [f"oversize_curve_{n:02d}_" + "x" * 46 for n in range(12)]},
                i % 12,
                i // 12,
            )
            for i in range(32)
        ],
    }
    invalid_version: LayoutFixture = {**layout, "version": 2}
    invalid_arrangement: LayoutFixture = {**layout, "arrangement": "grid"}
    check(
        "unknown kinds, sections, fields and oversize layouts are refused",
        all(
            refused(body)
            for body in [
                unknown_kind,
                unknown_section,
                unknown_field,
                unknown_layout_field,
                duplicate_id,
                no_curves,
                repeated_curve,
                off_board,
                crowded,
                oversize,
                invalid_version,
                invalid_arrangement,
            ]
        )
        and trader.call("dashboard/layout") == saved,
    )

    morning = save(trader, changed, expected=saved["version"])
    check(
        "switching arrangement keeps every widget",
        [(w["id"], w["config"]) for w in morning["layout"]["widgets"]]
        == [(w["id"], w["config"]) for w in layout["widgets"]]
        and morning["layout"]["arrangement"] == "morning"
        and morning["version"] != saved["version"]
        and other_browser.call("dashboard/layout") == morning,
    )

    catalog = trader.call("dashboard/catalog")
    check(
        "the renderer publishes typed widgets and explicit headline limits",
        {w["kind"] for w in catalog["widgets"]}
        == {
            "curve_browser",
            "trades",
            "flows",
            "power_tools",
            "system_status",
            "latest_levels",
            "price_chart",
            "positions",
        },
    )
    added_widget = widget("trades", {}, 0, 4)
    put_request_id = str(uuid4())
    put_request = {
        "requestId": put_request_id,
        "expectedVersion": morning["version"],
        "widget": added_widget,
    }
    put = trader.call("dashboard/widgets/put", put_request)
    check(
        "put appends one widget while preserving every existing widget",
        put["layout"]["widgets"] == [*morning["layout"]["widgets"], added_widget],
    )
    replacement = deepcopy(added_widget)
    replacement["kind"] = "curve_browser"
    replaced = trader.call(
        "dashboard/widgets/put",
        {
            "requestId": str(uuid4()),
            "expectedVersion": put["version"],
            "widget": replacement,
        },
    )
    check(
        "put retries return their original outcome after another edit",
        trader.call("dashboard/widgets/put", put_request) == put
        and trader.call("dashboard/layout") == replaced,
    )
    check(
        "put refuses a stale version and cross-operation request id reuse",
        trader.call(
            "dashboard/widgets/put",
            {**put_request, "requestId": str(uuid4())},
            expected=409,
        )["code"]
        == "dashboard_layout_conflict"
        and trader.call(
            "dashboard/widgets/put",
            {**put_request, "requestId": request_id},
            expected=409,
        )["code"]
        == "dashboard_request_conflict"
        and save(trader, replaced["layout"], put_request_id, status=409)["code"]
        == "dashboard_request_conflict",
    )
    docked: LayoutFixture = {
        **replaced["layout"],
        "arrangement": "dock",
        "dock": {
            "layout": {
                "kind": "group",
                "tabs": [w["id"] for w in replaced["layout"]["widgets"]],
                "active": replacement["id"],
            },
            "collapsed": [],
        },
    }
    dock = save(trader, docked, expected=replaced["version"])
    tools_widget = widget("power_tools", {"items": ["power", "delivery"]}, 6, 4)
    dock_put = trader.call(
        "dashboard/widgets/put",
        {
            "requestId": str(uuid4()),
            "expectedVersion": dock["version"],
            "widget": tools_widget,
        },
    )
    check(
        "a put into a dock preserves tabs and selects the new widget",
        dock_put["layout"]["dock"]["layout"]["tabs"]
        == [*docked["dock"]["layout"]["tabs"], tools_widget["id"]]
        and dock_put["layout"]["dock"]["layout"]["active"] == tools_widget["id"],
    )

    other_browser.call("profile", {"profile": "admin"})
    other_browser.call("dashboard/layout", expected=403)
    other_browser.call("dashboard/catalog", expected=403)
    other_browser.call("dashboard/widgets/put", put_request, expected=403)
    save(other_browser, layout, status=403)
    check("an account without ReadMarketData cannot read or save")
    print(f"{passed} account dashboard-layout checks passed.", flush=True)
