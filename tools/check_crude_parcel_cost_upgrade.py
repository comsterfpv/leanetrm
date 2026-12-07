"""Upgrade populated D533 parcel/measurement history without automatic cost enrollment."""

from __future__ import annotations

import json
from collections.abc import Callable
from pathlib import Path
from uuid import uuid4

from check_crude_parcels import fixture
from check_reference_editing import main
from crude_fixture import REVISION
from preview_fixture import catalogue_fixture, trade_booking, trading_fixture

Query = Callable[[str], str]


def run_checks(query: Query, manifest: dict[str, object]) -> None:
    """Write genuine predecessor commands and compare every retained row after upgrade."""
    catalog, tenant, workspace = (
        str(manifest[key]) for key in ("catalogId", "tenantId", "workspaceId")
    )
    previous = query(
        f"SELECT id FROM market_data.catalogue_publications WHERE catalog_id='{catalog}' ORDER BY publication_order DESC LIMIT 1;"
    )
    query(
        catalogue_fixture(
            manifest,
            "https://preview.invalid",
            role_revisions={"crude": REVISION},
            expected_head=previous or None,
            request_id=str(uuid4()),
        )
    )
    query(trading_fixture(catalog))
    point = json.loads(
        query(
            "SELECT to_jsonb(p)::text FROM ref_data.crude_delivery_points p "
            f"WHERE catalog_id='{manifest['referenceCatalogId']}' AND revision_id='{manifest['referenceRevisionId']}' "
            "ORDER BY commodity_code,grade_code,facility_code,custody_point_code LIMIT 1;"
        )
    )
    parties = trade_booking()

    def record(
        command: dict[str, object], computed: dict[str, object] | None = None
    ) -> dict:
        token = query(
            "SET SESSION AUTHORIZATION preview_authenticator;"
            "SELECT security.issue_context('https://preview.invalid','trader','human_interactive',"
            f"'{tenant}','{workspace}',NULL,'preview_runtime',60);"
        )
        body = json.dumps(command).replace("'", "''")
        result = "NULL" if computed is None else "'" + json.dumps(computed) + "'::jsonb"
        return json.loads(
            query(
                "SET SESSION AUTHORIZATION preview_runtime;BEGIN;"
                f"SELECT security.use_context('{token}');"
                f"SELECT security.record_crude_parcel_command('{catalog}','{uuid4()}','{command['kind']}',"
                f"'{body}'::jsonb,{result},'2021-01-15T07:00:00Z',"
                f"security.resolve_operation_context('{catalog}','2021-01-15',NULL))::text;COMMIT;"
            )
        )

    created = record(
        {
            "kind": "create",
            "parcelKey": "SYNTHETIC-COST-UPGRADE",
            "transportMode": "pipeline",
            "legalEntityId": parties["legalEntityId"],
            "legalEntityRevision": parties["legalEntityRevision"],
            "deliveryReferenceCatalogId": point["catalog_id"],
            "deliveryReferenceRevisionId": point["revision_id"],
            "commodityCode": point["commodity_code"],
            "gradeCode": point["grade_code"],
            "originFacilityCode": point["facility_code"],
            "originCustodyPointCode": point["custody_point_code"],
            "destinationFacilityCode": point["facility_code"],
            "destinationCustodyPointCode": point["custody_point_code"],
            "stage": "planned",
            "liftingFrom": "2021-01-15T00:00:00Z",
            "liftingTo": "2021-01-15T23:00:00Z",
            "quantity": "100",
            "carrierReference": "SYNTHETIC-BATCH",
            "discrepancyTolerancePercent": None,
            "evidence": "Synthetic populated predecessor",
        }
    )
    parcel = created["outcome"]["parcelId"]
    record(
        {
            "kind": "measure",
            "parcelId": parcel,
            "expectedStateVersion": created["outcome"]["stateVersion"],
            "role": "load_shore",
            "ticketKey": "SYNTHETIC-TICKET",
            "expectedPreviousMeasurementId": None,
            "observedAt": "2021-01-15T06:00:00Z",
            "method": "direct_certified_nsv_v1",
            "netStandardVolume": "99",
            "grossStandardVolume": "100",
            "bswPercent": "1",
            "obqRobVolume": None,
            "evidence": "Synthetic certified standard volume",
        },
        {
            "density60": None,
            "api60": None,
            "ctl": None,
            "cpl": None,
            "vcf": None,
            "grossStandardVolume": "100",
            "netStandardVolume": "99",
        },
    )
    tables = (
        "crude_parcels",
        "crude_parcel_stages",
        "crude_parcel_governing_selections",
        "crude_parcel_measurements",
        "crude_parcel_commands",
        "knowledge_receipts",
    )
    snapshots = {
        table: query(
            f"SELECT jsonb_agg(to_jsonb(t) ORDER BY to_jsonb(t)::text)::text FROM trading.{table} t;"
        )
        for table in tables
    }
    migration = (
        Path(__file__).resolve().parents[1]
        / "db/migrations/0492_crude_parcel_cost_scopes.sql"
    )
    query(migration.read_text())
    for table, retained in snapshots.items():
        assert (
            query(
                f"SELECT jsonb_agg(to_jsonb(t) ORDER BY to_jsonb(t)::text)::text FROM trading.{table} t;"
            )
            == retained
        )
    assert query("SELECT count(*) FROM trading.crude_parcel_cost_enrollments;") == "0"
    assert query("SELECT count(*) FROM accounting.books;") == "0"
    print(
        "PASS populated D533 cost-scope upgrade: exact parcel, measurement, outcomes and knowledge receipts; no automatic enrollment",
        flush=True,
    )


if __name__ == "__main__":
    main(checks=run_checks, fixture_factory=fixture, through_migration="0491")
