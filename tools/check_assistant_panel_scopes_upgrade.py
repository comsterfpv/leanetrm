"""Pre-0524 upgrade checks for panel-scoped assistant prompts and composite page reports (D562)."""

import json
from collections.abc import Callable, Mapping
from pathlib import Path
from uuid import uuid4

from assistant_context import migration_body
from check_agent_turns import (
    COMPOSITE_REPORT,
    REPORT,
    STATE_VALUES,
    SYNTHETIC_INSTANT,
    literal,
)
from check_fact_anchor_upgrade import run_checks as check_helpers

OPERATIONAL_REPORT = {"page": "jobs", "selection": {}}


def _turn_insert_sql(
    *,
    turn_id: str,
    tenant_id: str,
    workspace_id: str,
    runtime_set: str,
    state: str,
    page_report: Mapping[str, object],
    knowledge_mode: str = "current",
) -> str:
    """Builds a synthetic assistant.turns row insert for pre-0528 upgrade probes."""
    identities = {
        "id": f"'{turn_id}'",
        "conversation_id": f"'{uuid4()}'",
        "tenant_id": f"'{tenant_id}'",
        "workspace_id": f"'{workspace_id}'",
        "owner_id": f"'{uuid4()}'",
        "operation_id": f"'{uuid4()}'",
        "agent_id": f"'{uuid4()}'",
        "delegation_id": f"'{uuid4()}'",
        "catalog_id": f"'{uuid4()}'",
    }
    row = {
        **identities,
        "ordinal": "1",
        "agent_version": "1",
        "draft": "false",
        "question": "'Synthetic upgrade check question'",
        "page_report": literal(json.dumps(page_report)),
        "knowledge_mode": f"'{knowledge_mode}'",
        "included_turns": "'{}'",
        "runtime_set": f"'{runtime_set}'",
        "state": f"'{state}'",
        "answer": "''",
        "incomplete": "false",
        "generation": "1",
        "token_digest": f"'{'0' * 64}'",
        "session_digest": f"'{'c' * 64}'",
        "profile": "'Synthetic person'",
        "session_ends_at": SYNTHETIC_INSTANT,
        "asked_at": SYNTHETIC_INSTANT,
        **STATE_VALUES[state],
    }
    return (
        "SET LOCAL session_replication_role=replica;"
        f"INSERT INTO assistant.turns({','.join(row)}) VALUES({','.join(row.values())});"
        "SET LOCAL session_replication_role=origin;"
    )


def _check_unfinished_turns(query: Callable[[str], str], body: str) -> None:
    """Verifies 0528 refuses unfinished earlier-runtime turns and allows finished or turns_v24 turns."""
    cases = [
        *(("turns_v23", state, REPORT) for state in STATE_VALUES),
        ("turns_v22", "queued", REPORT),
        ("turns_v24", "queued", COMPOSITE_REPORT),
    ]
    for runtime_set, state, report in cases:
        turn_sql = _turn_insert_sql(
            turn_id=str(uuid4()),
            tenant_id=str(uuid4()),
            workspace_id=str(uuid4()),
            runtime_set=runtime_set,
            state=state,
            page_report=report,
        )
        refuses = runtime_set != "turns_v24" and "ended_at" not in STATE_VALUES[state]
        try:
            query(f"BEGIN;{turn_sql}{body}ROLLBACK;")
        except RuntimeError as error:
            assert (
                refuses
                and "assistant_panel_scopes_upgrade: unfinished earlier-runtime turns"
                in str(error)
                and "Start the installed release once and stop it" in str(error)
            ), error
        else:
            assert not refuses, (
                f"Migration 0528 applied over a {state} {runtime_set} turn"
            )
    print(
        "PASS migration 0528 refuses, naming the remedy, while an earlier-runtime turn is queued, "
        "running or cancelling, and applies over finished turns_v23 turns and an unfinished turns_v24 turn",
        flush=True,
    )


def _check_populated_upgrade(query: Callable[[str], str], body: str) -> None:
    """Verifies populated pre-0528 prompt, setting, and turn pin data migrates losslessly."""
    tenant, workspace, actor = str(uuid4()), str(uuid4()), str(uuid4())
    current_turn, operational_turn = str(uuid4()), str(uuid4())
    req_app, req_tool, req_curves, req_setting = (str(uuid4()) for _ in range(4))
    setup = (
        f"INSERT INTO security.tenants VALUES('{tenant}','synthetic_panel_scope_upgrade');"
        f"INSERT INTO security.workspaces VALUES('{tenant}','{workspace}','synthetic_panel_scope_upgrade');"
        f"INSERT INTO security.principals VALUES('{actor}','human',true);"
        f"INSERT INTO assistant.page_prompt_versions VALUES"
        f"('{tenant}','{workspace}','application',1,'Synthetic application prompt.','{actor}',{SYNTHETIC_INSTANT}),"
        f"('{tenant}','{workspace}','tool:read_current_page',1,'Synthetic tool prompt.','{actor}',{SYNTHETIC_INSTANT}),"
        f"('{tenant}','{workspace}','curves',1,'Synthetic curves prompt.','{actor}',{SYNTHETIC_INSTANT});"
        f"INSERT INTO assistant.page_prompt_commands VALUES"
        f"('{tenant}','{workspace}','{actor}','{req_app}','application',0,'Synthetic application prompt.',1),"
        f"('{tenant}','{workspace}','{actor}','{req_tool}','tool:read_current_page',0,'Synthetic tool prompt.',1),"
        f"('{tenant}','{workspace}','{actor}','{req_curves}','curves',0,'Synthetic curves prompt.',1);"
        f"INSERT INTO assistant.page_setting_versions VALUES"
        f"('{tenant}','{workspace}','curves',1,'{{\"reads\":\"allow\"}}'::jsonb,'{actor}',{SYNTHETIC_INSTANT});"
        f"INSERT INTO assistant.page_setting_commands VALUES"
        f"('{tenant}','{workspace}','{actor}','{req_setting}','curves',0,'{{\"reads\":\"allow\"}}'::jsonb,1);"
        + _turn_insert_sql(
            turn_id=current_turn,
            tenant_id=tenant,
            workspace_id=workspace,
            runtime_set="turns_v23",
            state="completed",
            page_report=REPORT,
            knowledge_mode="current",
        )
        + _turn_insert_sql(
            turn_id=operational_turn,
            tenant_id=tenant,
            workspace_id=workspace,
            runtime_set="turns_v23",
            state="completed",
            page_report=OPERATIONAL_REPORT,
            knowledge_mode="operational",
        )
        + f"INSERT INTO assistant.turn_instruction_pins VALUES"
        f"('{current_turn}','{tenant}','{workspace}','application',1),"
        f"('{current_turn}','{tenant}','{workspace}','tool:read_current_page',1),"
        f"('{operational_turn}','{tenant}','{workspace}','application',1);"
        f"INSERT INTO assistant.turn_prompt_pins VALUES"
        f"('{current_turn}','{tenant}','{workspace}','curves',1),"
        f"('{operational_turn}','{tenant}','{workspace}','jobs',NULL);"
    )
    six_panels = json.dumps(
        {
            "panels": [
                {"panelId": f"p{index}", "kind": kind, "selection": {}}
                for index, kind in enumerate(
                    (
                        "curves",
                        "blotter",
                        "jobs",
                        "iso_auctions",
                        "physical_operations",
                        "parties",
                    ),
                    start=1,
                )
            ],
            "focusedPanelId": "p1",
        }
    )
    seven_panels = json.dumps(
        {
            "panels": [
                {"panelId": f"p{index}", "kind": "curves", "selection": {}}
                for index in range(1, 8)
            ],
            "focusedPanelId": "p1",
        }
    )
    duplicate_id = json.dumps(
        {
            "panels": [
                {"panelId": "dup", "kind": "curves", "selection": {}},
                {"panelId": "dup", "kind": "blotter", "selection": {}},
            ],
            "focusedPanelId": "dup",
        }
    )
    conflicting_dates = json.dumps(
        {
            "panels": [
                {
                    "panelId": "p1",
                    "kind": "facility_quantities",
                    "selection": {},
                    "businessDate": "2026-04-01",
                },
                {
                    "panelId": "p2",
                    "kind": "physical_operations",
                    "selection": {},
                    "businessDate": "2026-04-02",
                },
            ],
            "focusedPanelId": "p1",
        }
    )
    oversized_report = json.dumps(
        {
            "panels": [
                {
                    "panelId": "main",
                    "kind": "curves",
                    "selection": {"pad": "x" * 13000},
                },
            ],
            "focusedPanelId": "main",
        }
    )
    verification = query(
        f"""BEGIN;
        {setup}
        CREATE TEMP TABLE before_prompts AS SELECT to_jsonb(v) value FROM assistant.page_prompt_versions v;
        CREATE TEMP TABLE before_prompt_cmds AS SELECT to_jsonb(v) value FROM assistant.page_prompt_commands v;
        CREATE TEMP TABLE before_settings AS SELECT to_jsonb(v) value FROM assistant.page_setting_versions v;
        CREATE TEMP TABLE before_setting_cmds AS SELECT to_jsonb(v) value FROM assistant.page_setting_commands v;
        CREATE TEMP TABLE before_turns AS SELECT to_jsonb(v) value FROM assistant.turns v;
        CREATE TEMP TABLE expected_pins AS
            SELECT turn_id, tenant_id, workspace_id, scope, version FROM assistant.turn_instruction_pins
            UNION
            SELECT turn_id, tenant_id, workspace_id, page AS scope, version FROM assistant.turn_prompt_pins;
        {body}
        DO $$
        BEGIN
            BEGIN
                UPDATE assistant.prompt_panel_scopes SET module_code='mutated' WHERE panel_kind='curves';
                RAISE EXCEPTION 'Expected UPDATE refusal on prompt_panel_scopes';
            EXCEPTION WHEN SQLSTATE '55000' THEN
                IF SQLERRM<>'Knowledge receipts are immutable' THEN RAISE; END IF;
            END;
            BEGIN
                DELETE FROM assistant.prompt_panel_scopes WHERE panel_kind='curves';
                RAISE EXCEPTION 'Expected DELETE refusal on prompt_panel_scopes';
            EXCEPTION WHEN SQLSTATE '55000' THEN
                IF SQLERRM<>'Knowledge receipts are immutable' THEN RAISE; END IF;
            END;
            BEGIN
                INSERT INTO assistant.page_prompt_versions VALUES('{tenant}','{workspace}','not_a_panel',1,'Bad scope.','{actor}',{SYNTHETIC_INSTANT});
                RAISE EXCEPTION 'Expected invalid prompt scope refusal';
            EXCEPTION WHEN SQLSTATE '23514' THEN
                IF SQLERRM<>'page_prompt_versions_scope_check' THEN RAISE; END IF;
            END;
            BEGIN
                INSERT INTO assistant.page_setting_versions VALUES('{tenant}','{workspace}','not_a_panel',1,'{{}}'::jsonb,'{actor}',{SYNTHETIC_INSTANT});
                RAISE EXCEPTION 'Expected invalid setting scope refusal';
            EXCEPTION WHEN SQLSTATE '23514' THEN
                IF SQLERRM<>'page_setting_versions_scope_check' THEN RAISE; END IF;
            END;
        END$$;
        SELECT json_build_object(
            'prompts_exact', NOT EXISTS(
                (SELECT value FROM before_prompts EXCEPT SELECT to_jsonb(v) FROM assistant.page_prompt_versions v)
                UNION ALL
                (SELECT to_jsonb(v) FROM assistant.page_prompt_versions v EXCEPT SELECT value FROM before_prompts)),
            'prompt_cmds_exact', NOT EXISTS(
                (SELECT value FROM before_prompt_cmds EXCEPT SELECT to_jsonb(v) FROM assistant.page_prompt_commands v)
                UNION ALL
                (SELECT to_jsonb(v) FROM assistant.page_prompt_commands v EXCEPT SELECT value FROM before_prompt_cmds)),
            'settings_exact', NOT EXISTS(
                (SELECT value FROM before_settings EXCEPT SELECT to_jsonb(v) FROM assistant.page_setting_versions v)
                UNION ALL
                (SELECT to_jsonb(v) FROM assistant.page_setting_versions v EXCEPT SELECT value FROM before_settings)),
            'setting_cmds_exact', NOT EXISTS(
                (SELECT value FROM before_setting_cmds EXCEPT SELECT to_jsonb(v) FROM assistant.page_setting_commands v)
                UNION ALL
                (SELECT to_jsonb(v) FROM assistant.page_setting_commands v EXCEPT SELECT value FROM before_setting_cmds)),
            'turns_exact', NOT EXISTS(
                (SELECT value FROM before_turns EXCEPT SELECT to_jsonb(v) FROM assistant.turns v)
                UNION ALL
                (SELECT to_jsonb(v) FROM assistant.turns v EXCEPT SELECT value FROM before_turns)),
            'pins_exact', NOT EXISTS(
                (SELECT turn_id, tenant_id, workspace_id, scope, version FROM expected_pins
                 EXCEPT
                 SELECT turn_id, tenant_id, workspace_id, scope, version FROM assistant.turn_instruction_pins)
                UNION ALL
                (SELECT turn_id, tenant_id, workspace_id, scope, version FROM assistant.turn_instruction_pins
                 EXCEPT
                 SELECT turn_id, tenant_id, workspace_id, scope, version FROM expected_pins)),
            'null_pin_preserved', EXISTS(
                SELECT 1 FROM assistant.turn_instruction_pins
                WHERE turn_id='{operational_turn}' AND scope='jobs' AND version IS NULL),
            'curves_pin_preserved', EXISTS(
                SELECT 1 FROM assistant.turn_instruction_pins
                WHERE turn_id='{current_turn}' AND scope='curves' AND version=1),
            'panel_scope_count', (SELECT count(*) FROM assistant.prompt_panel_scopes),
            'panel_scope_rls', (
                SELECT relrowsecurity AND relforcerowsecurity AND pg_get_userbyid(relowner)='openetrm_security_owner'
                FROM pg_class WHERE oid='assistant.prompt_panel_scopes'::regclass),
            'panel_scope_runtime_privs', (
                has_table_privilege('openetrm_runtime','assistant.prompt_panel_scopes','SELECT')
                OR has_table_privilege('openetrm_runtime','assistant.prompt_panel_scopes','INSERT')
                OR has_table_privilege('openetrm_runtime','assistant.prompt_panel_scopes','UPDATE')
                OR has_table_privilege('openetrm_runtime','assistant.prompt_panel_scopes','DELETE')),
            'scope_triggers_replaced_checks', (
                NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conname IN('page_prompt_versions_scope_check','page_setting_versions_scope_check'))
                AND EXISTS(SELECT 1 FROM pg_trigger WHERE tgrelid='assistant.page_prompt_versions'::regclass AND tgname='scope_check' AND NOT tgisinternal)
                AND EXISTS(SELECT 1 FROM pg_trigger WHERE tgrelid='assistant.page_setting_versions'::regclass AND tgname='scope_check' AND NOT tgisinternal)
                AND EXISTS(SELECT 1 FROM pg_trigger WHERE tgrelid='assistant.turns'::regclass AND tgname='pin_turn_instructions' AND NOT tgisinternal)),
            'superseded_dropped', (
                to_regclass('assistant.turn_prompt_pins') IS NULL
                AND to_regprocedure('assistant.is_prompt_page(text)') IS NULL
                AND to_regprocedure('assistant.pin_page_prompt()') IS NULL
                AND to_regprocedure('assistant.start_turn_with_page_prompt(uuid,bytea)') IS NULL
                AND to_regprocedure('assistant.start_turn_without_page_settings(uuid,bytea)') IS NULL),
            'stale_proc_refs', (
                SELECT count(*) FROM pg_proc
                WHERE position('is_prompt_page' IN prosrc)>0
                   OR position('turn_prompt_pins' IN prosrc)>0
                   OR position('start_turn_with_page_prompt' IN prosrc)>0
                   OR position('start_turn_without_page_settings' IN prosrc)>0
                   OR position('turns_v23' IN prosrc)>0),
            'scope_checks', (
                assistant.is_prompt_scope('curves')
                AND assistant.is_prompt_scope('iso_auctions')
                AND assistant.is_prompt_scope('application')
                AND assistant.is_prompt_scope('tool:read_current_page')
                AND NOT assistant.is_prompt_scope('unknown_panel')
                AND assistant.is_setting_scope('curves')
                AND assistant.is_setting_scope('application')
                AND NOT assistant.is_setting_scope('tool:read_current_page')
                AND NOT assistant.is_setting_scope('unknown_panel')),
            'report_checks', (
                assistant.composite_page_report_valid({literal(json.dumps(COMPOSITE_REPORT))})
                AND assistant.composite_page_report_valid({literal(six_panels)})
                AND NOT assistant.composite_page_report_valid({literal(json.dumps(REPORT))})
                AND NOT assistant.composite_page_report_valid({literal(seven_panels)})
                AND NOT assistant.composite_page_report_valid({literal(duplicate_id)})
                AND NOT assistant.composite_page_report_valid({literal(conflicting_dates)})
                AND NOT assistant.composite_page_report_valid({literal(oversized_report)})
                AND NOT assistant.composite_page_report_valid('null'::jsonb)
                AND NOT assistant.composite_page_report_valid('[]'::jsonb)
                AND NOT assistant.composite_page_report_valid('{{"panels":{{}},"focusedPanelId":"p1"}}'::jsonb)
                AND NOT assistant.composite_page_report_valid('{{"panels":[null],"focusedPanelId":"p1"}}'::jsonb)
                AND NOT assistant.composite_page_report_valid('{{"panels":[{{"panelId":"p1","kind":"facility_quantities","selection":{{}},"businessDate":"2026-02-31"}}],"focusedPanelId":"p1"}}'::jsonb)
                AND NOT assistant.is_operational_report('{{"panels":{{}},"focusedPanelId":"p1"}}'::jsonb)
                AND NOT assistant.is_operational_report('{{"panels":[null],"focusedPanelId":"p1"}}'::jsonb))
        )::text;
        ROLLBACK;"""
    )
    lines = [line for line in verification.splitlines() if line.strip()]
    report = json.loads(lines[-1])
    assert report == {
        "prompts_exact": True,
        "prompt_cmds_exact": True,
        "settings_exact": True,
        "setting_cmds_exact": True,
        "turns_exact": True,
        "pins_exact": True,
        "null_pin_preserved": True,
        "curves_pin_preserved": True,
        "panel_scope_count": 58,
        "panel_scope_rls": True,
        "panel_scope_runtime_privs": False,
        "scope_triggers_replaced_checks": True,
        "superseded_dropped": True,
        "stale_proc_refs": 0,
        "scope_checks": True,
        "report_checks": True,
    }, report
    print(
        "PASS populated migration 0528 preserves prompt/setting/turn history, backfills turn_prompt_pins "
        "into turn_instruction_pins, installs pg_dump-safe scope triggers, drops superseded objects, "
        "and enforces composite page_report contracts",
        flush=True,
    )


def run_checks(query: Callable[[str], str], migration: Path) -> None:
    """Runs pre-0528 helper-drift, drain-guard, and populated-database upgrade checks."""
    text = migration.read_text()
    contracts = json.loads(text.split("$assistant_helpers$")[1])
    check_helpers(
        query,
        migration,
        number="0528",
        guard="assistant_panel_scopes_upgrade",
        signatures=tuple(c["signature"] for c in contracts),
    )
    body = migration_body(text)
    _check_unfinished_turns(query, body)
    _check_populated_upgrade(query, body)
