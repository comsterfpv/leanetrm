"""Qualify 0526 bounded visibility, lifecycle authorization and margin discovery.

Covers migration ``0526_bounded_trading_visibility_and_lifecycle_auth.sql`` and
``FuturesLifecycleActions.Discover``.
"""

import argparse
import json
import os
import shlex
import shutil
import subprocess
import sys
import tempfile
from datetime import UTC, datetime, timedelta
from pathlib import Path
from uuid import uuid4

SOURCE = Path(__file__).resolve().parents[1]
MIGRATION = "0526_bounded_trading_visibility_and_lifecycle_auth.sql"

GUARDED_FUNCTIONS = (
    "security.visible_trading_publications()",
    "security.visible_reference_revisions()",
    "security.visible_market_revisions()",
    "security.visible_curve_grid_slabs()",
    "security.trading_catalogs(text)",
    "security.market_catalogs(text)",
    "security.reference_catalogs(text)",
    "security.request_market_cut()",
    "security.market_access(uuid,text)",
    "security.trading_access(uuid,text)",
    "security.ppa_visible_at(uuid,integer,timestamp with time zone,uuid,timestamp with time zone)",
    "automation.close_sweep_candidates(automation.close_sweep_enrollments,uuid[],market_data.market_closes,uuid,text,uuid,uuid,uuid)",
    "automation.lifecycle_authorized(automation.jobs,uuid,timestamp with time zone)",
    "automation.lifecycle_until(automation.jobs,uuid,timestamp with time zone)",
    "automation.lifecycle_context_until(uuid,text)",
    "automation.lifecycle_permissions(uuid)",
    "automation.authorized_pre_pilot(automation.jobs)",
    "automation.pilot_service_eligible(automation.jobs,automation.workers)",
    "automation.pilot_service_eligible_pre_vol_surface_sweeps(automation.jobs,automation.workers)",
    "security.principal_has_permission(uuid,uuid,uuid,text,timestamp with time zone)",
    "security.grant_until(uuid,uuid,uuid,text,timestamp with time zone)",
)

parser = argparse.ArgumentParser(
    description=(
        "Qualify 0526 bounded trading/reference visibility, single-pass lifecycle "
        "authorization and per-trade futures margin discovery."
    )
)
parser.add_argument("--pg-bin", type=Path, required=True)
parser.add_argument("--dotnet", type=str, default=None)
parser.add_argument("--no-build", action="store_true")
parser.add_argument(
    "--skip-upgrade-guards",
    action="store_true",
    help="Run only post-migration behavior checks (used to confirm baseline TDD failures).",
)
ARGS = parser.parse_args()
PG = ARGS.pg_bin.resolve()
sys.path.insert(0, str(SOURCE / "tools"))
from assistant_context import check_guard, migration_body
from check_pilot_close import prepare as prepare_pilot_scheduler
from close_session_fixture import sql_session
from preview_fixture import (
    catalogue_fixture,
    futures_brokers_sql,
    trade_booking,
    trading_fixture,
)
from preview_fixture import (
    fixture as baseline,
)
from rate_curve_fixture import discount_default
from seed_fixture_market import load_market

env = {k: v for k, v in os.environ.items() if not k.startswith("PG")}
env["PGTZ"] = "UTC"
owned = Path(tempfile.mkdtemp(prefix="openetrm-trading-vis-", dir="/tmp")).resolve()
data = owned / "data"
port = "55489"
psql = [
    str(PG / "psql"),
    "-X",
    "-h",
    str(owned),
    "-p",
    port,
    "-U",
    "preview_owner",
    "-d",
    "postgres",
    "-qAt",
    "-v",
    "ON_ERROR_STOP=1",
]


def query_raw(sql: str, timeout: int = 90) -> subprocess.CompletedProcess[str]:
    """Run SQL via psql and return the completed process without raising."""
    return subprocess.run(
        psql,
        input=sql,
        text=True,
        capture_output=True,
        env=env,
        timeout=timeout,
        cwd=SOURCE,
        check=False,
    )


def query(sql: str, timeout: int = 90) -> str:
    """Run SQL via psql and return stripped stdout, raising on failure."""
    r = query_raw(sql, timeout=timeout)
    if r.returncode:
        raise RuntimeError(r.stderr)
    return r.stdout.strip()


def check(name: str, condition: bool, actual: object = None) -> None:
    """Assert a named verification condition and log its pass marker."""
    assert condition, f"{name}: {actual}"
    print("PASS " + name, flush=True)


def lit(value: object) -> str:
    """Serialize a Python value as a PostgreSQL jsonb literal."""
    return "'" + json.dumps(value).replace("'", "''") + "'::jsonb"


def expect_guard_failure(
    mutation: str,
    label: str,
    body: str,
    expected_object: str | None = None,
) -> None:
    """Verify migration 0526 rejects an unexpected database precondition."""
    r = query_raw(f"BEGIN;{mutation}\n{body}\nROLLBACK;")
    assert (
        r.returncode != 0
        and "trading_visibility_lifecycle_auth_upgrade" in r.stderr
        and (expected_object is None or expected_object in r.stderr)
    ), f"{label}: rc={r.returncode} stderr={r.stderr!r}"
    print("PASS migration 0526 refuses " + label, flush=True)


def func_calls(schema: str, func_name: str) -> int:
    """Read cumulative pg_stat_user_functions call count for a single function name."""
    raw = query(
        "SELECT coalesce(sum(calls), 0) FROM pg_stat_user_functions "
        f"WHERE schemaname='{schema}' AND funcname='{func_name}';"
    )
    return int(raw or "0")


def reset_stats() -> None:
    """Reset PostgreSQL statistics counters for deterministic per-operation assertions."""
    query("SELECT pg_stat_reset();")


startup_attempted = False
try:
    subprocess.run(
        [
            str(PG / "initdb"),
            "-D",
            str(data),
            "--auth-local=trust",
            "--auth-host=reject",
            "--encoding=UTF8",
            "--locale=C",
            "--no-instructions",
            "--username=preview_owner",
        ],
        check=True,
        capture_output=True,
        env=env,
        cwd=SOURCE,
    )
    startup_attempted = True
    subprocess.run(
        [
            str(PG / "pg_ctl"),
            "-D",
            str(data),
            "-w",
            "-t",
            "15",
            "-l",
            str(owned / "postgres.log"),
            "-o",
            shlex.join(
                [
                    "-k",
                    str(owned),
                    "-h",
                    "",
                    "-p",
                    port,
                    "-c",
                    "track_commit_timestamp=on",
                    "-c",
                    "track_functions=all",
                ]
            ),
            "start",
        ],
        check=True,
        capture_output=True,
        env=env,
        cwd=SOURCE,
    )
    assert Path(query("SHOW data_directory;")).resolve() == data

    migrations = sorted((SOURCE / "db/migrations").glob("[0-9][0-9][0-9][0-9]_*.sql"))
    target_path = next((p for p in migrations if p.name == MIGRATION), None)
    if target_path is None:
        if not ARGS.skip_upgrade_guards:
            raise AssertionError(f"Missing migration {MIGRATION}")
        query(
            (SOURCE / "db/bootstrap.sql").read_text()
            + "\n"
            + "\n".join(p.read_text() for p in migrations)
        )
    else:
        prior = [p for p in migrations if p.name < MIGRATION]
        later = [p for p in migrations if p.name > MIGRATION]
        query(
            (SOURCE / "db/bootstrap.sql").read_text()
            + "\n"
            + "\n".join(p.read_text() for p in prior)
        )

        # 1. Fail-closed upgrade guards on every guarded helper.
        if not ARGS.skip_upgrade_guards:
            sql_0526 = target_path.read_text()
            body_0526 = migration_body(sql_0526)
            check_guard(
                query,
                sql_0526,
                "0526",
                "trading_visibility_lifecycle_auth_upgrade",
                [
                    (f"ALTER FUNCTION {sig} SET work_mem='64kB';", sig)
                    for sig in GUARDED_FUNCTIONS
                ],
            )
            expect_guard_failure(
                "GRANT EXECUTE ON FUNCTION security.visible_trading_publications() TO PUBLIC;",
                "PUBLIC execute grant on visible_trading_publications",
                body_0526,
            )
            expect_guard_failure(
                "REVOKE EXECUTE ON FUNCTION security.visible_trading_publications() FROM openetrm_runtime;",
                "revoked runtime grant on visible_trading_publications",
                body_0526,
            )
            expect_guard_failure(
                "ALTER FUNCTION security.visible_trading_publications() OWNER TO CURRENT_USER;",
                "owner drift on visible_trading_publications",
                body_0526,
            )
            expect_guard_failure(
                "ALTER FUNCTION security.visible_trading_publications() SECURITY INVOKER;",
                "SECURITY INVOKER drift on visible_trading_publications",
                body_0526,
            )
            expect_guard_failure(
                "ALTER FUNCTION security.visible_trading_publications() STRICT;",
                "STRICT drift on visible_trading_publications",
                body_0526,
            )
            expect_guard_failure(
                "ALTER FUNCTION security.visible_trading_publications() STABLE;",
                "volatility drift on visible_trading_publications",
                body_0526,
            )
            expect_guard_failure(
                "ALTER FUNCTION security.visible_trading_publications() PARALLEL SAFE;",
                "parallelism drift on visible_trading_publications",
                body_0526,
            )
            expect_guard_failure(
                "ALTER FUNCTION security.visible_trading_publications() LEAKPROOF;",
                "LEAKPROOF drift on visible_trading_publications",
                body_0526,
            )
            expect_guard_failure(
                "CREATE OR REPLACE FUNCTION security.trading_catalogs(permission text) "
                "RETURNS SETOF uuid LANGUAGE plpgsql VOLATILE SECURITY DEFINER "
                "SET search_path=pg_catalog AS $$ BEGIN RETURN; END $$;",
                "body drift on trading_catalogs",
                body_0526,
            )
            expect_guard_failure(
                "DROP FUNCTION automation.lifecycle_context_until(uuid,text);",
                "missing guarded helper lifecycle_context_until",
                body_0526,
            )
            expect_guard_failure(
                "GRANT EXECUTE ON FUNCTION automation.lifecycle_context_until(uuid,text) TO openetrm_runtime;",
                "runtime execute grant on lifecycle_context_until",
                body_0526,
            )
            expect_guard_failure(
                "ALTER FUNCTION automation.lifecycle_until(automation.jobs,uuid,timestamp with time zone) OWNER TO CURRENT_USER;",
                "owner drift on lifecycle_until",
                body_0526,
            )
            expect_guard_failure(
                "GRANT SELECT ON security.operation_read_inputs TO PUBLIC;",
                "PUBLIC select grant on operation_read_inputs",
                body_0526,
                "unexpected view security.operation_read_inputs",
            )
            expect_guard_failure(
                "REVOKE SELECT ON security.operation_read_inputs FROM openetrm_runtime;",
                "revoked runtime select grant on operation_read_inputs",
                body_0526,
                "unexpected view security.operation_read_inputs",
            )
            expect_guard_failure(
                "GRANT SELECT (catalog_id) ON security.operation_read_inputs TO PUBLIC;",
                "column-level select grant on operation_read_inputs",
                body_0526,
                "unexpected view security.operation_read_inputs",
            )
            expect_guard_failure(
                "ALTER VIEW security.operation_read_inputs ALTER COLUMN trading_prefix SET DEFAULT 0;",
                "column default on operation_read_inputs",
                body_0526,
                "unexpected view security.operation_read_inputs",
            )
            expect_guard_failure(
                "ALTER VIEW security.operation_read_inputs SET (security_barrier = true);",
                "security_barrier drift on operation_read_inputs",
                body_0526,
                "unexpected view security.operation_read_inputs",
            )
            expect_guard_failure(
                "ALTER VIEW security.operation_read_inputs SET (security_invoker = true);",
                "security_invoker drift on operation_read_inputs",
                body_0526,
                "unexpected view security.operation_read_inputs",
            )
            expect_guard_failure(
                "ALTER VIEW security.operation_read_inputs OWNER TO CURRENT_USER;",
                "owner drift on operation_read_inputs",
                body_0526,
                "unexpected view security.operation_read_inputs",
            )
            expect_guard_failure(
                "CREATE OR REPLACE VIEW security.operation_read_inputs AS "
                "SELECT s.* FROM security.request_contexts q "
                "CROSS JOIN LATERAL unnest(q.read_sources) s WHERE false;",
                "view body drift on operation_read_inputs",
                body_0526,
                "unexpected view security.operation_read_inputs",
            )
            expect_guard_failure(
                "CREATE RULE tamper_del AS ON DELETE TO security.operation_read_inputs DO INSTEAD NOTHING;",
                "extra pg_rewrite rule on operation_read_inputs",
                body_0526,
                "unexpected view security.operation_read_inputs",
            )
            expect_guard_failure(
                "CREATE FUNCTION pg_temp.tamper_view_trig() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN OLD; END $$; "
                "CREATE TRIGGER tamper_trig INSTEAD OF DELETE ON security.operation_read_inputs "
                "FOR EACH ROW EXECUTE FUNCTION pg_temp.tamper_view_trig();",
                "INSTEAD OF trigger on operation_read_inputs",
                body_0526,
                "unexpected view security.operation_read_inputs",
            )
            for sibling_view, sibling_body in (
                (
                    "security.operation_knowledge",
                    (
                        "CREATE OR REPLACE VIEW security.operation_knowledge WITH (security_invoker=true) AS "
                        "SELECT catalog_id,id,effective_on,known_at,schedule_prefix AS known_through,coverage_from,certified_through "
                        "FROM security.operation_read_inputs WHERE false;"
                    ),
                ),
                (
                    "security.operation_trading",
                    (
                        "CREATE OR REPLACE VIEW security.operation_trading WITH (security_invoker=true) AS "
                        "SELECT catalog_id,id AS context_id,trading_prefix AS known_through "
                        "FROM security.operation_read_inputs WHERE false;"
                    ),
                ),
            ):
                expect_guard_failure(
                    f"ALTER VIEW {sibling_view} SET (security_invoker = false);",
                    f"security_invoker drift on {sibling_view}",
                    body_0526,
                    f"unexpected view {sibling_view}",
                )
                expect_guard_failure(
                    f"GRANT SELECT ON {sibling_view} TO PUBLIC;",
                    f"PUBLIC select grant on {sibling_view}",
                    body_0526,
                    f"unexpected view {sibling_view}",
                )
                expect_guard_failure(
                    sibling_body,
                    f"view body drift on {sibling_view}",
                    body_0526,
                    f"unexpected view {sibling_view}",
                )

        query(target_path.read_text() + "\n" + "\n".join(p.read_text() for p in later))

        # 2. Metadata & least-privilege ACL assertions for all new and replaced helpers.
        internal_sigs = (
            (
                "security.grants_until(uuid,uuid,uuid,text[],timestamp with time zone)",
                "v",
            ),
            (
                "automation.lifecycle_grants_until(automation.jobs,uuid,timestamp with time zone,text[])",
                "v",
            ),
            (
                "automation.lifecycle_authorized(automation.jobs,uuid,timestamp with time zone)",
                "v",
            ),
            (
                "automation.lifecycle_until(automation.jobs,uuid,timestamp with time zone)",
                "v",
            ),
            ("automation.lifecycle_context_until(uuid,text)", "v"),
            (
                "security.ppa_visible_at(uuid,integer,timestamp with time zone,uuid,timestamp with time zone)",
                "v",
            ),
            (
                "automation.close_sweep_candidates(automation.close_sweep_enrollments,uuid[],market_data.market_closes,uuid,text,uuid,uuid,uuid)",
                "s",
            ),
        )
        visibility_acl = [
            "openetrm_risk_worker=X/openetrm_security_owner",
            "openetrm_runtime=X/openetrm_security_owner",
            "openetrm_security_owner=X/openetrm_security_owner",
        ]
        owner_only_acl = ["openetrm_security_owner=X/openetrm_security_owner"]
        for sig, expected_vol, expected_acl in (
            *((s, vol, owner_only_acl) for s, vol in internal_sigs),
            ("security.visible_trading_publications()", "v", visibility_acl),
            ("security.visible_reference_revisions()", "v", visibility_acl),
            ("security.visible_market_revisions()", "v", visibility_acl),
            ("security.visible_curve_grid_slabs()", "v", visibility_acl),
        ):
            meta = json.loads(
                query(
                    "SELECT jsonb_build_object("
                    "'owner',pg_get_userbyid(p.proowner),'secdef',p.prosecdef,"
                    "'strict',p.proisstrict,'leakproof',p.proleakproof,"
                    "'volatile',p.provolatile,'parallel',p.proparallel,"
                    "'config',p.proconfig,"
                    "'acl',(SELECT jsonb_agg(x::text ORDER BY x::text COLLATE \"C\") "
                    "FROM unnest(coalesce(p.proacl,acldefault('f',p.proowner))) x)"
                    f")::text FROM pg_proc p WHERE p.oid=to_regprocedure('{sig}');"
                )
            )
            check(
                f"metadata and ACL for {sig}",
                meta["owner"] == "openetrm_security_owner"
                and meta["secdef"] is True
                and meta["strict"] is False
                and meta["leakproof"] is False
                and meta["volatile"] == expected_vol
                and meta["parallel"] == "u"
                and meta["config"] == ["search_path=pg_catalog"]
                and meta["acl"] == expected_acl,
                meta,
            )
        for internal_sig, _ in internal_sigs:
            for role in (
                "public",
                "openetrm_runtime",
                "openetrm_risk_worker",
                "openetrm_scheduler",
                "openetrm_authenticator",
            ):
                denied = query(
                    f"SELECT NOT has_function_privilege('{role}','{internal_sig}','EXECUTE');"
                )
                check(f"{role} cannot execute {internal_sig}", denied == "t", denied)

    # 3. Load synthetic market, trading fixture, 120 trading publications, and a 25-occurrence futures margin job.
    reference_sql, market_sql, security_sql, manifest = baseline(
        SOURCE, fixing_frames=True
    )
    query(reference_sql)
    security_sql = load_market(query, market_sql, security_sql, manifest)
    if security_sql.strip():
        query(security_sql)
    catalog, tenant, workspace = (
        manifest[k] for k in ("catalogId", "tenantId", "workspaceId")
    )
    query(trading_fixture(catalog))
    publication = f"(SELECT max(publication_order) FROM trading.publications WHERE catalog_id='{catalog}')"
    reference = (
        f"'{manifest['referenceCatalogId']}','{manifest['referenceRevisionId']}'"
    )
    query(
        f"BEGIN;INSERT INTO trading.publications SELECT '{catalog}',max(publication_order)+1,pg_current_xact_id() "
        f"FROM trading.publications WHERE catalog_id='{catalog}';"
        + discount_default(
            catalog,
            str(uuid4()),
            manifest["revisionId"],
            reference,
            "usd",
            "interest_rates",
            publication,
            "2020-01-01T00:00:00Z",
        )
        + "COMMIT;"
    )
    query(f"SELECT security.initialize_operating_policies('{tenant}','{workspace}');")
    query(catalogue_fixture(manifest, "https://preview.invalid"))
    query(
        "INSERT INTO security.role_permissions SELECT role_id,'RunScenario' "
        "FROM security.role_permissions WHERE permission='AmendTrade' ON CONFLICT DO NOTHING;"
    )

    def issue_human(profile: str = "trader") -> str:
        """Issue a short-lived human interactive context token for ``profile``."""
        return query(
            "SET SESSION AUTHORIZATION preview_authenticator;"
            f"SELECT security.issue_context('https://preview.invalid','{profile}','human_interactive',"
            f"'{tenant}','{workspace}',NULL,'preview_runtime',60);"
        )

    def call_as(sql: str, profile: str = "trader") -> str:
        """Execute ``sql`` in a committed runtime transaction as ``profile``."""
        token = issue_human(profile)
        return query(
            f"SET SESSION AUTHORIZATION preview_runtime;BEGIN;SELECT security.use_context('{token}');{sql}COMMIT;"
        )

    def capture_ctx(
        day: str = "2020-12-21", profile: str = "trader"
    ) -> dict[str, object]:
        """Resolve and return a D435 ephemeral read cut for ``day``."""
        token = issue_human(profile)
        lines = query(
            f"SET SESSION AUTHORIZATION preview_runtime;BEGIN;SELECT security.use_context('{token}');"
            f"SELECT 'CTX|'||row_to_json(c)::text FROM security.resolve_read_cut('{catalog}','{day}',NULL,false) c;"
            "SELECT security.finish_operation_read();COMMIT;"
        ).splitlines()
        out: dict[str, object] = json.loads(
            next(line.split("|", 1)[1] for line in lines if line.startswith("CTX|"))
        )
        out["effective_on"] = day
        return out

    def register_sql(ctx: dict[str, object]) -> str:
        """Build the SQL statement registering a read source without binding read-only mode."""
        return (
            f"SELECT security.register_read_source('{catalog}','{ctx['id']}','{ctx['effective_on']}',"
            f"'{ctx['known_at']}',{ctx['known_through']},'{ctx['system_id']}',{ctx['timeline']});"
        )

    def bind_sql(ctx: dict[str, object]) -> str:
        """Build the SQL statement binding an operation read cut onto the active context."""
        return (
            f"SELECT security.bind_operation_read('{catalog}','{ctx['id']}','{ctx['effective_on']}',"
            f"'{ctx['known_at']}',{ctx['known_through']},'{ctx['system_id']}',{ctx['timeline']});"
        )

    # Seed 120 extra trading publications with knowledge receipts so O(N_publications) regressions stand out clearly.
    extra_pubs = 120
    query(
        f"""
        BEGIN;
        INSERT INTO trading.publications(catalog_id, publication_order, publication_xid)
        SELECT '{catalog}', base + g, pg_current_xact_id()
        FROM (SELECT max(publication_order) AS base FROM trading.publications WHERE catalog_id='{catalog}') b,
             generate_series(1, {extra_pubs}) g;
        COMMIT;
        """
    )
    # Record a mid-point cutoff (certifying receipts) before adding one more late publication.
    mid_ctx = capture_ctx("2020-12-18")
    mid_pub_count = int(
        query(
            f"SELECT count(*) FROM trading.knowledge_receipts WHERE catalog_id='{catalog}';"
        )
    )
    query(
        f"BEGIN;INSERT INTO trading.publications SELECT '{catalog}',max(publication_order)+1,pg_current_xact_id() "
        f"FROM trading.publications WHERE catalog_id='{catalog}';COMMIT;"
    )
    late_pub_order = int(
        query(
            f"SELECT max(publication_order) FROM trading.publications WHERE catalog_id='{catalog}';"
        )
    )
    check(
        "seeded >= 120 trading publications", mid_pub_count >= extra_pubs, mid_pub_count
    )

    # Book two futures on the synthetic contract:
    # (a) trade_many: adopted to a 25-occurrence policy (25 due daily occurrences <= 2020-12-21T16:00:00Z + final)
    # (b) trade_future_only: adopted to a policy with only future occurrences (> 2020-12-21T16:00:00Z)
    book = "d1000000-0000-0000-0000-000000000001"
    contract = "50000000-0000-0000-0000-000000000001"
    booked_many = json.loads(
        call_as(
            f"SELECT security.book_futures_with_brokers('{catalog}','{uuid4()}','{book}','{manifest['revisionId']}',"
            f"'future','{contract}','2020-11-01T15:00:00Z',NULL,2,3,'contract_lot_execution_pnl_v2',NULL,NULL,NULL,"
            f"{lit(trade_booking())},'{futures_brokers_sql(trade_booking())}'::jsonb)::text;"
        )
    )
    booked_later = json.loads(
        call_as(
            f"SELECT security.book_futures_with_brokers('{catalog}','{uuid4()}','{book}','{manifest['revisionId']}',"
            f"'future','{contract}','2020-12-18T15:00:00Z',NULL,1,3,'contract_lot_execution_pnl_v2',NULL,NULL,NULL,"
            f"{lit(trade_booking())},'{futures_brokers_sql(trade_booking())}'::jsonb)::text;"
        )
    )

    # Ensure daily_settlement observations exist for all 25 daily occurrence instants on the synthetic future series.
    sample_obs_id = query(
        f"SELECT o.id FROM market_data.observations o "
        f"JOIN market_data.series s ON (s.catalog_id,s.revision_id,s.id)=(o.catalog_id,o.definition_revision_id,o.series_id) "
        f"WHERE o.catalog_id='{catalog}' AND o.definition_revision_id='{manifest['revisionId']}' "
        f"AND s.contract_id='{contract}' AND o.role='daily_settlement' ORDER BY o.observed_at DESC LIMIT 1;"
    )
    assert sample_obs_id, (
        "Missing baseline daily_settlement observation for synthetic future contract"
    )
    occ_base = datetime(2020, 11, 24, 16, 0, 0, tzinfo=UTC)
    due_occurrences: list[dict[str, str]] = []
    extra_obs_sql: list[str] = []
    for idx in range(25):
        at_dt = occ_base + timedelta(days=idx)
        at_iso = at_dt.strftime("%Y-%m-%dT%H:%M:%SZ")
        due_iso = (at_dt + timedelta(days=1)).strftime("%Y-%m-%dT%H:%M:%SZ")
        due_occurrences.append(
            {"id": str(uuid4()), "at": at_iso, "dueAt": due_iso, "phase": "daily"}
        )
        obs_id = str(uuid4())
        extra_obs_sql.append(
            f"""
            INSERT INTO market_data.observations(
                catalog_id, id, definition_revision_id, series_id, reference_catalog_id,
                reference_revision_id, source_code, source_event_id, source_revision_id,
                role, publication_state, observed_at, received_at, value, corrects_id
            )
            SELECT o.catalog_id, '{obs_id}', o.definition_revision_id, o.series_id, o.reference_catalog_id,
                   o.reference_revision_id, o.source_code, 'synthetic-margin-day-{idx}', '1',
                   o.role, 'final', '{at_iso}', '{at_iso}', o.value, NULL
            FROM market_data.observations o
            WHERE o.catalog_id='{catalog}' AND o.id='{sample_obs_id}'
              AND NOT EXISTS (
                  SELECT 1 FROM market_data.observations e
                  WHERE e.catalog_id=o.catalog_id AND e.definition_revision_id=o.definition_revision_id
                    AND e.series_id=o.series_id AND e.source_code=o.source_code
                    AND e.role=o.role AND e.observed_at='{at_iso}'
              );
            """
        )
    query("BEGIN;\n" + "\n".join(extra_obs_sql) + "\nCOMMIT;")

    final_at = query(
        f"SELECT to_char(expiry_at AT TIME ZONE 'UTC','YYYY-MM-DD\"T\"HH24:MI:SS\"Z\"') "
        f"FROM market_data.contracts WHERE(catalog_id,revision_id,id)=('{catalog}','{manifest['revisionId']}','{contract}');"
    )
    policy_many_id = str(uuid4())
    policy_many = {
        "id": policy_many_id,
        "definitionRevisionId": manifest["revisionId"],
        "contractId": contract,
        "settlementCurve": "future",
        "referenceCatalogId": manifest["referenceCatalogId"],
        "referenceRevisionId": manifest["referenceRevisionId"],
        "currency": "usd",
        "fromAt": "2020-01-01T00:00:00Z",
        "untilAt": "2021-01-01T00:00:00Z",
        "opening": "include_opening_instant",
        "increment": "0.01",
        "tie": "to_even",
        "stage": "payment_total",
        "roundingScope": "held_binding_difference_payment_total_v1",
        "implementation": "dated_futures_margin_policy_v1",
        "occurrences": [
            *due_occurrences,
            {
                "id": str(uuid4()),
                "at": final_at,
                "dueAt": "2020-12-29T16:00:00Z",
                "phase": "final",
            },
        ],
    }
    policy_later_id = str(uuid4())
    policy_later = {
        **policy_many,
        "id": policy_later_id,
        "occurrences": [
            {
                "id": str(uuid4()),
                "at": final_at,
                "dueAt": "2020-12-29T16:00:00Z",
                "phase": "final",
            },
        ],
    }
    for pol in (policy_many, policy_later):
        pol_ctx = capture_ctx("2020-12-18", "editor")
        call_as(
            register_sql(pol_ctx)
            + f"SELECT settlement_data.save_futures_margin_policy('{catalog}',"
            f"{lit({'operationId': str(uuid4()), 'expectedRevision': 0, 'contextId': pol_ctx['id'], 'asOf': '2020-12-18T16:00:00Z', 'policy': pol})});"
            "SELECT security.finish_operation_read();",
            "editor",
        )
    for tr_rec, pol_id in (
        (booked_many, policy_many_id),
        (booked_later, policy_later_id),
    ):
        adopt_ctx = capture_ctx("2020-12-18")
        call_as(
            register_sql(adopt_ctx)
            + f"SELECT settlement_data.adopt_futures_margin('{catalog}',"
            f"{lit({'operationId': str(uuid4()), 'tradeId': tr_rec['tradeId'], 'bindingId': tr_rec['bindingId'], 'expectedRevision': 1, 'policyId': pol_id, 'policyRevision': 1, 'contextId': adopt_ctx['id'], 'asOf': '2020-12-18T16:00:00Z', 'adoption': 'native_execution_inception_v1'})});"
            "SELECT security.finish_operation_read();"
        )

    # Record a session close for 2020-12-18 so we can create a real lifecycle_action_v1 futures.margin job.
    query(
        "INSERT INTO security.role_permissions "
        "SELECT role_id, p FROM security.role_permissions "
        "CROSS JOIN unnest(ARRAY['RunJobs','PublishMarketData']) p "
        "WHERE permission='AmendTrade' ON CONFLICT DO NOTHING;"
    )
    sql_session(
        query,
        manifest,
        "synthetic_bounded_margin",
        "test_business",
        "16:00",
        ["future"],
        ["trader"],
    )
    pins = json.loads(
        query(
            f"SELECT jsonb_agg(jsonb_build_object('definitionRevisionId',o.definition_revision_id,"
            f"'seriesId',o.series_id,'observationId',o.id,'inputUse','variable')) "
            f"FROM market_data.observations o "
            f"JOIN market_data.series s ON (s.catalog_id,s.revision_id,s.id)=(o.catalog_id,o.definition_revision_id,o.series_id) "
            f"WHERE o.catalog_id='{catalog}' AND o.definition_revision_id='{manifest['revisionId']}' "
            f"AND s.contract_id='{contract}' AND o.role='daily_settlement' AND o.observed_at='2020-12-18T16:00:00Z';"
        )
    )
    members = [
        {
            "definitionRevisionId": manifest["revisionId"],
            "curve": "future",
            "contractId": contract,
            "ordinal": 0,
            "scope": "root",
        }
    ]
    close_id = call_as(
        f"SELECT security.register_market_close('{catalog}','{manifest['revisionId']}','{uuid4()}',"
        f"'Synthetic 2020-12-18 close','synthetic_bounded_margin','2020-12-18','2020-12-18T16:00:00Z',"
        f"{lit(pins)},{lit(members)});"
    )

    # Save an automatic futures.margin action policy and provision pilot scheduler with AmendTrade.
    action_policy_id = str(uuid4())
    call_as(
        f"SELECT lifecycle.save_policy('{catalog}',"
        f"{lit({'operationId': str(uuid4()), 'policyId': action_policy_id, 'expectedRevision': 0, 'action': 'futures.margin', 'mode': 'automatic', 'fromAt': '2020-01-01T00:00:00Z', 'untilAt': '2021-01-01T00:00:00Z', 'implementation': 'explicit_lifecycle_action_policy_v1'})});"
    )
    prepare_pilot_scheduler(query, manifest)
    query(
        "INSERT INTO security.role_permissions "
        "SELECT role_id, 'AmendTrade' FROM security.role_permissions WHERE permission='ImportObservations' "
        "ON CONFLICT DO NOTHING;"
    )

    now = datetime.now(UTC)
    through_occ_id = due_occurrences[-1]["id"]
    job_req = {
        "schedule": {
            "requestId": str(uuid4()),
            "name": "Synthetic 25-occurrence futures margin job",
            "operation": "lifecycle_action_v1",
            "dueAt": (now - timedelta(seconds=1)).isoformat(),
            "expiresAt": (now + timedelta(hours=2)).isoformat(),
            "intervalSeconds": None,
            "timeZone": "UTC",
            "misfire": "run_once",
            "overlap": "forbid",
            "timeoutSeconds": 30,
            "maximumAttempts": 2,
            "profileId": None,
            "profileVersion": None,
        },
        "definition": {
            "closeId": close_id,
            "target": {
                "handler": "futures",
                "scopeId": booked_many["tradeId"],
                "bindingId": booked_many["bindingId"],
            },
            "action": "futures.margin",
            "occurrenceId": through_occ_id,
            "policyId": action_policy_id,
            "policyRevision": 1,
            "knowledgePolicy": "current_knowledge_at_execution_v1",
            "settingsPolicy": "source_known_exact_action_settings_v1",
            "inputPolicy": "source_derived_only_no_cash_corrections_v1",
            "settings": {
                "tradeRevision": 1,
                "optionProfileRevision": None,
                "swapProfileId": None,
                "swapProfileRevision": None,
                "marginPolicyId": policy_many_id,
                "marginPolicyRevision": 1,
            },
        },
    }
    created_job = json.loads(
        call_as(
            f"SELECT automation.create_lifecycle_job('{catalog}',{lit(job_req)})::text;"
        )
    )["outcome"]
    job_id = created_job["id"]
    check("created lifecycle_action_v1 futures.margin job", bool(job_id), created_job)

    # 4. Claim a lifecycle run and test O(1) bounds for visible_trading_publications,
    #    visible_reference_revisions, visible_market_revisions, visible_curve_grid_slabs and lifecycle_context_until!
    claim = json.loads(
        query(
            f"SET SESSION AUTHORIZATION pilot_fixture_scheduler;"
            f"SELECT automation.claim_lifecycle_next('{uuid4()}',120)::text;"
        )
    )
    check("claimed futures.margin job", claim["jobId"] == job_id, claim)

    def issue_lifecycle_token() -> str:
        """Issue a scoped lifecycle execution context token for the claimed run."""
        return query(
            f"SET SESSION AUTHORIZATION pilot_fixture_scheduler;"
            f"SELECT automation.issue_lifecycle_context('{claim['id']}',{claim['fence']},'{claim['workerId']}');"
        )

    # Admit occurrence inputs once, then capture the ephemeral source cut inside each lifecycle test transaction.
    query(
        f"SET SESSION AUTHORIZATION pilot_fixture_runtime;BEGIN;"
        f"SELECT security.use_context('{issue_lifecycle_token()}');"
        "SELECT automation.admit_occurrence_inputs();SELECT security.finish_operation_read();COMMIT;"
    )
    late_ctx = capture_ctx("2020-12-18")

    # 4a. visible_trading_publications() must call trading_catalogs ONCE (O(1)), not O(N_publications)!
    tok = issue_lifecycle_token()
    reset_stats()
    vis_lines = query(
        f"SET SESSION AUTHORIZATION pilot_fixture_runtime;BEGIN;"
        f"SELECT security.use_context('{tok}');"
        f"{bind_sql(late_ctx)}"
        "SELECT 'CNT|'||count(*)::text FROM security.visible_trading_publications();"
        "SELECT security.finish_operation_read();COMMIT;"
    ).splitlines()
    vis_pub_count = int(
        next(line.split("|", 1)[1] for line in vis_lines if line.startswith("CNT|"))
    )
    tc_calls = func_calls("security", "trading_catalogs")
    lcu_calls = func_calls("automation", "lifecycle_context_until")
    check(
        "visible_trading_publications returns all visible publications",
        vis_pub_count >= extra_pubs,
        vis_pub_count,
    )
    check(
        "visible_trading_publications evaluates trading_catalogs O(1) times (== 1)",
        tc_calls == 1,
        f"trading_catalogs={tc_calls} for {vis_pub_count} publications",
    )
    check(
        "visible_trading_publications evaluates lifecycle_context_until O(1) times (<= 10)",
        lcu_calls <= 10,
        f"lifecycle_context_until={lcu_calls} for {vis_pub_count} publications",
    )

    # 4b. visible_reference_revisions(), visible_market_revisions(), visible_curve_grid_slabs() O(1) catalog calls.
    tok = issue_lifecycle_token()
    reset_stats()
    query(
        f"SET SESSION AUTHORIZATION pilot_fixture_runtime;BEGIN;"
        f"SELECT security.use_context('{tok}');"
        f"{bind_sql(late_ctx)}"
        "SELECT count(*) FROM security.visible_reference_revisions();"
        "SELECT security.finish_operation_read();COMMIT;"
    )
    mc_calls = func_calls("security", "market_catalogs")
    rc_calls = func_calls("security", "reference_catalogs")
    check(
        "bound visible_reference_revisions evaluates market_catalogs and reference_catalogs <= 1 time",
        mc_calls <= 1 and rc_calls <= 1,
        f"market_catalogs={mc_calls}, reference_catalogs={rc_calls}",
    )

    tok = issue_lifecycle_token()
    reset_stats()
    query(
        f"SET SESSION AUTHORIZATION pilot_fixture_runtime;BEGIN;"
        f"SELECT security.use_context('{tok}');"
        f"{bind_sql(late_ctx)}"
        "SELECT count(*) FROM security.visible_market_revisions();"
        "SELECT security.finish_operation_read();COMMIT;"
    )
    mc_calls = func_calls("security", "market_catalogs")
    check(
        "bound visible_market_revisions evaluates market_catalogs <= 1 time",
        mc_calls <= 1,
        f"market_catalogs={mc_calls}",
    )

    tok = issue_lifecycle_token()
    reset_stats()
    query(
        f"SET SESSION AUTHORIZATION pilot_fixture_runtime;BEGIN;"
        f"SELECT security.use_context('{tok}');"
        f"{bind_sql(late_ctx)}"
        "SELECT count(*) FROM security.visible_curve_grid_slabs();"
        "SELECT security.finish_operation_read();COMMIT;"
    )
    rc_calls = func_calls("security", "reference_catalogs")
    check(
        "bound visible_curve_grid_slabs evaluates reference_catalogs <= 1 time",
        rc_calls <= 1,
        f"reference_catalogs={rc_calls}",
    )

    # Unbound branches (market_context_id IS NULL) must also evaluate catalog helpers O(1) times.
    for fn_name in (
        "visible_reference_revisions",
        "visible_market_revisions",
        "visible_curve_grid_slabs",
    ):
        tok = issue_lifecycle_token()
        reset_stats()
        query(
            f"SET SESSION AUTHORIZATION pilot_fixture_runtime;BEGIN;"
            f"SELECT security.use_context('{tok}');"
            f"SELECT count(*) FROM security.{fn_name}();"
            "COMMIT;"
        )
        mc_calls = func_calls("security", "market_catalogs")
        rc_calls = func_calls("security", "reference_catalogs")
        check(
            f"unbound {fn_name} evaluates market_catalogs and reference_catalogs <= 1 time",
            mc_calls <= 1 and rc_calls <= 1,
            f"market_catalogs={mc_calls}, reference_catalogs={rc_calls}",
        )

    # 4c. lifecycle_context_until single-pass O(1) permission check (1 lifecycle_permissions + 2 grants_until per call).
    tok = issue_lifecycle_token()
    reset_stats()
    ok_ten = int(
        query(
            f"SET SESSION AUTHORIZATION pilot_fixture_runtime;BEGIN;"
            f"SELECT security.use_context('{tok}');"
            "SELECT count(*) FROM generate_series(1, 10) g "
            "WHERE security.authority_until('ReadTrades') > clock_timestamp();"
            "COMMIT;"
        ).splitlines()[-1]
    )
    lp_calls = func_calls("automation", "lifecycle_permissions")
    gu_calls = func_calls("security", "grants_until")
    php_calls = func_calls("security", "principal_has_permission")
    single_gu_calls = func_calls("security", "grant_until")
    check("10 authority_until calls succeed for lifecycle worker", ok_ten == 10, ok_ten)
    check(
        "lifecycle_context_until calls lifecycle_permissions once per check (== 10)",
        lp_calls == 10,
        f"lifecycle_permissions={lp_calls}",
    )
    check(
        "lifecycle_context_until uses set-based grants_until (== 20) and zero per-permission loops",
        gu_calls == 20 and php_calls == 0 and single_gu_calls == 0,
        f"grants_until={gu_calls}, principal_has_permission={php_calls}, grant_until={single_gu_calls}",
    )

    # 5. Historical cutoff and negative authorization checks on visible_trading_publications.
    # Earlier context `mid_ctx` must exclude `late_pub_order`.
    mid_lines = call_as(
        bind_sql(mid_ctx)
        + f"SELECT 'LATE|'||EXISTS(SELECT 1 FROM security.visible_trading_publications() WHERE catalog='{catalog}' AND ordinal={late_pub_order})::text;"
        + "SELECT security.finish_operation_read();"
    ).splitlines()
    mid_contains_late = next(
        line.split("|", 1)[1] for line in mid_lines if line.startswith("LATE|")
    )
    check(
        "visible_trading_publications excludes publications after mid_ctx cutoff",
        mid_contains_late == "false",
        mid_contains_late,
    )

    # Unbound context (no use_market_context) returns 0 rows for visible_trading_publications.
    unbound_count = int(
        call_as("SELECT count(*) FROM security.visible_trading_publications();")
    )
    check(
        "visible_trading_publications returns 0 rows without bound market context",
        unbound_count == 0,
        unbound_count,
    )

    # Removing ReadTrades (while ReadMarketData remains) immediately hides all trading publications for a human caller,
    # and revokes the entire lifecycle worker context because lifecycle jobs require all profile permissions.
    human_tok = issue_human("trader")
    revoked_human_lines = query(
        f"""
        BEGIN;
        DELETE FROM security.role_permissions WHERE permission='ReadTrades';
        SET LOCAL SESSION AUTHORIZATION preview_runtime;
        SELECT security.use_context('{human_tok}');
        {bind_sql(late_ctx)}
        SELECT 'REV|'||count(*)::text FROM security.visible_trading_publications();
        ROLLBACK;
        """
    ).splitlines()
    revoked_count = int(
        next(
            line.split("|", 1)[1]
            for line in revoked_human_lines
            if line.startswith("REV|")
        )
    )
    check(
        "removing ReadTrades immediately returns 0 visible_trading_publications",
        revoked_count == 0,
        revoked_count,
    )

    worker_tok = issue_lifecycle_token()
    revoked_worker = query(
        f"""
        BEGIN;
        DELETE FROM security.role_permissions WHERE permission='ReadTrades';
        SET LOCAL SESSION AUTHORIZATION pilot_fixture_runtime;
        SELECT security.use_context('{worker_tok}');
        SELECT security.authority_until('ReadMarketData')::text;
        ROLLBACK;
        """
    ).splitlines()[-1]
    check(
        "removing ReadTrades from lifecycle profile denies ReadMarketData on lifecycle worker",
        revoked_worker == "-infinity",
        revoked_worker,
    )

    # 6. Exhaustive security.grants_until & automation.lifecycle_* semantic/adversarial checks (all inside ROLLBACK).
    if target_path is not None:
        worker_id = query(
            "SELECT principal_id FROM automation.workers WHERE login='pilot_fixture_scheduler';"
        )
        # 6a. grants_until edge cases: NULLs, 2D array, +/-infinity, disabled membership, revoked longer grant, cross-workspace isolation.
        edge_json = json.loads(
            query(
                f"""
                BEGIN;
                INSERT INTO security.roles(id,code,name) VALUES
                    ('11111111-1111-1111-1111-111111111101','test_g1','Test G1'),
                    ('11111111-1111-1111-1111-111111111102','test_g2','Test G2');
                INSERT INTO security.role_permissions(role_id,permission) VALUES
                    ('11111111-1111-1111-1111-111111111101','RunJobs'),
                    ('11111111-1111-1111-1111-111111111101','ReadTrades'),
                    ('11111111-1111-1111-1111-111111111102','ReadTrades');
                INSERT INTO security.principals(id,kind,enabled) VALUES
                    ('22222222-2222-2222-2222-222222222201','human',true),
                    ('22222222-2222-2222-2222-222222222202','human',false),
                    ('22222222-2222-2222-2222-222222222203','human',true);
                INSERT INTO security.workspace_memberships(tenant_id,workspace_id,principal_id,login_handle,display_name,enabled,version) VALUES
                    ('{tenant}','{workspace}','22222222-2222-2222-2222-222222222201','test_overlap','Test Overlap',true,1),
                    ('{tenant}','{workspace}','22222222-2222-2222-2222-222222222202','test_disabled','Test Disabled',true,1),
                    ('{tenant}','{workspace}','22222222-2222-2222-2222-222222222203','test_mem_off','Test Member Off',false,1);
                INSERT INTO security.role_grants(id,principal_id,role_id,tenant_id,workspace_id,granted_from,granted_to,revoked) VALUES
                    ('{uuid4()}','22222222-2222-2222-2222-222222222201','11111111-1111-1111-1111-111111111101','{tenant}','{workspace}','2020-01-01T00:00:00Z','2099-03-01T00:00:00Z',false),
                    ('{uuid4()}','22222222-2222-2222-2222-222222222201','11111111-1111-1111-1111-111111111102','{tenant}','{workspace}','2020-01-01T00:00:00Z','2099-06-01T00:00:00Z',false),
                    ('{uuid4()}','22222222-2222-2222-2222-222222222201','11111111-1111-1111-1111-111111111102','{tenant}','{workspace}','2020-01-01T00:00:00Z','2099-12-01T00:00:00Z',true),
                    ('{uuid4()}','22222222-2222-2222-2222-222222222202','11111111-1111-1111-1111-111111111101','{tenant}','{workspace}','2020-01-01T00:00:00Z','2099-03-01T00:00:00Z',false),
                    ('{uuid4()}','22222222-2222-2222-2222-222222222203','11111111-1111-1111-1111-111111111101','{tenant}','{workspace}','2020-01-01T00:00:00Z','2099-03-01T00:00:00Z',false);
                SELECT jsonb_build_object(
                    'null_arr', security.grants_until('22222222-2222-2222-2222-222222222201','{tenant}','{workspace}',NULL,now())::text,
                    'empty_arr', security.grants_until('22222222-2222-2222-2222-222222222201','{tenant}','{workspace}',ARRAY[]::text[],now())::text,
                    'null_elem', security.grants_until('22222222-2222-2222-2222-222222222201','{tenant}','{workspace}',ARRAY['RunJobs',NULL],now())::text,
                    'two_d_arr', security.grants_until('22222222-2222-2222-2222-222222222201','{tenant}','{workspace}',ARRAY[['RunJobs'],['ReadTrades']],now())::text,
                    'null_actor', security.grants_until(NULL,'{tenant}','{workspace}',ARRAY['RunJobs'],now())::text,
                    'null_checked', security.grants_until('22222222-2222-2222-2222-222222222201','{tenant}','{workspace}',ARRAY['RunJobs'],NULL)::text,
                    'pos_inf', security.grants_until('22222222-2222-2222-2222-222222222201','{tenant}','{workspace}',ARRAY['RunJobs'],'infinity'::timestamptz)::text,
                    'neg_inf', security.grants_until('22222222-2222-2222-2222-222222222201','{tenant}','{workspace}',ARRAY['RunJobs'],'-infinity'::timestamptz)::text,
                    'missing_one', security.grants_until('22222222-2222-2222-2222-222222222201','{tenant}','{workspace}',ARRAY['RunJobs','AmendTrade'],now())::text,
                    'overlap_single', security.grants_until('22222222-2222-2222-2222-222222222201','{tenant}','{workspace}',ARRAY['ReadTrades','ReadTrades'],now())::text,
                    'overlap_min', security.grants_until('22222222-2222-2222-2222-222222222201','{tenant}','{workspace}',ARRAY['RunJobs','ReadTrades'],now())::text,
                    'disabled_principal', security.grants_until('22222222-2222-2222-2222-222222222202','{tenant}','{workspace}',ARRAY['RunJobs'],now())::text,
                    'disabled_membership', security.grants_until('22222222-2222-2222-2222-222222222203','{tenant}','{workspace}',ARRAY['RunJobs'],now())::text,
                    'wrong_workspace', security.grants_until('22222222-2222-2222-2222-222222222201','{tenant}','{uuid4()}',ARRAY['RunJobs'],now())::text,
                    'future_checked', security.grants_until('22222222-2222-2222-2222-222222222201','{tenant}','{workspace}',ARRAY['RunJobs'],'2019-01-01T00:00:00Z')::text,
                    'expired_checked', security.grants_until('22222222-2222-2222-2222-222222222201','{tenant}','{workspace}',ARRAY['RunJobs'],'2099-03-01T00:00:00Z')::text
                )::text;
                ROLLBACK;
                """
            ).splitlines()[-1]
        )
        check(
            "grants_until fails closed on NULL/empty/NULL-element/2D arrays and NULL/infinite inputs",
            all(
                edge_json[k] == "-infinity"
                for k in (
                    "null_arr",
                    "empty_arr",
                    "null_elem",
                    "two_d_arr",
                    "null_actor",
                    "null_checked",
                    "pos_inf",
                    "neg_inf",
                )
            ),
            edge_json,
        )
        check(
            "grants_until rejects missing permission, disabled principal/membership, wrong workspace and out-of-window bounds",
            all(
                edge_json[k] == "-infinity"
                for k in (
                    "missing_one",
                    "disabled_principal",
                    "disabled_membership",
                    "wrong_workspace",
                    "future_checked",
                    "expired_checked",
                )
            ),
            edge_json,
        )
        check(
            "grants_until takes max(granted_to) over non-revoked grants (ignoring revoked longer grant) then min across permissions",
            edge_json["overlap_single"].startswith("2099-06-01")
            and edge_json["overlap_min"].startswith("2099-03-01"),
            edge_json,
        )

        # 6b. Expired job parity + authorized_pre_pilot parity on non-current checked_at + service grant clamping!
        expired_parity = json.loads(
            query(
                f"""
                BEGIN;
                UPDATE automation.jobs SET expires_at = clock_timestamp() - interval '1 minute' WHERE id='{job_id}';
                SELECT jsonb_build_object(
                    'auth', automation.lifecycle_authorized(j, '{worker_id}', clock_timestamp()),
                    'until_past', automation.lifecycle_until(j, '{worker_id}', clock_timestamp()) < clock_timestamp()
                )::text FROM automation.jobs j WHERE j.id='{job_id}';
                ROLLBACK;
                """
            ).splitlines()[-1]
        )
        check(
            "expired job preserves lifecycle_authorized=true while lifecycle_until clamps below now",
            expired_parity["auth"] is True and expired_parity["until_past"] is True,
            expired_parity,
        )

        pre_pilot_parity = json.loads(
            query(
                f"""
                BEGIN;
                -- Expire owner's RunJobs grant 1 minute ago (was valid 5 minutes ago);
                -- predecessor authorized_pre_pilot(j) rejects at clock_timestamp() even for past checked_at!
                UPDATE security.role_grants SET granted_to = clock_timestamp() - interval '1 minute'
                WHERE principal_id = (SELECT owner_id FROM automation.jobs WHERE id='{job_id}')
                  AND role_id IN (SELECT role_id FROM security.role_permissions WHERE permission='RunJobs');
                SELECT jsonb_build_object(
                    'past_auth', automation.lifecycle_authorized(j, '{worker_id}', clock_timestamp() - interval '5 minutes'),
                    'past_until', automation.lifecycle_until(j, '{worker_id}', clock_timestamp() - interval '5 minutes')::text
                )::text FROM automation.jobs j WHERE j.id='{job_id}';
                ROLLBACK;
                """
            ).splitlines()[-1]
        )
        check(
            "lifecycle_authorized and lifecycle_until retain exact authorized_pre_pilot parity when checked_at precedes expiry",
            pre_pilot_parity["past_auth"] is False
            and pre_pilot_parity["past_until"] == "-infinity",
            pre_pilot_parity,
        )

        # 6c. Delegated agent owner + service clamping + missing market_catalog_scopes!
        deleg_res = json.loads(
            query(
                f"""
                BEGIN;
                INSERT INTO security.roles(id,code,name) VALUES
                    ('33333333-3333-3333-3333-333333333302','test_delegator_role','Test Delegator Role');
                INSERT INTO security.role_permissions(role_id,permission) VALUES
                    ('a0000000-0000-0000-0000-000000000007','RunJobs'),
                    ('a0000000-0000-0000-0000-000000000007','ReadMarketData'),
                    ('a0000000-0000-0000-0000-000000000007','ReadTrades'),
                    ('a0000000-0000-0000-0000-000000000007','AmendTrade'),
                    ('33333333-3333-3333-3333-333333333302','RunJobs'),
                    ('33333333-3333-3333-3333-333333333302','ReadMarketData'),
                    ('33333333-3333-3333-3333-333333333302','ReadTrades'),
                    ('33333333-3333-3333-3333-333333333302','AmendTrade'),
                    ('33333333-3333-3333-3333-333333333302','CreateDelegations')
                ON CONFLICT DO NOTHING;
                INSERT INTO security.principals(id,kind,enabled) VALUES
                    ('44444444-4444-4444-4444-444444444401','agent',true),
                    ('44444444-4444-4444-4444-444444444402','human',true);
                INSERT INTO security.workspace_memberships(tenant_id,workspace_id,principal_id,login_handle,display_name,enabled,version) VALUES
                    ('{tenant}','{workspace}','44444444-4444-4444-4444-444444444401','test_agent','Test Agent',true,1),
                    ('{tenant}','{workspace}','44444444-4444-4444-4444-444444444402','test_delegator','Test Delegator',true,1);
                INSERT INTO security.role_grants(id,principal_id,role_id,tenant_id,workspace_id,granted_from,granted_to,revoked) VALUES
                    ('{uuid4()}','44444444-4444-4444-4444-444444444401','a0000000-0000-0000-0000-000000000007','{tenant}','{workspace}','2020-01-01T00:00:00Z','2099-08-01T00:00:00Z',false),
                    ('{uuid4()}','44444444-4444-4444-4444-444444444402','33333333-3333-3333-3333-333333333302','{tenant}','{workspace}','2020-01-01T00:00:00Z','2099-07-01T00:00:00Z',false);
                INSERT INTO security.agent_delegations(id,tenant_id,workspace_id,agent_id,delegator_id,granted_from,granted_to,revoked) VALUES
                    ('55555555-5555-5555-5555-555555555501','{tenant}','{workspace}','44444444-4444-4444-4444-444444444401','44444444-4444-4444-4444-444444444402','2020-01-01T00:00:00Z','2099-05-01T00:00:00Z',false);
                INSERT INTO security.delegation_permissions(delegation_id,permission) VALUES
                    ('55555555-5555-5555-5555-555555555501','RunJobs'),
                    ('55555555-5555-5555-5555-555555555501','ReadMarketData'),
                    ('55555555-5555-5555-5555-555555555501','ReadTrades'),
                    ('55555555-5555-5555-5555-555555555501','AmendTrade');
                DO $$
                DECLARE
                    j automation.jobs;
                    r_valid boolean;
                    u_valid timestamptz;
                    u_delegator_clamp timestamptz;
                    u_service_clamp timestamptz;
                    r_no_deleg boolean;
                    r_human_stray boolean;
                    r_missing_dp boolean;
                    r_no_create boolean;
                    r_delegator_missing_perm boolean;
                    r_revoked boolean;
                    r_service_missing boolean;
                    r_no_scope boolean;
                BEGIN
                    SELECT * INTO j FROM automation.jobs WHERE id='{job_id}';
                    j.expires_at := '2099-09-01T00:00:00Z';
                    -- Human with stray delegation_id must be refused
                    j.delegation_id := '55555555-5555-5555-5555-555555555501';
                    r_human_stray := automation.lifecycle_authorized(j, '{worker_id}', clock_timestamp());
                    -- Agent without delegation_id must be refused
                    j.owner_id := '44444444-4444-4444-4444-444444444401';
                    j.delegation_id := NULL;
                    r_no_deleg := automation.lifecycle_authorized(j, '{worker_id}', clock_timestamp());
                    -- Valid delegated agent must be authorized and clamped by delegation.granted_to (2099-05-01)
                    j.delegation_id := '55555555-5555-5555-5555-555555555501';
                    r_valid := automation.lifecycle_authorized(j, '{worker_id}', clock_timestamp());
                    u_valid := automation.lifecycle_until(j, '{worker_id}', clock_timestamp());
                    -- Delegator grant expiring earlier (2099-04-01) clamps lifecycle_until
                    UPDATE security.role_grants SET granted_to='2099-04-01T00:00:00Z'
                    WHERE principal_id='44444444-4444-4444-4444-444444444402';
                    u_delegator_clamp := automation.lifecycle_until(j, '{worker_id}', clock_timestamp());
                    UPDATE security.role_grants SET granted_to='2099-07-01T00:00:00Z'
                    WHERE principal_id='44444444-4444-4444-4444-444444444402';
                    -- Service grant expiring earlier (2099-03-15) clamps lifecycle_until
                    UPDATE security.role_grants SET granted_to='2099-03-15T00:00:00Z'
                    WHERE principal_id='{worker_id}';
                    u_service_clamp := automation.lifecycle_until(j, '{worker_id}', clock_timestamp());
                    -- Service missing a required permission refuses
                    UPDATE security.role_grants SET revoked=true WHERE principal_id='{worker_id}';
                    r_service_missing := automation.lifecycle_authorized(j, '{worker_id}', clock_timestamp());
                    UPDATE security.role_grants SET revoked=false, granted_to='9999-12-31T00:00:00Z' WHERE principal_id='{worker_id}';
                    -- Removing one delegation permission refuses immediately
                    DELETE FROM security.delegation_permissions
                    WHERE delegation_id='55555555-5555-5555-5555-555555555501' AND permission='AmendTrade';
                    r_missing_dp := automation.lifecycle_authorized(j, '{worker_id}', clock_timestamp());
                    INSERT INTO security.delegation_permissions(delegation_id,permission)
                    VALUES ('55555555-5555-5555-5555-555555555501','AmendTrade');
                    -- Removing CreateDelegations from delegator refuses immediately
                    DELETE FROM security.role_permissions
                    WHERE role_id='33333333-3333-3333-3333-333333333302' AND permission='CreateDelegations';
                    r_no_create := automation.lifecycle_authorized(j, '{worker_id}', clock_timestamp());
                    INSERT INTO security.role_permissions(role_id,permission)
                    VALUES ('33333333-3333-3333-3333-333333333302','CreateDelegations');
                    -- Removing a profile permission (AmendTrade) from delegator refuses immediately
                    DELETE FROM security.role_permissions
                    WHERE role_id='33333333-3333-3333-3333-333333333302' AND permission='AmendTrade';
                    r_delegator_missing_perm := automation.lifecycle_authorized(j, '{worker_id}', clock_timestamp());
                    INSERT INTO security.role_permissions(role_id,permission)
                    VALUES ('33333333-3333-3333-3333-333333333302','AmendTrade');
                    -- Revoking delegation refuses immediately
                    UPDATE security.agent_delegations SET revoked=true WHERE id='55555555-5555-5555-5555-555555555501';
                    r_revoked := automation.lifecycle_authorized(j, '{worker_id}', clock_timestamp());
                    UPDATE security.agent_delegations SET revoked=false WHERE id='55555555-5555-5555-5555-555555555501';
                    -- Removing market_catalog_scopes refuses immediately
                    DELETE FROM security.market_catalog_scopes WHERE catalog_id='{catalog}';
                    r_no_scope := automation.lifecycle_authorized(j, '{worker_id}', clock_timestamp());

                    CREATE TEMP TABLE _deleg_out(payload text) ON COMMIT DROP;
                    INSERT INTO _deleg_out VALUES (jsonb_build_object(
                        'valid', r_valid,
                        'until', u_valid::text,
                        'delegator_clamp', u_delegator_clamp::text,
                        'service_clamp', u_service_clamp::text,
                        'no_deleg', r_no_deleg,
                        'human_stray', r_human_stray,
                        'missing_dp', r_missing_dp,
                        'no_create', r_no_create,
                        'delegator_missing_perm', r_delegator_missing_perm,
                        'revoked', r_revoked,
                        'service_missing', r_service_missing,
                        'no_scope', r_no_scope
                    )::text);
                END$$;
                SELECT payload FROM _deleg_out;
                ROLLBACK;
                """
            ).splitlines()[-1]
        )
        check(
            "delegated agent, service clamping, delegator clamping, and scope checks all enforce exact boundaries",
            deleg_res["valid"] is True
            and deleg_res["until"].startswith("2099-05-01")
            and deleg_res["delegator_clamp"].startswith("2099-04-01")
            and deleg_res["service_clamp"].startswith("2099-03-15")
            and deleg_res["no_deleg"] is False
            and deleg_res["human_stray"] is False
            and deleg_res["missing_dp"] is False
            and deleg_res["no_create"] is False
            and deleg_res["delegator_missing_perm"] is False
            and deleg_res["revoked"] is False
            and deleg_res["service_missing"] is False
            and deleg_res["no_scope"] is False,
            deleg_res,
        )

        # 6d. lifecycle_context_until refuses unlisted permission, stale epoch, non-running run, cancelled job, and mismatched runtime login.
        ctx_neg = json.loads(
            query(
                f"""
                BEGIN;
                SET LOCAL SESSION AUTHORIZATION pilot_fixture_runtime;
                SELECT security.use_context('{issue_lifecycle_token()}');
                SELECT jsonb_build_object(
                    'unlisted_perm', security.authority_until('BookTrade')::text
                )::text;
                ROLLBACK;
                """
            ).splitlines()[-1]
        )
        check(
            "lifecycle_context_until refuses unlisted permission",
            ctx_neg["unlisted_perm"] == "-infinity",
            ctx_neg,
        )

        for label, mutation in (
            (
                "stale security.epoch generation",
                "UPDATE security.epoch SET generation = generation + 1;",
            ),
            (
                "non-running run state",
                f"UPDATE automation.runs SET state='failed', finished_at=clock_timestamp() WHERE id='{claim['id']}';",
            ),
            (
                "cancelled job state",
                f"UPDATE automation.jobs SET state='cancelled' WHERE id='{job_id}';",
            ),
            (
                "mismatched pilot_runtime_logins",
                "DELETE FROM automation.pilot_runtime_logins WHERE worker_login='pilot_fixture_scheduler';",
            ),
        ):
            tok_mut = issue_lifecycle_token()
            out_mut = query(
                f"""
                BEGIN;
                {mutation}
                SET LOCAL SESSION AUTHORIZATION pilot_fixture_runtime;
                SELECT security.use_context('{tok_mut}');
                SELECT security.authority_until('ReadTrades')::text;
                ROLLBACK;
                """
            ).splitlines()[-1]
            check(
                f"lifecycle_context_until refuses {label}",
                out_mut == "-infinity",
                out_mut,
            )

        # 6e. Unfiltered Discover SQL ($3 IS NULL) skips booked_later (0 due occurrences) and calls read_futures_margin_state ONCE!
        tok_disc2 = issue_lifecycle_token()
        reset_stats()
        disc_lines = query(
            f"""
            SET SESSION AUTHORIZATION pilot_fixture_runtime;
            BEGIN;
            SELECT security.use_context('{tok_disc2}');
            {bind_sql(late_ctx)}
            SELECT security.use_trading_context('{catalog}','2020-12-18T16:00:00Z'::timestamptz,'2020-12-18'::date);
            WITH scoped AS MATERIALIZED(
             SELECT a.catalog_id,a.trade_id,a.binding_id,a.policy_id,a.policy_revision
             FROM settlement_data.futures_margin_adoptions a
             WHERE a.catalog_id='{catalog}'
            ),
            matched AS MATERIALIZED(
             SELECT a.catalog_id,a.trade_id,a.binding_id,a.policy_id,a.policy_revision,o.id,o.at,o.phase,r.revision,r.book_id,b.name book_name,
              tr.reference_number trade_reference,fp.name product_name
             FROM scoped a
             JOIN settlement_data.futures_margin_policies p ON(p.catalog_id,p.id,p.revision)=(a.catalog_id,a.policy_id,a.policy_revision)
             JOIN settlement_data.futures_margin_policy_occurrences o ON(o.catalog_id,o.policy_id,o.policy_revision)=(p.catalog_id,p.id,p.revision)
             JOIN LATERAL(SELECT h.revision,h.book_id FROM trading.trade_revisions h WHERE(h.catalog_id,h.trade_id)=(a.catalog_id,a.trade_id) ORDER BY h.revision DESC LIMIT 1)r ON true
             JOIN trading.books b ON(b.catalog_id,b.id)=(a.catalog_id,r.book_id)
             JOIN trading.trade_references tr ON(tr.catalog_id,tr.trade_id)=(a.catalog_id,a.trade_id)
             JOIN market_data.contracts c ON(c.catalog_id,c.revision_id,c.id)=(p.catalog_id,p.definition_revision_id,p.contract_id)
             JOIN ref_data.futures_series s ON(s.catalog_id,s.revision_id,s.code)=(c.reference_catalog_id,c.reference_revision_id,c.futures_series_code)
             JOIN ref_data.futures_products fp ON(fp.catalog_id,fp.revision_id,fp.code)=(s.catalog_id,s.revision_id,s.product_code)
             WHERE o.at<='2020-12-18T16:00:00Z'::timestamptz AND(false OR p.delivery_profile_id IS NULL)
            ),
            states AS MATERIALIZED(
             SELECT d.catalog_id,d.trade_id,d.binding_id,
              (settlement_data.read_futures_margin_state(d.catalog_id,d.trade_id,d.binding_id,'{late_ctx["id"]}'::uuid,'2020-12-18T16:00:00Z'::timestamptz)->>'version')::integer AS margin_revision
             FROM(SELECT DISTINCT catalog_id,trade_id,binding_id FROM matched)d
            )
            SELECT 'DISC|'||count(*)::text FROM matched m JOIN states s ON(s.catalog_id,s.trade_id,s.binding_id)=(m.catalog_id,m.trade_id,m.binding_id);
            SELECT security.finish_operation_read();
            COMMIT;
            """
        ).splitlines()
        disc_count = int(
            next(
                line.split("|", 1)[1] for line in disc_lines if line.startswith("DISC|")
            )
        )
        disc_state_calls = func_calls("settlement_data", "read_futures_margin_state")
        check(
            "unfiltered Discover returns 25 due occurrences and skips booked_later (0 due occurrences) with exactly 1 read_futures_margin_state call",
            disc_count == 25 and disc_state_calls == 1,
            f"rows={disc_count}, read_futures_margin_state={disc_state_calls}",
        )

    # 7. Real compiled OpenEtrm.Worker.dll --once on the 25-occurrence future under 5s Command Timeout!
    # Cancel our manual diagnostic run claim so the worker claims & executes job_id cleanly from scratch.
    query(
        f"UPDATE automation.runs SET state='failed', finished_at=clock_timestamp(), error_code='diagnostic_reset' "
        f"WHERE id='{claim['id']}';"
        f"UPDATE automation.jobs SET state='active', next_due_at=clock_timestamp() - interval '1 second' "
        f"WHERE id='{job_id}';"
    )
    dotnet = ARGS.dotnet or os.environ.get("DOTNET", "dotnet")
    worker_dll = SOURCE / "src/OpenEtrm.Worker/bin/Debug/net10.0/OpenEtrm.Worker.dll"
    if not ARGS.no_build:
        built = subprocess.run(
            [dotnet, "build", "src/OpenEtrm.Worker", "--nologo", "-v", "quiet"],
            cwd=SOURCE,
            capture_output=True,
            text=True,
            timeout=180,
            check=False,
        )
        if built.returncode != 0:
            raise RuntimeError(
                f"OpenEtrm.Worker build failed:\n{built.stdout}\n{built.stderr}"
            )
    assert worker_dll.is_file(), f"Missing {worker_dll}"

    sched_conn = owned / "worker-scheduler.connection"
    run_conn = owned / "worker-runtime.connection"
    manifest_file = owned / "worker-manifest.json"
    sched_conn.write_text(
        f"Host={owned};Port={port};Database=postgres;Username=pilot_fixture_scheduler;"
        "SSL Mode=Disable;Timeout=5;Command Timeout=5;Maximum Pool Size=2;Application Name=check-scheduler"
    )
    run_conn.write_text(
        f"Host={owned};Port={port};Database=postgres;Username=pilot_fixture_runtime;"
        "SSL Mode=Disable;Timeout=5;Command Timeout=5;Maximum Pool Size=2;Application Name=check-runtime"
    )
    sched_conn.chmod(0o600)
    run_conn.chmod(0o600)
    manifest_file.write_text(json.dumps(manifest))

    reset_stats()
    worker_env = {
        k: v
        for k, v in os.environ.items()
        if not k.startswith(("OPENETRM_", "ASPNETCORE_"))
    }
    worker_env.update(
        OPENETRM_WORKER_CONNECTION_FILE=str(sched_conn),
        OPENETRM_PILOT_RUNTIME_CONNECTION_FILE=str(run_conn),
        OPENETRM_PILOT_MANIFEST_FILE=str(manifest_file),
        OPENETRM_WORKER_POLL_SECONDS="1",
        OPENETRM_WORKER_LEASE_SECONDS="120",
        ASPNETCORE_URLS="not-an-http-listener",
        DOTNET_NOLOGO="1",
        DOTNET_CLI_TELEMETRY_OPTOUT="1",
    )
    worker_run = subprocess.run(
        [dotnet, str(worker_dll), "--once"],
        env=worker_env,
        cwd=SOURCE,
        stdin=subprocess.DEVNULL,
        capture_output=True,
        text=True,
        timeout=60,
        check=False,
    )
    check(
        "OpenEtrm.Worker --once exits 0 under 5s Command Timeout",
        worker_run.returncode == 0,
        f"rc={worker_run.returncode} out={worker_run.stdout[-300:]!r} err={worker_run.stderr[-300:]!r}",
    )
    run_row = json.loads(
        query(
            f"SELECT jsonb_build_object('state',state,'error',error_code)::text "
            f"FROM automation.runs WHERE job_id='{job_id}' ORDER BY started_at DESC LIMIT 1;"
        )
    )
    check(
        "scheduled 25-occurrence futures.margin run succeeded",
        run_row["state"] == "succeeded",
        run_row,
    )
    det_count = int(
        query(
            f"SELECT count(*) FROM settlement_data.futures_margin_determinations "
            f"WHERE catalog_id='{catalog}' AND trade_id='{booked_many['tradeId']}';"
        )
    )
    check(
        "all 25 due futures margin occurrences were determined",
        det_count == 25,
        det_count,
    )

    margin_state_calls = func_calls("settlement_data", "read_futures_margin_state")
    # Discover (1) + Preview (2: Coordinator + FuturesMarginStore) + Execute (2: Coordinator + FuturesMarginStore) = 5.
    # Before deduplicating Discover, 25 occurrences invoked read_futures_margin_state >= 29 times!
    check(
        "read_futures_margin_state is O(1) per trade across 25 occurrences (<= 6 calls total)",
        margin_state_calls <= 6,
        f"read_futures_margin_state={margin_state_calls}",
    )
    worker_tc_calls = func_calls("security", "trading_catalogs")
    check(
        "total trading_catalogs calls across full worker run stay bounded (<= 40, not O(N_publications))",
        worker_tc_calls <= 40,
        f"trading_catalogs={worker_tc_calls}",
    )

    # 8. security.ppa_visible_at single-cut parity & automation.close_sweep_candidates multi-trade O(1) bounds.
    # 8a. ppa_visible_at reads security.operation_read_inputs once (2 market_access calls per call vs 3 pre-0526)
    #     and enforces cutoff, effective_at, UTC date, all NULL inputs, and ReadTrades/ReadMarketData revocation.
    ppa_ctx = capture_ctx("2020-12-18")
    ppa_tok = issue_human("trader")
    reset_stats()
    ppa_res = json.loads(
        query(
            f"""
            BEGIN;
            GRANT EXECUTE ON FUNCTION security.ppa_visible_at(uuid,integer,timestamptz,uuid,timestamptz) TO openetrm_runtime;
            SET LOCAL SESSION AUTHORIZATION preview_runtime;
            SELECT security.use_context('{ppa_tok}');
            {register_sql(ppa_ctx)}
            {register_sql(mid_ctx)}
            SELECT jsonb_build_object(
                'visible', security.ppa_visible_at('{catalog}',{mid_pub_count},'2020-12-18T15:00:00Z'::timestamptz,'{ppa_ctx["id"]}'::uuid,'2020-12-18T16:00:00Z'::timestamptz),
                'future_eff', security.ppa_visible_at('{catalog}',{mid_pub_count},'2020-12-18T17:00:00Z'::timestamptz,'{ppa_ctx["id"]}'::uuid,'2020-12-18T16:00:00Z'::timestamptz),
                'late_ord', security.ppa_visible_at('{catalog}',{late_pub_order},'2020-12-18T15:00:00Z'::timestamptz,'{mid_ctx["id"]}'::uuid,'2020-12-18T16:00:00Z'::timestamptz),
                'wrong_day', security.ppa_visible_at('{catalog}',{mid_pub_count},'2020-12-18T15:00:00Z'::timestamptz,'{ppa_ctx["id"]}'::uuid,'2020-12-19T16:00:00Z'::timestamptz),
                'null_cat', security.ppa_visible_at(NULL,{mid_pub_count},'2020-12-18T15:00:00Z'::timestamptz,'{ppa_ctx["id"]}'::uuid,'2020-12-18T16:00:00Z'::timestamptz),
                'null_ord', security.ppa_visible_at('{catalog}',NULL,'2020-12-18T15:00:00Z'::timestamptz,'{ppa_ctx["id"]}'::uuid,'2020-12-18T16:00:00Z'::timestamptz),
                'null_eff', security.ppa_visible_at('{catalog}',{mid_pub_count},NULL,'{ppa_ctx["id"]}'::uuid,'2020-12-18T16:00:00Z'::timestamptz),
                'null_ctx', security.ppa_visible_at('{catalog}',{mid_pub_count},'2020-12-18T15:00:00Z'::timestamptz,NULL,'2020-12-18T16:00:00Z'::timestamptz),
                'null_asof', security.ppa_visible_at('{catalog}',{mid_pub_count},'2020-12-18T15:00:00Z'::timestamptz,'{ppa_ctx["id"]}'::uuid,NULL),
                'other_cat', security.ppa_visible_at('{uuid4()}',{mid_pub_count},'2020-12-18T15:00:00Z'::timestamptz,'{ppa_ctx["id"]}'::uuid,'2020-12-18T16:00:00Z'::timestamptz)
            )::text;
            ROLLBACK;
            """
        ).splitlines()[-1]
    )
    check(
        "ppa_visible_at accepts visible revision and rejects future effective_at, late ordinal, wrong day, other catalog and all NULLs",
        ppa_res["visible"] is True
        and all(
            ppa_res[k] is False
            for k in (
                "future_eff",
                "late_ord",
                "wrong_day",
                "null_cat",
                "null_ord",
                "null_eff",
                "null_ctx",
                "null_asof",
                "other_cat",
            )
        ),
        ppa_res,
    )
    for revoked_perm in ("ReadTrades", "ReadMarketData"):
        ppa_rev_tok = issue_human("trader")
        ppa_rev_out = json.loads(
            query(
                f"""
                BEGIN;
                GRANT EXECUTE ON FUNCTION security.ppa_visible_at(uuid,integer,timestamptz,uuid,timestamptz) TO openetrm_runtime;
                SET LOCAL SESSION AUTHORIZATION preview_runtime;
                SELECT security.use_context('{ppa_rev_tok}');
                {register_sql(ppa_ctx)}
                CREATE TEMP TABLE _ppa_rev(before_ok boolean, after_ok boolean) ON COMMIT DROP;
                INSERT INTO _ppa_rev(before_ok)
                SELECT security.ppa_visible_at('{catalog}',{mid_pub_count},'2020-12-18T15:00:00Z'::timestamptz,'{ppa_ctx["id"]}'::uuid,'2020-12-18T16:00:00Z'::timestamptz);
                RESET SESSION AUTHORIZATION;
                DELETE FROM security.role_permissions WHERE permission='{revoked_perm}';
                SET LOCAL SESSION AUTHORIZATION preview_runtime;
                UPDATE _ppa_rev SET after_ok = security.ppa_visible_at('{catalog}',{mid_pub_count},'2020-12-18T15:00:00Z'::timestamptz,'{ppa_ctx["id"]}'::uuid,'2020-12-18T16:00:00Z'::timestamptz);
                SELECT jsonb_build_object('before', before_ok, 'after', after_ok)::text FROM _ppa_rev;
                ROLLBACK;
                """
            ).splitlines()[-1]
        )
        check(
            f"ppa_visible_at flips from true to false immediately when {revoked_perm} is revoked",
            ppa_rev_out["before"] is True and ppa_rev_out["after"] is False,
            ppa_rev_out,
        )
    ppa_cnt_tok = issue_human("trader")
    reset_stats()
    ppa_cnt_out = int(
        query(
            f"""
            BEGIN;
            GRANT EXECUTE ON FUNCTION security.ppa_visible_at(uuid,integer,timestamptz,uuid,timestamptz) TO openetrm_runtime;
            SET LOCAL SESSION AUTHORIZATION preview_runtime;
            SELECT security.use_context('{ppa_cnt_tok}');
            {register_sql(ppa_ctx)}
            SELECT count(*) FROM generate_series(1, 10) g
            WHERE security.ppa_visible_at('{catalog}',{mid_pub_count},'2020-12-18T15:00:00Z'::timestamptz,'{ppa_ctx["id"]}'::uuid,'2020-12-18T16:00:00Z'::timestamptz);
            ROLLBACK;
            """
        ).splitlines()[-1]
    )
    # register_read_source (2) + 10 * (trading_access (1) + single operation_read_inputs (1)) = 22 (vs 32 pre-0526).
    ppa_ma_calls = func_calls("security", "market_access")
    check(
        "10 ppa_visible_at calls read operation_read_inputs once each (market_access == 22, down from 32)",
        ppa_cnt_out == 10 and ppa_ma_calls == 22,
        f"out={ppa_cnt_out}, market_access={ppa_ma_calls}",
    )

    # 8b. Multi-trade automation.close_sweep_candidates:
    #     - 4 extra Book A futures adopted to 25-occurrence policy_many_id (100 due occurrences)
    #     - 1 Book A future with effective_at > close.at (must be excluded)
    #     - 1 future booked in Book A (rev 1) then amended to Book B (rev 2, effective <= close.at) and adopted
    #       (rev 2 in Book B must NOT revive rev 1 in Book A!)
    #     - 1 Book A future adopted at rev 1 then amended at rev 2 (memo change, effective <= close.at) -> must bind rev 2
    #     - 1 Book A future adopted at rev 1 then amended at rev 2 (memo change, effective > close.at) -> must bind rev 1
    #     - 1 Book A future adopted at rev 1 then amended at rev 2 AFTER sweep admission cutoff -> must bind rev 1
    book_b = "d1000000-0000-0000-0000-000000000002"
    sweep_trades: list[dict[str, object]] = []
    for _ in range(4):
        rec = json.loads(
            call_as(
                f"SELECT security.book_futures_with_brokers('{catalog}','{uuid4()}','{book}','{manifest['revisionId']}',"
                f"'future','{contract}','2020-11-01T15:00:00Z',NULL,2,3,'contract_lot_execution_pnl_v2',NULL,NULL,NULL,"
                f"{lit(trade_booking())},'{futures_brokers_sql(trade_booking())}'::jsonb)::text;"
            )
        )
        adopt_ctx = capture_ctx("2020-12-18")
        call_as(
            register_sql(adopt_ctx)
            + f"SELECT settlement_data.adopt_futures_margin('{catalog}',"
            f"{lit({'operationId': str(uuid4()), 'tradeId': rec['tradeId'], 'bindingId': rec['bindingId'], 'expectedRevision': 1, 'policyId': policy_many_id, 'policyRevision': 1, 'contextId': adopt_ctx['id'], 'asOf': '2020-12-18T16:00:00Z', 'adoption': 'native_execution_inception_v1'})});"
            "SELECT security.finish_operation_read();"
        )
        sweep_trades.append(rec)

    booked_future_eff = json.loads(
        call_as(
            f"SELECT security.book_futures_with_brokers('{catalog}','{uuid4()}','{book}','{manifest['revisionId']}',"
            f"'future','{contract}','2020-12-20T15:00:00Z',NULL,2,3,'contract_lot_execution_pnl_v2',NULL,NULL,NULL,"
            f"{lit(trade_booking())},'{futures_brokers_sql(trade_booking())}'::jsonb)::text;"
        )
    )
    future_adopt_ctx = capture_ctx("2020-12-20")
    call_as(
        register_sql(future_adopt_ctx)
        + f"SELECT settlement_data.adopt_futures_margin('{catalog}',"
        f"{lit({'operationId': str(uuid4()), 'tradeId': booked_future_eff['tradeId'], 'bindingId': booked_future_eff['bindingId'], 'expectedRevision': 1, 'policyId': policy_many_id, 'policyRevision': 1, 'contextId': future_adopt_ctx['id'], 'asOf': '2020-12-20T16:00:00Z', 'adoption': 'native_execution_inception_v1'})});"
        "SELECT security.finish_operation_read();"
    )

    booked_moved = json.loads(
        call_as(
            f"SELECT security.book_futures_with_brokers('{catalog}','{uuid4()}','{book}','{manifest['revisionId']}',"
            f"'future','{contract}','2020-11-01T15:00:00Z',NULL,2,3,'contract_lot_execution_pnl_v2',NULL,NULL,NULL,"
            f"{lit(trade_booking())},'{futures_brokers_sql(trade_booking())}'::jsonb)::text;"
        )
    )
    moved_rev2 = json.loads(
        call_as(
            f"SELECT security.amend_futures_with_brokers('{catalog}','{uuid4()}','{booked_moved['tradeId']}',1,'{book_b}',"
            f"'{manifest['revisionId']}','future','{contract}','2020-11-02T15:00:00Z','2020-11-02T15:00:00Z',NULL,2,3,"
            f"'Synthetic move to Book B','contract_lot_execution_pnl_v2','unprocessed_futures_booking_amendment_v1',"
            f"NULL,NULL,NULL,{lit(trade_booking())},'{futures_brokers_sql(trade_booking())}'::jsonb)::text;"
        )
    )
    adopt_ctx = capture_ctx("2020-12-18")
    call_as(
        register_sql(adopt_ctx)
        + f"SELECT settlement_data.adopt_futures_margin('{catalog}',"
        f"{lit({'operationId': str(uuid4()), 'tradeId': booked_moved['tradeId'], 'bindingId': moved_rev2['bindingId'], 'expectedRevision': 2, 'policyId': policy_many_id, 'policyRevision': 1, 'contextId': adopt_ctx['id'], 'asOf': '2020-12-18T16:00:00Z', 'adoption': 'native_execution_inception_v1'})});"
        "SELECT security.finish_operation_read();"
    )

    booked_eff_rev2 = json.loads(
        call_as(
            f"SELECT security.book_futures_with_brokers('{catalog}','{uuid4()}','{book}','{manifest['revisionId']}',"
            f"'future','{contract}','2020-11-01T15:00:00Z',NULL,2,3,'contract_lot_execution_pnl_v2',NULL,NULL,NULL,"
            f"{lit(trade_booking())},'{futures_brokers_sql(trade_booking())}'::jsonb)::text;"
        )
    )
    adopt_ctx = capture_ctx("2020-12-18")
    call_as(
        register_sql(adopt_ctx)
        + f"SELECT settlement_data.adopt_futures_margin('{catalog}',"
        f"{lit({'operationId': str(uuid4()), 'tradeId': booked_eff_rev2['tradeId'], 'bindingId': booked_eff_rev2['bindingId'], 'expectedRevision': 1, 'policyId': policy_many_id, 'policyRevision': 1, 'contextId': adopt_ctx['id'], 'asOf': '2020-12-18T16:00:00Z', 'adoption': 'native_execution_inception_v1'})});"
        "SELECT security.finish_operation_read();"
    )
    call_as(
        f"SELECT security.amend_futures_with_brokers('{catalog}','{uuid4()}','{booked_eff_rev2['tradeId']}',1,'{book}',"
        f"'{manifest['revisionId']}','future','{contract}','2020-11-05T15:00:00Z','2020-11-05T15:00:00Z',NULL,2,3,"
        f"'Synthetic effective memo update','contract_lot_execution_pnl_v2','unprocessed_futures_booking_amendment_v1',"
        f"NULL,NULL,'Pre-close memo',{lit(trade_booking())},'{futures_brokers_sql(trade_booking())}'::jsonb);"
    )

    # Enroll a D493 close sweep for Book A (pageLimit=8, dispatchLimit=8 per 0440 CHECK constraint) and run one real page
    # over the 5 visible Book A trades (4 fresh + booked_eff_rev2 -> 125 due occurrences) while excluding booked_future_eff
    # and booked_moved (Book B). All 5 visible trades match their current head, so all 8 page items dispatch deterministically!
    now_sweep = datetime.now(UTC)
    sweep_req = {
        "schedule": {
            "requestId": str(uuid4()),
            "name": "Synthetic bounded close sweep",
            "operation": "lifecycle_action_v1",
            "dueAt": (now_sweep - timedelta(seconds=1)).isoformat(),
            "expiresAt": (now_sweep + timedelta(hours=2)).isoformat(),
            "intervalSeconds": 60,
            "timeZone": "UTC",
            "misfire": "run_once",
            "overlap": "forbid",
            "timeoutSeconds": 30,
            "maximumAttempts": 2,
            "profileId": None,
            "profileVersion": None,
        },
        "enrollmentId": str(uuid4()),
        "expectedRevision": 0,
        "jobId": None,
        "expectedJobVersion": None,
        "source": {
            "discoveryPolicy": "lifecycle_close_sweep_v1",
            "knowledgePolicy": "current_knowledge_at_execution_v1",
            "childTimeoutSeconds": 30,
            "childMaximumAttempts": 2,
            "session": "synthetic_bounded_margin",
            "from": "2020-12-17",
            "to": "2020-12-20",
            "bookIds": [book],
            "actions": ["futures.margin"],
            "futuresPolicyId": action_policy_id,
            "futuresPolicyRevision": 1,
            "swapDuePolicy": None,
            "physicalDelivery": False,
            "pageLimit": 8,
            "dispatchLimit": 8,
        },
    }
    sweep_lines = call_as(
        f"SELECT 'SWEEP|'||automation.save_close_sweep_enrollment('{catalog}',{lit(sweep_req)})::text;"
        "SELECT security.finish_operation_read();"
    ).splitlines()
    sweep_job = json.loads(
        next(line.split("|", 1)[1] for line in sweep_lines if line.startswith("SWEEP|"))
    )["outcome"]["id"]
    sweep_claim = json.loads(
        query(
            f"SET SESSION AUTHORIZATION pilot_fixture_scheduler;"
            f"SELECT automation.claim_lifecycle_next('{uuid4()}',120)::text;"
        )
    )
    check("claimed close sweep job", sweep_claim["jobId"] == sweep_job, sweep_claim)

    def issue_sweep_token(claim_row: dict[str, object]) -> str:
        """Issue a scoped lifecycle execution context token for a claimed sweep run."""
        return query(
            "SET SESSION AUTHORIZATION pilot_fixture_scheduler;"
            f"SELECT automation.issue_lifecycle_context('{claim_row['id']}',{claim_row['fence']},'{claim_row['workerId']}');"
        )

    query(
        f"SET SESSION AUTHORIZATION pilot_fixture_runtime;BEGIN;"
        f"SELECT security.use_context('{issue_sweep_token(sweep_claim)}');"
        "SELECT automation.admit_occurrence_inputs();SELECT security.finish_operation_read();COMMIT;"
    )
    reset_stats()
    sweep_tok = issue_sweep_token(sweep_claim)
    query(
        f"SET SESSION AUTHORIZATION pilot_fixture_runtime;BEGIN;"
        f"SELECT security.use_context('{sweep_tok}');"
        "SELECT automation.capture_lifecycle_source()::text;"
        "SELECT automation.publish_lifecycle_result('discovery',NULL,automation.run_close_sweep_page())::text;"
        "SELECT security.finish_operation_read();COMMIT;"
    )
    sweep_outcome = json.loads(
        query(
            f"SELECT automation.close_sweep_scan_outcome(s)::text "
            f"FROM automation.close_sweep_scan_results s WHERE s.run_id='{sweep_claim['id']}';"
        )
    )
    sweep_ppa_calls = func_calls("security", "ppa_visible_at")
    sweep_cand_calls = func_calls("automation", "close_sweep_candidates")
    sweep_ta_calls = func_calls("security", "trading_access")
    sweep_lcu_calls = func_calls("automation", "lifecycle_context_until")

    check(
        "real run_close_sweep_page dispatches full 8-item page with more=true over 125 due occurrences",
        sweep_outcome["closeId"] == close_id
        and sweep_outcome["items"] == 8
        and sweep_outcome["dispatched"] == 8
        and sweep_outcome["more"] is True,
        sweep_outcome,
    )
    check(
        "close_sweep_candidates ran once with zero ppa_visible_at calls during real sweep page dispatch",
        sweep_cand_calls == 1 and sweep_ppa_calls == 0,
        f"close_sweep_candidates={sweep_cand_calls}, ppa_visible_at={sweep_ppa_calls}",
    )
    check(
        "close sweep page calls trading_access once (== 1) and keeps lifecycle_context_until bounded (<= 350) while dispatching 8 children",
        sweep_ta_calls == 1 and sweep_lcu_calls <= 350,
        f"trading_access={sweep_ta_calls}, lifecycle_context_until={sweep_lcu_calls}",
    )

    # Now add booked_late_rev2 (future-effective rev 2) and booked_cutoff_rev2 (post-cutoff rev 2), claim a second
    # sweep run, and directly verify all 175 candidates, exact revisions, cursor, NULLs, and ReadTrades/ReadMarketData revocation.
    booked_late_rev2 = json.loads(
        call_as(
            f"SELECT security.book_futures_with_brokers('{catalog}','{uuid4()}','{book}','{manifest['revisionId']}',"
            f"'future','{contract}','2020-11-01T15:00:00Z',NULL,2,3,'contract_lot_execution_pnl_v2',NULL,NULL,NULL,"
            f"{lit(trade_booking())},'{futures_brokers_sql(trade_booking())}'::jsonb)::text;"
        )
    )
    adopt_ctx = capture_ctx("2020-12-18")
    call_as(
        register_sql(adopt_ctx)
        + f"SELECT settlement_data.adopt_futures_margin('{catalog}',"
        f"{lit({'operationId': str(uuid4()), 'tradeId': booked_late_rev2['tradeId'], 'bindingId': booked_late_rev2['bindingId'], 'expectedRevision': 1, 'policyId': policy_many_id, 'policyRevision': 1, 'contextId': adopt_ctx['id'], 'asOf': '2020-12-18T16:00:00Z', 'adoption': 'native_execution_inception_v1'})});"
        "SELECT security.finish_operation_read();"
    )
    call_as(
        f"SELECT security.amend_futures_with_brokers('{catalog}','{uuid4()}','{booked_late_rev2['tradeId']}',1,'{book}',"
        f"'{manifest['revisionId']}','future','{contract}','2020-12-20T15:00:00Z','2020-12-20T15:00:00Z',NULL,2,3,"
        f"'Synthetic future memo update','contract_lot_execution_pnl_v2','unprocessed_futures_booking_amendment_v1',"
        f"NULL,NULL,'Post-close memo',{lit(trade_booking())},'{futures_brokers_sql(trade_booking())}'::jsonb);"
    )

    booked_cutoff_rev2 = json.loads(
        call_as(
            f"SELECT security.book_futures_with_brokers('{catalog}','{uuid4()}','{book}','{manifest['revisionId']}',"
            f"'future','{contract}','2020-11-01T15:00:00Z',NULL,2,3,'contract_lot_execution_pnl_v2',NULL,NULL,NULL,"
            f"{lit(trade_booking())},'{futures_brokers_sql(trade_booking())}'::jsonb)::text;"
        )
    )
    adopt_ctx = capture_ctx("2020-12-18")
    call_as(
        register_sql(adopt_ctx)
        + f"SELECT settlement_data.adopt_futures_margin('{catalog}',"
        f"{lit({'operationId': str(uuid4()), 'tradeId': booked_cutoff_rev2['tradeId'], 'bindingId': booked_cutoff_rev2['bindingId'], 'expectedRevision': 1, 'policyId': policy_many_id, 'policyRevision': 1, 'contextId': adopt_ctx['id'], 'asOf': '2020-12-18T16:00:00Z', 'adoption': 'native_execution_inception_v1'})});"
        "SELECT security.finish_operation_read();"
    )

    query(
        f"UPDATE automation.jobs SET state='paused' WHERE id IN("
        f"SELECT job_id FROM automation.close_sweep_children "
        f"WHERE profile_id=(SELECT lifecycle_profile_id FROM automation.jobs WHERE id='{sweep_job}'));"
        f"UPDATE automation.jobs SET next_due_at=clock_timestamp() - interval '1 second' WHERE id='{sweep_job}';"
    )
    sweep_claim2 = json.loads(
        query(
            f"SET SESSION AUTHORIZATION pilot_fixture_scheduler;"
            f"SELECT automation.claim_lifecycle_next('{uuid4()}',120)::text;"
        )
    )
    check(
        "claimed second close sweep run for direct candidate checks",
        sweep_claim2["jobId"] == sweep_job,
        sweep_claim2,
    )
    query(
        f"SET SESSION AUTHORIZATION pilot_fixture_runtime;BEGIN;"
        f"SELECT security.use_context('{issue_sweep_token(sweep_claim2)}');"
        "SELECT automation.admit_occurrence_inputs();SELECT security.finish_operation_read();COMMIT;"
    )
    # Publish AND certify revision 2 of booked_cutoff_rev2 AFTER admit_occurrence_inputs() so rev 2 has a certified
    # trading.knowledge_receipts row strictly past the admitted sweep cutoff (effective_at <= close.at, but
    # publication_order > cut.trading_prefix and known_from > cut.known_at -> rev 1 surfaces without leaking rev 2).
    call_as(
        f"SELECT security.amend_futures_with_brokers('{catalog}','{uuid4()}','{booked_cutoff_rev2['tradeId']}',1,'{book}',"
        f"'{manifest['revisionId']}','future','{contract}','2020-11-06T15:00:00Z','2020-11-06T15:00:00Z',NULL,2,3,"
        f"'Synthetic post-cutoff memo update','contract_lot_execution_pnl_v2','unprocessed_futures_booking_amendment_v1',"
        f"NULL,NULL,'Post-cutoff memo',{lit(trade_booking())},'{futures_brokers_sql(trade_booking())}'::jsonb);"
    )
    capture_ctx("2020-12-18")
    cutoff_rev2_certified = query(
        f"SELECT EXISTS(SELECT 1 FROM trading.trade_revisions r "
        f"JOIN trading.knowledge_receipts k ON (k.catalog_id,k.publication_order)=(r.catalog_id,r.publication_order) "
        f"WHERE r.catalog_id='{catalog}' AND r.trade_id='{booked_cutoff_rev2['tradeId']}' AND r.revision=2);"
    )
    check(
        "post-cutoff rev 2 has a certified trading.knowledge_receipts row",
        cutoff_rev2_certified == "t",
        cutoff_rev2_certified,
    )

    direct_tok = issue_sweep_token(sweep_claim2)
    direct_res = json.loads(
        query(
            f"""
            BEGIN;
            GRANT EXECUTE ON FUNCTION automation.close_sweep_candidates(
                automation.close_sweep_enrollments,uuid[],market_data.market_closes,uuid,text,uuid,uuid,uuid
            ) TO openetrm_runtime;
            CREATE TEMP TABLE _sweep_args(
                e automation.close_sweep_enrollments,
                anchor market_data.market_closes
            ) ON COMMIT DROP;
            INSERT INTO _sweep_args
            SELECT e, c
            FROM automation.close_sweep_enrollments e
            JOIN automation.jobs j ON j.lifecycle_profile_id=e.profile_id
            JOIN market_data.market_closes c ON c.id='{close_id}'
            WHERE j.id='{sweep_job}';
            GRANT SELECT ON _sweep_args TO openetrm_runtime;
            SET LOCAL SESSION AUTHORIZATION pilot_fixture_runtime;
            SELECT security.use_context('{direct_tok}');
            CREATE TEMP TABLE _direct_out(payload jsonb) ON COMMIT DROP;
            DO $$
            DECLARE
                src jsonb;
                ctx_id uuid;
                a _sweep_args;
                total_cnt integer;
                rev_map jsonb;
                pivot record;
                after_cnt integer;
                after_strictly_gt boolean;
                null_e integer;
                null_anchor integer;
                null_ctx integer;
                null_books integer;
                empty_books integer;
            BEGIN
                src := automation.capture_lifecycle_source();
                ctx_id := (src #>> '{{context,contextId}}')::uuid;
                IF ctx_id IS NULL THEN RAISE EXCEPTION 'expected non-null capture_lifecycle_source contextId'; END IF;
                SELECT * INTO STRICT a FROM _sweep_args;
                SELECT count(*) INTO total_cnt
                FROM automation.close_sweep_candidates(a.e, ARRAY['{book}'::uuid], a.anchor, ctx_id, NULL, NULL, NULL, NULL);
                SELECT jsonb_object_agg(trade_id::text, rev) INTO rev_map FROM (
                    SELECT DISTINCT trade_id, (definition->'settings'->>'tradeRevision')::integer AS rev
                    FROM automation.close_sweep_candidates(a.e, ARRAY['{book}'::uuid], a.anchor, ctx_id, NULL, NULL, NULL, NULL)
                ) r;
                SELECT action, trade_id, binding_id, occurrence_id INTO STRICT pivot
                FROM automation.close_sweep_candidates(a.e, ARRAY['{book}'::uuid], a.anchor, ctx_id, NULL, NULL, NULL, NULL)
                OFFSET 9 LIMIT 1;
                SELECT count(*), bool_and(
                    (c.action, c.trade_id::text, c.binding_id::text, c.occurrence_id::text)
                    > (pivot.action, pivot.trade_id::text, pivot.binding_id::text, pivot.occurrence_id::text)
                ) INTO after_cnt, after_strictly_gt
                FROM automation.close_sweep_candidates(a.e, ARRAY['{book}'::uuid], a.anchor, ctx_id,
                    pivot.action, pivot.trade_id, pivot.binding_id, pivot.occurrence_id) c;
                SELECT count(*) INTO null_e FROM automation.close_sweep_candidates(NULL, ARRAY['{book}'::uuid], a.anchor, ctx_id, NULL, NULL, NULL, NULL);
                SELECT count(*) INTO null_anchor FROM automation.close_sweep_candidates(a.e, ARRAY['{book}'::uuid], NULL, ctx_id, NULL, NULL, NULL, NULL);
                SELECT count(*) INTO null_ctx FROM automation.close_sweep_candidates(a.e, ARRAY['{book}'::uuid], a.anchor, NULL, NULL, NULL, NULL, NULL);
                SELECT count(*) INTO null_books FROM automation.close_sweep_candidates(a.e, NULL, a.anchor, ctx_id, NULL, NULL, NULL, NULL);
                SELECT count(*) INTO empty_books FROM automation.close_sweep_candidates(a.e, ARRAY[]::uuid[], a.anchor, ctx_id, NULL, NULL, NULL, NULL);
                INSERT INTO _direct_out VALUES (jsonb_build_object(
                    'total', total_cnt,
                    'revs', rev_map,
                    'after_cnt', after_cnt,
                    'after_strictly_gt', after_strictly_gt,
                    'null_e', null_e,
                    'null_anchor', null_anchor,
                    'null_ctx', null_ctx,
                    'null_books', null_books,
                    'empty_books', empty_books
                ));
            END$$;
            SELECT payload::text FROM _direct_out;
            ROLLBACK;
            """
        ).splitlines()[-1]
    )
    expected_trades = {str(r["tradeId"]) for r in sweep_trades} | {
        str(booked_eff_rev2["tradeId"]),
        str(booked_late_rev2["tradeId"]),
        str(booked_cutoff_rev2["tradeId"]),
    }
    rev_map = direct_res["revs"]
    check(
        "close_sweep_candidates surfaces all 175 due occurrences across 7 visible Book A trades with exact revisions",
        direct_res["total"] == 175
        and set(rev_map.keys()) == expected_trades
        and rev_map.get(str(booked_eff_rev2["tradeId"])) == 2
        and rev_map.get(str(booked_late_rev2["tradeId"])) == 1
        and rev_map.get(str(booked_cutoff_rev2["tradeId"])) == 1,
        direct_res,
    )
    check(
        "close_sweep_candidates excludes future-effective trade and rev-2 Book B moved trade without reviving rev 1",
        str(booked_future_eff["tradeId"]) not in rev_map
        and str(booked_moved["tradeId"]) not in rev_map,
        rev_map,
    )
    check(
        "close_sweep_candidates keyset cursor returns exact 165 strictly-ordered remaining rows and NULL/empty inputs fail closed",
        direct_res["after_cnt"] == 165
        and direct_res["after_strictly_gt"] is True
        and direct_res["null_e"] == 0
        and direct_res["null_anchor"] == 0
        and direct_res["null_ctx"] == 0
        and direct_res["null_books"] == 0
        and direct_res["empty_books"] == 0,
        direct_res,
    )

    for revoked_perm in ("ReadTrades", "ReadMarketData"):
        rev_cand_tok = issue_sweep_token(sweep_claim2)
        rev_cand_res = json.loads(
            query(
                f"""
                BEGIN;
                GRANT EXECUTE ON FUNCTION automation.close_sweep_candidates(
                    automation.close_sweep_enrollments,uuid[],market_data.market_closes,uuid,text,uuid,uuid,uuid
                ) TO openetrm_runtime;
                CREATE TEMP TABLE _sweep_args(
                    e automation.close_sweep_enrollments,
                    anchor market_data.market_closes
                ) ON COMMIT DROP;
                INSERT INTO _sweep_args
                SELECT e, c
                FROM automation.close_sweep_enrollments e
                JOIN automation.jobs j ON j.lifecycle_profile_id=e.profile_id
                JOIN market_data.market_closes c ON c.id='{close_id}'
                WHERE j.id='{sweep_job}';
                GRANT SELECT ON _sweep_args TO openetrm_runtime;
                CREATE TEMP TABLE _rev_state(ctx_id uuid, before_cnt integer, after_cnt integer) ON COMMIT DROP;
                GRANT SELECT, INSERT, UPDATE ON _rev_state TO openetrm_runtime;
                SET LOCAL SESSION AUTHORIZATION pilot_fixture_runtime;
                SELECT security.use_context('{rev_cand_tok}');
                INSERT INTO _rev_state(ctx_id)
                SELECT (automation.capture_lifecycle_source() #>> '{{context,contextId}}')::uuid;
                UPDATE _rev_state s SET before_cnt = (
                    SELECT count(*) FROM _sweep_args a,
                    LATERAL automation.close_sweep_candidates(a.e, ARRAY['{book}'::uuid], a.anchor, s.ctx_id, NULL, NULL, NULL, NULL)
                );
                RESET SESSION AUTHORIZATION;
                DELETE FROM security.role_permissions WHERE permission='{revoked_perm}';
                SET LOCAL SESSION AUTHORIZATION pilot_fixture_runtime;
                UPDATE _rev_state s SET after_cnt = (
                    SELECT count(*) FROM _sweep_args a,
                    LATERAL automation.close_sweep_candidates(a.e, ARRAY['{book}'::uuid], a.anchor, s.ctx_id, NULL, NULL, NULL, NULL)
                );
                SELECT jsonb_build_object('ctx_nonnull', ctx_id IS NOT NULL, 'before', before_cnt, 'after', after_cnt)::text FROM _rev_state;
                ROLLBACK;
                """
            ).splitlines()[-1]
        )
        check(
            f"close_sweep_candidates drops from 175 to 0 rows immediately when {revoked_perm} is revoked",
            rev_cand_res["ctx_nonnull"] is True
            and rev_cand_res["before"] == 175
            and rev_cand_res["after"] == 0,
            rev_cand_res,
        )

    print("ALL BOUNDED TRADING VISIBILITY & LIFECYCLE AUTH CHECKS PASSED", flush=True)
finally:
    if startup_attempted:
        subprocess.run(
            [str(PG / "pg_ctl"), "-D", str(data), "-m", "immediate", "stop"],
            capture_output=True,
            env=env,
            cwd=SOURCE,
            check=False,
        )
    shutil.rmtree(owned, ignore_errors=True)
