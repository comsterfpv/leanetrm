"""Qualify populated F3-to-F4 upgrade preservation, helper identity and post-upgrade revision."""

from __future__ import annotations

import json
from collections.abc import Callable
from pathlib import Path
from typing import Any
from uuid import uuid4

from check_fact_anchor_upgrade import run_checks as guard_checks

Query = Callable[[str], str]


def _json(value: object) -> str:
    """Quote synthetic JSON for SQL without shell interpolation."""
    return (
        "'" + json.dumps(value, separators=(",", ":")).replace("'", "''") + "'::jsonb"
    )


def _refused(work: Callable[[], str], code: str) -> None:
    """Require the specific native refusal and fail if admission succeeds."""
    try:
        work()
    except RuntimeError as error:
        assert code in str(error), str(error)
    else:
        raise AssertionError("Expected " + code)


def run_checks(
    query: Query, manifest: dict[str, object], report: dict[str, object]
) -> None:
    """Populate real F3 history at 0522, verify 0524 guards/preservation, then run F4."""
    migration = (
        Path(__file__).resolve().parents[1]
        / "db/migrations/0524_crude_parcel_freight_corrections.sql"
    )
    catalog, tenant, workspace = (
        str(manifest[key]) for key in ("catalogId", "tenantId", "workspaceId")
    )
    parcel = str(report["parcel"])
    plan_id = str(report["planId"])

    def call(sql: str, *, rollback: bool = False) -> str:
        token = query(
            "SET SESSION AUTHORIZATION preview_authenticator;"
            f"SELECT security.issue_context('https://preview.invalid','trader','human_interactive',"
            f"'{tenant}','{workspace}',NULL,'preview_runtime',60);"
        )
        return query(
            "SET SESSION AUTHORIZATION preview_runtime;BEGIN;"
            f"SELECT security.use_context('{token}');{sql};"
            + ("ROLLBACK;" if rollback else "COMMIT;")
        )

    def resolve_ctx(day: str = "2021-01-15") -> str:
        return call(
            f"SELECT security.resolve_operation_context('{catalog}','{day}',NULL)"
        )

    def read_assessment(at: str) -> dict[str, Any]:
        ctx = resolve_ctx(at[:10])
        return json.loads(
            call(
                f"SELECT security.use_market_context('{catalog}','{ctx}');"
                f"SELECT security.use_trading_context('{catalog}','{at}');"
                f"SELECT security.read_crude_cost_assessment('{catalog}','{parcel}')::text"
            )
        )

    def commit_cost(command: dict[str, Any], at: str) -> dict[str, Any]:
        op = str(uuid4())
        ctx = resolve_ctx(at[:10])
        prepared = json.loads(
            call(
                f"SELECT security.preview_crude_cost('{catalog}','{op}',{_json(command)},'{at}','{ctx}')::text",
                rollback=True,
            )
        )
        expected = json.loads(
            query(
                f"SELECT accounting.crude_cost_result({_json(prepared)}-'freightCorrection')::text;"
            )
        )
        if command["kind"] == "revise_freight":
            adj = json.loads(
                query(
                    f"SELECT accounting.crude_freight_adjustment_result({_json(prepared)})::text;"
                )
            )
            computed: object = {"assessment": expected, "freightAdjustment": adj}
        else:
            computed = expected
        return json.loads(
            call(
                f"SELECT security.record_crude_cost('{catalog}','{op}',{_json(command)},"
                f"{_json(computed)},'{at}','{ctx}')::text"
            )
        )

    # First check all 10 helper guards and OID/owner/ACL identity preservation before mutating data.
    guard_checks(
        query,
        migration,
        number="0524",
        guard="crude_cost_freight_upgrade",
        signatures=(
            "accounting.crude_cost_command(jsonb)",
            "accounting.crude_cost_manifest(uuid,uuid,boolean)",
            "accounting.prepare_crude_cost(uuid,uuid,jsonb,timestamp with time zone)",
            "accounting.prepare_crude_cost_statement(uuid,uuid,uuid)",
            "accounting.crude_cost_fact(jsonb,timestamp with time zone)",
            "security.recover_crude_cost(uuid,uuid,jsonb,timestamp with time zone,uuid)",
            "security.preview_crude_cost(uuid,uuid,jsonb,timestamp with time zone,uuid)",
            "security.record_crude_cost(uuid,uuid,jsonb,jsonb,timestamp with time zone,uuid)",
            "security.read_crude_cost_assessment(uuid,uuid)",
            "security.read_crude_cost_statement(uuid,uuid,uuid)",
        ),
        preserve_identity=True,
    )

    # Populate genuine F3 acquisition, both estimate and actual rev-1 freight claims, and S1 at 0522.
    query(
        "INSERT INTO security.role_permissions SELECT id,'RecordParcelCosts' FROM security.roles WHERE code='trader';"
    )
    supplier = json.loads(
        query(
            f"SELECT jsonb_build_object('id',id,'revision',revision)::text FROM trading.counterparties WHERE catalog_id='{catalog}' ORDER BY id LIMIT 1;"
        )
    )
    cur = read_assessment("2021-01-15T07:11:00Z")
    active_invoice = cur["input"]["activeInvoiceIds"][0]
    currency = cur["input"]["currency"]
    commit_cost(
        {
            "kind": "adopt_acquisition",
            "parcelId": parcel,
            "planId": plan_id,
            "expectedHeadId": cur["headId"],
            "sourceVersion": cur["sourceVersion"],
            "previousEvidenceId": None,
            "sourceKind": "invoice",
            "invoiceId": active_invoice,
            "goodsCoverage": "goods_only_v1",
            "evidence": "Synthetic F3 acquisition before F4 upgrade",
        },
        "2021-01-15T07:11:00Z",
    )
    cur = read_assessment("2021-01-15T07:12:00Z")
    est_claim_id = str(uuid4())
    act_claim_id = str(uuid4())
    adopted = commit_cost(
        {
            "kind": "adopt_freight",
            "parcelId": parcel,
            "planId": plan_id,
            "expectedHeadId": cur["headId"],
            "sourceVersion": cur["sourceVersion"],
            "evidence": "Synthetic F3 freight rev 1 (estimate + actual) before F4 upgrade",
            "coverage": "selected_claims",
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "claims": [
                {
                    "claimId": est_claim_id,
                    "claimKey": "SYNTHETIC-UPGRADE-EST-CLAIM",
                    "supplierId": supplier["id"],
                    "supplierRevision": supplier["revision"],
                    "supplierRole": "service_vendor",
                    "serviceKey": "SYNTHETIC-UPGRADE-LEG-1",
                    "serviceFrom": "2021-01-14T00:00:00Z",
                    "serviceTo": "2021-01-15T06:00:00Z",
                    "scope": "incurred_inbound_owner_v1",
                    "state": "estimate",
                    "amount": "90000",
                    "documentKey": "SYNTHETIC-UPGRADE-EST",
                    "documentRevision": "1",
                    "lineKey": "1",
                    "liabilityEvidence": "Owner separately bears inbound freight leg 1",
                    "evidence": "Synthetic F3 incurred freight estimate",
                },
                {
                    "claimId": act_claim_id,
                    "claimKey": "SYNTHETIC-UPGRADE-ACT-CLAIM",
                    "supplierId": supplier["id"],
                    "supplierRevision": supplier["revision"],
                    "supplierRole": "service_vendor",
                    "serviceKey": "SYNTHETIC-UPGRADE-LEG-2",
                    "serviceFrom": "2021-01-14T00:00:00Z",
                    "serviceTo": "2021-01-15T06:00:00Z",
                    "scope": "incurred_inbound_owner_v1",
                    "state": "actual",
                    "amount": "10000",
                    "documentKey": "SYNTHETIC-UPGRADE-ACT-REV1",
                    "documentRevision": "1",
                    "lineKey": "1",
                    "liabilityEvidence": "Owner separately bears inbound freight leg 2",
                    "evidence": "Synthetic F3 incurred freight actual rev 1",
                },
            ],
        },
        "2021-01-15T07:12:00Z",
    )
    assert adopted["assessment"]["total"] == "7100000"
    s1_rec = commit_cost(
        {
            "kind": "retain_statement",
            "parcelId": parcel,
            "determinationId": adopted["determinationId"],
            "evidence": "Synthetic F3 S1 before F4 upgrade",
        },
        "2021-01-15T07:13:00Z",
    )
    s1_id = str(s1_rec["statementId"])
    s1_ctx = resolve_ctx("2021-01-15")
    s1_before = json.loads(
        call(
            f"SELECT security.use_market_context('{catalog}','{s1_ctx}');"
            f"SELECT security.use_trading_context('{catalog}','2021-01-15T07:13:00Z');"
            f"SELECT security.read_crude_cost_statement('{catalog}','{parcel}','{s1_id}')::text"
        )
    )
    assert s1_before["assessment"]["total"] == "7100000"
    assert [d["cost"] for d in s1_before["assessment"]["dispatches"]] == [
        "2840000",
        "2485000",
    ]
    assert s1_before["assessment"]["remainingCost"] == "1775000"

    # Snapshot every predecessor table before applying 0524.
    tables = json.loads(
        query("""
        SELECT jsonb_agg(quote_ident(schemaname)||'.'||quote_ident(tablename))::text
        FROM pg_tables WHERE (schemaname='trading' AND
          (tablename LIKE 'crude_%' OR tablename IN('publications','knowledge_receipts')))
          OR (schemaname='accounting' AND tablename<>'crude_freight_revisions')
          OR (schemaname='security' AND tablename IN('role_grants','role_permissions','agent_delegations'));
        """)
    )

    def snapshot(table: str) -> str:
        return query(
            f"SELECT coalesce(jsonb_agg(to_jsonb(t) ORDER BY to_jsonb(t)::text),'[]')::text FROM {table} t;"
        )

    original = {table: snapshot(table) for table in tables}
    freight_rev_before = snapshot("accounting.crude_freight_revisions")

    # Apply 0524!
    query(migration.read_text())

    for table, expected in original.items():
        assert snapshot(table) == expected, f"0524 altered predecessor rows in {table}"
    assert (
        query("""
        SELECT jsonb_agg(to_jsonb(t)-'cause'-'reason'-'document_date'
          ORDER BY (to_jsonb(t)-'cause'-'reason'-'document_date')::text)::text
        FROM accounting.crude_freight_revisions t;
        """)
        == freight_rev_before
    ), "0524 altered existing revision-1 freight rows"
    assert (
        query("""
        SELECT count(*) FROM accounting.crude_freight_revisions
        WHERE cause IS NOT NULL OR reason IS NOT NULL OR document_date IS NOT NULL;
        """)
        == "0"
    ), "0524 invented cause/reason/document_date on existing estimate/actual rev-1 rows"
    assert query("SELECT count(*) FROM accounting.crude_freight_adjustments;") == "0"
    assert (
        query("SELECT count(*) FROM accounting.crude_freight_adjustment_allocations;")
        == "0"
    )

    # Verify S1 reads identically after 0524 with empty adjustment bridge/history.
    s1_after = json.loads(
        call(
            f"SELECT security.use_market_context('{catalog}','{s1_ctx}');"
            f"SELECT security.use_trading_context('{catalog}','2021-01-15T07:13:00Z');"
            f"SELECT security.read_crude_cost_statement('{catalog}','{parcel}','{s1_id}')::text"
        )
    )
    for key in (
        "statementId",
        "determinationId",
        "input",
        "assessment",
        "effectiveAt",
        "sourceKnownAt",
        "acceptedKnownAt",
        "statementKnownAt",
    ):
        assert s1_after[key] == s1_before[key], f"S1 {key} changed across 0524"
    assert s1_after["freightAdjustment"] is None
    assert s1_after["freightAdjustments"] == []

    # 1. Actualize upgraded estimate rev-1 claim (+20,000 => +8,000/+7,000/+5,000)
    cur = read_assessment("2021-01-15T07:14:00Z")
    assert cur["current"] is True
    assert len(cur["freightClaims"]) == 2
    rev2 = commit_cost(
        {
            "kind": "revise_freight",
            "parcelId": parcel,
            "planId": plan_id,
            "expectedHeadId": cur["headId"],
            "sourceVersion": cur["sourceVersion"],
            "evidence": "Synthetic post-upgrade F4 freight actualization",
            "claimId": est_claim_id,
            "previousRevisionId": est_claim_id,
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "state": "actual",
            "amount": "110000",
            "cause": "actualization",
            "reason": "Final freight invoice applied on upgraded F3 estimate claim",
            "documentKey": "SYNTHETIC-UPGRADE-INV-110K",
            "documentRevision": "1",
            "lineKey": "1",
            "documentDate": "2021-01-14",
        },
        "2021-01-15T07:14:00Z",
    )
    assert rev2["assessment"]["total"] == "7120000"
    assert [d["cost"] for d in rev2["assessment"]["dispatches"]] == [
        "2848000",
        "2492000",
    ]
    assert rev2["assessment"]["remainingCost"] == "1780000"
    assert rev2["freightAdjustment"]["total"] == "20000"
    assert [d["delta"] for d in rev2["freightAdjustment"]["dispatches"]] == [
        "8000",
        "7000",
    ]
    assert rev2["freightAdjustment"]["remainingCostDelta"] == "5000"

    # 2. Verify upgraded initially-actual rev-1 claim refuses actualization/downgrade and accepts actual_correction
    cur = read_assessment("2021-01-15T07:14:30Z")
    act_ctx = resolve_ctx("2021-01-15")
    for bad_cause, bad_state, bad_date in (
        ("actualization", "actual", "2021-01-15"),
        ("estimate_revision", "estimate", None),
    ):
        bad_cmd = {
            "kind": "revise_freight",
            "parcelId": parcel,
            "planId": plan_id,
            "expectedHeadId": cur["headId"],
            "sourceVersion": cur["sourceVersion"],
            "evidence": "Invalid transition on rev-1 actual claim",
            "claimId": act_claim_id,
            "previousRevisionId": act_claim_id,
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "state": bad_state,
            "amount": "8000",
            "cause": bad_cause,
            "reason": "Should refuse",
            "documentKey": "SYNTHETIC-UPGRADE-BAD",
            "documentRevision": "1",
            "lineKey": "1",
            "documentDate": bad_date,
        }
        _refused(
            lambda bc=bad_cmd: call(
                f"SELECT security.preview_crude_cost('{catalog}','{uuid4()}',{_json(bc)},'2021-01-15T07:14:30Z','{act_ctx}')",
                rollback=True,
            ),
            "crude_cost_predecessor",
        )
    rev3 = commit_cost(
        {
            "kind": "revise_freight",
            "parcelId": parcel,
            "planId": plan_id,
            "expectedHeadId": cur["headId"],
            "sourceVersion": cur["sourceVersion"],
            "evidence": "Correct initially-actual rev-1 freight claim after upgrade",
            "claimId": act_claim_id,
            "previousRevisionId": act_claim_id,
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "state": "actual",
            "amount": "0",
            "cause": "actual_correction",
            "reason": "Replacement zero bill for upgraded rev-1 actual claim",
            "documentKey": "SYNTHETIC-UPGRADE-ACT-CORR",
            "documentRevision": "1",
            "lineKey": "1",
            "documentDate": "2021-01-15",
        },
        "2021-01-15T07:14:30Z",
    )
    assert rev3["assessment"]["total"] == "7110000"
    assert rev3["freightAdjustment"]["total"] == "-10000"

    s2_rec = commit_cost(
        {
            "kind": "retain_statement",
            "parcelId": parcel,
            "determinationId": rev2["determinationId"],
            "evidence": "Synthetic post-upgrade S2",
        },
        "2021-01-15T07:15:00Z",
    )
    s2_ctx = resolve_ctx("2021-01-15")
    s2 = json.loads(
        call(
            f"SELECT security.use_market_context('{catalog}','{s2_ctx}');"
            f"SELECT security.use_trading_context('{catalog}','2021-01-15T07:15:00Z');"
            f"SELECT security.read_crude_cost_statement('{catalog}','{parcel}','{s2_rec['statementId']}')::text"
        )
    )
    s1_final = json.loads(
        call(
            f"SELECT security.use_market_context('{catalog}','{s2_ctx}');"
            f"SELECT security.use_trading_context('{catalog}','2021-01-15T07:15:00Z');"
            f"SELECT security.read_crude_cost_statement('{catalog}','{parcel}','{s1_id}')::text"
        )
    )
    assert s1_final == s1_after, "S1 changed after post-upgrade F4 revision"
    assert s2["assessment"]["total"] == "7120000"
    assert s2["freightAdjustment"]["total"] == "20000"
    assert [d["delta"] for d in s2["freightAdjustment"]["dispatches"]] == [
        "8000",
        "7000",
    ]
    assert s2["freightAdjustment"]["remainingCostDelta"] == "5000"
    assert s2["freightAdjustment"]["documentDate"] == "2021-01-14"
    assert len(s2["freightAdjustments"]) == 1
    print(
        "PASS populated F3-to-F4 upgrade: all 10 helper identities preserved, zero invented estimate/actual rev-1 data, S1 exact and post-upgrade F4 bridges verified",
        flush=True,
    )
