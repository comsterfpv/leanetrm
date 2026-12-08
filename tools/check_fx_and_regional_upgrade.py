#!/usr/bin/env python3
"""Populated D541 upgrade & SQL security checks for migrations 0493 (FX tables & discount defaults) and 0494 (regional multipliers & captured IANA gas clocks)."""

import json
import time
from collections.abc import Callable
from copy import deepcopy
from pathlib import Path
from typing import Any
from uuid import uuid4

from check_heat_rate_call_storage import BOOKED_AT, exercise
from check_reference_editing import main
from preview_fixture import fixture, trade_booking, trading_fixture


def _sql_json(value: Any) -> str:
    return json.dumps(value).replace("'", "''")


def _expect_error(work: Callable[[], Any], fragment: str) -> None:
    try:
        work()
    except RuntimeError as exc:
        assert fragment.lower() in str(exc).lower(), (
            f"Expected {fragment!r} in error: {exc}"
        )
        return
    raise AssertionError(
        f"Expected failure containing {fragment!r}, but call succeeded"
    )


def _runtime(
    query: Callable[[str], str],
    manifest: dict[str, Any],
    sql: str,
    actor: str = "editor",
) -> str:
    token = query(
        "SET SESSION AUTHORIZATION preview_authenticator;"
        "SELECT security.issue_context("
        f"'https://preview.invalid','{actor}','human_interactive',"
        f"'{manifest['tenantId']}','{manifest['workspaceId']}',NULL,'preview_runtime',120);"
    )
    return query(
        "\\set VERBOSITY verbose\n"
        "BEGIN;SET LOCAL SESSION AUTHORIZATION preview_runtime;"
        f"SELECT security.use_context('{token}');" + sql + "COMMIT;"
    )


def qualification() -> None:
    """Run populated 0492 -> 0493 -> 0494 upgrade, RLS/D238/D375, and regional unlock checks."""
    retained: dict[str, Any] = {}

    def before(query: Callable[[str], str], migration: Path) -> None:
        if migration.name != "0520_fx_tables_and_discount_defaults.sql":
            return
        root = migration.parents[2]
        reference, market, security_sql, manifest = fixture(root)
        from seed_fixture_market import load_market

        catalog = manifest["catalogId"]
        ref_cat = manifest["referenceCatalogId"]
        ref_rev = manifest["referenceRevisionId"]
        def_rev = manifest["revisionId"]

        extra_ref_sql = (
            "INSERT INTO ref_data.currencies(catalog_id,revision_id,code,display_code,name,display_minor_units) VALUES "
            f"('{ref_cat}','{ref_rev}','eur','EUR','Synthetic Euro',2),"
            f"('{ref_cat}','{ref_rev}','gbp','GBP','Synthetic Pound Sterling',2),"
            f"('{ref_cat}','{ref_rev}','cad','CAD','Synthetic Canadian Dollar',2) "
            "ON CONFLICT DO NOTHING;\n"
            "INSERT INTO ref_data.quote_specifications "
            "SELECT (jsonb_populate_record(NULL::ref_data.quote_specifications,"
            "row_to_json(q)::jsonb || jsonb_build_object("
            "'code','test_nbp_pence_quote','currency_code','gbp','multiplier',0.01))).* "
            "FROM ref_data.quote_specifications q "
            f"WHERE(q.catalog_id,q.revision_id,q.code)=('{ref_cat}','{ref_rev}','test_gas_outright');\n"
            "INSERT INTO ref_data.price_index_definitions "
            "SELECT (jsonb_populate_record(NULL::ref_data.price_index_definitions,"
            "row_to_json(p)::jsonb || jsonb_build_object("
            "'code','test_nbp_pence_index','currency_code','gbp','quote_multiplier',0.01))).* "
            "FROM ref_data.price_index_definitions p "
            f"WHERE(p.catalog_id,p.revision_id,p.code)=('{ref_cat}','{ref_rev}','test_price');\n"
            "INSERT INTO ref_data.settlement_targets(catalog_id,revision_id,code,kind,index_a_code,index_b_code) "
            f"VALUES('{ref_cat}','{ref_rev}','test_nbp_pence_target','index','test_nbp_pence_index',NULL);\n"
        )
        from rate_curve_fixture import dated_curve

        ref_pair = f"'{ref_cat}','{ref_rev}'"
        alt_pillars = ["2021-01-18", "2021-06-18", "2021-12-18"]
        alt_series = [f"90000000-0000-0000-0000-00000000090{i}" for i in range(3)]
        alt_series_sql = "\n".join(
            f"INSERT INTO market_data.series VALUES('{catalog}','{def_rev}','{sid}','zero_rate_alt_{i}',{ref_pair},NULL,NULL,'test_zero_rate');"
            for i, sid in enumerate(alt_series)
        )
        alt_curve_sql = dated_curve(
            catalog,
            def_rev,
            ref_pair,
            "interest_rates_alt",
            "Alternate USD rates",
            alt_pillars,
            alt_series,
            currency="usd",
            source="fixture",
            interest_rate="test_interest",
            named=True,
        )
        nbp_contract = "50000000-0000-0000-0000-000000000901"
        nbp_series = "90000000-0000-0000-0000-000000000999"
        extra_market_sql = (
            alt_series_sql + "\n" + alt_curve_sql + "\n"
            f"INSERT INTO market_data.contracts VALUES('{catalog}','{def_rev}','{nbp_contract}',{ref_pair},"
            "'forward','2021-02-01','2021-03-01','2021-03-01T00:00:00Z',NULL);\n"
            f"INSERT INTO market_data.series VALUES('{catalog}','{def_rev}','{nbp_series}','uk_nbp_pence_202102',"
            f"{ref_pair},'{nbp_contract}','test_nbp_pence_quote',NULL);\n"
            "INSERT INTO market_data.curves(catalog_id,revision_id,code,reference_catalog_id,reference_revision_id,"
            "commodity_code,location_code,quote_code,profile_code,settlement_target_code,rule,direct_source_code,direct_role,name) "
            f"VALUES('{catalog}','{def_rev}','uk_nbp_pence',{ref_pair},'test_gas','test_hub_a','test_nbp_pence_quote',"
            "'test_uniform','test_nbp_pence_target','direct','fixture','trader_mark','Synthetic UK NBP (p/unit)');\n"
            f"INSERT INTO market_data.curve_members VALUES('{catalog}','{def_rev}','uk_nbp_pence','{nbp_contract}',1);\n"
        )
        assert "UPDATE ref_data.revisions SET" in market
        assert "UPDATE market_data.revisions SET" in market
        market = market.replace(
            "UPDATE ref_data.revisions SET",
            extra_ref_sql + "UPDATE ref_data.revisions SET",
            1,
        )
        market = market.replace(
            "UPDATE market_data.revisions SET",
            extra_market_sql + "UPDATE market_data.revisions SET",
            1,
        )

        query(reference)
        security_sql = load_market(query, market, security_sql, manifest)
        if security_sql:
            query(security_sql)
        query(trading_fixture(catalog))

        # Verify pre-0494 refusal: recording a volatility mark on a 0.01 quote multiplier curve fails before 0493.
        vol_mark_body = {
            "operationId": str(uuid4()),
            "convention": "curve_marks_log_return_held_v1",
            "definitionRevisionId": def_rev,
            "curve": "uk_nbp_pence",
            "reason": "Synthetic UK NBP vol mark",
            "marks": [
                {"month": "2021-02", "expectedRevision": 0, "volatility": "0.42"}
            ],
        }
        _expect_error(
            lambda: _runtime(
                query,
                manifest,
                f"SELECT security.record_volatility_marks('{catalog}','{_sql_json(vol_mark_body)}'::jsonb,'{BOOKED_AT}');",
                actor="editor",
            ),
            "curve_mark_source",
        )

        # Book a pre-0493 HRCO trade and capture baseline pre-upgrade trade/default rows (D541).
        terms = {
            "definitionRevisionId": def_rev,
            "referenceCatalogId": ref_cat,
            "referenceRevisionId": ref_rev,
            "quantity": "50",
            "capacityQuantity": "test_power_quantity",
            "powerCurve": "local_power",
            "fuelCurve": "local_gas",
            "heatRate": "7.5",
            "strike": "3",
            "exerciseStyle": "daily_automatic_cash_exercise_v1",
            "model": "spread_call_kirk_lognormal_v1",
            "dayCount": "act_365_fixed_instant_v1",
            "deliveryFrom": "2021-02-01",
            "deliveryTo": "2021-02-04",
            "clock": "test_utc",
            "intervalMinutes": 60,
            "hours": {
                "membership": "all",
                "touProduct": None,
                "touVersion": None,
                "calendar": "test_business",
            },
            "exerciseRule": {
                "implementation": "business_day_lead_local_cutoff_v1",
                "leadBusinessDays": 1,
                "localCutoff": "15:00",
                "calendar": "test_business",
            },
            "paymentRule": {
                "frequency": "monthly",
                "rule": "days_after_period_end",
                "days": 10,
                "dayOfMonth": None,
                "dayBasis": "calendar_days",
                "shortMonth": None,
                "adjustment": "unadjusted",
                "calendar": None,
                "implementation": "monthly_payment_date_rules_v1",
            },
        }
        body = {
            "operationId": str(uuid4()),
            "convention": "heat_rate_call_trade_v1",
            "bookId": "d1000000-0000-0000-0000-000000000001",
            **trade_booking(),
            "reason": "Pre-0493 baseline HRCO",
            "terms": terms,
        }
        prepared = {
            "instrumentId": str(uuid4()),
            "exercises": [
                exercise("2021-02-01", "2021-01-29T15:00:00.000000Z"),
                exercise("2021-02-02", "2021-02-01T15:00:00.000000Z"),
                exercise("2021-02-03", "2021-02-02T15:00:00.000000Z"),
            ],
        }
        booked = json.loads(
            _runtime(
                query,
                manifest,
                f"SELECT security.book_heat_rate_call('{catalog}','{_sql_json(body)}'::jsonb,'{_sql_json(prepared)}'::jsonb,'{BOOKED_AT}');",
                actor="trader",
            )
        )
        assert booked["changed"] is True, booked

        baseline_hrco = query(
            "SELECT row_to_json(r)::text FROM trading.heat_rate_call_trade_revisions r "
            f"WHERE r.catalog_id='{catalog}' AND r.trade_id='{booked['tradeId']}';"
        )
        baseline_defaults = query(
            "SELECT coalesce(jsonb_agg(row_to_json(d) ORDER BY d.publication_order),'[]'::jsonb)::text "
            f"FROM trading.currency_discount_defaults d WHERE d.catalog_id='{catalog}';"
        )
        retained.update(
            manifest=manifest,
            booked=booked,
            baseline_hrco=baseline_hrco,
            baseline_defaults=baseline_defaults,
        )

    def before_with_0528(query: Callable[[str], str], migration: Path) -> None:
        if migration.name == "0520_fx_tables_and_discount_defaults.sql":
            before(query, migration)
            return
        if migration.name == "0530_regional_exchange_intake_multipliers.sql":
            manifest_524: dict[str, Any] = retained["manifest"]
            catalog_524: str = manifest_524["catalogId"]
            req_s = str(uuid4())
            req_e = str(uuid4())
            doc_sha = "a" * 64
            pre_settle_price = {
                "providerCode": "CME",
                "exchangeCode": "NYMEX",
                "productCode": "SYN_NG",
                "contractCode": "SYN_NG_PRE0529",
                "maturityPeriod": "2021-02",
                "instrumentKind": "Future",
                "optionRight": None,
                "strikePrice": None,
                "businessDate": "2021-01-15",
                "observedAtUtc": "2021-01-15T16:00:00Z",
                "role": "daily_settlement",
                "publicationState": "final",
                "revisionNumber": 1,
                "price": "3.25",
                "currencyCode": "USD",
                "quoteUnitCode": "MMBtu",
                "volume": "500",
                "openInterest": "9000",
                "documentSha256": doc_sha,
            }
            pre_settle_body = {
                "receipt": {
                    "connectorId": "cme_settlement_prices",
                    "providerCode": "CME",
                    "provenanceKind": "OperatorRetainedFile",
                    "requestId": req_s,
                    "startedAtUtc": "2021-01-15T16:00:00Z",
                    "completedAtUtc": "2021-01-15T16:00:01Z",
                    "inputSha256": "1" * 64,
                    "outputSha256": "2" * 64,
                    "documents": [],
                },
                "prices": [pre_settle_price],
            }
            s_res = json.loads(
                _runtime(
                    query,
                    manifest_524,
                    f"SELECT market_data.record_exchange_settlement_batch('{catalog_524}','{req_s}','{_sql_json(pre_settle_body)}'::jsonb)::text;",
                    actor="editor",
                )
            )
            assert s_res["insertedCount"] == 1, s_res
            pre_exec = {
                "providerCode": "CME",
                "exchangeCode": "NYMEX",
                "clearingHouseCode": "CME_CLEARING",
                "executionId": "EXEC-PRE-0529",
                "revisionNumber": 1,
                "supersedesExecutionId": None,
                "tradeDate": "2021-01-15",
                "executedAtUtc": "2021-01-15T15:00:00Z",
                "instrumentKind": "Future",
                "productCode": "SYN_NG",
                "contractCode": "SYN_NG_PRE0529",
                "maturityPeriod": "2021-02",
                "optionRight": None,
                "strikePrice": None,
                "side": "Buy",
                "quantityLots": "4",
                "executionPrice": "3.25",
                "currencyCode": "USD",
                "priceUnitCode": "MMBtu",
                "positionEffect": "Open",
                "accountCode": "ACCT-01",
                "clearingFirmCode": "FCM-01",
                "executingBrokerCode": None,
                "counterpartyCode": None,
                "status": "New",
                "documentSha256": doc_sha,
                "dedupKey": "3" * 64,
                "economicPayloadSha256": "4" * 64,
            }
            pre_exec_body = {
                "receipt": {
                    "connectorId": "cme_stp_fixml",
                    "providerCode": "CME",
                    "provenanceKind": "OperatorRetainedFile",
                    "requestId": req_e,
                    "startedAtUtc": "2021-01-15T16:00:00Z",
                    "completedAtUtc": "2021-01-15T16:00:01Z",
                    "inputSha256": "5" * 64,
                    "outputSha256": "6" * 64,
                    "documents": [],
                },
                "executions": [pre_exec],
            }
            e_res = json.loads(
                _runtime(
                    query,
                    manifest_524,
                    f"SELECT market_data.record_exchange_execution_batch('{catalog_524}','{req_e}','{_sql_json(pre_exec_body)}'::jsonb)::text;",
                    actor="editor",
                )
            )
            assert e_res["insertedCount"] == 1, e_res
            s_id = s_res["settlementIds"][0]
            e_id = e_res["executionIds"][0]
            s_hash = query(
                f"SELECT encode(fact_hash,'hex') FROM market_data.exchange_settlement_revisions WHERE id='{s_id}';"
            ).strip()
            e_hash = query(
                f"SELECT encode(fact_hash,'hex') FROM market_data.exchange_execution_revisions WHERE id='{e_id}';"
            ).strip()
            retained.update(
                pre_0529_settle_id=s_id,
                pre_0529_settle_hash=s_hash,
                pre_0529_settle_price=pre_settle_price,
                pre_0529_exec_id=e_id,
                pre_0529_exec_hash=e_hash,
                pre_0529_exec=pre_exec,
            )
            return
        if migration.name != "0529_fx_risk_jobs_and_custom_curve_nodes.sql":
            return
        manifest: dict[str, Any] = retained["manifest"]
        catalog: str = manifest["catalogId"]
        def_rev: str = manifest["revisionId"]
        ref_cat: str = manifest["referenceCatalogId"]
        ref_rev: str = manifest["referenceRevisionId"]
        frame_seed = manifest["frames"][0]
        at = frame_seed["at"]
        from check_risk_jobs_db import provision_worker

        provision_worker(query, manifest, "fx_0528_worker")
        books = json.loads(
            query(
                f"SELECT coalesce(jsonb_agg(id),'[]'::jsonb)::text FROM trading.books WHERE catalog_id='{catalog}';"
            )
        )
        curve = {
            "revision": {"catalogId": catalog, "revisionId": def_rev},
            "code": next(iter(frame_seed["curveContracts"])),
        }
        factor = {
            "coordinate": "market_quote",
            "target": {"kind": "parallel", "curve": curve},
        }
        axis = {
            "id": "a" * 64,
            "marketRevisionId": def_rev,
            "factor": factor,
            "points": [{"curve": curve, "pointId": str(uuid4())}],
        }
        legacy_frame: dict[str, Any] = {
            "id": str(uuid4()),
            "name": "Pre-0528 legacy retained inputs",
            "at": at,
            "contextId": None,
            "observationIds": frame_seed["observationIds"],
            "curveContracts": frame_seed["curveContracts"],
            "frozenObservationIds": [],
            "businessDate": at[:10],
            "sourceInputs": None,
            "resolvesLatestCorrection": False,
            "source": {
                "definitionRevisionId": def_rev,
                "referenceCatalogId": ref_cat,
                "referenceRevisionId": ref_rev,
            },
            "supplementalMarkets": {},
            "swapMarketSelections": {},
            "scenarioAxes": [axis],
            "connectedMarkets": [
                {
                    "revisionId": def_rev,
                    "manifestId": "b" * 64,
                    "sourceExecutionConvention": "contract_lot_execution_pnl_v2",
                    "recipes": [],
                    "samples": [],
                }
            ],
        }
        legacy_request: dict[str, Any] = {
            "context": {
                "snapshotId": legacy_frame["id"],
                "contextId": None,
                "knowledgeMode": "retained",
                "convention": "trading_workspace_v1",
            },
            "bookIds": books,
            "portfolioIds": [],
            "bumps": [
                {
                    "factor": factor,
                    "size": "0.01",
                    "convention": "absolute_curve_coordinate_symmetric_v1",
                }
            ],
            "convention": "portfolio_instrument_repricing_v1",
            "numericalPolicy": "exact_rational_portfolio_repricing_v1",
            "detail": "books",
            "stress": [],
            "engineVersion": "synthetic_legacy_0522_engine_v1",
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
            },
        }
        submitted = json.loads(
            _runtime(
                query,
                manifest,
                "CREATE TEMP TABLE _legacy_0522(res jsonb) ON COMMIT DROP;"
                "DO $sub$ DECLARE ctx uuid; req jsonb; frm jsonb; job jsonb; BEGIN "
                f"ctx:=security.resolve_operation_context('{catalog}','{at[:10]}',NULL);"
                f"req:=jsonb_set('{_sql_json(legacy_request)}'::jsonb,'{{context,contextId}}',to_jsonb(ctx::text));"
                f"frm:=jsonb_set('{_sql_json(legacy_frame)}'::jsonb,'{{contextId}}',to_jsonb(ctx::text));"
                f"PERFORM security.use_market_context('{catalog}',ctx);"
                f"PERFORM security.use_trading_context('{catalog}','{at}');"
                f"job:=risk.submit('{catalog}','{uuid4()}',ctx,'{def_rev}','{at}',req,frm);"
                "PERFORM security.finish_operation_read();"
                "INSERT INTO _legacy_0522 VALUES(jsonb_build_object('job',job,'ctx',ctx));"
                "END $sub$;"
                "SELECT res::text FROM _legacy_0522;",
                actor="risk",
            )
        )
        legacy_job = submitted["job"]
        ctx_id = submitted["ctx"]
        legacy_frame["contextId"] = ctx_id
        legacy_request["context"] = {**legacy_request["context"], "contextId": ctx_id}
        baseline_legacy_job = query(
            f"SELECT row_to_json(j)::text FROM risk.jobs j WHERE j.catalog_id='{catalog}' AND j.id='{legacy_job['jobId']}';"
        )
        retained.update(
            legacy_job=legacy_job,
            baseline_legacy_job=baseline_legacy_job,
            legacy_frame=legacy_frame,
            legacy_request=legacy_request,
            legacy_ctx=ctx_id,
            legacy_at=at,
        )

    def after(query: Callable[[str], str], _: dict[str, Any]) -> None:
        manifest: dict[str, Any] = retained["manifest"]
        catalog: str = manifest["catalogId"]
        ref_cat: str = manifest["referenceCatalogId"]
        ref_rev: str = manifest["referenceRevisionId"]
        def_rev: str = manifest["revisionId"]
        booked: dict[str, Any] = retained["booked"]

        # 1. D541 zero-drift check: pre-existing booked trades and discount defaults are unchanged.
        post_hrco = query(
            "SELECT row_to_json(r)::text FROM trading.heat_rate_call_trade_revisions r "
            f"WHERE r.catalog_id='{catalog}' AND r.trade_id='{booked['tradeId']}';"
        )
        post_defaults = query(
            "SELECT coalesce(jsonb_agg(row_to_json(d) ORDER BY d.publication_order),'[]'::jsonb)::text "
            f"FROM trading.currency_discount_defaults d WHERE d.catalog_id='{catalog}';"
        )
        assert post_hrco == retained["baseline_hrco"], (
            "Pre-0493 HRCO drifted after upgrade"
        )
        assert post_defaults == retained["baseline_defaults"], (
            "Pre-0493 currency discount defaults drifted after upgrade"
        )
        print(
            "PASS D541 populated upgrade (0492 -> 0493 -> 0494): existing trades and currency discount defaults preserved with zero drift",
            flush=True,
        )

        # 2. RLS private_storage refusal on all 6 new 0493 tables.
        for schema, table in (
            ("market_data", "fx_table_identities"),
            ("market_data", "fx_tables"),
            ("market_data", "fx_table_rates"),
            ("market_data", "fx_table_commands"),
            ("market_data", "fx_fixing_commands"),
            ("trading", "currency_discount_default_commands"),
        ):
            _expect_error(
                lambda s=schema, t=table: _runtime(
                    query, manifest, f"SELECT count(*) FROM {s}.{t};", actor="editor"
                ),
                "permission denied",
            )
        print(
            "PASS 0493 storage security: direct openetrm_runtime access refused on all 6 FX tables",
            flush=True,
        )

        # 3. RBAC enforcement + FX table lifecycle (create, D238 replay/no-op/conflict/revert, D375 cutoff isolation).
        base_entries = [
            {
                "baseCurrency": "eur",
                "quoteCurrency": "usd",
                "valueDate": "2021-01-15",
                "rate": "1.20",
                "isSpot": True,
            },
            {
                "baseCurrency": "eur",
                "quoteCurrency": "usd",
                "valueDate": "2021-07-15",
                "rate": "1.22",
                "isSpot": False,
            },
            {
                "baseCurrency": "usd",
                "quoteCurrency": "cad",
                "valueDate": "2021-01-15",
                "rate": "1.28",
                "isSpot": True,
            },
            {
                "baseCurrency": "gbp",
                "quoteCurrency": "usd",
                "valueDate": "2021-01-15",
                "rate": "1.35",
                "isSpot": True,
            },
        ]
        req1 = str(uuid4())
        save_payload = {
            "requestId": req1,
            "code": "desk_fx_main",
            "name": "Synthetic desk FX table",
            "expectedRevision": 0,
            "referenceCatalogId": ref_cat,
            "referenceRevisionId": ref_rev,
            "spotDate": "2021-01-15",
            "interpolationPolicy": "fx_table_linear_days_v1",
            "extrapolationPolicy": "none",
            "effectiveAt": "2021-01-15T16:00:00Z",
            "reason": "Initial synthetic desk FX curve",
            "entries": base_entries,
        }

        def save_fx(payload: dict[str, Any], actor: str = "editor") -> dict[str, Any]:
            raw = _runtime(
                query,
                manifest,
                f"SELECT security.save_fx_table('{catalog}','{_sql_json(payload)}'::jsonb)::text;",
                actor=actor,
            )
            return json.loads(raw)

        # Viewer lacks WriteMarketDefinitions -> fx_denied.
        _expect_error(lambda: save_fx(save_payload, actor="viewer"), "fx_denied")

        # Duplicate inverse pair (eur/usd + usd/eur) -> fx_table_duplicate_pair.
        inv_payload = {
            **save_payload,
            "requestId": str(uuid4()),
            "entries": [
                *base_entries,
                {
                    "baseCurrency": "usd",
                    "quoteCurrency": "eur",
                    "valueDate": "2021-01-15",
                    "rate": "0.83",
                    "isSpot": True,
                },
            ],
        }
        _expect_error(lambda: save_fx(inv_payload), "fx_table_duplicate_pair")

        # Spot-only policy with non-spot pillar -> fx_table_input.
        spot_bad = {
            **save_payload,
            "requestId": str(uuid4()),
            "interpolationPolicy": "fx_table_spot_only_v1",
        }
        _expect_error(lambda: save_fx(spot_bad), "fx_table_input")

        # Create Rev 1.
        rev1 = save_fx(save_payload)
        assert rev1["changed"] is True and rev1["revision"] == 1, rev1

        # Immutability triggers block UPDATE and DELETE on persisted rows.
        _expect_error(
            lambda: query(
                f"UPDATE market_data.fx_tables SET name='Tampered' WHERE id='{rev1['id']}';"
            ),
            "immutable",
        )
        _expect_error(
            lambda: query(
                f"DELETE FROM market_data.fx_table_rates WHERE table_revision_id='{rev1['id']}';"
            ),
            "fx_table_immutable",
        )
        _expect_error(
            lambda: query(
                f"DELETE FROM market_data.fx_table_commands WHERE request_id='{req1}';"
            ),
            "immutable",
        )

        # D238 exact requestId replay returns identical outcome with zero extra rows.
        replayed = save_fx(save_payload)
        assert replayed == rev1, (replayed, rev1)

        # D238 requestId reused with different payload -> fx_table_request_conflict.
        conflict_payload = {
            **save_payload,
            "name": "Changed name under same requestId",
        }
        _expect_error(lambda: save_fx(conflict_payload), "fx_table_request_conflict")

        # D238 new requestId with identical head state -> changed=false, revision=1.
        noop_payload = {**save_payload, "requestId": str(uuid4())}
        noop_res = save_fx(noop_payload)
        assert (
            noop_res["changed"] is False
            and noop_res["revision"] == 1
            and noop_res["id"] == rev1["id"]
        ), noop_res

        # Pin a D375 certified context BEFORE Rev 2 is committed.
        time.sleep(0.05)
        ctx_after_rev1 = _runtime(
            query,
            manifest,
            f"SELECT security.resolve_operation_context('{catalog}','2021-01-15',NULL)::text;",
            actor="viewer",
        )
        time.sleep(0.05)

        # Save Rev 2 updating EUR/USD spot rate.
        rev2_payload = {
            **save_payload,
            "requestId": str(uuid4()),
            "expectedRevision": 1,
            "entries": [{**base_entries[0], "rate": "1.25"}, *base_entries[1:]],
        }
        rev2 = save_fx(rev2_payload)
        assert (
            rev2["changed"] is True
            and rev2["revision"] == 2
            and rev2["tableId"] == rev1["tableId"]
        ), rev2

        # D238 revert check: reverting back to Rev 1's rate with expectedRevision=2 MUST write Rev 3!
        rev3_payload = deepcopy(save_payload)
        rev3_payload["requestId"] = str(uuid4())
        rev3_payload["expectedRevision"] = 2
        rev3_payload["reason"] = "Revert to original rate"
        rev3 = save_fx(rev3_payload)
        assert (
            rev3["changed"] is True
            and rev3["revision"] == 3
            and rev3["tableId"] == rev1["tableId"]
        ), rev3

        # Stale expectedRevision=1 -> fx_table_stale.
        stale_payload = deepcopy(rev2_payload)
        stale_payload["requestId"] = str(uuid4())
        _expect_error(lambda: save_fx(stale_payload), "fx_table_stale")

        # D375 historical cutoff isolation: ctx_after_rev1 sees ONLY Rev 1, current sees [3, 2, 1].
        hist_tables = json.loads(
            _runtime(
                query,
                manifest,
                f"SELECT security.read_fx_tables('{catalog}','{ctx_after_rev1}')::text;",
                actor="viewer",
            )
        )
        assert [t["revision"] for t in hist_tables] == [1], hist_tables

        ctx_current = _runtime(
            query,
            manifest,
            f"SELECT security.resolve_operation_context('{catalog}','2021-01-15',NULL)::text;",
            actor="viewer",
        )
        curr_tables = json.loads(
            _runtime(
                query,
                manifest,
                f"SELECT security.read_fx_tables('{catalog}','{ctx_current}')::text;",
                actor="viewer",
            )
        )
        assert [t["revision"] for t in curr_tables] == [3, 2, 1], curr_tables
        print(
            "PASS 0493 FX tables: RBAC, immutability, D238 replay/no-op/conflict/revert, inverse-pair guard and D375 cutoff isolation",
            flush=True,
        )

        # 4. Currency discount defaults governance (0493).
        def set_default(
            payload: dict[str, Any], actor: str = "approver"
        ) -> dict[str, Any]:
            raw = _runtime(
                query,
                manifest,
                f"SELECT security.set_currency_discount_default('{catalog}','{_sql_json(payload)}'::jsonb)::text;",
                actor=actor,
            )
            return json.loads(raw)

        eff_at = "2021-01-15T16:00:00Z"
        dd_req1 = str(uuid4())
        dd_payload = {
            "requestId": dd_req1,
            "definitionRevisionId": def_rev,
            "currencyCode": "usd",
            "curveCode": "interest_rates_alt",
            "effectiveAt": eff_at,
        }
        # Viewer and editor lack SealMarketDefinitions -> fx_denied.
        _expect_error(lambda: set_default(dd_payload, actor="viewer"), "fx_denied")
        _expect_error(lambda: set_default(dd_payload, actor="editor"), "fx_denied")
        # Currency mismatch -> currency_discount_source.
        bad_ccy = {**dd_payload, "requestId": str(uuid4()), "currencyCode": "eur"}
        _expect_error(
            lambda: set_default(bad_ccy, actor="approver"), "currency_discount_source"
        )

        dd1 = set_default(dd_payload, actor="approver")
        assert dd1["changed"] is True and dd1["curveCode"] == "interest_rates_alt", dd1
        # Exact replay returns original outcome.
        assert set_default(dd_payload, actor="approver") == dd1
        # Request conflict raises currency_discount_request_conflict.
        _expect_error(
            lambda: set_default(
                {**dd_payload, "curveCode": "interest_rates"}, actor="approver"
            ),
            "currency_discount_request_conflict",
        )
        # New requestId repeating current head -> changed=false.
        dd_noop = set_default(
            {**dd_payload, "requestId": str(uuid4())}, actor="approver"
        )
        assert dd_noop["changed"] is False and dd_noop["id"] == dd1["id"], dd_noop
        # Revert back to original curve at same effective_at -> MUST write a new row (changed=true).
        dd_revert = set_default(
            {**dd_payload, "requestId": str(uuid4()), "curveCode": "interest_rates"},
            actor="approver",
        )
        assert (
            dd_revert["changed"] is True and dd_revert["curveCode"] == "interest_rates"
        ), dd_revert

        # Verify read_currency_discount_defaults shows interest_rates active now and hides changes at ctx_after_rev1.
        ctx_dd_now = _runtime(
            query,
            manifest,
            f"SELECT security.resolve_operation_context('{catalog}','2021-01-15',NULL)::text;",
            actor="viewer",
        )
        dd_now = json.loads(
            _runtime(
                query,
                manifest,
                f"SELECT security.read_currency_discount_defaults('{catalog}','{ctx_dd_now}','2021-01-16T00:00:00Z'::timestamptz)::text;",
                actor="viewer",
            )
        )
        active_usd = [d for d in dd_now if d["currencyCode"] == "usd" and d["active"]]
        assert (
            len(active_usd) == 1 and active_usd[0]["curveCode"] == "interest_rates"
        ), active_usd

        dd_hist = json.loads(
            _runtime(
                query,
                manifest,
                f"SELECT security.read_currency_discount_defaults('{catalog}','{ctx_after_rev1}','2021-01-16T00:00:00Z'::timestamptz)::text;",
                actor="viewer",
            )
        )
        assert all(d["curveCode"] != "interest_rates_alt" for d in dd_hist), dd_hist

        # H4: Unsealed (draft) reference/market revisions must be refused by FX writes.
        draft_ref_rev = str(uuid4())
        draft_def_rev = str(uuid4())
        query(
            f"INSERT INTO ref_data.revisions(catalog_id,id,revision_key,state) "
            f"VALUES('{ref_cat}','{draft_ref_rev}','draft_fx_h4','draft');"
            f"INSERT INTO market_data.revisions(catalog_id,id,reference_catalog_id,reference_revision_id,state,generation) "
            f"VALUES('{catalog}','{draft_def_rev}','{ref_cat}','{ref_rev}','draft',0);"
            "INSERT INTO market_data.rate_curves "
            "SELECT (jsonb_populate_record(NULL::market_data.rate_curves,"
            f"row_to_json(r)::jsonb || jsonb_build_object('revision_id','{draft_def_rev}'))).* "
            "FROM market_data.rate_curves r "
            f"WHERE(r.catalog_id,r.revision_id,r.code)=('{catalog}','{def_rev}','interest_rates_alt');"
        )
        _expect_error(
            lambda: save_fx(
                {
                    **save_payload,
                    "requestId": str(uuid4()),
                    "code": "desk_fx_draft_ref",
                    "expectedRevision": 0,
                    "referenceRevisionId": draft_ref_rev,
                }
            ),
            "fx_denied",
        )
        _expect_error(
            lambda: set_default(
                {
                    **dd_payload,
                    "requestId": str(uuid4()),
                    "definitionRevisionId": draft_def_rev,
                },
                actor="approver",
            ),
            "currency_discount_source",
        )
        print(
            "PASS 0493 currency discount defaults & H4 sealed-revision guards: SealMarketDefinitions RBAC, D238 replay/no-op/conflict/revert, D375 isolation and draft-revision refusal",
            flush=True,
        )

        # 5. 0494 captured IANA DST gas-day clocks verification (C1 + M3).
        assert (
            query(
                f"SELECT ref_data.gas_clock_rules('{ref_cat}','{ref_rev}','test_utc') IS NOT NULL "
                f"AND ref_data.gas_clock_rules('{ref_cat}','{ref_rev}','synthetic_eastern') IS NOT NULL;"
            )
            == "t"
        )
        _expect_error(
            lambda: query(
                f"SELECT ref_data.gas_clock_rules('{ref_cat}','{ref_rev}','nonexistent_clock');"
            ),
            "gas_clock",
        )
        # America/New_York gas-day 09:00 local:
        # - 2021-03-13 09:00 EST (14:00Z) -> 2021-03-14 09:00 EDT (13:00Z) = 23 hours
        # - 2021-06-15 09:00 EDT (13:00Z) -> 2021-06-16 09:00 EDT (13:00Z) = 24 hours
        # - 2021-11-06 09:00 EDT (13:00Z) -> 2021-11-07 09:00 EST (14:00Z) = 25 hours
        durations = query(
            "SELECT "
            f"(EXTRACT(EPOCH FROM ref_data.gas_day_boundary('{ref_cat}','{ref_rev}','synthetic_eastern',DATE '2021-03-14',540) "
            f"- ref_data.gas_day_boundary('{ref_cat}','{ref_rev}','synthetic_eastern',DATE '2021-03-13',540))/3600)::int || '|' || "
            f"(EXTRACT(EPOCH FROM ref_data.gas_day_boundary('{ref_cat}','{ref_rev}','synthetic_eastern',DATE '2021-06-16',540) "
            f"- ref_data.gas_day_boundary('{ref_cat}','{ref_rev}','synthetic_eastern',DATE '2021-06-15',540))/3600)::int || '|' || "
            f"(EXTRACT(EPOCH FROM ref_data.gas_day_boundary('{ref_cat}','{ref_rev}','synthetic_eastern',DATE '2021-11-07',540) "
            f"- ref_data.gas_day_boundary('{ref_cat}','{ref_rev}','synthetic_eastern',DATE '2021-11-06',540))/3600)::int;"
        )
        assert durations == "23|24|25", (
            f"Expected 23|24|25 DST gas-day hours, got {durations}"
        )
        lump_end = query(
            f"SELECT ref_data.gas_lump_sum_end_day('{ref_cat}','{ref_rev}','synthetic_eastern',"
            f"'2021-03-15T00:00:00Z'::timestamptz,540)::text;"
        )
        assert lump_end == "2021-03-14", lump_end
        # M3: At payment_day = capture.coverage_to with start_minute > 0, lump-sum end day steps cleanly to coverage_to - 1.
        cov_check = query(
            "SELECT (ref_data.gas_lump_sum_end_day(c.catalog_id,c.revision_id,c.clock_code,"
            "(c.coverage_to::timestamp AT TIME ZONE 'UTC'),540) = (c.coverage_to - 1))::text "
            "FROM ref_data.clock_captures c "
            f"WHERE (c.catalog_id,c.revision_id,c.clock_code)=('{ref_cat}','{ref_rev}','synthetic_eastern');"
        )
        assert cov_check == "true", (
            f"M3 coverage_to lump-sum boundary check failed: {cov_check}"
        )
        # C1: Patched physical-gas SQL functions use gas_day_boundary and no fixed 24-hour gas-day step/cutoff math.
        for fn_sig, forbidden in (
            (
                "trading.require_gas_program_shape(uuid,uuid,integer,date,date,timestamptz,numeric,numeric,market_data.gas_valuation_assignments,ref_data.gas_delivery_conventions,timestamptz,jsonb,numeric,date[],timestamptz[],text)",
                "864000000000",
            ),
            (
                "security.record_gas_cash_payment(uuid,jsonb,timestamptz)",
                "interval '24 hours'",
            ),
            (
                "security.gas_amendment_refusal(uuid,uuid,integer,uuid,timestamptz)",
                "interval '24 hours'",
            ),
            (
                "security.gas_running_amendment_refusal(uuid,uuid,integer,uuid,timestamptz,date)",
                "interval '24 hours'",
            ),
        ):
            fn_def = query(f"SELECT pg_get_functiondef('{fn_sig}'::regprocedure);")
            assert "gas_day_boundary" in fn_def, (
                f"C1 missing gas_day_boundary in {fn_sig}"
            )
            assert forbidden not in fn_def, (
                f"C1 stale {forbidden!r} remained in {fn_sig}"
            )
        print(
            "PASS 0494 captured IANA DST gas clocks (C1 + M3): exact 23h/24h/25h boundaries, coverage_to lump-sum step and DST-patched gas functions",
            flush=True,
        )

        # 6. 0494 positive sub-unit quote multiplier unlock: record_volatility_marks now accepts uk_nbp_pence (0.01).
        vol_mark_post = {
            "operationId": str(uuid4()),
            "convention": "curve_marks_log_return_held_v1",
            "definitionRevisionId": def_rev,
            "curve": "uk_nbp_pence",
            "reason": "Synthetic UK NBP vol mark post-0494",
            "marks": [
                {"month": "2021-02", "expectedRevision": 0, "volatility": "0.42"}
            ],
        }
        vol_saved = json.loads(
            _runtime(
                query,
                manifest,
                f"SELECT security.record_volatility_marks('{catalog}','{_sql_json(vol_mark_post)}'::jsonb,'{BOOKED_AT}')::text;",
                actor="editor",
            )
        )
        assert (
            len(vol_saved["marks"]) == 1 and vol_saved["marks"][0]["changed"] is True
        ), vol_saved
        print(
            "PASS 0494 regional sub-unit quote multiplier (0.01): refused pre-0494 and accepted by native volatility marks post-0494",
            flush=True,
        )

        # 7. 0528 D541 populated upgrade + risk.job_fx_tables / guard_run / read_job_fx_tables / fx_convert SQL security.
        legacy_job = retained["legacy_job"]
        post_legacy_job = query(
            f"SELECT row_to_json(j)::text FROM risk.jobs j WHERE j.catalog_id='{catalog}' AND j.id='{legacy_job['jobId']}';"
        )
        assert post_legacy_job == retained["baseline_legacy_job"], (
            "Pre-0528 non-FX risk job drifted after 0528 upgrade"
        )
        legacy_claim = json.loads(
            query(
                "SET SESSION AUTHORIZATION fx_0528_worker;"
                "SELECT risk.claim(30,'synthetic_legacy_0522_engine_v1')::text;"
            )
        )
        assert legacy_claim["jobId"] == legacy_job["jobId"], legacy_claim
        empty_fx = json.loads(
            query(
                "BEGIN;SET LOCAL SESSION AUTHORIZATION fx_0528_worker;"
                f"SELECT risk.bind('{legacy_job['jobId']}','{legacy_claim['leaseToken']}');"
                f"SELECT risk.read_job_fx_tables('{legacy_job['jobId']}','{legacy_claim['leaseToken']}')::text;"
                "ROLLBACK;"
            ).splitlines()[-1]
        )
        assert empty_fx == [], f"Expected [] FX pins for pre-0528 job, got {empty_fx}"
        query(
            "SET SESSION AUTHORIZATION fx_0528_worker;"
            f"SELECT risk.finish('{legacy_job['jobId']}','{legacy_claim['leaseToken']}','{{\"measure\":\"portfolio\"}}',NULL);"
        )

        # Verify risk.guard_run() rejects multi-part runs with mismatched reportingFx, fxBumps, or fxTablePins.
        fx_at = retained["legacy_at"]
        fx_ctx = _runtime(
            query,
            manifest,
            f"SELECT security.resolve_operation_context('{catalog}','{fx_at[:10]}',NULL);",
            actor="risk",
        )
        tbl_row = json.loads(
            query(
                "SELECT jsonb_build_object('tableId',t.table_id,'revision',t.revision,'revisionId',t.id)::text "
                f"FROM market_data.fx_tables t WHERE t.catalog_id='{catalog}' AND t.code='desk_fx_main' "
                "ORDER BY t.revision DESC LIMIT 1;"
            )
        )
        fx_pin = {
            "purpose": "reporting_fx_v1",
            "tableId": tbl_row["tableId"],
            "revision": tbl_row["revision"],
            "tableRevisionId": tbl_row["revisionId"],
            "code": "desk_fx_main",
            "referenceCatalogId": ref_cat,
            "referenceRevisionId": ref_rev,
        }
        rfx_eur = {
            "currency": {
                "revision": {"catalogId": ref_cat, "revisionId": ref_rev},
                "code": "eur",
            },
            "numericalPolicy": "fx_reporting_leaf_half_even_18_v1",
            "valuePolicy": "fx_declared_current_pv_v1",
            "paths": [],
            "table": {
                "tableId": tbl_row["tableId"],
                "revision": tbl_row["revision"],
                "paths": [],
            },
        }
        fx_bump_1 = [
            {
                "baseCurrency": "eur",
                "quoteCurrency": "usd",
                "size": "0.01",
                "convention": "symmetric_absolute_fx_rate_bump_v1",
            }
        ]
        fx_bump_2 = [
            {
                "baseCurrency": "eur",
                "quoteCurrency": "usd",
                "size": "0.02",
                "convention": "symmetric_absolute_fx_rate_bump_v1",
            }
        ]

        def submit_fx_job(
            req_extra: dict[str, Any],
            frame_extra: dict[str, Any],
            actor: str = "risk",
        ) -> dict[str, Any]:
            req_payload: dict[str, Any] = {
                **deepcopy(retained["legacy_request"]),
                "engineVersion": "synthetic_fx_0528_engine_v1",
                **req_extra,
            }
            req_payload["context"] = {**req_payload["context"], "contextId": fx_ctx}
            frm_payload = {
                **deepcopy(retained["legacy_frame"]),
                "contextId": fx_ctx,
                **frame_extra,
            }
            return json.loads(
                _runtime(
                    query,
                    manifest,
                    f"SELECT security.use_market_context('{catalog}','{fx_ctx}');"
                    f"SELECT security.use_trading_context('{catalog}','{fx_at}');"
                    f"SELECT risk.submit('{catalog}','{uuid4()}','{fx_ctx}','{def_rev}','{fx_at}',"
                    f"'{_sql_json(req_payload)}'::jsonb,'{_sql_json(frm_payload)}'::jsonb)::text;",
                    actor=actor,
                )
            )

        run_id = str(uuid4())
        part1 = submit_fx_job(
            {"reportingFx": rfx_eur, "fxBumps": fx_bump_1},
            {"fxTablePins": [fx_pin], "run": {"id": run_id, "part": 1, "parts": 2}},
        )
        # Mismatched fxBumps across parts of one run -> refused by risk.guard_run()
        _expect_error(
            lambda: submit_fx_job(
                {"reportingFx": rfx_eur, "fxBumps": fx_bump_2},
                {"fxTablePins": [fx_pin], "run": {"id": run_id, "part": 2, "parts": 2}},
            ),
            "risk_job_run",
        )
        # Mismatched reportingFx across parts of one run -> refused by risk.guard_run()
        _expect_error(
            lambda: submit_fx_job(
                {},
                {"run": {"id": run_id, "part": 2, "parts": 2}},
            ),
            "risk_job_run",
        )

        # Claim part1 as worker -> verify wrong lease refused, unbound read fails closed,
        # valid bound lease returns pinned table, and revoking submitter's risk_analyst role
        # causes read_job_fx_tables to refuse with risk_job_authority_changed!
        fx_claim = json.loads(
            query(
                "SET SESSION AUTHORIZATION fx_0528_worker;"
                "SELECT risk.claim(30,'synthetic_fx_0528_engine_v1')::text;"
            )
        )
        assert fx_claim["jobId"] == part1["jobId"], fx_claim
        _expect_error(
            lambda: query(
                "SET SESSION AUTHORIZATION fx_0528_worker;"
                f"SELECT risk.read_job_fx_tables('{part1['jobId']}','{uuid4()}');"
            ),
            "risk_job_fence",
        )
        _expect_error(
            lambda: query(
                "SET SESSION AUTHORIZATION fx_0528_worker;"
                f"SELECT risk.read_job_fx_tables('{part1['jobId']}','{fx_claim['leaseToken']}');"
            ),
            "fx_bundle_missing",
        )
        pinned_rows = json.loads(
            query(
                "BEGIN;SET LOCAL SESSION AUTHORIZATION fx_0528_worker;"
                f"SELECT risk.bind('{part1['jobId']}','{fx_claim['leaseToken']}');"
                f"SELECT risk.read_job_fx_tables('{part1['jobId']}','{fx_claim['leaseToken']}')::text;"
                "ROLLBACK;"
            ).splitlines()[-1]
        )
        assert (
            len(pinned_rows) == 1
            and pinned_rows[0]["purpose"] == "reporting_fx_v1"
            and pinned_rows[0]["code"] == "desk_fx_main"
            and pinned_rows[0]["revision"] == tbl_row["revision"]
            and len(pinned_rows[0]["entries"]) >= 4
        ), pinned_rows
        # Revoke submitter's role inside a rolled-back transaction -> risk_job_authority_changed!
        _expect_error(
            lambda: query(
                "BEGIN;"
                "UPDATE security.role_grants SET granted_to=clock_timestamp()-interval '1 second' "
                f"WHERE principal_id=(SELECT actor_id FROM risk.jobs WHERE id='{part1['jobId']}');"
                "SET LOCAL SESSION AUTHORIZATION fx_0528_worker;"
                f"SELECT risk.read_job_fx_tables('{part1['jobId']}','{fx_claim['leaseToken']}');"
                "ROLLBACK;"
            ),
            "risk_job_authority_changed",
        )
        query(
            "SET SESSION AUTHORIZATION fx_0528_worker;"
            f"SELECT risk.finish('{part1['jobId']}','{fx_claim['leaseToken']}','{{\"measure\":\"portfolio\"}}',NULL);"
        )

        # Verify SQL publication guards on fx_convert nodes: malformed fxDateBasis refused by guard_fx_convert_publication,
        # and cross-currency fx_convert with empty fxSource refused by zz_recipe_price_units!
        for bad_params, expected_err in (
            (
                {
                    "targetCurrency": "usd",
                    "targetQuantity": "test_gas_quantity",
                    "targetMultiplier": "1",
                    "fxSource": "desk_fx_main@1",
                    "fxDateBasis": "bad_basis",
                    "conversionPolicy": "fx_and_unit_exact_conversion_v1",
                },
                "recipe_fx_convert_policy",
            ),
            (
                {
                    "targetCurrency": "eur",
                    "targetQuantity": "test_gas_quantity",
                    "targetMultiplier": "1",
                    "fxSource": "",
                    "fxDateBasis": "spot",
                    "conversionPolicy": "fx_and_unit_exact_conversion_v1",
                },
                "recipe_units",
            ),
        ):
            bad_curve_id = str(uuid4())
            _runtime(
                query,
                manifest,
                f"INSERT INTO market_data.custom_curves(catalog_id,id,code) VALUES('{catalog}','{bad_curve_id}','bad_fx_{bad_curve_id[:8]}');"
                f"INSERT INTO market_data.custom_curve_versions(catalog_id,curve_id,version,generation,state,name,output_node,engine_version,layout) "
                f"VALUES('{catalog}','{bad_curve_id}',1,1,'draft','Bad FX curve','out','custom_curve_recipe_v2','{{}}'::jsonb);"
                f"INSERT INTO market_data.custom_curve_nodes(catalog_id,curve_id,version,node_id,kind,parameters) VALUES "
                f"('{catalog}','{bad_curve_id}',1,'src','source','{{}}'::jsonb),"
                f'(\'{catalog}\',\'{bad_curve_id}\',1,\'sel\',\'select\',\'{{"mode":"positions","first":"1","count":"1","binding":"each_sample"}}\'::jsonb),'
                f'(\'{catalog}\',\'{bad_curve_id}\',1,\'dt\',\'dates\',\'{{"mode":"context","sampling":"context_utc_time","corrections":"exact_context_frame_history_latest_visible"}}\'::jsonb),'
                f"('{catalog}','{bad_curve_id}',1,'smp','sample','{{}}'::jsonb),"
                f"('{catalog}','{bad_curve_id}',1,'fx','fx_convert','{_sql_json(bad_params)}'::jsonb),"
                f"('{catalog}','{bad_curve_id}',1,'out','output','{{}}'::jsonb);"
                f"INSERT INTO market_data.custom_curve_node_sources(catalog_id,curve_id,version,node_id,source_catalog_id,source_revision_id,source_curve_code) "
                f"VALUES('{catalog}','{bad_curve_id}',1,'src','{catalog}','{def_rev}','base_forward');"
                f"INSERT INTO market_data.custom_curve_edges(catalog_id,curve_id,version,node_id,port,source_node) VALUES "
                f"('{catalog}','{bad_curve_id}',1,'sel','source','src'),"
                f"('{catalog}','{bad_curve_id}',1,'smp','selection','sel'),"
                f"('{catalog}','{bad_curve_id}',1,'smp','dates','dt'),"
                f"('{catalog}','{bad_curve_id}',1,'fx','values','smp'),"
                f"('{catalog}','{bad_curve_id}',1,'out','values','fx');",
                actor="editor",
            )
            _expect_error(
                lambda cid=bad_curve_id: _runtime(
                    query,
                    manifest,
                    f"SELECT security.publish_custom_curve('{catalog}','{cid}',1,1);",
                    actor="approver",
                ),
                expected_err,
            )

        print(
            "PASS 0529 D541 populated upgrade & SQL security (D563): pre-0529 job preserved and replayed, multi-part FX mismatch refused, "
            "read_job_fx_tables lease/authority enforced, and fx_convert SQL publication & unit guards enforced",
            flush=True,
        )

        # 8. 0530 D541 populated upgrade & SQL quote_multiplier / bare-therm admission checks (D564).
        s_id_524 = retained["pre_0529_settle_id"]
        e_id_524 = retained["pre_0529_exec_id"]
        assert (
            query(
                f"SELECT trim_scale(quote_multiplier)::text||'|'||encode(fact_hash,'hex') "
                f"FROM market_data.exchange_settlement_revisions WHERE id='{s_id_524}';"
            ).strip()
            == f"1|{retained['pre_0529_settle_hash']}"
        )
        assert (
            query(
                f"SELECT trim_scale(quote_multiplier)::text||'|'||encode(fact_hash,'hex') "
                f"FROM market_data.exchange_execution_revisions WHERE id='{e_id_524}';"
            ).strip()
            == f"1|{retained['pre_0529_exec_hash']}"
        )

        # Readers expose quoteMultiplier on pre-0529 rows.
        intake_read = json.loads(
            _runtime(
                query,
                manifest,
                f"SELECT market_data.read_exchange_intake('{catalog}')::text;",
                actor="editor",
            )
        )
        pre_s_view = next(s for s in intake_read["settlements"] if s["id"] == s_id_524)
        assert pre_s_view["quoteMultiplier"] == "1", pre_s_view
        stp_read = json.loads(
            _runtime(
                query,
                manifest,
                f"SELECT market_data.read_exchange_stp('{catalog}','2021-01-15T16:00:00Z'::timestamptz,100)::text;",
                actor="editor",
            )
        )
        pre_e_view = next(e for e in stp_read["executions"] if e["id"] == e_id_524)
        assert pre_e_view["quoteMultiplier"] == "1", pre_e_view

        def _stage_settle(price_row: dict[str, Any]) -> dict[str, Any]:
            rid = str(uuid4())
            payload = {
                "receipt": {
                    "connectorId": "cme_settlement_prices",
                    "providerCode": price_row["providerCode"],
                    "provenanceKind": "OperatorRetainedFile",
                    "requestId": rid,
                    "startedAtUtc": "2021-01-15T16:00:00Z",
                    "completedAtUtc": "2021-01-15T16:00:01Z",
                    "inputSha256": "a" * 64,
                    "outputSha256": "b" * 64,
                    "documents": [],
                },
                "prices": [price_row],
            }
            return json.loads(
                _runtime(
                    query,
                    manifest,
                    f"SELECT market_data.record_exchange_settlement_batch('{catalog}','{rid}','{_sql_json(payload)}'::jsonb)::text;",
                    actor="editor",
                )
            )

        def _stage_exec(exec_row: dict[str, Any]) -> dict[str, Any]:
            rid = str(uuid4())
            payload = {
                "receipt": {
                    "connectorId": "cme_stp_fixml",
                    "providerCode": exec_row["providerCode"],
                    "provenanceKind": "OperatorRetainedFile",
                    "requestId": rid,
                    "startedAtUtc": "2021-01-15T16:00:00Z",
                    "completedAtUtc": "2021-01-15T16:00:01Z",
                    "inputSha256": "c" * 64,
                    "outputSha256": "d" * 64,
                    "documents": [],
                },
                "executions": [exec_row],
            }
            return json.loads(
                _runtime(
                    query,
                    manifest,
                    f"SELECT market_data.record_exchange_execution_batch('{catalog}','{rid}','{_sql_json(payload)}'::jsonb)::text;",
                    actor="editor",
                )
            )

        # D238 compatibility: re-importing pre-0529 rows with quoteMultiplier="1" is a no-op; "0.01" raises conflict!
        s_noop = _stage_settle(
            {**retained["pre_0529_settle_price"], "quoteMultiplier": "1"}
        )
        assert s_noop["insertedCount"] == 0 and s_noop["duplicateCount"] == 1, s_noop
        _expect_error(
            lambda: _stage_settle(
                {**retained["pre_0529_settle_price"], "quoteMultiplier": "0.01"}
            ),
            "exchange_settlement_conflict",
        )
        e_noop = _stage_exec({**retained["pre_0529_exec"], "quoteMultiplier": "1"})
        assert e_noop["insertedCount"] == 0 and e_noop["duplicateCount"] == 1, e_noop
        _expect_error(
            lambda: _stage_exec(
                {**retained["pre_0529_exec"], "quoteMultiplier": "0.01"}
            ),
            "exchange_execution_conflict",
        )

        # Bare "therm", missing quoteMultiplier, and non-positive quoteMultiplier refused in SQL!
        for bad_row in (
            {
                **retained["pre_0529_settle_price"],
                "contractCode": "BAD_THERM",
                "quoteUnitCode": "therm",
                "quoteMultiplier": "0.01",
            },
            {**retained["pre_0529_settle_price"], "contractCode": "BAD_NOMULT"},
            {
                **retained["pre_0529_settle_price"],
                "contractCode": "BAD_ZERO",
                "quoteMultiplier": "0",
            },
        ):
            _expect_error(lambda r=bad_row: _stage_settle(r), "exchange_intake_input")

        # Post-0529 UK NBP 0.01 settlement promotes onto uk_nbp_pence (multiplier=0.01), while multiplier=1 is refused!
        nbp_series_id = "90000000-0000-0000-0000-000000000999"
        nbp_s_001 = _stage_settle(
            {
                **retained["pre_0529_settle_price"],
                "providerCode": "ICE_EU",
                "exchangeCode": "IFEU",
                "productCode": "SYN_NBP",
                "contractCode": "SYN_NBP_001",
                "price": "82.50",
                "currencyCode": "GBP",
                "quoteUnitCode": "MMBtu",
                "quoteMultiplier": "0.01",
            }
        )
        nbp_s_1 = _stage_settle(
            {
                **retained["pre_0529_settle_price"],
                "providerCode": "ICE_EU",
                "exchangeCode": "IFEU",
                "productCode": "SYN_NBP",
                "contractCode": "SYN_NBP_MAJOR",
                "price": "0.825",
                "currencyCode": "GBP",
                "quoteUnitCode": "MMBtu",
                "quoteMultiplier": "1",
            }
        )
        assert nbp_s_001["insertedCount"] == 1 and nbp_s_1["insertedCount"] == 1

        def _save_map(contract_code: str) -> str:
            rid = str(uuid4())
            mbody = {
                "expectedRevision": 0,
                "providerCode": "ICE_EU",
                "exchangeCode": "IFEU",
                "productCode": "SYN_NBP",
                "contractCode": contract_code,
                "maturityPeriod": "2021-02",
                "instrumentKind": "Future",
                "optionRight": None,
                "strikePrice": None,
                "definitionRevisionId": def_rev,
                "seriesId": nbp_series_id,
                "sourceCode": "fixture",
            }
            return json.loads(
                _runtime(
                    query,
                    manifest,
                    f"SELECT market_data.save_exchange_contract_mapping('{catalog}','{rid}','{_sql_json(mbody)}'::jsonb)::text;",
                    actor="editor",
                )
            )["id"]

        map_001 = _save_map("SYN_NBP_001")
        map_major = _save_map("SYN_NBP_MAJOR")
        promo_001 = json.loads(
            _runtime(
                query,
                manifest,
                f"SELECT market_data.promote_exchange_settlement('{catalog}','{uuid4()}',"
                f"'{_sql_json({'stagedSettlementId': nbp_s_001['settlementIds'][0], 'mappingId': map_001, 'observedAtUtc': '2021-01-15T16:00:00Z'})}'::jsonb)::text;",
                actor="editor",
            )
        )
        assert promo_001["observationId"], promo_001
        _expect_error(
            lambda: _runtime(
                query,
                manifest,
                f"SELECT market_data.promote_exchange_settlement('{catalog}','{uuid4()}',"
                f"'{_sql_json({'stagedSettlementId': nbp_s_1['settlementIds'][0], 'mappingId': map_major, 'observedAtUtc': '2021-01-15T16:00:00Z'})}'::jsonb)::text;",
                actor="editor",
            ),
            "exchange_promote_unit",
        )
        print(
            "PASS 0530 D541 populated upgrade & SQL quote_multiplier admission (D564): pre-0530 rows backfilled to 1 with D238 compatibility, "
            "bare therm/non-positive multiplier refused, 0.01 NBP promoted cleanly and multiplier mismatch refused",
            flush=True,
        )

        # 0531 (D565): FX instruments, D542 ledger/view isolation, D516 cross-book canonical reuse, D238 replay & conflict, instrument_fx_v1 pinning.
        ledger_meta = query(
            "SELECT c.relrowsecurity::text || '|' || c.relforcerowsecurity::text || '|' || v.relkind::text "
            "FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace "
            "JOIN pg_class v ON v.relname='fx_trade_revisions' "
            "JOIN pg_namespace vn ON vn.oid=v.relnamespace "
            "WHERE n.nspname='trading_ledger' AND c.relname='fx_trade_revisions' AND vn.nspname='trading';"
        )
        assert ledger_meta == "true|true|v", ledger_meta

        owner_id = _runtime(
            query,
            manifest,
            f"SELECT security.fx_trade_owner('{catalog}');",
            actor="trader",
        )
        book_a = "d1000000-0000-0000-0000-000000000001"
        book_b = "d1000000-0000-0000-0000-000000000002"
        snap_525 = str(uuid4())
        op_fwd1 = str(uuid4())
        tr_fwd1 = str(uuid4())
        inst_fwd1 = str(uuid4())
        fwd1_terms = {
            "instrumentKind": "fx_forward",
            "referenceCatalogId": ref_cat,
            "referenceRevisionId": ref_rev,
            "baseCurrency": "eur",
            "quoteCurrency": "usd",
            "valuationCurrency": "usd",
            "valuationPolicy": "fx_two_curve_spot_pv_v1",
            "direction": "buy_base",
            "baseNotional": "1000000",
            "nearValueDate": "2021-06-18",
            "nearRate": "1.2",
            "farValueDate": None,
            "farRate": None,
            "farBaseNotional": None,
            "farBaseRatioNum": None,
            "farBaseRatioDen": None,
            "discounting": False,
        }
        fwd1_req = {
            "context": {
                "snapshotId": snap_525,
                "convention": "fx_trade_v1",
                "knowledgeMode": "current",
                "contextId": None,
            },
            "operationId": op_fwd1,
            "tradeId": tr_fwd1,
            "ownerId": owner_id,
            "bookId": book_a,
            "tradeDate": "2020-12-18",
            **trade_booking(),
            "terms": fwd1_terms,
        }
        fx_rec1 = json.loads(
            _runtime(
                query,
                manifest,
                f"SELECT security.book_fx_trade('{catalog}','{_sql_json(fwd1_req)}'::jsonb,"
                f"'{_sql_json({'instrumentId': inst_fwd1})}'::jsonb,'{BOOKED_AT}')::text;",
                actor="trader",
            )
        )
        assert fx_rec1["changed"] is True and fx_rec1["instrumentId"] == inst_fwd1, (
            fx_rec1
        )

        # D238 exact replay and conflict detection.
        fx_replay = json.loads(
            _runtime(
                query,
                manifest,
                f"SELECT security.fx_trade_booking_replay('{catalog}','{_sql_json(fwd1_req)}'::jsonb)::text;",
                actor="trader",
            )
        )
        assert fx_replay == fx_rec1, fx_replay
        _expect_error(
            lambda: _runtime(
                query,
                manifest,
                f"SELECT security.book_fx_trade('{catalog}','{_sql_json({**fwd1_req, 'terms': {**fwd1_terms, 'baseNotional': '2000000'}})}'::jsonb,"
                f"'{_sql_json({'instrumentId': str(uuid4())})}'::jsonb,'{BOOKED_AT}')::text;",
                actor="trader",
            ),
            "fx_trade_request_conflict",
        )
        _expect_error(
            lambda: _runtime(
                query,
                manifest,
                f"SELECT security.book_fx_trade('{catalog}','{_sql_json({**fwd1_req, 'operationId': str(uuid4()), 'terms': {**fwd1_terms, 'baseNotional': '2000000'}})}'::jsonb,"
                f"'{_sql_json({'instrumentId': str(uuid4())})}'::jsonb,'{BOOKED_AT}')::text;",
                actor="trader",
            ),
            "fx_trade_revision_conflict",
        )

        # D516 cross-book canonical deduplication: Book B books opposite direction & different notional on identical canonical economics.
        fwd2_req = {
            **fwd1_req,
            "operationId": str(uuid4()),
            "tradeId": str(uuid4()),
            "bookId": book_b,
            "terms": {
                **fwd1_terms,
                "direction": "sell_base",
                "baseNotional": "400000",
            },
        }
        fx_rec2 = json.loads(
            _runtime(
                query,
                manifest,
                f"SELECT security.book_fx_trade('{catalog}','{_sql_json(fwd2_req)}'::jsonb,"
                f"'{_sql_json({'instrumentId': str(uuid4())})}'::jsonb,'{BOOKED_AT}')::text;",
                actor="trader",
            )
        )
        assert fx_rec2["changed"] is True, fx_rec2
        assert fx_rec2["instrumentId"] == fx_rec1["instrumentId"], (fx_rec1, fx_rec2)
        assert fx_rec2["bindingId"] != fx_rec1["bindingId"], (fx_rec1, fx_rec2)

        # H1 regression: backdated booking (earlier at_time) with identical canonical economics reuses same instrumentId cleanly.
        fwd_backdated_req = {
            **fwd2_req,
            "operationId": str(uuid4()),
            "tradeId": str(uuid4()),
            "tradeDate": "2020-12-17",
        }
        fx_rec_backdated = json.loads(
            _runtime(
                query,
                manifest,
                f"SELECT security.book_fx_trade('{catalog}','{_sql_json(fwd_backdated_req)}'::jsonb,"
                f"'{_sql_json({'instrumentId': inst_fwd1})}'::jsonb,'2020-12-17T16:00:00Z')::text;",
                actor="trader",
            )
        )
        assert fx_rec_backdated["instrumentId"] == fx_rec1["instrumentId"], (
            fx_rec1,
            fx_rec_backdated,
        )
        assert fx_rec_backdated["bindingId"] != fx_rec1["bindingId"], (
            fx_rec1,
            fx_rec_backdated,
        )

        # Uneven FX Swap (ratio 3/2) books cleanly; unauthorized viewer refused.
        swap_req = {
            **fwd1_req,
            "operationId": str(uuid4()),
            "tradeId": str(uuid4()),
            "bookId": book_a,
            "terms": {
                **fwd1_terms,
                "instrumentKind": "fx_swap",
                "nearValueDate": "2021-02-18",
                "nearRate": "1.24",
                "farValueDate": "2021-06-18",
                "farRate": "1.22",
                "farBaseNotional": "1500000",
                "farBaseRatioNum": "3",
                "farBaseRatioDen": "2",
            },
        }
        fx_rec3 = json.loads(
            _runtime(
                query,
                manifest,
                f"SELECT security.book_fx_trade('{catalog}','{_sql_json(swap_req)}'::jsonb,"
                f"'{_sql_json({'instrumentId': str(uuid4())})}'::jsonb,'{BOOKED_AT}')::text;",
                actor="trader",
            )
        )
        assert fx_rec3["changed"] is True, fx_rec3
        _expect_error(
            lambda: _runtime(
                query,
                manifest,
                f"SELECT security.book_fx_trade('{catalog}','{_sql_json({**swap_req, 'operationId': str(uuid4()), 'tradeId': str(uuid4())})}'::jsonb,"
                f"'{_sql_json({'instrumentId': str(uuid4())})}'::jsonb,'{BOOKED_AT}')::text;",
                actor="viewer",
            ),
            "fx_trade_denied",
        )

        # Verify job_fx_tables constraint admits instrument_fx_v1.
        purpose_def = query(
            "SELECT pg_get_constraintdef(oid) FROM pg_constraint "
            "WHERE conname='job_fx_tables_purpose_check' AND conrelid='risk.job_fx_tables'::regclass;"
        )
        assert "instrument_fx_v1" in purpose_def, purpose_def
        print(
            "PASS 0531 D541 populated upgrade & FX instruments SQL (D565): D542 ledger+view isolation, "
            "D516 cross-book shared instrumentId with distinct bindingIds, uneven 3/2 FX swap, D238 replay/conflict, "
            "unauthorized viewer refusal, and instrument_fx_v1 constraint",
            flush=True,
        )

    # Check the upgrade as 0531 leaves it. A later control-plane migration advances
    # the security generation, which by design refuses the risk job queued before it.
    main(
        checks=after,
        before_migration=before_with_0528,
        fixture_factory=lambda _root: ("", "", "", {}),
        through_migration="0531",
    )


if __name__ == "__main__":
    qualification()
