"""Qualify F4 late freight revisions and concurrent races over the live preview API."""

from __future__ import annotations

import argparse
import json
from concurrent.futures import ThreadPoolExecutor
from datetime import UTC, datetime, timedelta
from pathlib import Path
from threading import Barrier
from typing import Any
from uuid import uuid4

from preview_client import PreviewClient, example_frame


def run_checks(url: str, report: dict[str, Any]) -> dict[str, Any]:
    """Run live HTTP F4 revision flows, refusals and concurrent races on fresh parcels."""
    day = "2021-01-15"
    business: dict[str, Any] = {
        "effectiveOn": day,
        "knowledgeMode": "current",
        "retained": None,
        "convention": "facility_business_date_end_utc_v1",
    }
    clients = [PreviewClient(url), PreviewClient(url), PreviewClient(url)]
    native_contexts: list[dict[str, Any]] = []
    booking_contexts: list[dict[str, Any]] = []
    for client in clients:
        client.bootstrap()
        client.call("profile", {"profile": "trader"})
        workspace = client.call("workspace")
        booking_frame = example_frame(client, "2020-12-18T16:00:00Z", workspace)
        native_frame = example_frame(client, day + "T08:00:00Z", workspace)
        booking_contexts.append(
            {
                "snapshotId": booking_frame["id"],
                "convention": "physical_crude_fixed_volume_v1",
                "knowledgeMode": "current",
            }
        )
        native_contexts.append(
            {
                "snapshotId": native_frame["id"],
                "convention": "physical_crude_fixed_volume_v1",
                "knowledgeMode": "current",
            }
        )
    finance, native, peer = clients
    parties: dict[str, Any] = report["parties"]
    book_id: str = report["bookId"]
    coverage_id: str = report["coverageId"]
    currency: dict[str, Any] = report["currency"]
    physical_cal: dict[str, Any] = report["physicalCalendar"]
    cash_cal: dict[str, Any] = report["cashCalendar"]
    crude_catalog = finance.call("crude/catalog", booking_contexts[0])
    assignment = crude_catalog["assignments"][0]
    profile = crude_catalog["profiles"][0]
    directory = finance.call("crude/parcels/directory", {"context": business})
    point = directory["choices"]["deliveryPoints"][0]
    owner: str = directory["ownerId"]
    peer_owner: str = peer.call("crude/parcels/directory", {"context": business})[
        "ownerId"
    ]

    cursor = datetime(2021, 1, 15, 7, 46, 0, tzinfo=UTC)

    def tick() -> str:
        """Advance monotonically inside the selected synthetic UTC operating day."""
        nonlocal cursor
        cursor += timedelta(seconds=1)
        assert cursor < datetime(2021, 1, 15, 8, 0, 0, tzinfo=UTC)
        return cursor.strftime("%Y-%m-%dT%H:%M:%SZ")

    def book(direction: str, quantity: str, price: str) -> str:
        """Book one synthetic fixed-price crude trade in the admitted book."""
        return str(
            finance.call(
                "crude/book",
                {
                    **booking_contexts[0],
                    **parties,
                    "operationId": str(uuid4()),
                    "bookId": book_id,
                    "definitionRevisionId": assignment["definitionRevisionId"],
                    "assignmentCode": assignment["code"],
                    "profile": profile["code"],
                    "quantityBasis": profile["quantityBasis"],
                    "tolerance": profile["tolerance"],
                    "discounting": profile["discounting"],
                    "direction": direction,
                    "quantity": quantity,
                    "deliveryFrom": "2021-01-01T00:00:00Z",
                    "deliveryTo": "2021-02-01T00:00:00Z",
                    "paymentAt": "2021-02-01T00:00:00Z",
                    "fixedPrice": price,
                    "considerationDirection": "pay"
                    if direction == "receive"
                    else "receive",
                    "handlingFee": None,
                    "handlingFeeDirection": None,
                    "handlingFeePaymentAt": None,
                    "deliveryCalendarPolicy": physical_cal,
                    "considerationCalendarPolicy": cash_cal,
                    "feeCalendarPolicy": None,
                },
            )["tradeId"]
        )

    def parcel_write(command: dict[str, Any], at: str | None = None) -> dict[str, Any]:
        return finance.call(
            "crude/parcels/record",
            {
                "context": business,
                "ownerId": owner,
                "operationId": str(uuid4()),
                "effectiveAt": at or tick(),
                "command": command,
            },
        )

    def native_op(
        client: PreviewClient,
        context: dict[str, Any],
        trade_id: str,
        kind: str,
        fields: dict[str, Any],
        at: str | None = None,
    ) -> dict[str, Any]:
        state = client.call(
            "crude/operations/read", {"context": context, "tradeId": trade_id}
        )
        body = {
            "context": context,
            "tradeId": trade_id,
            "expectedRevision": state["head"]["revision"],
            "expectedVersion": state["version"],
            "operationId": str(uuid4()),
            "businessKey": "SYNTHETIC-F4-" + uuid4().hex,
            "profile": state["profile"],
            "effectiveAt": at or tick(),
            "evidence": "Synthetic F4 physical operation",
            **fields,
        }
        return client.call("crude/operations/" + kind, body)

    def assessment(parcel_id: str, client: PreviewClient = finance) -> dict[str, Any]:
        return client.call(
            "crude/parcels/cost-scope/assessment",
            {"context": business, "parcelId": parcel_id},
        )

    def read_statement(
        parcel_id: str, statement_id: str, expected: int = 200
    ) -> dict[str, Any]:
        return finance.call(
            "crude/parcels/cost-scope/statement",
            {"context": business, "parcelId": parcel_id, "statementId": statement_id},
            expected=expected,
        )

    def retain_statement(
        parcel_id: str, determination_id: str, at: str | None = None
    ) -> dict[str, Any]:
        return finance.call(
            "crude/parcels/cost-scope/record",
            {
                "context": business,
                "ownerId": owner,
                "operationId": str(uuid4()),
                "effectiveAt": at or tick(),
                "command": {
                    "kind": "retain_statement",
                    "parcelId": parcel_id,
                    "determinationId": determination_id,
                    "evidence": "Synthetic F4 retained statement",
                },
            },
        )

    def accept_cost(
        parcel_id: str,
        plan_id: str,
        kind: str,
        fields: dict[str, Any],
        *,
        at: str | None = None,
        verify_retry: bool | None = None,
    ) -> tuple[dict[str, Any], dict[str, Any], dict[str, Any]]:
        """Preview, verify read-only preview, commit, and verify exact retry on revisions."""
        check_retry = (
            (kind == "revise_freight") if verify_retry is None else verify_retry
        )
        current = assessment(parcel_id)
        body = {
            "context": business,
            "ownerId": owner,
            "operationId": str(uuid4()),
            "effectiveAt": at or tick(),
            "command": {
                "kind": kind,
                "parcelId": parcel_id,
                "planId": plan_id,
                "expectedHeadId": current["headId"],
                "sourceVersion": current["sourceVersion"],
                "evidence": "Synthetic F4 reviewed cost action",
                **fields,
            },
        }
        preview = finance.call("crude/parcels/cost-scope/preview", body)
        if check_retry:
            assert assessment(parcel_id)["headId"] == current["headId"], (
                "Preview mutated parcel cost head"
            )
        accepted = finance.call("crude/parcels/cost-scope/record", body)
        assert accepted["assessment"] == preview["assessment"]
        if kind == "revise_freight":
            assert accepted["freightAdjustment"] == preview["freightAdjustment"]
        if check_retry:
            assert finance.call("crude/parcels/cost-scope/record", body) == accepted, (
                "Exact retry did not preserve first outcome"
            )
        return body, preview, accepted

    def make_claim(
        claim_key: str,
        service_key: str,
        amount: str,
        *,
        state: str = "estimate",
        document_key: str = "SYNTHETIC-F4-EST",
        line_key: str = "1",
    ) -> dict[str, Any]:
        return {
            "claimId": str(uuid4()),
            "claimKey": claim_key,
            "supplierId": parties["counterpartyId"],
            "supplierRevision": parties["counterpartyRevision"],
            "supplierRole": "service_vendor",
            "serviceKey": service_key,
            "serviceFrom": "2021-01-14T00:00:00Z",
            "serviceTo": "2021-01-15T06:00:00Z",
            "scope": "incurred_inbound_owner_v1",
            "state": state,
            "amount": amount,
            "documentKey": document_key,
            "documentRevision": "1",
            "lineKey": line_key,
            "liabilityEvidence": "Owner separately bears this completed inbound leg; purchase is goods only",
            "evidence": "Synthetic F4 incurred freight",
        }

    def enroll_parcel(
        key: str,
        quantity: str,
        price: str,
        sale_specs: list[tuple[str, str]],
        remaining_owned: str | None = None,
    ) -> dict[str, Any]:
        purchase_id = book("receive", quantity, price)
        sale_ids = [book("deliver", qty, sprice) for qty, sprice in sale_specs]
        parcel_id = str(
            parcel_write(
                {
                    "kind": "create",
                    "parcelKey": key,
                    "transportMode": "marine_vessel",
                    "legalEntityId": parties["legalEntityId"],
                    "legalEntityRevision": parties["legalEntityRevision"],
                    "deliveryReferenceCatalogId": point["deliveryReferenceCatalogId"],
                    "deliveryReferenceRevisionId": point["deliveryReferenceRevisionId"],
                    "commodityCode": point["commodityCode"],
                    "gradeCode": point["gradeCode"],
                    "originFacilityCode": point["facilityCode"],
                    "originCustodyPointCode": point["custodyPointCode"],
                    "destinationFacilityCode": point["facilityCode"],
                    "destinationCustodyPointCode": point["custodyPointCode"],
                    "stage": "planned",
                    "liftingFrom": f"{day}T00:00:00Z",
                    "liftingTo": f"{day}T23:00:00Z",
                    "quantity": quantity,
                    "carrierReference": key,
                    "discrepancyTolerancePercent": None,
                    "evidence": "Synthetic F4 parcel",
                }
            )["parcelId"]
        )
        detail = finance.call(
            "crude/parcels/read", {"context": business, "parcelId": parcel_id}
        )
        lines: list[dict[str, Any]] = [
            {
                "role": "supply",
                "custodySide": "origin",
                "tradeId": purchase_id,
                "tradeRevision": 1,
                "quantity": quantity,
            }
        ]
        for sale_id, (qty, _) in zip(sale_ids, sale_specs, strict=True):
            lines.append(
                {
                    "role": "sale",
                    "custodySide": "destination",
                    "tradeId": sale_id,
                    "tradeRevision": 1,
                    "quantity": qty,
                }
            )
        if remaining_owned is not None and remaining_owned != "0":
            lines.append(
                {
                    "role": "owned_inventory",
                    "custodySide": "destination",
                    "tradeId": None,
                    "tradeRevision": None,
                    "quantity": remaining_owned,
                }
            )
        parcel_write(
            {
                "kind": "allocate",
                "parcelId": parcel_id,
                "expectedStateVersion": detail["stateVersion"],
                "expectedAllocationPlanId": None,
                "lines": lines,
                "evidence": "Synthetic F4 quantity allocations",
            }
        )
        detail = finance.call(
            "crude/parcels/read", {"context": business, "parcelId": parcel_id}
        )
        plan = next(
            p
            for p in detail["allocationPlans"]
            if p["id"] == detail["currentAllocationPlanId"]
        )
        supply = next(line for line in plan["lines"] if line["role"] == "supply")
        receipt_id = str(
            native_op(
                native,
                native_contexts[1],
                purchase_id,
                "receipt",
                {
                    "quantity": quantity,
                    "titleTransferred": True,
                    "disposition": "owned_inventory",
                    "saleTradeId": None,
                    "saleRevision": None,
                    "parcelAllocations": [
                        {"planId": plan["id"], "ordinal": supply["ordinal"]}
                    ],
                },
            )["eventId"]
        )
        reservations: list[str] = []
        for sale_id, (qty, _) in zip(sale_ids, sale_specs, strict=True):
            sale_line = next(
                line for line in plan["lines"] if line["tradeId"] == sale_id
            )
            reservations.append(
                str(
                    native_op(
                        native,
                        native_contexts[1],
                        purchase_id,
                        "allocation",
                        {
                            "receiptId": receipt_id,
                            "quantity": qty,
                            "saleTradeId": sale_id,
                            "saleRevision": 1,
                            "parcelAllocations": [
                                {"planId": plan["id"], "ordinal": sale_line["ordinal"]}
                            ],
                        },
                    )["eventId"]
                )
            )
        detail = finance.call(
            "crude/parcels/read", {"context": business, "parcelId": parcel_id}
        )
        finance.call(
            "crude/parcels/cost-scope/record",
            {
                "context": business,
                "ownerId": owner,
                "operationId": str(uuid4()),
                "effectiveAt": tick(),
                "command": {
                    "kind": "enroll",
                    "coverageId": coverage_id,
                    "parcelId": parcel_id,
                    "receiptId": receipt_id,
                    "planId": plan["id"],
                    "supplyOrdinal": supply["ordinal"],
                    "expectedStateVersion": detail["stateVersion"],
                    "evidence": "Synthetic F4 enrollment",
                },
            },
        )
        return {
            "parcelId": parcel_id,
            "purchaseId": purchase_id,
            "saleIds": sale_ids,
            "receiptId": receipt_id,
            "planId": plan["id"],
            "reservations": reservations,
        }

    # 1. Flagship CP03 + CP04 + CP06 + CP07 (all-dispatched) + CP13 parcel
    # Exact CP06 sequence: dispatch 40k -> S0 -> dispatch 35k -> S1 -> revise 100k->120k -> S2
    # -> dispatch final 25k (cost 1,780,000) -> S3 -> revise 120k->110k (CP04 + CP07 all-dispatched) -> S4
    main_parcel = enroll_parcel(
        "SYNTHETIC-F4-MAIN",
        "100000",
        "70",
        [("40000", "80"), ("35000", "82"), ("25000", "84")],
    )
    main_id, main_plan = main_parcel["parcelId"], main_parcel["planId"]
    native_op(
        native,
        native_contexts[1],
        main_parcel["purchaseId"],
        "dispatch",
        {
            "receiptId": main_parcel["receiptId"],
            "allocationId": main_parcel["reservations"][0],
            "quantity": "40000",
            "titleTransferred": True,
        },
    )
    accept_cost(
        main_id,
        main_plan,
        "adopt_acquisition",
        {
            "previousEvidenceId": None,
            "sourceKind": "receipt",
            "invoiceId": None,
            "goodsCoverage": "goods_only_v1",
        },
    )
    main_claim = make_claim(
        "SYNTHETIC-F4-INBOUND",
        "SYNTHETIC-F4-LEG-1",
        "100000",
        document_key="SYNTHETIC-F4-EST-01",
    )
    _, _, adopted_40k = accept_cost(
        main_id,
        main_plan,
        "adopt_freight",
        {
            "coverage": "selected_claims",
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "claims": [main_claim],
        },
    )
    assert adopted_40k["assessment"]["total"] == "7100000"
    assert [d["cost"] for d in adopted_40k["assessment"]["dispatches"]] == ["2840000"]
    assert adopted_40k["assessment"]["remainingCost"] == "4260000"
    s0_id = str(
        retain_statement(main_id, adopted_40k["determinationId"])["statementId"]
    )
    s0_before = read_statement(main_id, s0_id)

    native_op(
        native,
        native_contexts[1],
        main_parcel["purchaseId"],
        "dispatch",
        {
            "receiptId": main_parcel["receiptId"],
            "allocationId": main_parcel["reservations"][1],
            "quantity": "35000",
            "titleTransferred": True,
        },
    )
    _, _, det_75k = accept_cost(main_id, main_plan, "record_determination", {})
    assert det_75k["assessment"]["total"] == "7100000"
    assert [d["cost"] for d in det_75k["assessment"]["dispatches"]] == [
        "2840000",
        "2485000",
    ]
    assert det_75k["assessment"]["remainingCost"] == "1775000"
    pre_rev_view = assessment(main_id)
    assert pre_rev_view["current"] is True
    assert len(pre_rev_view["freightClaims"]) == 1
    assert pre_rev_view["freightClaims"][0]["revision"] == 1
    assert pre_rev_view["freightClaims"][0]["state"] == "estimate"
    assert pre_rev_view["freightClaims"][0]["cause"] is None
    assert pre_rev_view["freightClaims"][0]["documentDate"] is None
    assert pre_rev_view["accepted"]["freightAdjustment"] is None

    s1_id = str(retain_statement(main_id, det_75k["determinationId"])["statementId"])
    s1_before = read_statement(main_id, s1_id)
    assert s1_before["assessment"]["total"] == "7100000"
    assert s1_before["freightAdjustment"] is None
    assert s1_before["freightAdjustments"] == []

    # Wrong cause on estimate -> actual (actual_correction instead of actualization) refuses 422 predecessor
    bad_est_act = finance.call(
        "crude/parcels/cost-scope/preview",
        {
            "context": business,
            "ownerId": owner,
            "operationId": str(uuid4()),
            "effectiveAt": tick(),
            "command": {
                "kind": "revise_freight",
                "parcelId": main_id,
                "planId": main_plan,
                "expectedHeadId": pre_rev_view["headId"],
                "sourceVersion": pre_rev_view["sourceVersion"],
                "evidence": "Wrong cause for estimate actualization",
                "claimId": main_claim["claimId"],
                "previousRevisionId": main_claim["claimId"],
                "currencyCatalogId": currency["catalogId"],
                "currencyRevisionId": currency["revisionId"],
                "currencyCode": currency["code"],
                "state": "actual",
                "amount": "120000",
                "cause": "actual_correction",
                "reason": "Should require actualization",
                "documentKey": "SYNTHETIC-F4-BAD-CAUSE",
                "documentRevision": "1",
                "lineKey": "1",
                "documentDate": "2021-01-14",
            },
        },
        expected=422,
    )
    assert bad_est_act["code"] == "crude_cost_predecessor"

    # CP03 + CP06: 100,000 estimate -> 120,000 actual over 75k dispatched (+8,000 / +7,000 / +5,000)
    rev2_at = tick()
    rev2_body, _, rev2 = accept_cost(
        main_id,
        main_plan,
        "revise_freight",
        {
            "claimId": main_claim["claimId"],
            "previousRevisionId": main_claim["claimId"],
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "state": "actual",
            "amount": "120000",
            "cause": "actualization",
            "reason": "Final vessel freight invoice received after loading",
            "documentKey": "SYNTHETIC-F4-INV-120K",
            "documentRevision": "1",
            "lineKey": "1",
            "documentDate": "2021-01-14",
        },
        at=rev2_at,
    )
    assert rev2["assessment"]["total"] == "7120000"
    assert [d["cost"] for d in rev2["assessment"]["dispatches"]] == [
        "2848000",
        "2492000",
    ]
    assert rev2["assessment"]["remainingCost"] == "1780000"
    adj2 = rev2["freightAdjustment"]
    assert adj2["previousAmount"] == "100000"
    assert adj2["amount"] == "120000"
    assert adj2["total"] == "20000"
    assert adj2["previousRemainingCost"] == "25000"
    assert adj2["remainingCost"] == "30000"
    assert adj2["remainingCostDelta"] == "5000"
    assert [d["previousCost"] for d in adj2["dispatches"]] == ["40000", "35000"]
    assert [d["cost"] for d in adj2["dispatches"]] == ["48000", "42000"]
    assert [d["delta"] for d in adj2["dispatches"]] == ["8000", "7000"]

    after_rev2 = assessment(main_id)
    assert after_rev2["current"] is True
    assert after_rev2["headId"] == rev2["determinationId"]
    assert after_rev2["freightClaims"][0]["revision"] == 2
    assert after_rev2["freightClaims"][0]["state"] == "actual"
    assert after_rev2["freightClaims"][0]["amount"] == "120000"
    assert after_rev2["freightClaims"][0]["cause"] == "actualization"
    assert after_rev2["freightClaims"][0]["documentDate"] == "2021-01-14"
    assert after_rev2["accepted"]["freightAdjustment"]["total"] == "20000"

    # CP13: conflict on changed retry, semantic no-op with refreshed head, status recovery
    conflict = finance.call(
        "crude/parcels/cost-scope/record",
        {
            **rev2_body,
            "command": {**rev2_body["command"], "reason": "Changed reason"},
        },
        expected=409,
    )
    assert conflict["code"] == "crude_cost_conflict"
    semantic_body = {
        **rev2_body,
        "operationId": str(uuid4()),
        "command": {
            **rev2_body["command"],
            "expectedHeadId": after_rev2["headId"],
            "sourceVersion": after_rev2["sourceVersion"],
        },
    }
    assert finance.call("crude/parcels/cost-scope/record", semantic_body) == rev2
    assert assessment(main_id)["headId"] == rev2["determinationId"], (
        "Semantic no-op created a second revision"
    )
    status_res = finance.call(
        "crude/parcels/cost-scope/status",
        {
            "context": business,
            "ownerId": owner,
            "operationId": rev2_body["operationId"],
        },
    )
    assert status_res["found"] is True and status_res["outcome"] == rev2

    s2_id = str(retain_statement(main_id, rev2["determinationId"])["statementId"])
    s2 = read_statement(main_id, s2_id)
    assert read_statement(main_id, s0_id) == s0_before, (
        "S0 (40k) changed after revision"
    )
    assert read_statement(main_id, s1_id) == s1_before, (
        "S1 (75k) changed after revision"
    )
    assert s2["assessment"]["total"] == "7120000"
    assert s2["freightAdjustment"]["total"] == "20000"
    assert s2["freightAdjustment"]["previousDocumentKey"] == "SYNTHETIC-F4-EST-01"
    assert s2["freightAdjustment"]["documentKey"] == "SYNTHETIC-F4-INV-120K"
    assert s2["freightAdjustment"]["documentDate"] == "2021-01-14"
    assert s2["freightAdjustment"]["serviceFrom"] == "2021-01-14T00:00:00.000000Z"
    assert s2["freightAdjustment"]["serviceTo"] == "2021-01-15T06:00:00.000000Z"
    assert s2["freightAdjustment"]["effectiveAt"].startswith("2021-01-15T07:")
    assert s2["freightAdjustment"]["knownAt"] != s2["freightAdjustment"]["effectiveAt"]
    assert [d["delta"] for d in s2["freightAdjustment"]["dispatches"]] == [
        "8000",
        "7000",
    ]
    assert s2["freightAdjustment"]["remainingCostDelta"] == "5000"
    assert len(s2["freightAdjustments"]) == 1

    # CP06: final 25,000 dispatch consumes latest 120,000 freight -> exact cost 1,780,000, stock 0
    native_op(
        native,
        native_contexts[1],
        main_parcel["purchaseId"],
        "dispatch",
        {
            "receiptId": main_parcel["receiptId"],
            "allocationId": main_parcel["reservations"][2],
            "quantity": "25000",
            "titleTransferred": True,
        },
    )
    assert assessment(main_id)["current"] is False
    _, _, post_dispatch = accept_cost(main_id, main_plan, "record_determination", {})
    assert [d["cost"] for d in post_dispatch["assessment"]["dispatches"]] == [
        "2848000",
        "2492000",
        "1780000",
    ]
    assert post_dispatch["assessment"]["remainingCost"] == "0"
    assert post_dispatch["assessment"]["ownedQuantity"] == "0"
    s3_id = str(
        retain_statement(main_id, post_dispatch["determinationId"])["statementId"]
    )
    s3 = read_statement(main_id, s3_id)
    assert s3["freightAdjustment"] is None
    assert len(s3["freightAdjustments"]) == 1

    # CP04 + CP07 (all-dispatched reduction): 120,000 -> 110,000 (-10,000 => -4,000 / -3,500 / -2,500, stock 0)
    _, _, rev3 = accept_cost(
        main_id,
        main_plan,
        "revise_freight",
        {
            "claimId": main_claim["claimId"],
            "previousRevisionId": rev2["freightRevisionId"],
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "state": "actual",
            "amount": "110000",
            "cause": "actual_correction",
            "reason": "Replacement supplier invoice correcting freight tariff after full dispatch",
            "documentKey": "SYNTHETIC-F4-INV-110K",
            "documentRevision": "1",
            "lineKey": "1",
            "documentDate": "2021-01-15",
        },
    )
    assert rev3["assessment"]["total"] == "7110000"
    assert [d["cost"] for d in rev3["assessment"]["dispatches"]] == [
        "2844000",
        "2488500",
        "1777500",
    ]
    assert rev3["assessment"]["remainingCost"] == "0"
    assert rev3["freightAdjustment"]["total"] == "-10000"
    assert [d["delta"] for d in rev3["freightAdjustment"]["dispatches"]] == [
        "-4000",
        "-3500",
        "-2500",
    ]
    assert rev3["freightAdjustment"]["previousRemainingCost"] == "0"
    assert rev3["freightAdjustment"]["remainingCost"] == "0"
    assert rev3["freightAdjustment"]["remainingCostDelta"] == "0"
    s4_id = str(retain_statement(main_id, rev3["determinationId"])["statementId"])
    s4 = read_statement(main_id, s4_id)
    assert read_statement(main_id, s0_id) == s0_before
    assert read_statement(main_id, s1_id) == s1_before
    assert read_statement(main_id, s2_id) == s2, "S2 changed after S4"
    assert read_statement(main_id, s3_id) == s3, "S3 changed after S4"
    assert len(s4["freightAdjustments"]) == 2
    assert [x["total"] for x in s4["freightAdjustments"]] == ["20000", "-10000"]

    # 2. CP05 + CP07 (all-stock) + multi-claim (estimate + zero + initially-actual)
    #    + concurrent retry/no-op/dispatch/same-claim races + refusals
    edge_parcel = enroll_parcel(
        "SYNTHETIC-F4-EDGE",
        "100000",
        "70",
        [("75000", "80")],
        remaining_owned="25000",
    )
    edge_id, edge_plan = edge_parcel["parcelId"], edge_parcel["planId"]
    # Cross-parcel statement mismatch MUST return 403 crude_cost_source (not 500)
    cross_stmt = read_statement(edge_id, s1_id, expected=403)
    assert cross_stmt["code"] == "crude_cost_source", cross_stmt

    accept_cost(
        edge_id,
        edge_plan,
        "adopt_acquisition",
        {
            "previousEvidenceId": None,
            "sourceKind": "receipt",
            "invoiceId": None,
            "goodsCoverage": "goods_only_v1",
        },
    )
    claim_a = make_claim(
        "SYNTHETIC-F4-CLAIM-A",
        "SYNTHETIC-F4-SVC-A",
        "100000",
        document_key="SYNTHETIC-F4-EST-A",
    )
    claim_b = make_claim(
        "SYNTHETIC-F4-CLAIM-B",
        "SYNTHETIC-F4-SVC-B",
        "0",
        document_key="SYNTHETIC-F4-EST-B",
    )
    claim_c = make_claim(
        "SYNTHETIC-F4-CLAIM-C",
        "SYNTHETIC-F4-SVC-C",
        "5000",
        state="actual",
        document_key="SYNTHETIC-F4-ACT-REV1",
    )
    accept_cost(
        edge_id,
        edge_plan,
        "adopt_freight",
        {
            "coverage": "selected_claims",
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "claims": [claim_a, claim_b, claim_c],
        },
    )
    # Initially-actual rev-1 Claim C accepts actual_correction (5,000 -> 0) and leaves Claims A/B untouched
    _, _, rev_c = accept_cost(
        edge_id,
        edge_plan,
        "revise_freight",
        {
            "claimId": claim_c["claimId"],
            "previousRevisionId": claim_c["claimId"],
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "state": "actual",
            "amount": "0",
            "cause": "actual_correction",
            "reason": "Correct initially-actual rev-1 claim to zero",
            "documentKey": "SYNTHETIC-F4-ACT-REV1-CORR",
            "documentRevision": "1",
            "lineKey": "1",
            "documentDate": "2021-01-15",
        },
    )
    assert rev_c["freightAdjustment"]["total"] == "-5000"
    assert rev_c["assessment"]["total"] == "7100000"
    claim_c_rev = str(rev_c["freightRevisionId"])

    def submit_ok(
        client: PreviewClient, body: dict[str, Any], gate: Barrier
    ) -> dict[str, Any]:
        gate.wait(timeout=10)
        return client.call("crude/parcels/cost-scope/record", body, expected=200)

    # All-stock estimate -> estimate (+2,000) via concurrent EXACT RETRY (same operationId, HIGH-1 / CP13)
    at = tick()
    cur_edge = assessment(edge_id)
    same_op_cmd = {
        "context": business,
        "ownerId": owner,
        "operationId": str(uuid4()),
        "effectiveAt": at,
        "command": {
            "kind": "revise_freight",
            "parcelId": edge_id,
            "planId": edge_plan,
            "expectedHeadId": cur_edge["headId"],
            "sourceVersion": cur_edge["sourceVersion"],
            "evidence": "Concurrent exact retry test",
            "claimId": claim_a["claimId"],
            "previousRevisionId": claim_a["claimId"],
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "state": "estimate",
            "amount": "102000",
            "cause": "estimate_revision",
            "reason": "Updated broker freight estimate (concurrent exact retry)",
            "documentKey": "SYNTHETIC-F4-EST-A",
            "documentRevision": "2",
            "lineKey": "1",
            "documentDate": None,
        },
    }
    same_op_peer = {**same_op_cmd, "ownerId": peer_owner}
    gate_retry = Barrier(2)
    with ThreadPoolExecutor(max_workers=2) as pool:
        rf1 = pool.submit(submit_ok, finance, same_op_cmd, gate_retry)
        rf2 = pool.submit(submit_ok, peer, same_op_peer, gate_retry)
        rr1, rr2 = rf1.result(timeout=40), rf2.result(timeout=40)
    assert rr1 == rr2, (rr1, rr2)
    assert rr1["freightAdjustment"]["dispatches"] == []
    assert rr1["freightAdjustment"]["total"] == "2000"
    assert rr1["freightAdjustment"]["remainingCostDelta"] == "2000"
    assert rr1["assessment"]["total"] == "7102000"
    claim_a_rev = str(rr1["freightRevisionId"])

    # All-stock estimate -> estimate (+3,000) via concurrent SEMANTIC NO-OP (distinct operationIds, HIGH-1 / CP13)
    at = tick()
    cur_edge = assessment(edge_id)
    assert (
        next(
            c for c in cur_edge["freightClaims"] if c["claimId"] == claim_a["claimId"]
        )["revision"]
        == 2
    )
    sem_base = {
        "context": business,
        "ownerId": owner,
        "operationId": str(uuid4()),
        "effectiveAt": at,
        "command": {
            "kind": "revise_freight",
            "parcelId": edge_id,
            "planId": edge_plan,
            "expectedHeadId": cur_edge["headId"],
            "sourceVersion": cur_edge["sourceVersion"],
            "evidence": "Concurrent semantic no-op test",
            "claimId": claim_a["claimId"],
            "previousRevisionId": claim_a_rev,
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "state": "estimate",
            "amount": "105000",
            "cause": "estimate_revision",
            "reason": "Updated broker freight estimate before dispatch",
            "documentKey": "SYNTHETIC-F4-EST-A",
            "documentRevision": "3",
            "lineKey": "1",
            "documentDate": None,
        },
    }
    sem_peer = {**sem_base, "ownerId": peer_owner, "operationId": str(uuid4())}
    gate_sem = Barrier(2)
    with ThreadPoolExecutor(max_workers=2) as pool:
        sf1 = pool.submit(submit_ok, finance, sem_base, gate_sem)
        sf2 = pool.submit(submit_ok, peer, sem_peer, gate_sem)
        sr1, sr2 = sf1.result(timeout=40), sf2.result(timeout=40)
    assert sr1 == sr2, (sr1, sr2)
    assert sr1["freightAdjustment"]["dispatches"] == []
    assert sr1["freightAdjustment"]["total"] == "3000"
    assert sr1["freightAdjustment"]["remainingCostDelta"] == "3000"
    assert sr1["assessment"]["total"] == "7105000"
    claim_a_rev = str(sr1["freightRevisionId"])

    # CP05: unchanged-amount actualization (105,000 -> 105,000); stale preview before it fails 409!
    before_cp05 = assessment(edge_id)
    assert (
        next(
            c
            for c in before_cp05["freightClaims"]
            if c["claimId"] == claim_a["claimId"]
        )["revision"]
        == 3
    )
    stale_cp05_cmd = {
        "context": business,
        "ownerId": owner,
        "operationId": str(uuid4()),
        "effectiveAt": tick(),
        "command": {
            "kind": "revise_freight",
            "parcelId": edge_id,
            "planId": edge_plan,
            "expectedHeadId": before_cp05["headId"],
            "sourceVersion": before_cp05["sourceVersion"],
            "evidence": "Stale preview captured before unchanged actualization",
            "claimId": claim_a["claimId"],
            "previousRevisionId": claim_a_rev,
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "state": "estimate",
            "amount": "106000",
            "cause": "estimate_revision",
            "reason": "Stale revision attempt",
            "documentKey": "SYNTHETIC-F4-EST-A",
            "documentRevision": "4",
            "lineKey": "1",
            "documentDate": None,
        },
    }
    finance.call("crude/parcels/cost-scope/preview", stale_cp05_cmd)
    cp05_body, _, cp05 = accept_cost(
        edge_id,
        edge_plan,
        "revise_freight",
        {
            "claimId": claim_a["claimId"],
            "previousRevisionId": claim_a_rev,
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "state": "actual",
            "amount": "105000",
            "cause": "actualization",
            "reason": "Invoice confirmed estimate at exact amount",
            "documentKey": "SYNTHETIC-F4-CP05-INV",
            "documentRevision": "1",
            "lineKey": "1",
            "documentDate": "2021-01-15",
        },
    )
    assert cp05["freightAdjustment"]["total"] == "0"
    assert cp05["freightAdjustment"]["remainingCostDelta"] == "0"
    assert assessment(edge_id)["sourceVersion"] != before_cp05["sourceVersion"]
    stale_err = finance.call(
        "crude/parcels/cost-scope/record", stale_cp05_cmd, expected=409
    )
    assert stale_err["code"] == "crude_cost_stale"
    claim_a_rev = str(cp05["freightRevisionId"])

    # Zero-amount finalization on Claim B (0 estimate -> 0 actual)
    _, _, zero_fin = accept_cost(
        edge_id,
        edge_plan,
        "revise_freight",
        {
            "claimId": claim_b["claimId"],
            "previousRevisionId": claim_b["claimId"],
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "state": "actual",
            "amount": "0",
            "cause": "actualization",
            "reason": "Zero-billed ancillary inbound claim confirmed by invoice",
            "documentKey": "SYNTHETIC-F4-ZERO-INV",
            "documentRevision": "1",
            "lineKey": "1",
            "documentDate": "2021-01-15",
        },
    )
    assert zero_fin["freightAdjustment"]["total"] == "0"
    assert zero_fin["freightAdjustment"]["remainingCostDelta"] == "0"

    # CP12: 2 concurrent revise_freight vs native dispatch cycles on edge_parcel (40k + 35k)
    race_outcomes: list[str] = []
    for cycle, (qty, amt) in enumerate((("40000", "115000"), ("35000", "125000"))):
        at = tick()
        cur = assessment(edge_id)
        rev_cmd = {
            "context": business,
            "ownerId": owner,
            "operationId": str(uuid4()),
            "effectiveAt": at,
            "command": {
                "kind": "revise_freight",
                "parcelId": edge_id,
                "planId": edge_plan,
                "expectedHeadId": cur["headId"],
                "sourceVersion": cur["sourceVersion"],
                "evidence": f"Synthetic race revision {cycle}",
                "claimId": claim_a["claimId"],
                "previousRevisionId": claim_a_rev,
                "currencyCatalogId": currency["catalogId"],
                "currencyRevisionId": currency["revisionId"],
                "currencyCode": currency["code"],
                "state": "actual",
                "amount": amt,
                "cause": "actual_correction",
                "reason": f"Concurrent revision vs dispatch {cycle}",
                "documentKey": f"SYNTHETIC-F4-EDGE-RACE-{cycle}",
                "documentRevision": "1",
                "lineKey": "1",
                "documentDate": "2021-01-15",
            },
        }
        finance.call("crude/parcels/cost-scope/preview", rev_cmd)
        state = native.call(
            "crude/operations/read",
            {"context": native_contexts[1], "tradeId": edge_parcel["purchaseId"]},
        )
        disp_cmd = {
            "context": native_contexts[1],
            "tradeId": edge_parcel["purchaseId"],
            "expectedRevision": state["head"]["revision"],
            "expectedVersion": state["version"],
            "operationId": str(uuid4()),
            "businessKey": "SYNTHETIC-F4-DISP-RACE-" + uuid4().hex,
            "profile": state["profile"],
            "effectiveAt": at,
            "evidence": f"Synthetic concurrent dispatch {cycle}",
            "receiptId": edge_parcel["receiptId"],
            "allocationId": edge_parcel["reservations"][0],
            "quantity": qty,
            "titleTransferred": True,
        }
        gate = Barrier(2)

        def run_rev(
            cmd: dict[str, Any] = rev_cmd, b: Barrier = gate
        ) -> tuple[int, dict[str, Any]]:
            b.wait(timeout=10)
            res = finance.call(
                "crude/parcels/cost-scope/record", cmd, expected=(200, 409)
            )
            assert finance.last_status is not None
            return int(finance.last_status), res

        def run_disp(
            cmd: dict[str, Any] = disp_cmd, b: Barrier = gate
        ) -> dict[str, Any]:
            b.wait(timeout=10)
            return native.call("crude/operations/dispatch", cmd)

        with ThreadPoolExecutor(max_workers=2) as pool:
            rf = pool.submit(run_rev)
            df = pool.submit(run_disp)
            st, res = rf.result(timeout=40)
            df.result(timeout=40)
        if st == 409:
            assert res["code"] == "crude_cost_stale", res
            race_outcomes.append("dispatch-first")
            st_check = finance.call(
                "crude/parcels/cost-scope/status",
                {
                    "context": business,
                    "ownerId": owner,
                    "operationId": rev_cmd["operationId"],
                },
            )
            assert st_check["found"] is False
            _, _, committed = accept_cost(
                edge_id,
                edge_plan,
                "revise_freight",
                {
                    "claimId": claim_a["claimId"],
                    "previousRevisionId": claim_a_rev,
                    "currencyCatalogId": currency["catalogId"],
                    "currencyRevisionId": currency["revisionId"],
                    "currencyCode": currency["code"],
                    "state": "actual",
                    "amount": amt,
                    "cause": "actual_correction",
                    "reason": f"Re-reviewed after dispatch {cycle}",
                    "documentKey": f"SYNTHETIC-F4-EDGE-RACE-{cycle}-R",
                    "documentRevision": "1",
                    "lineKey": "1",
                    "documentDate": "2021-01-15",
                },
                verify_retry=False,
            )
            claim_a_rev = str(committed["freightRevisionId"])
        else:
            race_outcomes.append("revise-first")
            claim_a_rev = str(res["freightRevisionId"])
            assert assessment(edge_id)["current"] is False
            accept_cost(edge_id, edge_plan, "record_determination", {})
        assert assessment(edge_id)["current"] is True

    # Concurrent conflicting revise_freight on SAME claim (1 wins 200, 1 fails 409 stale)
    at = tick()
    cur_edge = assessment(edge_id)
    cmd_1 = {
        "context": business,
        "ownerId": owner,
        "operationId": str(uuid4()),
        "effectiveAt": at,
        "command": {
            "kind": "revise_freight",
            "parcelId": edge_id,
            "planId": edge_plan,
            "expectedHeadId": cur_edge["headId"],
            "sourceVersion": cur_edge["sourceVersion"],
            "evidence": "Concurrent same-claim revision 1",
            "claimId": claim_a["claimId"],
            "previousRevisionId": claim_a_rev,
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "state": "actual",
            "amount": "126000",
            "cause": "actual_correction",
            "reason": "Racer 1",
            "documentKey": "SYNTHETIC-F4-SAME-CLAIM-1",
            "documentRevision": "1",
            "lineKey": "1",
            "documentDate": "2021-01-15",
        },
    }
    cmd_2 = {
        **cmd_1,
        "ownerId": peer_owner,
        "operationId": str(uuid4()),
        "command": {
            **cmd_1["command"],
            "amount": "127000",
            "reason": "Racer 2",
            "documentKey": "SYNTHETIC-F4-SAME-CLAIM-2",
        },
    }
    gate2 = Barrier(2)

    def submit_client(
        client: PreviewClient, body: dict[str, Any], expected: tuple[int, ...]
    ) -> tuple[int, dict[str, Any]]:
        gate2.wait(timeout=10)
        res = client.call("crude/parcels/cost-scope/record", body, expected=expected)
        assert client.last_status is not None
        return int(client.last_status), res

    with ThreadPoolExecutor(max_workers=2) as pool:
        f1 = pool.submit(submit_client, finance, cmd_1, (200, 409))
        f2 = pool.submit(submit_client, peer, cmd_2, (200, 409))
        r1, r2 = f1.result(timeout=40), f2.result(timeout=40)
    assert sorted([r1[0], r2[0]]) == [200, 409], (r1, r2)
    loser = r1[1] if r1[0] == 409 else r2[1]
    assert loser["code"] == "crude_cost_stale", loser
    winner = r1[1] if r1[0] == 200 else r2[1]
    claim_a_rev = str(winner["freightRevisionId"])
    claim_a_amt = int(winner["freightAdjustment"]["amount"])
    assert claim_a_amt in (126000, 127000)

    # Full reduction to zero after dispatches (126k/127k -> 0 across 40k/35k dispatches + 25k stock)
    _, _, full_zero = accept_cost(
        edge_id,
        edge_plan,
        "revise_freight",
        {
            "claimId": claim_a["claimId"],
            "previousRevisionId": claim_a_rev,
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "state": "actual",
            "amount": "0",
            "cause": "actual_correction",
            "reason": "Replacement zero-total freight bill after carrier waiver",
            "documentKey": "SYNTHETIC-F4-WAIVER-INV",
            "documentRevision": "1",
            "lineKey": "1",
            "documentDate": "2021-01-15",
        },
    )
    assert full_zero["freightAdjustment"]["total"] == str(-claim_a_amt)
    assert [d["delta"] for d in full_zero["freightAdjustment"]["dispatches"]] == [
        str(-(claim_a_amt * 40 // 100)),
        str(-(claim_a_amt * 35 // 100)),
    ]
    assert full_zero["freightAdjustment"]["remainingCostDelta"] == str(
        -(claim_a_amt * 25 // 100)
    )
    assert full_zero["assessment"]["total"] == "7000000"

    # Live HTTP refusals on edge_parcel and earlyParcel (no_freight)
    edge_now = assessment(edge_id)

    def try_revise(
        overrides: dict[str, Any],
        expected_status: int,
        expected_code: str,
        *,
        effective_at: str | None = None,
        parcel_id: str = edge_id,
        plan_id: str = edge_plan,
        view: dict[str, Any] | None = None,
    ) -> None:
        v = view or edge_now
        base = {
            "kind": "revise_freight",
            "parcelId": parcel_id,
            "planId": plan_id,
            "expectedHeadId": v["headId"],
            "sourceVersion": v["sourceVersion"],
            "evidence": "Synthetic refusal probe",
            "claimId": claim_b["claimId"],
            "previousRevisionId": zero_fin["freightRevisionId"],
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "state": "actual",
            "amount": "10",
            "cause": "actual_correction",
            "reason": "Refusal test",
            "documentKey": "SYNTHETIC-F4-REFUSE-" + uuid4().hex[:8],
            "documentRevision": "1",
            "lineKey": "1",
            "documentDate": "2021-01-15",
            **overrides,
        }
        err = finance.call(
            "crude/parcels/cost-scope/preview",
            {
                "context": business,
                "ownerId": owner,
                "operationId": str(uuid4()),
                "effectiveAt": effective_at or tick(),
                "command": base,
            },
            expected=expected_status,
        )
        assert err["code"] == expected_code, err

    try_revise(
        {
            "documentKey": "SYNTHETIC-F4-CP05-INV",
            "documentRevision": "2",
            "lineKey": "1",
        },
        422,
        "crude_cost_source_reuse",
    )
    try_revise(
        {"state": "estimate", "cause": "estimate_revision", "documentDate": None},
        422,
        "crude_cost_predecessor",
    )
    try_revise({"cause": "actualization"}, 422, "crude_cost_predecessor")
    try_revise({"previousRevisionId": claim_b["claimId"]}, 409, "crude_cost_stale")
    try_revise({"currencyCode": "eur"}, 422, "crude_cost_amount")
    try_revise({"claimId": main_claim["claimId"]}, 422, "crude_cost_coverage")
    try_revise({"documentDate": "2021-02-30"}, 422, "crude_cost_input")
    try_revise({"documentDate": None}, 422, "crude_cost_input")
    try_revise({"amount": "-1"}, 422, "crude_cost_input")
    try_revise({"amount": "00100"}, 422, "crude_cost_input")
    try_revise({"amount": "1.005"}, 422, "crude_cost_amount")
    try_revise({}, 409, "crude_cost_stale", effective_at=cp05_body["effectiveAt"])
    early_id = str(report["earlyParcel"])
    early_view = assessment(early_id)
    try_revise(
        {"claimId": claim_b["claimId"], "previousRevisionId": claim_b["claimId"]},
        422,
        "crude_cost_coverage",
        parcel_id=early_id,
        plan_id=early_view["input"]["planId"],
        view=early_view,
    )

    # 3. CP08 penny-rounding parcel (3 bbl @ 1, three 1-bbl partial dispatches, 0.01 -> 0.02)
    penny = enroll_parcel("SYNTHETIC-F4-PENNY", "3", "1", [("3", "2")])
    penny_id, penny_plan = penny["parcelId"], penny["planId"]
    for _ in range(3):
        native_op(
            native,
            native_contexts[1],
            penny["purchaseId"],
            "dispatch",
            {
                "receiptId": penny["receiptId"],
                "allocationId": penny["reservations"][0],
                "quantity": "1",
                "titleTransferred": True,
            },
        )
    accept_cost(
        penny_id,
        penny_plan,
        "adopt_acquisition",
        {
            "previousEvidenceId": None,
            "sourceKind": "receipt",
            "invoiceId": None,
            "goodsCoverage": "goods_only_v1",
        },
    )
    penny_claim = make_claim(
        "SYNTHETIC-F4-PENNY-CLAIM",
        "SYNTHETIC-F4-PENNY-SVC",
        "0.01",
        document_key="SYNTHETIC-F4-PENNY-EST",
    )
    _, _, penny_adopt = accept_cost(
        penny_id,
        penny_plan,
        "adopt_freight",
        {
            "coverage": "selected_claims",
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "claims": [penny_claim],
        },
    )
    assert penny_adopt["assessment"]["components"][1]["dispatchCosts"] == [
        "0",
        "0.01",
        "0",
    ]
    _, _, penny_rev = accept_cost(
        penny_id,
        penny_plan,
        "revise_freight",
        {
            "claimId": penny_claim["claimId"],
            "previousRevisionId": penny_claim["claimId"],
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "state": "actual",
            "amount": "0.02",
            "cause": "actualization",
            "reason": "Penny rounding predecessor-difference verification",
            "documentKey": "SYNTHETIC-F4-PENNY-INV",
            "documentRevision": "1",
            "lineKey": "1",
            "documentDate": "2021-01-15",
        },
    )
    assert [
        d["previousCost"] for d in penny_rev["freightAdjustment"]["dispatches"]
    ] == ["0", "0.01", "0"]
    assert [d["cost"] for d in penny_rev["freightAdjustment"]["dispatches"]] == [
        "0.01",
        "0",
        "0.01",
    ]
    assert [d["delta"] for d in penny_rev["freightAdjustment"]["dispatches"]] == [
        "0.01",
        "-0.01",
        "0.01",
    ]
    assert penny_rev["freightAdjustment"]["remainingCostDelta"] == "0"

    # 4. Incomplete parcel with dispatches + CP23 earlier-effective dispatch
    #    + concurrent cross-parcel duplicate actual invoice race
    incomp = enroll_parcel(
        "SYNTHETIC-F4-INCOMPLETE",
        "100000",
        "70",
        [("60000", "80")],
        remaining_owned="40000",
    )
    first_incomp_disp_at = tick()
    native_op(
        native,
        native_contexts[1],
        incomp["purchaseId"],
        "dispatch",
        {
            "receiptId": incomp["receiptId"],
            "allocationId": incomp["reservations"][0],
            "quantity": "40000",
            "titleTransferred": True,
        },
        at=first_incomp_disp_at,
    )
    incomp_claim = make_claim(
        "SYNTHETIC-F4-INCOMP-CLAIM",
        "SYNTHETIC-F4-INCOMP-SVC",
        "50000",
        document_key="SYNTHETIC-F4-INCOMP-EST",
    )
    accept_cost(
        incomp["parcelId"],
        incomp["planId"],
        "adopt_freight",
        {
            "coverage": "selected_claims",
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "claims": [incomp_claim],
        },
    )
    # Leave a 2-second gap before the freight revision so CP23 can record a later-known
    # native dispatch whose effectiveAt precedes the freight revision head!
    cp23_earlier_at = tick()
    _ = tick()
    _, _, incomp_rev = accept_cost(
        incomp["parcelId"],
        incomp["planId"],
        "revise_freight",
        {
            "claimId": incomp_claim["claimId"],
            "previousRevisionId": incomp_claim["claimId"],
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "state": "actual",
            "amount": "60000",
            "cause": "actualization",
            "reason": "Freight actualized with dispatch present while acquisition remains pending",
            "documentKey": "SYNTHETIC-F4-INCOMP-INV",
            "documentRevision": "1",
            "lineKey": "1",
            "documentDate": "2021-01-15",
        },
    )
    assert incomp_rev["assessment"]["complete"] is False
    assert incomp_rev["assessment"]["total"] is None
    assert incomp_rev["assessment"]["dispatches"][0]["cost"] is None
    assert incomp_rev["freightAdjustment"]["total"] == "10000"
    assert [d["delta"] for d in incomp_rev["freightAdjustment"]["dispatches"]] == [
        "4000"
    ]
    assert incomp_rev["freightAdjustment"]["remainingCostDelta"] == "6000"
    assert assessment(incomp["parcelId"])["current"] is False

    # CP23: later-known native dispatch with effectiveAt earlier than the freight revision head
    native_op(
        native,
        native_contexts[1],
        incomp["purchaseId"],
        "dispatch",
        {
            "receiptId": incomp["receiptId"],
            "allocationId": incomp["reservations"][0],
            "quantity": "20000",
            "titleTransferred": True,
        },
        at=cp23_earlier_at,
    )
    _, _, bridged = accept_cost(
        incomp["parcelId"], incomp["planId"], "record_determination", {}
    )
    assert bridged["assessment"]["components"][1]["dispatchCosts"] == ["24000", "12000"]
    assert bridged["assessment"]["components"][1]["remainingCost"] == "24000"

    # Concurrent cross-parcel duplicate actual invoice race:
    # edge_parcel Claim C (leaves Claims A & B at 0 for the 10,000-revision probe) vs incomp Claim
    at = tick()
    cur_edge = assessment(edge_id)
    cur_incomp = assessment(incomp["parcelId"])
    shared_doc = "SYNTHETIC-F4-CROSS-PARCEL-DUP"
    dup_a = {
        "context": business,
        "ownerId": owner,
        "operationId": str(uuid4()),
        "effectiveAt": at,
        "command": {
            "kind": "revise_freight",
            "parcelId": edge_id,
            "planId": edge_plan,
            "expectedHeadId": cur_edge["headId"],
            "sourceVersion": cur_edge["sourceVersion"],
            "evidence": "Cross-parcel duplicate race A",
            "claimId": claim_c["claimId"],
            "previousRevisionId": claim_c_rev,
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "state": "actual",
            "amount": "5000",
            "cause": "actual_correction",
            "reason": "Cross-parcel actual invoice A",
            "documentKey": shared_doc,
            "documentRevision": "1",
            "lineKey": "1",
            "documentDate": "2021-01-15",
        },
    }
    dup_b = {
        "context": business,
        "ownerId": peer_owner,
        "operationId": str(uuid4()),
        "effectiveAt": at,
        "command": {
            "kind": "revise_freight",
            "parcelId": incomp["parcelId"],
            "planId": incomp["planId"],
            "expectedHeadId": cur_incomp["headId"],
            "sourceVersion": cur_incomp["sourceVersion"],
            "evidence": "Cross-parcel duplicate race B",
            "claimId": incomp_claim["claimId"],
            "previousRevisionId": incomp_rev["freightRevisionId"],
            "currencyCatalogId": currency["catalogId"],
            "currencyRevisionId": currency["revisionId"],
            "currencyCode": currency["code"],
            "state": "actual",
            "amount": "65000",
            "cause": "actual_correction",
            "reason": "Cross-parcel actual invoice B",
            "documentKey": shared_doc,
            "documentRevision": "2",
            "lineKey": "1",
            "documentDate": "2021-01-15",
        },
    }
    gate3 = Barrier(2)

    def submit_dup(
        client: PreviewClient, body: dict[str, Any]
    ) -> tuple[int, dict[str, Any]]:
        gate3.wait(timeout=10)
        res = client.call("crude/parcels/cost-scope/record", body, expected=(200, 422))
        assert client.last_status is not None
        return int(client.last_status), res

    with ThreadPoolExecutor(max_workers=2) as pool:
        da = pool.submit(submit_dup, finance, dup_a)
        db = pool.submit(submit_dup, peer, dup_b)
        ra, rb = da.result(timeout=40), db.result(timeout=40)
    assert sorted([ra[0], rb[0]]) == [200, 422], (ra, rb)
    dup_err = ra[1] if ra[0] == 422 else rb[1]
    assert dup_err["code"] == "crude_cost_source_reuse", dup_err

    print(
        "PASS F4 live HTTP freight revisions (CP03-CP08, CP10, CP12, CP13, CP23, concurrent retry/no-op): "
        + ", ".join(race_outcomes),
        flush=True,
    )
    return {
        "mainParcelId": main_id,
        "mainPlanId": main_plan,
        "mainClaimId": main_claim["claimId"],
        "mainRev1Id": main_claim["claimId"],
        "mainRev2Id": rev2["freightRevisionId"],
        "mainRev2At": rev2_at,
        "mainRev2Op": rev2_body["operationId"],
        "mainRev3Id": rev3["freightRevisionId"],
        "mainDet3Id": post_dispatch["determinationId"],
        "s0Id": s0_id,
        "s1Id": s1_id,
        "s1KnownAt": s1_before["acceptedKnownAt"],
        "s2Id": s2_id,
        "s3Id": s3_id,
        "s4Id": s4_id,
        "edgeParcelId": edge_id,
        "edgePlanId": edge_plan,
        "edgeClaimAId": claim_a["claimId"],
        "edgeClaimBId": claim_b["claimId"],
        "pennyParcelId": penny_id,
        "pennyPlanId": penny_plan,
        "pennyClaimId": penny_claim["claimId"],
        "pennyRev2Id": penny_rev["freightRevisionId"],
    }


def main() -> None:
    """Run live F4 checks and attach F4 coordinates into the shared report JSON."""
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("url")
    parser.add_argument("report", type=Path)
    args = parser.parse_args()
    data = json.loads(args.report.read_text())
    data["f4"] = run_checks(args.url, data)
    args.report.write_text(json.dumps(data))


if __name__ == "__main__":
    main()
