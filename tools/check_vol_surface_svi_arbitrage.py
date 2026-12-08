#!/usr/bin/env python3
"""Native PostgreSQL 19 qualification for D512 Increment 6 (D559, migration 0525).

Verifies the Raw SVI volatility smile model (smile_svi_raw_v1), explicit nullable
arbitrage_policy ('report' | 'refuse') with zero synthetic backfill on pre-0525
quadratic definitions, D238 save replay continuity, refuse-policy enforcement across
recording and bound/worker pricing reads, and SVI 5-parameter (a, b, rho, m, sigma)
shock validation.
"""

import argparse
import hashlib
import json
import os
import shlex
import shutil
import subprocess
import tempfile
from collections.abc import Mapping, Sequence
from pathlib import Path
from uuid import uuid4

from check_risk_jobs_db import provision_worker
from exchange_fixture import fixture as exchange
from native_read_transport import NativeReadTransport
from preview_fixture import fixture as baseline
from seed_fixture_market import load_market

SOURCE = Path(__file__).resolve().parents[1]
QUAD = "smile_quadratic_log_moneyness_v1"
SVI = "smile_svi_raw_v1"
CRR = "american_futures_option_crr_v1"
MIGRATION = "0525_vol_surface_svi_and_arbitrage.sql"

parser = argparse.ArgumentParser(
    description="Qualify 0525 Raw SVI and arbitrage policy migration."
)
parser.add_argument("--pg-bin", type=Path, required=True)
PG = parser.parse_args().pg_bin.resolve()

env = {k: v for k, v in os.environ.items() if not k.startswith("PG")}
env["PGTZ"] = "UTC"
owned = Path(tempfile.mkdtemp(prefix="openetrm-vol-svi-", dir="/tmp")).resolve()
data = owned / "data"
marker = str(uuid4())
(owned / ".check-owned").write_text(marker)
port = "55524"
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
transport: NativeReadTransport | None = None


def query(sql: str, checked: bool = True) -> str | subprocess.CompletedProcess[str]:
    """Run SQL against the disposable PostgreSQL 19 cluster."""
    r = subprocess.run(
        psql,
        check=False,
        input=transport.prepare(sql) if transport else sql,
        text=True,
        capture_output=True,
        env=env,
        timeout=240,
        cwd=SOURCE,
    )
    if checked and r.returncode:
        raise RuntimeError(r.stderr)
    if transport and r.returncode == 0:
        r.stdout = transport.receive(r.stdout)
    return r.stdout.strip() if checked else r


def qstr(sql: str) -> str:
    """Run a checked SQL query and return stripped stdout text."""
    result = query(sql, checked=True)
    assert isinstance(result, str)
    return result


def literal(value: object) -> str:
    """Format a scalar SQL single-quoted string literal."""
    return "'" + str(value).replace("'", "''") + "'"


def jlit(value: object) -> str:
    """Serialize a Python value as a PostgreSQL jsonb literal."""
    return literal(json.dumps(value)) + "::jsonb"


def digest(surface: dict[str, object]) -> str:
    """Compute canonical SHA-256 hex digest of a surface JSON object."""
    return hashlib.sha256(json.dumps(surface, sort_keys=True).encode()).hexdigest()


def check(name: str, condition: bool, actual: object = None) -> None:
    """Assert a qualification invariant and log PASS on success."""
    assert condition, f"{name}: {actual}"
    print("PASS " + name, flush=True)


def rejection(body: str, code: str | None = None, state: str = "P0001") -> str:
    """Build a PL/pgSQL DO block asserting a specific SQLSTATE and message."""
    guard = "" if code is None else f"IF SQLERRM<>{literal(code)} THEN RAISE;END IF;"
    return f"DO $$ BEGIN {body};RAISE EXCEPTION 'Expected rejection';EXCEPTION WHEN SQLSTATE '{state}' THEN {guard}END $$;"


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
                ]
            ),
            "start",
        ],
        check=True,
        capture_output=True,
        env=env,
        cwd=SOURCE,
    )
    assert Path(qstr("SHOW data_directory;")).resolve() == data

    all_migrations = sorted(
        (SOURCE / "db/migrations").glob("[0-9][0-9][0-9][0-9]_*.sql")
    )
    mig_0525 = next((p for p in all_migrations if p.name == MIGRATION), None)
    assert mig_0525 is not None, f"Missing migration {MIGRATION}"
    pre_migs = [p for p in all_migrations if p.name < MIGRATION]
    post_migs = [p for p in all_migrations if p.name >= MIGRATION]
    qstr(
        (SOURCE / "db/bootstrap.sql").read_text()
        + "\n"
        + "\n".join(p.read_text() for p in pre_migs)
    )

    # 1. Verify predecessor drift refusal before applying 0525!
    # Test in a sub-transaction that mutates a guarded function then tries to apply 0525: must reject with vol_surface_svi_arbitrage_upgrade.
    drift_body = mig_0525.read_text().replace("BEGIN;\n", "", 1).rsplit("COMMIT;", 1)[0]
    drift_test = (
        "BEGIN;\n"
        "CREATE OR REPLACE FUNCTION trading.vol_surface_key(product jsonb, business_date date, model text) "
        "RETURNS ref_data.futures_option_products LANGUAGE plpgsql STABLE SET search_path TO pg_catalog AS $d$ "
        "BEGIN RAISE EXCEPTION 'drifted'; END $d$;\n" + drift_body + "\nROLLBACK;"
    )
    drift_res = query(drift_test, checked=False)
    assert isinstance(drift_res, subprocess.CompletedProcess)
    check(
        "0525 predecessor SHA-256 guard refuses drifted helper cleanly",
        drift_res.returncode != 0
        and "vol_surface_svi_arbitrage_upgrade" in drift_res.stderr,
        drift_res.stderr,
    )

    transport = NativeReadTransport()
    reference, market, security, baseline_manifest = baseline(SOURCE)
    qstr(reference)
    security = load_market(query, market, security, baseline_manifest)
    if security.strip():
        qstr(security)
    reference, market, security, trading, manifest = exchange(SOURCE)
    qstr(reference)
    security = load_market(query, market, security, manifest)
    if security.strip():
        qstr(security)
    qstr(trading)

    catalog, tenant, workspace = (
        manifest[k] for k in ("catalogId", "tenantId", "workspaceId")
    )
    issuer = manifest["identityIssuer"]
    ref_catalog, ref_revision = (
        manifest["referenceCatalogId"],
        manifest["referenceRevisionId"],
    )
    rev_id = manifest["revisionId"]
    frame_spec = next(f for f in manifest["frames"] if f["at"].startswith("2026-10-16"))
    frame_at = frame_spec["at"]
    day = frame_at[:10]
    product_on = {
        "referenceCatalogId": ref_catalog,
        "referenceRevisionId": ref_revision,
        "code": "nymex_on",
    }
    product_lo = {
        "referenceCatalogId": ref_catalog,
        "referenceRevisionId": ref_revision,
        "code": "nymex_lo",
    }
    obs_rows = [
        row.split("|")
        for row in qstr(
            f"SELECT id||'|'||series_id FROM market_data.observations "
            f"WHERE(catalog_id,definition_revision_id,observed_at)=('{catalog}','{rev_id}','{frame_at}') ORDER BY id LIMIT 2;"
        ).splitlines()
    ]
    pins = [obs_rows[0][0], obs_rows[1][0]]
    all_pins = list(dict.fromkeys(list(frame_spec["observationIds"]) + pins))
    book_id = qstr(
        f"SELECT id FROM trading.books WHERE catalog_id='{catalog}' ORDER BY id LIMIT 1;"
    )
    trader_id = qstr(
        f"SELECT principal_id FROM security.identity_bindings WHERE issuer='{issuer}' AND subject='trader';"
    )

    worker_login = "preview_risk_worker"
    provision_worker(query, manifest, worker_login)
    fitter_role, fitter_grant = str(uuid4()), str(uuid4())
    qstr(
        f"INSERT INTO security.roles VALUES('{fitter_role}','synthetic_vol_svi_fitter','Synthetic vol SVI fitter');"
        f"INSERT INTO security.role_permissions VALUES('{fitter_role}','PublishMarketData');"
        f"INSERT INTO security.role_grants VALUES('{fitter_grant}','{trader_id}','{fitter_role}','{tenant}','{workspace}',clock_timestamp(),'9999-12-31',false);"
    )

    def as_user(subject: str, sql: str, end: str = "COMMIT") -> str:
        """Execute SQL under a freshly issued interactive user context."""
        token = qstr(
            f"SET SESSION AUTHORIZATION preview_authenticator;SELECT security.issue_context("
            f"'{issuer}','{subject}','human_interactive','{tenant}','{workspace}',NULL,'preview_runtime',60);"
        )
        return qstr(
            f"SET SESSION AUTHORIZATION preview_runtime;BEGIN;SELECT security.use_context('{token}');{sql}{end};"
        )

    def as_worker(sql: str) -> str:
        """Execute SQL under the provisioned background risk-worker login."""
        return qstr(f"SET SESSION AUTHORIZATION {worker_login};BEGIN;{sql}COMMIT;")

    def capture(subject: str = "approver") -> str:
        """Resolve an operation context id for the named subject."""
        return as_user(
            subject,
            f"SELECT security.resolve_operation_context('{catalog}','{day}',NULL);",
        )

    def bound(ctx: str) -> str:
        """Bind market and trading contexts for subsequent security calls."""
        return f"SELECT security.use_market_context('{catalog}','{ctx}');SELECT security.use_trading_context('{catalog}','{frame_at}');"

    # 2. Seed a pre-0525 quadratic published definition BEFORE applying 0525!
    pre_req_id = str(uuid4())
    pre_save_body = {
        "requestId": pre_req_id,
        "definition": {
            "code": "on_pre_0525",
            "name": "ON Pre 0525",
            "product": product_on,
            "model": QUAD,
            "solverPolicy": CRR,
        },
        "id": None,
        "version": None,
        "generation": None,
        "expectedState": None,
    }
    pre_saved = json.loads(
        as_user(
            "editor",
            f"SELECT security.save_vol_surface_definition('{catalog}',{jlit(pre_save_body)})::text;",
        )
    )
    as_user(
        "approver",
        f"SELECT security.publish_vol_surface_definition('{catalog}',"
        f"{jlit({'requestId': str(uuid4()), 'id': pre_saved['id'], 'version': pre_saved['version'], 'generation': pre_saved['generation'], 'shockDefault': {'basis': 'absolute', 'amount': '0.01'}})})::text;",
    )

    # Apply 0525 (and any subsequent migrations) as preview_owner.
    qstr(
        "SET SESSION AUTHORIZATION preview_owner;\n"
        + "\n".join(p.read_text() for p in post_migs)
    )
    check(
        "0525_vol_surface_svi_and_arbitrage.sql applies cleanly over pre-0525 definitions",
        True,
    )

    # Verify owner & ACL preservation on all 12 updated functions.
    bad_owners = qstr(
        "SELECT count(*) FROM pg_proc WHERE oid IN ("
        "'trading.vol_surface_key(jsonb,date,text)'::regprocedure,"
        "'security.save_vol_surface_definition(uuid,jsonb)'::regprocedure,"
        "'security.read_vol_surface_definitions(uuid,uuid)'::regprocedure,"
        "'market_data.vol_surface_binding_document(market_data.vol_surface_bindings,timestamp with time zone)'::regprocedure,"
        "'security.record_vol_surface_binding(uuid,uuid,timestamp with time zone,jsonb)'::regprocedure,"
        "'security.read_bound_vol_surface(uuid,uuid,jsonb,date,uuid,timestamp with time zone,uuid[],uuid,integer)'::regprocedure,"
        "'risk.read_vol_surface_fit_definition(uuid,uuid)'::regprocedure,"
        "'trading.record_vol_surface_revision(uuid,uuid,uuid,jsonb,date,text,text,uuid,uuid,timestamp with time zone,uuid[],jsonb,text,uuid,integer,uuid)'::regprocedure,"
        "'security.read_vol_surface(uuid,uuid,jsonb,date,text,uuid,timestamp with time zone,uuid[],uuid,integer)'::regprocedure,"
        "'security.vol_surface_library(uuid,uuid,uuid,uuid,text,text,uuid,timestamp with time zone,uuid[],integer,integer,uuid,integer)'::regprocedure,"
        "'risk.retain_vol_surfaces()'::regprocedure,"
        "'risk.read_job_vol_surfaces(uuid,uuid)'::regprocedure"
        ") AND proowner<>'openetrm_security_owner'::regrole;"
    )
    check(
        "all 12 updated functions retain openetrm_security_owner ownership",
        bad_owners == "0",
        bad_owners,
    )

    # 3. Verify pre-0525 row keeps arbitragePolicy null (zero backfill) & exact D238 replay!
    defs_after = json.loads(
        as_user(
            "editor",
            f"SELECT security.read_vol_surface_definitions('{catalog}',NULL)::text;",
        )
    )
    pre_row = next(d for d in defs_after if d["code"] == "on_pre_0525")
    check(
        "pre-0525 quadratic definition keeps arbitragePolicy null (zero backfill)",
        pre_row["arbitragePolicy"] is None,
        pre_row,
    )

    replayed_omitted = json.loads(
        as_user(
            "editor",
            f"SELECT security.save_vol_surface_definition('{catalog}',{jlit(pre_save_body)})::text;",
        )
    )
    pre_save_null = {
        **pre_save_body,
        "definition": {**pre_save_body["definition"], "arbitragePolicy": None},
    }
    replayed_null = json.loads(
        as_user(
            "editor",
            f"SELECT security.save_vol_surface_definition('{catalog}',{jlit(pre_save_null)})::text;",
        )
    )
    check(
        "D238 pre-0525 save replays identically with omitted or null arbitragePolicy",
        replayed_omitted == pre_saved and replayed_null == pre_saved,
        (replayed_omitted, replayed_null),
    )

    pre_save_conflict = {
        **pre_save_body,
        "definition": {**pre_save_body["definition"], "arbitragePolicy": "report"},
    }
    as_user(
        "editor",
        rejection(
            f"PERFORM security.save_vol_surface_definition('{catalog}',{jlit(pre_save_conflict)})",
            "vol_surface_definition_conflict",
        ),
        end="ROLLBACK",
    )
    check(
        "D238 replay with different arbitragePolicy raises vol_surface_definition_conflict",
        True,
    )

    # 4. Raw SVI requires explicit arbitragePolicy; invalid policy rejected; table CHECK rejects null on SVI.
    svi_missing_pol = {
        "requestId": str(uuid4()),
        "definition": {
            "code": "on_svi_no_pol",
            "name": "ON SVI No Policy",
            "product": product_on,
            "model": SVI,
            "solverPolicy": CRR,
        },
        "id": None,
        "version": None,
        "generation": None,
        "expectedState": None,
    }
    as_user(
        "editor",
        rejection(
            f"PERFORM security.save_vol_surface_definition('{catalog}',{jlit(svi_missing_pol)})",
            "vol_arbitrage_policy_required",
        ),
        end="ROLLBACK",
    )
    for bad_pol in ["warn", "", 7]:
        bad_body = {
            "requestId": str(uuid4()),
            "definition": {
                "code": "on_svi_bad_pol",
                "name": "ON SVI Bad Policy",
                "product": product_on,
                "model": SVI,
                "solverPolicy": CRR,
                "arbitragePolicy": bad_pol,
            },
            "id": None,
            "version": None,
            "generation": None,
            "expectedState": None,
        }
        as_user(
            "editor",
            rejection(
                f"PERFORM security.save_vol_surface_definition('{catalog}',{jlit(bad_body)})",
                "vol_surface_definition",
            ),
            end="ROLLBACK",
        )
    check(
        "Raw SVI refuses missing arbitragePolicy with vol_arbitrage_policy_required and invalid policies with vol_surface_definition",
        True,
    )

    # Save & publish Raw SVI with refuse policy on nymex_on, and Raw SVI with report policy on nymex_lo.
    svi_refuse_save = json.loads(
        as_user(
            "editor",
            f"SELECT security.save_vol_surface_definition('{catalog}',"
            f"{jlit({'requestId': str(uuid4()), 'definition': {'code': 'on_svi_refuse', 'name': 'ON SVI Refuse', 'product': product_on, 'model': SVI, 'solverPolicy': CRR, 'transportWingRule': 'model_continuation_v1', 'arbitragePolicy': 'refuse'}, 'id': None, 'version': None, 'generation': None, 'expectedState': None})})::text;",
        )
    )
    # Direct SQL CHECK test on SVI draft: clearing arbitrage_policy must hit 23514!
    qstr(
        "SET SESSION AUTHORIZATION preview_owner;BEGIN;"
        + rejection(
            f"UPDATE market_data.vol_surface_definition_versions SET arbitrage_policy=NULL, generation=generation+1 WHERE definition_id='{svi_refuse_save['id']}' AND version=1",
            None,
            "23514",
        )
        + "ROLLBACK;"
    )
    svi_refuse_pub = json.loads(
        as_user(
            "approver",
            f"SELECT security.publish_vol_surface_definition('{catalog}',"
            f"{jlit({'requestId': str(uuid4()), 'id': svi_refuse_save['id'], 'version': 1, 'generation': 1, 'shockDefault': {'basis': 'absolute', 'amount': '0.01'}})})::text;",
        )
    )
    svi_refuse_id, svi_refuse_shock = (
        svi_refuse_save["id"],
        svi_refuse_pub["shockDefault"]["id"],
    )

    svi_report_save = json.loads(
        as_user(
            "editor",
            f"SELECT security.save_vol_surface_definition('{catalog}',"
            f"{jlit({'requestId': str(uuid4()), 'definition': {'code': 'lo_svi_report', 'name': 'LO SVI Report', 'product': product_lo, 'model': SVI, 'solverPolicy': CRR, 'transportWingRule': 'model_continuation_v1', 'arbitragePolicy': 'report'}, 'id': None, 'version': None, 'generation': None, 'expectedState': None})})::text;",
        )
    )
    svi_report_pub = json.loads(
        as_user(
            "approver",
            f"SELECT security.publish_vol_surface_definition('{catalog}',"
            f"{jlit({'requestId': str(uuid4()), 'id': svi_report_save['id'], 'version': 1, 'generation': 1, 'shockDefault': {'basis': 'absolute', 'amount': '0.01'}})})::text;",
        )
    )
    svi_report_id, svi_report_shock = (
        svi_report_save["id"],
        svi_report_pub["shockDefault"]["id"],
    )

    defs_all = json.loads(
        as_user(
            "editor",
            f"SELECT security.read_vol_surface_definitions('{catalog}',NULL)::text;",
        )
    )
    by_code = {d["code"]: d for d in defs_all}
    check(
        "read_vol_surface_definitions echoes Raw SVI model and arbitragePolicy (refuse & report)",
        by_code["on_svi_refuse"]["model"] == SVI
        and by_code["on_svi_refuse"]["arbitragePolicy"] == "refuse"
        and by_code["lo_svi_report"]["arbitragePolicy"] == "report",
        (by_code["on_svi_refuse"], by_code["lo_svi_report"]),
    )

    # 5. Fit and record SVI surfaces: verify refuse-policy guard & report-policy acceptance!
    expiries_svi = [
        {
            "expiryAt": "2026-11-24T19:30:00Z",
            "underlyingCode": "ng_z26",
            "futures": "3.2",
            "status": "fitted",
            "parameters": {
                "a": "0.04",
                "b": "0.12",
                "rho": "-0.3",
                "m": "0.01",
                "sigma": "0.2",
            },
            "points": 5,
            "rmsResidual": "0",
            "maxAbsResidual": "0",
            "grid": [],
            "atTheMoneyStrike": "3.25",
            "yearFraction": "0.5",
            "atTheMoneyVolatility": "0.358",
        }
    ]
    series_svi = [
        {
            "series": {
                "code": "on_svi_call",
                "right": "call",
                "strike": "3.25",
                "expiryAt": "2026-11-24T19:30:00Z",
                "underlyingCode": "ng_z26",
                "settlement": "0.1",
                "outcome": "solved",
                "marketVolatility": "0.36",
            },
            "logMoneyness": "0.0155",
            "fitted": "0.36",
            "richCheap": "0",
            "fitPoint": True,
            "inTheMoney": False,
        }
    ]
    pins_arr = "ARRAY[" + ",".join(literal(p) for p in pins) + "]::uuid[]"

    def submit_and_claim_fit(
        prod: dict[str, str], def_id: str, shock_id: str
    ) -> tuple[str, str, dict[str, object]]:
        """Submit a Raw SVI fit job as trader, claim it as worker, and read its fit definition."""
        ctx_t = capture("trader")
        frame_doc = {
            "id": str(uuid4()),
            "name": "Synthetic SVI fit frame",
            "contextId": ctx_t,
            "at": frame_at,
            "businessDate": day,
            "sourceInputs": None,
            "resolvesLatestCorrection": False,
            "source": {
                "definitionRevisionId": rev_id,
                "referenceCatalogId": ref_catalog,
                "referenceRevisionId": ref_revision,
            },
            "observationIds": all_pins,
            "curveContracts": frame_spec["curveContracts"],
            "frozenObservationIds": [],
        }
        req = {
            "convention": "vol_surface_fit_v1",
            "engineVersion": "engine_v1",
            "product": prod,
            "businessDate": day,
            "model": SVI,
            "solverPolicy": CRR,
            "futuresConvention": "contract_lot_execution_pnl_v2",
            "sensitivities": {
                "policy": "option_sensitivities_layers_v1",
                "volatilityBump": "0.01",
                "volatilityBumpBasis": "absolute",
            },
            "surfaceDefinition": {"id": def_id, "version": 1},
            "shockDefault": {
                "id": shock_id,
                "revision": 1,
                "basis": "absolute",
                "amount": "0.01",
            },
        }
        as_user(
            "trader",
            bound(ctx_t)
            + f"SELECT risk.submit_vol_surface_fit('{catalog}','{uuid4()}','{ctx_t}','{rev_id}','{frame_at}'::timestamptz,{jlit(req)},{jlit(frame_doc)})::text;",
        )
        claimed = json.loads(as_worker("SELECT risk.claim(60,'engine_v1')::text;"))
        job_id, lease = claimed["jobId"], claimed["leaseToken"]
        fit_def = json.loads(
            as_worker(
                f"SELECT risk.read_vol_surface_fit_definition('{job_id}','{lease}')::text;"
            )
        )
        return job_id, lease, fit_def

    def make_surf(
        def_id: str,
        code: str,
        name: str,
        shock_id: str,
        arb: Mapping[str, object] | None,
    ) -> dict[str, object]:
        """Build a synthetic Raw SVI surface JSON payload with optional arbitrage receipt."""
        doc: dict[str, object] = {
            "modelId": SVI,
            "strikeAxis": ["3.25"],
            "sensitivities": {
                "policy": "option_sensitivities_layers_v1",
                "volatilityBump": "0.01",
                "volatilityBumpBasis": "absolute",
            },
            "surfaceDefinition": {
                "id": def_id,
                "version": 1,
                "code": code,
                "name": name,
            },
            "shockDefault": {
                "revisionId": shock_id,
                "revision": 1,
                "basis": "absolute",
                "amount": "0.01",
            },
            "expiries": expiries_svi,
            "series": series_svi,
        }
        if arb is not None:
            doc["arbitrage"] = arb
        return doc

    measures = {
        "series": 1,
        "solves": 1,
        "elapsedMs": 1,
        "analyticsTreePrices": 0,
        "analyticsMs": 1,
    }
    job_refuse, lease_refuse, fit_def_refuse = submit_and_claim_fit(
        product_on, svi_refuse_id, svi_refuse_shock
    )
    fit_def_obj = fit_def_refuse["definition"]
    check(
        "read_vol_surface_fit_definition echoes arbitragePolicy",
        isinstance(fit_def_obj, dict)
        and fit_def_obj.get("arbitragePolicy") == "refuse",
        fit_def_refuse,
    )

    # Refuse policy rejects violated or missing arbitrage receipt!
    bad_arb_surf = make_surf(
        svi_refuse_id,
        "on_svi_refuse",
        "ON SVI Refuse",
        svi_refuse_shock,
        {
            "policy": "refuse",
            "status": "violations_refused",
            "discreteButterflyChecked": True,
            "continuousButterflyChecked": False,
            "sameUnderlyingCalendarPairsChecked": 0,
            "violationCount": 1,
            "violations": [],
        },
    )
    missing_arb_surf = make_surf(
        svi_refuse_id, "on_svi_refuse", "ON SVI Refuse", svi_refuse_shock, None
    )
    qstr(
        f"SET SESSION AUTHORIZATION {worker_login};BEGIN;"
        + rejection(
            f"PERFORM risk.finish_vol_surface_fit('{job_refuse}','{lease_refuse}',{pins_arr},{jlit(bad_arb_surf)},{literal(digest(bad_arb_surf))},{jlit(measures)})",
            "vol_surface_arbitrage_refused",
        )
        + rejection(
            f"PERFORM risk.finish_vol_surface_fit('{job_refuse}','{lease_refuse}',{pins_arr},{jlit(missing_arb_surf)},{literal(digest(missing_arb_surf))},{jlit(measures)})",
            "vol_surface_arbitrage_refused",
        )
        + "ROLLBACK;"
    )
    sample_violation = {
        "kind": "discrete_call_butterfly",
        "underlyingCode": "nymex_cl_20270101",
        "expiryAt": "2026-12-16T19:30:00Z",
        "right": "call",
        "strikes": ["58", "60", "62"],
        "metricValue": "-0.01",
        "boundValue": "0",
        "detail": "Call butterfly across strikes is negative.",
    }
    forged_clean_surf = make_surf(
        svi_refuse_id,
        "on_svi_refuse",
        "ON SVI Refuse",
        svi_refuse_shock,
        {
            "policy": "refuse",
            "status": "clean",
            "violationCount": 0,
            "violations": [sample_violation],
        },
    )
    # Refuse policy must also reject forged clean receipts with non-empty violations, string "0", negative count, policy="report", or missing violations!
    for forged_arb in (
        {
            "policy": "refuse",
            "status": "clean",
            "violationCount": 0,
            "violations": [sample_violation],
        },
        {
            "policy": "refuse",
            "status": "clean",
            "violationCount": "0",
            "violations": [],
        },
        {
            "policy": "refuse",
            "status": "clean",
            "violationCount": -1,
            "violations": [],
        },
        {
            "policy": "report",
            "status": "clean",
            "violationCount": 0,
            "violations": [],
        },
        {
            "policy": "refuse",
            "status": "clean",
            "violationCount": 0,
        },
    ):
        forged_surf = make_surf(
            svi_refuse_id,
            "on_svi_refuse",
            "ON SVI Refuse",
            svi_refuse_shock,
            forged_arb,
        )
        qstr(
            f"SET SESSION AUTHORIZATION {worker_login};BEGIN;"
            + rejection(
                f"PERFORM risk.finish_vol_surface_fit('{job_refuse}','{lease_refuse}',{pins_arr},{jlit(forged_surf)},{literal(digest(forged_surf))},{jlit(measures)})",
                "vol_surface_arbitrage_refused",
            )
            + "ROLLBACK;"
        )
    check(
        "finish_vol_surface_fit refuses violated, missing, and forged arbitrage receipts under refuse policy",
        True,
    )

    clean_arb_surf = make_surf(
        svi_refuse_id,
        "on_svi_refuse",
        "ON SVI Refuse",
        svi_refuse_shock,
        {
            "policy": "refuse",
            "status": "clean",
            "discreteButterflyChecked": True,
            "continuousButterflyChecked": False,
            "sameUnderlyingCalendarPairsChecked": 0,
            "violationCount": 0,
            "violations": [],
        },
    )
    done_refuse = as_worker(
        f"SELECT risk.finish_vol_surface_fit('{job_refuse}','{lease_refuse}',{pins_arr},{jlit(clean_arb_surf)},{literal(digest(clean_arb_surf))},{jlit(measures)});"
    )
    assert done_refuse == "completed", done_refuse
    surf_refuse_id = qstr(
        f"SELECT id FROM trading.vol_surface_revisions WHERE(catalog_id,surface_definition_id,surface_definition_version)=('{catalog}','{svi_refuse_id}',1) ORDER BY publication_order DESC LIMIT 1;"
    )

    # Report policy accepts violations_reported, refuses missing/inconsistent receipts.
    job_report, lease_report, _ = submit_and_claim_fit(
        product_lo, svi_report_id, svi_report_shock
    )

    # Report policy rejects missing arbitrage receipt, negative/fractional counts, and status/length mismatches!
    for bad_rep_arb in (
        None,
        {
            "policy": "report",
            "status": "violations_reported",
            "violationCount": 1,
            "violations": [],
        },
        {
            "policy": "report",
            "status": "clean",
            "violationCount": 1,
            "violations": [sample_violation],
        },
        {
            "policy": "report",
            "status": "violations_reported",
            "violationCount": -1,
            "violations": [sample_violation],
        },
        {
            "policy": "report",
            "status": "violations_reported",
            "violationCount": 0.5,
            "violations": [sample_violation],
        },
    ):
        bad_rep_surf = make_surf(
            svi_report_id,
            "lo_svi_report",
            "LO SVI Report",
            svi_report_shock,
            bad_rep_arb,
        )
        qstr(
            f"SET SESSION AUTHORIZATION {worker_login};BEGIN;"
            + rejection(
                f"PERFORM risk.finish_vol_surface_fit('{job_report}','{lease_report}',{pins_arr},{jlit(bad_rep_surf)},{literal(digest(bad_rep_surf))},{jlit(measures)})",
                "vol_surface_input",
            )
            + "ROLLBACK;"
        )
    reported_surf = make_surf(
        svi_report_id,
        "lo_svi_report",
        "LO SVI Report",
        svi_report_shock,
        {
            "policy": "report",
            "status": "violations_reported",
            "discreteButterflyChecked": True,
            "continuousButterflyChecked": False,
            "sameUnderlyingCalendarPairsChecked": 0,
            "violationCount": 1,
            "violations": [sample_violation],
        },
    )
    done_report = as_worker(
        f"SELECT risk.finish_vol_surface_fit('{job_report}','{lease_report}',{pins_arr},{jlit(reported_surf)},{literal(digest(reported_surf))},{jlit(measures)});"
    )
    assert done_report == "completed", done_report
    check(
        "finish_vol_surface_fit records clean refuse-policy SVI surface and violations_reported report-policy SVI surface",
        True,
    )

    # 6. Verify read_vol_surface, vol_surface_library, record_vol_surface_binding, read_vol_surface_bindings, read_bound_vol_surface.
    ctx_read = capture("trader")
    all_pins_arr = "ARRAY[" + ",".join(literal(p) for p in all_pins) + "]::uuid[]"
    read_s = json.loads(
        as_user(
            "trader",
            bound(ctx_read)
            + f"SELECT security.read_vol_surface('{catalog}','{rev_id}',{jlit(product_on)},'{day}','{SVI}',NULL::uuid,'{frame_at}'::timestamptz,{all_pins_arr},'{svi_refuse_id}',1)::text;",
        )
    )
    lib_s = json.loads(
        as_user(
            "trader",
            bound(ctx_read)
            + f"SELECT security.vol_surface_library('{catalog}','{rev_id}','{ref_catalog}','{ref_revision}','nymex_on','{SVI}',NULL::uuid,'{frame_at}'::timestamptz,{all_pins_arr},0,10,'{svi_refuse_id}',1)::text;",
        )
    )
    check(
        "read_vol_surface and vol_surface_library support smile_svi_raw_v1 and echo arbitragePolicy",
        read_s["model"] == SVI
        and read_s["surfaceDefinition"]["arbitragePolicy"] == "refuse"
        and len(lib_s["surfaces"]) == 1
        and lib_s["surfaces"][0]["surfaceDefinition"]["arbitragePolicy"] == "refuse",
        (read_s["surfaceDefinition"], lib_s),
    )

    ctx_bind = capture("approver")
    bind_on = json.loads(
        as_user(
            "approver",
            f"SELECT security.record_vol_surface_binding('{catalog}','{ctx_bind}','{frame_at}'::timestamptz,"
            f"{jlit({'requestId': str(uuid4()), 'product': product_on, 'expectedRevision': 0, 'definition': {'id': svi_refuse_id, 'version': 1}, 'effectiveAt': None, 'reason': 'Bind SVI refuse'})})::text;",
        )
    )
    bind_lo = json.loads(
        as_user(
            "approver",
            f"SELECT security.record_vol_surface_binding('{catalog}','{ctx_bind}','{frame_at}'::timestamptz,"
            f"{jlit({'requestId': str(uuid4()), 'product': product_lo, 'expectedRevision': 0, 'definition': {'id': svi_report_id, 'version': 1}, 'effectiveAt': None, 'reason': 'Bind SVI report'})})::text;",
        )
    )
    ctx_after_bind = capture("trader")
    bindings_read = json.loads(
        as_user(
            "trader",
            f"SELECT security.read_vol_surface_bindings('{catalog}','{ctx_after_bind}','{frame_at}'::timestamptz,{jlit([product_on, product_lo])})::text;",
        )
    )
    bound_on = json.loads(
        as_user(
            "trader",
            bound(ctx_after_bind)
            + f"SELECT security.read_bound_vol_surface('{catalog}','{rev_id}',{jlit(product_on)},'{day}',NULL::uuid,'{frame_at}'::timestamptz,{all_pins_arr},'{svi_refuse_id}',1)::text;",
        )
    )
    bound_lo = json.loads(
        as_user(
            "trader",
            bound(ctx_after_bind)
            + f"SELECT security.read_bound_vol_surface('{catalog}','{rev_id}',{jlit(product_lo)},'{day}',NULL::uuid,'{frame_at}'::timestamptz,{all_pins_arr},'{svi_report_id}',1)::text;",
        )
    )
    check(
        "binding readers and read_bound_vol_surface echo arbitragePolicy and admit clean refuse + reported report surfaces",
        bind_on["definition"]["arbitragePolicy"] == "refuse"
        and bind_lo["definition"]["arbitragePolicy"] == "report"
        and bindings_read[0]["selected"]["definition"]["arbitragePolicy"] == "refuse"
        and bound_on["arbitragePolicy"] == "refuse"
        and bound_lo["arbitragePolicy"] == "report",
        (
            bind_on["definition"],
            bound_on["arbitragePolicy"],
            bound_lo["arbitragePolicy"],
        ),
    )

    # 7. Risk job admission & worker replay for SVI: 5 params (a,b,rho,m,sigma), bounds, no false collinearity on 'a', reject 'c'.
    ctx_risk = capture("risk")
    connected_market = [
        {
            "revisionId": rev_id,
            "manifestId": "c" * 64,
            "sourceExecutionConvention": "contract_lot_execution_pnl_v2",
            "recipes": [],
            "samples": [],
        }
    ]
    target_on = {"definitionRevisionId": rev_id, "product": product_on}

    def build_risk_job(
        bumps: Sequence[Mapping[str, object]],
    ) -> tuple[dict[str, object], dict[str, object]]:
        """Build a synthetic surface-bound risk job request and frame payload."""
        frame_id = str(uuid4())
        req = {
            "context": {
                "knowledgeMode": "retained",
                "contextId": ctx_risk,
                "snapshotId": frame_id,
                "convention": "trading_workspace_v1",
            },
            "bookIds": [book_id],
            "portfolioIds": [],
            "bumps": [],
            "stress": [],
            "volatilityBumps": bumps,
            "convention": "portfolio_instrument_repricing_v1",
            "numericalPolicy": "exact_rational_portfolio_repricing_v1",
            "pricingPolicy": {
                "curveNumericalPolicy": "exact_18_fractional_abs_lt_1e24_v1",
                "riskNumericalPolicy": "exact_rational_portfolio_repricing_v1",
                "futuresConvention": "contract_lot_execution_pnl_v2",
                "swapConvention": "independent_side_financial_swap_v2",
                "rateNumericalPolicy": "rate_curve_lattice30_to_even_18_v1",
                "discountInterpolationPolicy": "log_discount_geometric_root_to_even_18_v1",
                "bumpConvention": "absolute_quote_v1",
                "bumpBasis": "trading_tick",
                "bumpTicks": 1,
                "futuresOptions": {
                    "numericalPolicy": CRR,
                    "scenarioPolicy": "vol_surface_bound_v1",
                    "observationRole": "daily_settlement",
                    "calibrationFallback": "option_settlement_at_intrinsic_v1",
                },
            },
            "detail": "holdings",
            "engineVersion": "engine_v1",
        }
        frame = {
            "id": frame_id,
            "name": "Synthetic SVI risk frame",
            "contextId": ctx_risk,
            "at": frame_at,
            "businessDate": day,
            "sourceInputs": None,
            "resolvesLatestCorrection": False,
            "source": {
                "definitionRevisionId": rev_id,
                "referenceCatalogId": ref_catalog,
                "referenceRevisionId": ref_revision,
            },
            "observationIds": all_pins,
            "curveContracts": frame_spec["curveContracts"],
            "frozenObservationIds": [],
            "supplementalMarkets": {},
            "swapMarketSelections": {},
            "connectedMarkets": connected_market,
            "scenarioAxes": [],
            "excludedPositions": [],
            "optionCalibrations": [],
            "ppaReadContexts": [],
            "scope": {"bookIds": [book_id], "portfolioIds": []},
            "volSurfaceBindings": [
                {
                    "definitionRevisionId": rev_id,
                    "product": product_on,
                    "bindingId": bind_on["id"],
                    "bindingRevision": 1,
                    "definitionId": svi_refuse_id,
                    "definitionVersion": 1,
                    "surfaceRevisionId": surf_refuse_id,
                    "model": SVI,
                    "solverPolicy": CRR,
                }
            ],
        }
        return req, frame

    # Unknown parameter 'c' on SVI -> vol_model_param!
    req_bad_param, frm_bad_param = build_risk_job(
        [
            {
                "target": target_on,
                "basis": "model_parameter",
                "parameter": "c",
                "size": "0.01",
                "convention": "model_parameter_volatility_symmetric_v1",
            }
        ]
    )
    as_user(
        "risk",
        bound(ctx_risk)
        + rejection(
            f"PERFORM risk.submit('{catalog}','{uuid4()}','{ctx_risk}','{rev_id}','{frame_at}'::timestamptz,{jlit(req_bad_param)},{jlit(frm_bad_param)})",
            "vol_model_param",
        ),
        end="ROLLBACK",
    )

    # SVI parameter bounds: rho >= 1, b >= 2, m >= 5 -> risk_axis_input!
    for p_name, bad_sz in [
        ("a", "1"),
        ("rho", "1"),
        ("b", "2"),
        ("m", "5"),
        ("sigma", "5"),
    ]:
        req_b, frm_b = build_risk_job(
            [
                {
                    "target": target_on,
                    "basis": "model_parameter",
                    "parameter": p_name,
                    "size": bad_sz,
                    "convention": "model_parameter_volatility_symmetric_v1",
                }
            ]
        )
        as_user(
            "risk",
            bound(ctx_risk)
            + rejection(
                f"PERFORM risk.submit('{catalog}','{uuid4()}','{ctx_risk}','{rev_id}','{frame_at}'::timestamptz,{jlit(req_b)},{jlit(frm_b)})",
                "risk_axis_input",
            ),
            end="ROLLBACK",
        )
    check(
        "retain_vol_surfaces refuses unknown SVI parameter c and enforces exact SVI bump bounds",
        True,
    )

    # Joint derivatives enforce half-nominal-double SVI bounds (vamount * 2 >= max -> risk_joint_input)!
    for p_name, bad_joint_sz in (
        ("a", "0.5"),
        ("rho", "0.5"),
        ("b", "1"),
        ("m", "2.5"),
        ("sigma", "2.5"),
    ):
        req_j, frm_j = build_risk_job([])
        req_j["joint"] = {
            "convention": "portfolio_joint_risk_v1",
            "derivatives": {
                "convention": "finite_difference_joint_derivatives_v1",
                "axes": [
                    {
                        "id": f"svi_{p_name}",
                        "volatilityBump": {
                            "target": target_on,
                            "basis": "model_parameter",
                            "parameter": p_name,
                            "size": bad_joint_sz,
                            "convention": "model_parameter_volatility_symmetric_v1",
                        },
                    }
                ],
                "pairs": [],
            },
        }
        as_user(
            "risk",
            bound(ctx_risk)
            + rejection(
                f"PERFORM risk.submit('{catalog}','{uuid4()}','{ctx_risk}','{rev_id}','{frame_at}'::timestamptz,{jlit(req_j)},{jlit(frm_j)})",
                "risk_joint_input",
            ),
            end="ROLLBACK",
        )
    check(
        "retain_vol_surfaces enforces exact half-nominal-double SVI bounds on joint derivative axes",
        True,
    )

    # All 5 SVI parameters + parallel absolute combined (NO false collinearity for SVI 'a'!) -> admitted & worker-replayed cleanly!
    valid_bumps = [
        {
            "target": target_on,
            "basis": "absolute",
            "size": "0.01",
            "convention": "absolute_annualized_volatility_symmetric_v1",
        },
        *[
            {
                "target": target_on,
                "basis": "model_parameter",
                "parameter": p_name,
                "size": "0.01",
                "convention": "model_parameter_volatility_symmetric_v1",
            }
            for p_name in ("a", "b", "rho", "m", "sigma")
        ],
    ]
    req_ok, frm_ok = build_risk_job(valid_bumps)
    admitted = json.loads(
        as_user(
            "risk",
            bound(ctx_risk)
            + f"SELECT risk.submit('{catalog}','{uuid4()}','{ctx_risk}','{rev_id}','{frame_at}'::timestamptz,{jlit(req_ok)},{jlit(frm_ok)})::text;",
        )
    )
    claimed_risk = json.loads(as_worker("SELECT risk.claim(60,'engine_v1')::text;"))
    assert claimed_risk["jobId"] == admitted["jobId"], claimed_risk
    worker_surfs = json.loads(
        as_worker(
            f"SELECT risk.read_job_vol_surfaces('{claimed_risk['jobId']}','{claimed_risk['leaseToken']}')::text;"
        )
    )
    check(
        "SVI 5-parameter + parallel-absolute job admits without false collinearity and read_job_vol_surfaces echoes arbitragePolicy",
        len(worker_surfs) == 1
        and worker_surfs[0]["model"] == SVI
        and worker_surfs[0]["arbitragePolicy"] == "refuse",
        worker_surfs,
    )

    # 8. Simulate tampered stored surfaces (violated status, missing arbitrage object, and forged clean-with-violations) under refuse policy:
    # read_bound_vol_surface, retain_vol_surfaces, and read_job_vol_surfaces must ALL refuse!
    for tamper_label, tampered_payload in (
        ("violated arbitrage receipt", bad_arb_surf),
        ("missing arbitrage receipt", missing_arb_surf),
        ("forged clean receipt with non-empty violations", forged_clean_surf),
    ):
        tampered_content = json.dumps(tampered_payload)
        qstr(
            "SET SESSION AUTHORIZATION preview_owner;"
            "ALTER TABLE trading.vol_surface_revisions DISABLE TRIGGER USER;"
            f"UPDATE trading.vol_surface_revisions SET content={literal(tampered_content)}::jsonb WHERE id='{surf_refuse_id}';"
            "ALTER TABLE trading.vol_surface_revisions ENABLE TRIGGER USER;"
        )
        as_user(
            "trader",
            bound(ctx_after_bind)
            + rejection(
                f"PERFORM security.read_bound_vol_surface('{catalog}','{rev_id}',{jlit(product_on)},'{day}',NULL::uuid,'{frame_at}'::timestamptz,{all_pins_arr},'{svi_refuse_id}',1)",
                "vol_surface_arbitrage_refused",
            ),
            end="ROLLBACK",
        )
        as_user(
            "risk",
            bound(ctx_risk)
            + rejection(
                f"PERFORM risk.submit('{catalog}','{uuid4()}','{ctx_risk}','{rev_id}','{frame_at}'::timestamptz,{jlit(req_ok)},{jlit(frm_ok)})",
                "vol_surface_arbitrage_refused",
            ),
            end="ROLLBACK",
        )
        qstr(
            f"SET SESSION AUTHORIZATION {worker_login};BEGIN;"
            + rejection(
                f"PERFORM risk.read_job_vol_surfaces('{claimed_risk['jobId']}','{claimed_risk['leaseToken']}')",
                "vol_surface_arbitrage_refused",
            )
            + "ROLLBACK;"
        )
        check(
            f"read_bound_vol_surface, retain_vol_surfaces, and read_job_vol_surfaces refuse {tamper_label}",
            True,
        )

    print("All 0525 Raw SVI and arbitrage policy PostgreSQL checks passed.")
finally:
    if startup_attempted:
        subprocess.run(
            [str(PG / "pg_ctl"), "-D", str(data), "-m", "immediate", "stop"],
            check=False,
            capture_output=True,
            env=env,
            cwd=SOURCE,
        )
    shutil.rmtree(owned, ignore_errors=True)
