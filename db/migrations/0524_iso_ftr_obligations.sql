-- Slice 2: ISO FTR / CRR / TCR / TCC Obligations, participant accounts, bulk auction
-- award staging/booking, native participant-hour congestion funding, separate period
-- excess allocations, and acquisition invoice payment state (D559).
-- Current consumers: IsoFtrStore, IsoFtrPositions, IsoFtrPortfolio, IsoFtrBlotter,
-- IsoFtrRoutes, web/src/ftr-obligation-view.ts, web/src/iso-markets-view.ts, and
-- tools/check_iso_ftr.py.
BEGIN;
SET LOCAL search_path=pg_catalog;
SET LOCAL lock_timeout='5s';
SELECT 1 FROM security.epoch WHERE id=true FOR UPDATE;
SELECT pg_advisory_xact_lock(730849102);

-- Register blotter_new_ftr and blotter_iso_ftr in assistant prompt-page admission only.
-- No assistant read tool, navigation target, or write grant is added.
DO $pages$
DECLARE definition text;marker text:='''iso_auctions''';
BEGIN
 SELECT pg_get_functiondef(p.oid) INTO STRICT definition FROM pg_proc p WHERE p.oid='assistant.is_prompt_page(text)'::regprocedure
  AND encode(sha256(convert_to(pg_get_functiondef(p.oid),'UTF8')),'hex')='54117fabd992480d6b384105874aed43b7ada45bc3ca4451362934c97ba98cf6'
  AND pg_get_userbyid(p.proowner)='openetrm_security_owner'
  AND NOT p.prosecdef AND p.provolatile='i' AND p.prokind='f' AND p.proparallel='u' AND NOT p.proisstrict AND NOT p.proleakproof AND NOT p.proretset
  AND p.provariadic=0 AND p.proargmodes IS NULL AND p.proargnames=ARRAY['page'] AND p.prorettype='boolean'::regtype
  AND p.prolang=(SELECT oid FROM pg_language WHERE lanname='sql') AND p.proconfig=ARRAY['search_path=pg_catalog']
  AND p.proacl='{openetrm_security_owner=X/openetrm_security_owner}'::aclitem[];
 IF (length(definition)-length(replace(definition,marker,'')))/length(marker)<>1
  OR definition LIKE '%''blotter_new_ftr''%' OR definition LIKE '%''blotter_iso_ftr''%'
 THEN RAISE EXCEPTION 'iso_ftr_upgrade: unexpected helper assistant.is_prompt_page(text)';END IF;
 EXECUTE replace(definition,marker,marker||',''blotter_new_ftr'',''blotter_iso_ftr''');
EXCEPTION WHEN no_data_found THEN RAISE EXCEPTION 'iso_ftr_upgrade: unexpected helper assistant.is_prompt_page(text)';
END$pages$;

-- 1. Participant ISO accounts (shared across Slices 2-7 for FTR funding, virtuals, statements, capacity, physical)
CREATE TABLE settlement_data.iso_accounts(
 catalog_id uuid NOT NULL,
 id uuid NOT NULL,
 iso_reference_catalog_id uuid NOT NULL,
 iso_reference_revision_id uuid NOT NULL,
 iso_market_code ref_data.code NOT NULL,
 legal_entity_id uuid NOT NULL,
 legal_entity_revision integer NOT NULL CHECK(legal_entity_revision>=1),
 external_account_id text NOT NULL CHECK(external_account_id=btrim(external_account_id) AND length(external_account_id) BETWEEN 1 AND 80),
 display_name text NOT NULL CHECK(display_name=btrim(display_name) AND length(display_name) BETWEEN 1 AND 160),
 account_role text NOT NULL CHECK(account_role IN('ftr_participant','virtual_trader','generator','lse','qse','scheduling_coordinator')),
 effective_from date NOT NULL CHECK(effective_from BETWEEN DATE '2000-01-01' AND DATE '2100-01-01'),
 effective_to date CHECK(effective_to IS NULL OR(effective_to>effective_from AND effective_to<=DATE '2100-01-01')),
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 publication_order integer NOT NULL,
 fact_hash bytea NOT NULL,
 PRIMARY KEY(catalog_id,id),
 UNIQUE(catalog_id,id,iso_market_code),
 UNIQUE(catalog_id,iso_market_code,external_account_id),
 FOREIGN KEY(catalog_id) REFERENCES market_data.catalogs(id),
 FOREIGN KEY(iso_reference_catalog_id,iso_reference_revision_id,iso_market_code) REFERENCES ref_data.iso_markets(catalog_id,revision_id,code),
 FOREIGN KEY(catalog_id,legal_entity_id,legal_entity_revision) REFERENCES trading.legal_entities(catalog_id,id,revision),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);

-- 2. Explicit external ISO account -> book & clearing counterparty mapping for bulk auction award intake
CREATE TABLE trading.iso_ftr_account_book_mappings(
 catalog_id uuid NOT NULL,
 id uuid NOT NULL,
 iso_account_id uuid NOT NULL,
 book_id uuid NOT NULL,
 counterparty_id uuid NOT NULL,
 counterparty_revision integer NOT NULL CHECK(counterparty_revision>=1),
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 publication_order integer NOT NULL,
 fact_hash bytea NOT NULL,
 PRIMARY KEY(catalog_id,id),
 UNIQUE(catalog_id,iso_account_id,book_id,counterparty_id,counterparty_revision),
 FOREIGN KEY(catalog_id,iso_account_id) REFERENCES settlement_data.iso_accounts(catalog_id,id),
 FOREIGN KEY(catalog_id,book_id) REFERENCES trading.books(catalog_id,id),
 FOREIGN KEY(catalog_id,counterparty_id,counterparty_revision) REFERENCES trading.counterparties(catalog_id,id,revision),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);

-- 3. D516 deduplicated economic Sides (IsoNodeCongestionSide, IsoPathCongestionSide, IsoFtrAcquisitionSide)
CREATE TABLE trading.iso_ftr_sides(
 catalog_id uuid NOT NULL,
 id uuid NOT NULL,
 side_kind text NOT NULL CHECK(side_kind IN('node_congestion','path_congestion','acquisition_cost')),
 iso_reference_catalog_id uuid NOT NULL,
 iso_reference_revision_id uuid NOT NULL,
 iso_market_code ref_data.code NOT NULL,
 economic_version text NOT NULL CHECK(economic_version=btrim(economic_version) AND length(economic_version) BETWEEN 1 AND 80),
 economic_hash bytea NOT NULL,
 economic_canonical text NOT NULL CHECK(length(economic_canonical) BETWEEN 2 AND 131072),
 terms jsonb NOT NULL,
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 publication_order integer NOT NULL,
 PRIMARY KEY(catalog_id,id),
 UNIQUE(catalog_id,id,side_kind),
 FOREIGN KEY(catalog_id) REFERENCES market_data.catalogs(id),
 FOREIGN KEY(iso_reference_catalog_id,iso_reference_revision_id,iso_market_code) REFERENCES ref_data.iso_markets(catalog_id,revision_id,code),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
CREATE INDEX iso_ftr_sides_hash_idx ON trading.iso_ftr_sides(catalog_id,side_kind,economic_hash);

-- 4. D516 deduplicated economic Instruments (IsoTransmissionRightInstrument)
CREATE TABLE trading.iso_ftr_instruments(
 catalog_id uuid NOT NULL,
 instrument_id uuid NOT NULL,
 iso_reference_catalog_id uuid NOT NULL,
 iso_reference_revision_id uuid NOT NULL,
 iso_market_code ref_data.code NOT NULL,
 definition_revision_id uuid NOT NULL,
 source_node_id uuid NOT NULL,
 sink_node_id uuid NOT NULL,
 tou_class_id uuid NOT NULL,
 tou_class_code text NOT NULL CHECK(tou_class_code=btrim(tou_class_code) AND length(tou_class_code) BETWEEN 1 AND 64),
 delivery_from date NOT NULL CHECK(delivery_from BETWEEN DATE '2000-01-01' AND DATE '2100-01-01'),
 delivery_to date NOT NULL CHECK(delivery_to>delivery_from AND delivery_to<=DATE '2100-01-01'),
 valuation_policy text NOT NULL CHECK(valuation_policy IN('nodal_congestion_curve_v1','mark_to_auction_nodal_v1','path_spread_curve_v1')),
 billing_schedule_policy text NOT NULL CHECK(billing_schedule_policy IN('upfront_auction_invoice_v1','pro_rata_monthly_installment_v1','pro_rata_daily_installment_v1','secondary_bilateral_v1')),
 price_unit_basis text NOT NULL CHECK(price_unit_basis IN('per_mw_hour','per_mw_period','per_mw_calendar_day')),
 acquisition_price ref_data.exact_number NOT NULL,
 total_per_mw_price ref_data.exact_number NOT NULL,
 currency_code ref_data.code NOT NULL,
 economic_version text NOT NULL CHECK(economic_version=btrim(economic_version) AND length(economic_version) BETWEEN 1 AND 80),
 economic_hash bytea NOT NULL,
 economic_canonical text NOT NULL CHECK(length(economic_canonical) BETWEEN 2 AND 262144),
 terms jsonb NOT NULL,
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 publication_order integer NOT NULL,
 PRIMARY KEY(catalog_id,instrument_id),
 CHECK(source_node_id<>sink_node_id),
 FOREIGN KEY(catalog_id,instrument_id) REFERENCES trading.instruments(catalog_id,id),
 FOREIGN KEY(iso_reference_catalog_id,iso_reference_revision_id,iso_market_code) REFERENCES ref_data.iso_markets(catalog_id,revision_id,code),
 FOREIGN KEY(catalog_id,definition_revision_id) REFERENCES market_data.revisions(catalog_id,id),
 FOREIGN KEY(catalog_id,source_node_id,iso_market_code) REFERENCES market_data.iso_pricing_nodes(catalog_id,id,iso_market_code),
 FOREIGN KEY(catalog_id,sink_node_id,iso_market_code) REFERENCES market_data.iso_pricing_nodes(catalog_id,id,iso_market_code),
 FOREIGN KEY(catalog_id,tou_class_id) REFERENCES market_data.iso_market_tou_classes(catalog_id,id),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
CREATE INDEX iso_ftr_instruments_hash_idx ON trading.iso_ftr_instruments(catalog_id,economic_hash);

-- 5. Ordered signed Side memberships per FTR obligation instrument
CREATE TABLE trading.iso_ftr_memberships(
 catalog_id uuid NOT NULL,
 instrument_id uuid NOT NULL,
 slot integer NOT NULL CHECK(slot BETWEEN 0 AND 2),
 side_id uuid NOT NULL,
 side_kind text NOT NULL CHECK(side_kind IN('node_congestion','path_congestion','acquisition_cost')),
 coefficient ref_data.exact_number NOT NULL CHECK(coefficient IN(-1,1)),
 role text NOT NULL CHECK(role IN('sink_congestion','source_congestion','path_congestion','acquisition_cost')),
 PRIMARY KEY(catalog_id,instrument_id,slot),
 FOREIGN KEY(catalog_id,instrument_id) REFERENCES trading.iso_ftr_instruments(catalog_id,instrument_id),
 FOREIGN KEY(catalog_id,side_id,side_kind) REFERENCES trading.iso_ftr_sides(catalog_id,id,side_kind)
);

-- 6. Official FTR obligation trade revisions (D542 official FK to trading_ledger.trades)
CREATE TABLE trading.iso_ftr_trade_revisions(
 catalog_id uuid NOT NULL,
 trade_id uuid NOT NULL,
 revision integer NOT NULL CHECK(revision>=1),
 official boolean NOT NULL DEFAULT true CHECK(official),
 binding_id uuid NOT NULL,
 instrument_id uuid NOT NULL,
 book_id uuid NOT NULL,
 definition_revision_id uuid NOT NULL,
 iso_account_id uuid NOT NULL,
 mw_quantity ref_data.exact_number NOT NULL CHECK(mw_quantity<>0),
 acquisition_kind text NOT NULL CHECK(acquisition_kind IN('primary_auction','arr_self_schedule_zero_cost','secondary_transfer')),
 entitlement_settlement_basis text,
 pinned_entitlement_trade_id uuid,
 auction_id uuid,
 external_award_id text CHECK(external_award_id IS NULL OR(external_award_id=btrim(external_award_id) AND length(external_award_id) BETWEEN 1 AND 80)),
 trade_date date NOT NULL CHECK(trade_date BETWEEN DATE '2000-01-01' AND DATE '2100-01-01'),
 legal_entity_id uuid NOT NULL,
 legal_entity_revision integer NOT NULL CHECK(legal_entity_revision>=1),
 counterparty_id uuid NOT NULL,
 counterparty_revision integer NOT NULL CHECK(counterparty_revision>=1),
 executed_at ref_data.instant NOT NULL,
 booking_facts jsonb NOT NULL,
 memo text CHECK(memo IS NULL OR(memo=btrim(memo) AND length(memo) BETWEEN 1 AND 500)),
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 publication_order integer NOT NULL,
 effective_at ref_data.instant NOT NULL,
 PRIMARY KEY(catalog_id,trade_id,revision),
 UNIQUE(catalog_id,binding_id),
 CHECK(acquisition_kind NOT IN('primary_auction','arr_self_schedule_zero_cost') OR mw_quantity>0),
 CHECK((acquisition_kind='secondary_transfer' AND entitlement_settlement_basis IN('gross_target_allocation_v1','iso_funded_passthrough_v1'))
    OR (acquisition_kind<>'secondary_transfer' AND entitlement_settlement_basis IS NULL)),
 CHECK((entitlement_settlement_basis='iso_funded_passthrough_v1' AND pinned_entitlement_trade_id IS NOT NULL)
    OR (coalesce(entitlement_settlement_basis,'')<>'iso_funded_passthrough_v1' AND pinned_entitlement_trade_id IS NULL)),
 FOREIGN KEY(catalog_id,trade_id,official) REFERENCES trading_ledger.trades(catalog_id,id,official),
 FOREIGN KEY(catalog_id,instrument_id) REFERENCES trading.iso_ftr_instruments(catalog_id,instrument_id),
 FOREIGN KEY(catalog_id,book_id) REFERENCES trading.books(catalog_id,id),
 FOREIGN KEY(catalog_id,definition_revision_id) REFERENCES market_data.revisions(catalog_id,id),
 FOREIGN KEY(catalog_id,iso_account_id) REFERENCES settlement_data.iso_accounts(catalog_id,id),
 FOREIGN KEY(catalog_id,auction_id) REFERENCES market_data.iso_auctions(catalog_id,id),
 FOREIGN KEY(catalog_id,legal_entity_id,legal_entity_revision) REFERENCES trading.legal_entities(catalog_id,id,revision),
 FOREIGN KEY(catalog_id,counterparty_id,counterparty_revision) REFERENCES trading.counterparties(catalog_id,id,revision),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
CREATE INDEX iso_ftr_trade_revisions_account_idx ON trading.iso_ftr_trade_revisions(catalog_id,iso_account_id,trade_id);
CREATE INDEX iso_ftr_trade_revisions_book_idx ON trading.iso_ftr_trade_revisions(catalog_id,book_id,trade_id);

-- 7. Staged bulk auction award intake batches, rows, and 1:1 atomic reviewed booking receipts
CREATE TABLE trading.iso_ftr_award_intake_batches(
 catalog_id uuid NOT NULL,
 id uuid NOT NULL,
 iso_market_code ref_data.code NOT NULL,
 auction_id uuid NOT NULL,
 provenance_kind text NOT NULL CHECK(provenance_kind IN('OfficialIsoApi','OperatorRetainedFile','SyntheticFixture')),
 document_sha256 text NOT NULL CHECK(document_sha256 ~ '^[0-9a-f]{64}$'),
 row_count integer NOT NULL CHECK(row_count BETWEEN 1 AND 5000),
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 publication_order integer NOT NULL,
 PRIMARY KEY(catalog_id,id),
 FOREIGN KEY(catalog_id,auction_id) REFERENCES market_data.iso_auctions(catalog_id,id),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);

CREATE TABLE trading.iso_ftr_award_intake_rows(
 catalog_id uuid NOT NULL,
 id uuid NOT NULL,
 batch_id uuid NOT NULL,
 iso_market_code ref_data.code NOT NULL,
 iso_account_id uuid NOT NULL,
 auction_id uuid NOT NULL,
 external_award_id text NOT NULL CHECK(external_award_id=btrim(external_award_id) AND length(external_award_id) BETWEEN 1 AND 80),
 source_node_id uuid NOT NULL,
 sink_node_id uuid NOT NULL,
 tou_class_id uuid NOT NULL,
 tou_class_code text NOT NULL CHECK(tou_class_code=btrim(tou_class_code) AND length(tou_class_code) BETWEEN 1 AND 64),
 delivery_from date NOT NULL,
 delivery_to date NOT NULL CHECK(delivery_to>delivery_from),
 mw_quantity ref_data.exact_number NOT NULL CHECK(mw_quantity>0),
 clearing_price ref_data.exact_number NOT NULL,
 price_unit_basis text NOT NULL CHECK(price_unit_basis IN('per_mw_hour','per_mw_period','per_mw_calendar_day')),
 billing_schedule_policy text NOT NULL CHECK(billing_schedule_policy IN('upfront_auction_invoice_v1','pro_rata_monthly_installment_v1','pro_rata_daily_installment_v1')),
 valuation_policy text NOT NULL CHECK(valuation_policy IN('nodal_congestion_curve_v1','mark_to_auction_nodal_v1','path_spread_curve_v1')),
 acquisition_kind text NOT NULL CHECK(acquisition_kind IN('primary_auction','arr_self_schedule_zero_cost')),
 currency_code ref_data.code NOT NULL,
 payload jsonb NOT NULL,
 fact_hash bytea NOT NULL,
 publication_order integer NOT NULL,
 PRIMARY KEY(catalog_id,id),
 UNIQUE(catalog_id,iso_account_id,auction_id,external_award_id),
 CHECK(source_node_id<>sink_node_id),
 CHECK(acquisition_kind<>'arr_self_schedule_zero_cost' OR clearing_price=0),
 FOREIGN KEY(catalog_id,batch_id) REFERENCES trading.iso_ftr_award_intake_batches(catalog_id,id),
 FOREIGN KEY(catalog_id,iso_account_id,iso_market_code) REFERENCES settlement_data.iso_accounts(catalog_id,id,iso_market_code),
 FOREIGN KEY(catalog_id,auction_id) REFERENCES market_data.iso_auctions(catalog_id,id),
 FOREIGN KEY(catalog_id,source_node_id,iso_market_code) REFERENCES market_data.iso_pricing_nodes(catalog_id,id,iso_market_code),
 FOREIGN KEY(catalog_id,sink_node_id,iso_market_code) REFERENCES market_data.iso_pricing_nodes(catalog_id,id,iso_market_code),
 FOREIGN KEY(catalog_id,tou_class_id) REFERENCES market_data.iso_market_tou_classes(catalog_id,id),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);

CREATE TABLE trading.iso_ftr_award_bookings(
 catalog_id uuid NOT NULL,
 id uuid NOT NULL,
 staged_row_id uuid NOT NULL,
 account_mapping_id uuid NOT NULL,
 trade_id uuid NOT NULL,
 official boolean NOT NULL DEFAULT true CHECK(official),
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 publication_order integer NOT NULL,
 PRIMARY KEY(catalog_id,id),
 UNIQUE(catalog_id,staged_row_id),
 UNIQUE(catalog_id,trade_id),
 FOREIGN KEY(catalog_id,staged_row_id) REFERENCES trading.iso_ftr_award_intake_rows(catalog_id,id),
 FOREIGN KEY(catalog_id,account_mapping_id) REFERENCES trading.iso_ftr_account_book_mappings(catalog_id,id),
 FOREIGN KEY(catalog_id,trade_id,official) REFERENCES trading_ledger.trades(catalog_id,id,official),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);

-- 8. Certified ISO hourly congestion funding ratios (0 <= num/den <= 1)
CREATE TABLE settlement_data.iso_ftr_hourly_funding_factors(
 catalog_id uuid NOT NULL,
 id uuid NOT NULL,
 iso_reference_catalog_id uuid NOT NULL,
 iso_reference_revision_id uuid NOT NULL,
 iso_market_code ref_data.code NOT NULL,
 hour_start_utc ref_data.instant NOT NULL,
 hour_end_utc ref_data.instant NOT NULL,
 funding_numerator bigint NOT NULL CHECK(funding_numerator>=0),
 funding_denominator bigint NOT NULL CHECK(funding_denominator>0 AND funding_numerator<=funding_denominator),
 revision_number integer NOT NULL CHECK(revision_number>=1),
 provenance_kind text NOT NULL CHECK(provenance_kind IN('OfficialIsoApi','OperatorRetainedFile','SyntheticFixture')),
 document_sha256 text NOT NULL CHECK(document_sha256 ~ '^[0-9a-f]{64}$'),
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 publication_order integer NOT NULL,
 fact_hash bytea NOT NULL,
 PRIMARY KEY(catalog_id,id),
 UNIQUE(catalog_id,iso_market_code,hour_start_utc,revision_number),
 CHECK(hour_end_utc-hour_start_utc=interval '1 hour'),
 FOREIGN KEY(catalog_id) REFERENCES market_data.catalogs(id),
 FOREIGN KEY(iso_reference_catalog_id,iso_reference_revision_id,iso_market_code) REFERENCES ref_data.iso_markets(catalog_id,revision_id,code),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);

-- 9. Native participant-account operating-hour funding determinations + per-trade contractual target breakdown
CREATE TABLE settlement_data.iso_ftr_account_hour_determinations(
 catalog_id uuid NOT NULL,
 id uuid NOT NULL,
 iso_account_id uuid NOT NULL,
 iso_market_code ref_data.code NOT NULL,
 hour_start_utc ref_data.instant NOT NULL,
 hour_end_utc ref_data.instant NOT NULL,
 funding_factor_id uuid NOT NULL,
 currency_code ref_data.code NOT NULL,
 gross_positive_num numeric NOT NULL CHECK(scale(gross_positive_num)=0),
 gross_positive_den numeric NOT NULL CHECK(gross_positive_den>0 AND scale(gross_positive_den)=0),
 gross_negative_num numeric NOT NULL CHECK(scale(gross_negative_num)=0),
 gross_negative_den numeric NOT NULL CHECK(gross_negative_den>0 AND scale(gross_negative_den)=0),
 net_target_num numeric NOT NULL CHECK(scale(net_target_num)=0),
 net_target_den numeric NOT NULL CHECK(net_target_den>0 AND scale(net_target_den)=0),
 funded_num numeric NOT NULL CHECK(scale(funded_num)=0),
 funded_den numeric NOT NULL CHECK(funded_den>0 AND scale(funded_den)=0),
 shortfall_num numeric NOT NULL CHECK(scale(shortfall_num)=0),
 shortfall_den numeric NOT NULL CHECK(shortfall_den>0 AND scale(shortfall_den)=0),
 attribution_policy text CHECK(attribution_policy IS NULL OR attribution_policy='pro_rata_positive_targets_v1'),
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 publication_order integer NOT NULL,
 fact_hash bytea NOT NULL,
 PRIMARY KEY(catalog_id,id),
 CHECK(hour_end_utc-hour_start_utc=interval '1 hour'),
 FOREIGN KEY(catalog_id,iso_account_id,iso_market_code) REFERENCES settlement_data.iso_accounts(catalog_id,id,iso_market_code),
 FOREIGN KEY(catalog_id,funding_factor_id) REFERENCES settlement_data.iso_ftr_hourly_funding_factors(catalog_id,id),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
CREATE INDEX iso_ftr_acct_hour_det_idx ON settlement_data.iso_ftr_account_hour_determinations(catalog_id,iso_account_id,hour_start_utc,publication_order DESC);
CREATE UNIQUE INDEX iso_ftr_acct_hour_det_uk ON settlement_data.iso_ftr_account_hour_determinations(catalog_id,iso_account_id,hour_start_utc,funding_factor_id,coalesce(attribution_policy,''));

CREATE TABLE settlement_data.iso_ftr_trade_target_determinations(
 catalog_id uuid NOT NULL,
 determination_id uuid NOT NULL,
 binding_id uuid NOT NULL,
 trade_id uuid NOT NULL,
 official boolean NOT NULL DEFAULT true CHECK(official),
 source_node_id uuid NOT NULL,
 sink_node_id uuid NOT NULL,
 mw_quantity ref_data.exact_number NOT NULL CHECK(mw_quantity>0),
 unit_payoff_num numeric NOT NULL CHECK(scale(unit_payoff_num)=0),
 unit_payoff_den numeric NOT NULL CHECK(unit_payoff_den>0 AND scale(unit_payoff_den)=0),
 target_num numeric NOT NULL CHECK(scale(target_num)=0),
 target_den numeric NOT NULL CHECK(target_den>0 AND scale(target_den)=0),
 attributed_shortfall_num numeric NOT NULL CHECK(scale(attributed_shortfall_num)=0),
 attributed_shortfall_den numeric NOT NULL CHECK(attributed_shortfall_den>0 AND scale(attributed_shortfall_den)=0),
 PRIMARY KEY(catalog_id,determination_id,binding_id),
 CHECK(source_node_id<>sink_node_id),
 FOREIGN KEY(catalog_id,determination_id) REFERENCES settlement_data.iso_ftr_account_hour_determinations(catalog_id,id),
 FOREIGN KEY(catalog_id,trade_id,official) REFERENCES trading_ledger.trades(catalog_id,id,official),
 FOREIGN KEY(catalog_id,binding_id) REFERENCES trading.iso_ftr_trade_revisions(catalog_id,binding_id)
);

-- 10. Separate period-level excess congestion, annual surplus true-up, and CRR balancing account allocations
CREATE TABLE settlement_data.iso_ftr_period_excess_allocations(
 catalog_id uuid NOT NULL,
 id uuid NOT NULL,
 iso_account_id uuid NOT NULL,
 iso_market_code ref_data.code NOT NULL,
 period_from date NOT NULL CHECK(period_from BETWEEN DATE '2000-01-01' AND DATE '2100-01-01'),
 period_to date NOT NULL CHECK(period_to>period_from AND period_to<=DATE '2100-01-01'),
 allocation_kind text NOT NULL CHECK(allocation_kind IN('monthly_excess_allocation','annual_surplus_true_up','crr_balancing_account_distribution')),
 amount_numerator numeric NOT NULL CHECK(scale(amount_numerator)=0),
 amount_denominator numeric NOT NULL CHECK(amount_denominator>0 AND scale(amount_denominator)=0),
 currency_code ref_data.code NOT NULL,
 revision_number integer NOT NULL CHECK(revision_number>=1),
 provenance_kind text NOT NULL CHECK(provenance_kind IN('OfficialIsoApi','OperatorRetainedFile','SyntheticFixture')),
 document_sha256 text NOT NULL CHECK(document_sha256 ~ '^[0-9a-f]{64}$'),
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 publication_order integer NOT NULL,
 fact_hash bytea NOT NULL,
 PRIMARY KEY(catalog_id,id),
 UNIQUE(catalog_id,iso_account_id,period_from,period_to,allocation_kind,revision_number),
 FOREIGN KEY(catalog_id,iso_account_id,iso_market_code) REFERENCES settlement_data.iso_accounts(catalog_id,id,iso_market_code),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);

-- 11. Recorded acquisition cost invoice determinations & paid cash allocations (feeds CashflowBindingValuation)
CREATE TABLE settlement_data.iso_ftr_payments(
 catalog_id uuid NOT NULL,
 id uuid NOT NULL,
 trade_id uuid NOT NULL,
 official boolean NOT NULL DEFAULT true CHECK(official),
 binding_id uuid NOT NULL,
 installment_ordinal integer NOT NULL CHECK(installment_ordinal>=0),
 payment_reference text NOT NULL CHECK(payment_reference=btrim(payment_reference) AND length(payment_reference) BETWEEN 1 AND 80),
 determined_at ref_data.instant NOT NULL,
 paid_at ref_data.instant NOT NULL CHECK(paid_at>=determined_at),
 amount_numerator numeric NOT NULL CHECK(scale(amount_numerator)=0 AND amount_numerator<>0),
 amount_denominator numeric NOT NULL CHECK(amount_denominator>0 AND scale(amount_denominator)=0),
 currency_code ref_data.code NOT NULL,
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 publication_order integer NOT NULL,
 fact_hash bytea NOT NULL,
 PRIMARY KEY(catalog_id,id),
 UNIQUE(catalog_id,trade_id,binding_id,installment_ordinal,payment_reference),
 FOREIGN KEY(catalog_id,trade_id,official) REFERENCES trading_ledger.trades(catalog_id,id,official),
 FOREIGN KEY(catalog_id,binding_id) REFERENCES trading.iso_ftr_trade_revisions(catalog_id,binding_id),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);

-- 12. D238 first-outcome request idempotency table for all ISO FTR commands
CREATE TABLE trading.iso_ftr_requests(
 catalog_id uuid NOT NULL,
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 request_id uuid NOT NULL,
 kind text NOT NULL CHECK(kind IN('save_account','save_account_mapping','book_obligation','stage_award_batch','link_award_booking','book_staged_awards','record_funding_factors','record_account_hour_determination','record_excess_allocation','record_payment')),
 command_hash bytea NOT NULL,
 outcome jsonb NOT NULL,
 PRIMARY KEY(catalog_id,actor_id,request_id),
 FOREIGN KEY(catalog_id) REFERENCES market_data.catalogs(id)
);

-- Enforce owner, FORCE RLS, private_storage deny policy, deterministic grants, and append-only triggers across all 15 tables
DO $rls$
DECLARE tbl text;
BEGIN
 FOREACH tbl IN ARRAY ARRAY[
  'settlement_data.iso_accounts',
  'trading.iso_ftr_account_book_mappings',
  'trading.iso_ftr_sides',
  'trading.iso_ftr_instruments',
  'trading.iso_ftr_memberships',
  'trading.iso_ftr_trade_revisions',
  'trading.iso_ftr_award_intake_batches',
  'trading.iso_ftr_award_intake_rows',
  'trading.iso_ftr_award_bookings',
  'settlement_data.iso_ftr_hourly_funding_factors',
  'settlement_data.iso_ftr_account_hour_determinations',
  'settlement_data.iso_ftr_trade_target_determinations',
  'settlement_data.iso_ftr_period_excess_allocations',
  'settlement_data.iso_ftr_payments',
  'trading.iso_ftr_requests'
 ] LOOP
  EXECUTE format('ALTER TABLE %s OWNER TO openetrm_security_owner',tbl);
  EXECUTE format('ALTER TABLE %s ENABLE ROW LEVEL SECURITY',tbl);
  EXECUTE format('ALTER TABLE %s FORCE ROW LEVEL SECURITY',tbl);
  EXECUTE format('CREATE POLICY private_storage ON %s FOR SELECT TO openetrm_runtime USING(false)',tbl);
  EXECUTE format('CREATE POLICY owner_access ON %s FOR ALL TO openetrm_security_owner USING(true) WITH CHECK(true)',tbl);
  EXECUTE format('REVOKE ALL ON %s FROM PUBLIC',tbl);
  EXECUTE format('GRANT SELECT ON %s TO openetrm_runtime',tbl);
  EXECUTE format('GRANT SELECT,INSERT ON %s TO openetrm_security_owner',tbl);
  EXECUTE format('CREATE TRIGGER immutable_record BEFORE UPDATE OR DELETE ON %s FOR EACH ROW EXECUTE FUNCTION market_data.guard_knowledge_receipt()',tbl);
 END LOOP;
END$rls$;

-- Owner-only authority helper (never granted to PUBLIC or openetrm_runtime)
CREATE FUNCTION security.iso_ftr_scope(catalog uuid,perm text,writing boolean) RETURNS uuid
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;
BEGIN
 PERFORM 1 FROM security.epoch WHERE id=true FOR SHARE;
 IF security.market_access(catalog,'ReadMarketData') IS NOT TRUE
  OR security.has_permission(perm) IS NOT TRUE
  OR (perm IN('ReadTrades','BookTrade','AmendTrade') AND security.trading_access(catalog,perm) IS NOT TRUE)
  OR (writing AND security.current_write_context() IS NOT TRUE)
  OR (pg_has_role(session_user,'openetrm_risk_worker','MEMBER') AND (writing OR risk.worker_read() IS NOT TRUE))
 THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;
 SELECT q.actor_id INTO actor FROM security.request_contexts q
  WHERE q.backend_pid=pg_backend_pid() AND q.transaction_id=pg_current_xact_id_if_assigned()
   AND q.runtime_login=session_user AND q.expires_at>clock_timestamp();
 IF actor IS NULL THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;
 RETURN actor;
END$$;

-- Owner-only D375 commit-certified visibility helper over trading.publications / trading.knowledge_receipts (fails closed across catalogs)
CREATE FUNCTION security.iso_ftr_visible(catalog uuid,ordinal integer) RETURNS boolean
LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE ctx uuid;ctx_cat uuid;v_known_through integer;v_known_at timestamptz;
BEGIN
 SELECT c.market_catalog_id,c.market_context_id INTO ctx_cat,ctx FROM security.request_contexts c
  WHERE c.backend_pid=pg_backend_pid()
   AND c.transaction_id=pg_current_xact_id_if_assigned() AND c.runtime_login=session_user;
 IF ctx IS NULL THEN RETURN true;END IF;
 IF ctx_cat IS DISTINCT FROM catalog THEN RETURN false;END IF;
 SELECT t.known_through,k.known_at INTO v_known_through,v_known_at
  FROM security.operation_trading t JOIN security.operation_knowledge k ON(k.catalog_id,k.id)=(t.catalog_id,t.context_id)
  WHERE(t.catalog_id,t.context_id)=(catalog,ctx);
 IF v_known_through IS NULL THEN RETURN false;END IF;
 IF ordinal>v_known_through THEN RETURN false;END IF;
 RETURN EXISTS(SELECT 1 FROM trading.knowledge_receipts r
  WHERE(r.catalog_id,r.publication_order)=(catalog,ordinal) AND r.known_from<=v_known_at);
END$$;

-- Owner-only integer GCD helper for exact funding ratio reduction
CREATE FUNCTION security.iso_ftr_gcd(a bigint,b bigint) RETURNS bigint
LANGUAGE plpgsql IMMUTABLE SET search_path=pg_catalog AS $$
DECLARE x bigint:=abs(a);y bigint:=abs(b);t bigint;
BEGIN
 IF x=0 THEN RETURN greatest(y,1);END IF;
 IF y=0 THEN RETURN greatest(x,1);END IF;
 WHILE y<>0 LOOP t:=x%y;x:=y;y:=t;END LOOP;
 RETURN x;
END$$;

-- Upfront D238 replay/conflict check (usable before resolving ephemeral snapshotIds)
CREATE FUNCTION security.iso_ftr_check_request(catalog uuid,perm text,req_id uuid,expected_kind text,envelope jsonb) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;cmd_hash bytea;prior trading.iso_ftr_requests;
BEGIN
 IF req_id IS NULL OR req_id='00000000-0000-0000-0000-000000000000' OR expected_kind IS NULL OR jsonb_typeof(envelope) IS DISTINCT FROM 'object'
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 IF expected_kind NOT IN('save_account','save_account_mapping','book_obligation','stage_award_batch','link_award_booking','book_staged_awards','record_funding_factors','record_account_hour_determination','record_excess_allocation','record_payment')
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 IF (expected_kind IN('book_obligation','book_staged_awards','save_account_mapping','link_award_booking') AND perm IS DISTINCT FROM 'BookTrade')
  OR (expected_kind IN('record_account_hour_determination','record_excess_allocation','record_payment') AND perm IS DISTINCT FROM 'AmendTrade')
  OR (expected_kind IN('stage_award_batch','record_funding_factors') AND perm IS DISTINCT FROM 'ImportObservations')
  OR (expected_kind='save_account' AND perm IS DISTINCT FROM 'WriteMarketDefinitions')
 THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;
 actor:=security.iso_ftr_scope(catalog,perm,true);
 cmd_hash:=sha256(convert_to(envelope::text,'UTF8'));
 SELECT * INTO prior FROM trading.iso_ftr_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,req_id);
 IF NOT FOUND THEN RETURN NULL;END IF;
 IF prior.kind<>expected_kind OR prior.command_hash<>cmd_hash THEN RAISE EXCEPTION 'iso_ftr_request_conflict' USING ERRCODE='40001';END IF;
 RETURN prior.outcome||jsonb_build_object('replayed',true);
END$$;

-- Record parent D238 receipt for atomic multi-row staged award booking
CREATE FUNCTION security.iso_ftr_record_batch_receipt(catalog uuid,req_id uuid,envelope jsonb,outcome jsonb) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;cmd_hash bytea;prior trading.iso_ftr_requests;
BEGIN
 IF req_id IS NULL OR req_id='00000000-0000-0000-0000-000000000000'
  OR jsonb_typeof(envelope) IS DISTINCT FROM 'object' OR jsonb_typeof(outcome) IS DISTINCT FROM 'object'
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 actor:=security.iso_ftr_scope(catalog,'BookTrade',true);
 PERFORM pg_advisory_xact_lock(730849102);
 actor:=security.iso_ftr_scope(catalog,'BookTrade',true);
 cmd_hash:=sha256(convert_to(envelope::text,'UTF8'));
 SELECT * INTO prior FROM trading.iso_ftr_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,req_id);
 IF FOUND THEN
  IF prior.kind<>'book_staged_awards' OR prior.command_hash<>cmd_hash THEN RAISE EXCEPTION 'iso_ftr_request_conflict' USING ERRCODE='40001';END IF;
  RETURN prior.outcome||jsonb_build_object('replayed',true);
 END IF;
 INSERT INTO trading.iso_ftr_requests VALUES(catalog,actor,req_id,'book_staged_awards',cmd_hash,outcome);
 PERFORM security.iso_ftr_scope(catalog,'BookTrade',true);
 RETURN outcome;
END$$;

-- Save participant ISO account (D238 idempotent)
CREATE FUNCTION security.iso_ftr_save_account(catalog uuid,req_id uuid,payload jsonb) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;cmd_hash bytea;prior trading.iso_ftr_requests;
 ref_cat uuid;ref_rev uuid;iso_code text;le_id uuid;le_rev integer;ext_id text;dname text;role_val text;
 eff_from date;eff_to date;fhash bytea;existing settlement_data.iso_accounts;new_id uuid;pub integer;outcome jsonb;
BEGIN
 IF req_id IS NULL OR req_id='00000000-0000-0000-0000-000000000000' OR jsonb_typeof(payload) IS DISTINCT FROM 'object'
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 actor:=security.iso_ftr_scope(catalog,'WriteMarketDefinitions',true);
 PERFORM pg_advisory_xact_lock(730849102);
 actor:=security.iso_ftr_scope(catalog,'WriteMarketDefinitions',true);
 cmd_hash:=sha256(convert_to(payload::text,'UTF8'));
 SELECT * INTO prior FROM trading.iso_ftr_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,req_id);
 IF FOUND THEN
  IF prior.kind<>'save_account' OR prior.command_hash<>cmd_hash THEN RAISE EXCEPTION 'iso_ftr_request_conflict' USING ERRCODE='40001';END IF;
  RETURN prior.outcome||jsonb_build_object('replayed',true);
 END IF;
 ref_cat:=(payload->>'isoReferenceCatalogId')::uuid;
 ref_rev:=(payload->>'isoReferenceRevisionId')::uuid;
 iso_code:=payload->>'isoMarketCode';
 le_id:=(payload->>'legalEntityId')::uuid;
 le_rev:=(payload->>'legalEntityRevision')::integer;
 ext_id:=btrim(coalesce(payload->>'externalAccountId',''));
 dname:=btrim(coalesce(payload->>'displayName',''));
 role_val:=payload->>'accountRole';
 eff_from:=(payload->>'effectiveFrom')::date;
 eff_to:=CASE WHEN nullif(payload->>'effectiveTo','') IS NULL THEN NULL ELSE (payload->>'effectiveTo')::date END;
 IF security.reference_access(ref_cat,'ReadMarketData') IS NOT TRUE THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;
 IF NOT EXISTS(SELECT 1 FROM ref_data.iso_markets m JOIN ref_data.revisions rv ON(rv.catalog_id,rv.id)=(m.catalog_id,m.revision_id)
   WHERE(m.catalog_id,m.revision_id,m.code)=(ref_cat,ref_rev,iso_code) AND rv.state='sealed')
 THEN RAISE EXCEPTION 'iso_ftr_market_missing';END IF;
 IF NOT EXISTS(SELECT 1 FROM trading.legal_entities le WHERE(le.catalog_id,le.id,le.revision)=(catalog,le_id,le_rev))
 THEN RAISE EXCEPTION 'iso_ftr_party_missing';END IF;
 fhash:=sha256(convert_to(jsonb_build_object('refCat',ref_cat,'refRev',ref_rev,'iso',iso_code,'leId',le_id,'leRev',le_rev,'ext',ext_id,'name',dname,'role',role_val,'from',eff_from,'to',eff_to)::text,'UTF8'));
 SELECT * INTO existing FROM settlement_data.iso_accounts a WHERE(a.catalog_id,a.iso_market_code,a.external_account_id)=(catalog,iso_code,ext_id);
 IF FOUND THEN
  IF existing.fact_hash<>fhash THEN RAISE EXCEPTION 'iso_ftr_account_conflict' USING ERRCODE='40001';END IF;
  outcome:=jsonb_build_object('accountId',existing.id,'isoMarketCode',existing.iso_market_code,'externalAccountId',existing.external_account_id,'created',false);
 ELSE
  SELECT coalesce(max(publication_order),0)+1 INTO pub FROM trading.publications WHERE catalog_id=catalog;
  INSERT INTO trading.publications VALUES(catalog,pub,pg_current_xact_id());
  new_id:=gen_random_uuid();
  INSERT INTO settlement_data.iso_accounts VALUES(catalog,new_id,ref_cat,ref_rev,iso_code,le_id,le_rev,ext_id,dname,role_val,eff_from,eff_to,actor,pub,fhash);
  outcome:=jsonb_build_object('accountId',new_id,'isoMarketCode',iso_code,'externalAccountId',ext_id,'created',true);
 END IF;
 INSERT INTO trading.iso_ftr_requests VALUES(catalog,actor,req_id,'save_account',cmd_hash,outcome);
 PERFORM security.iso_ftr_scope(catalog,'WriteMarketDefinitions',true);
 RETURN outcome;
EXCEPTION WHEN invalid_text_representation OR invalid_datetime_format OR check_violation OR not_null_violation
 THEN RAISE EXCEPTION 'iso_ftr_input';
END$$;

-- Save explicit ISO account -> book & clearing counterparty mapping (D238 idempotent)
CREATE FUNCTION security.iso_ftr_save_account_mapping(catalog uuid,req_id uuid,payload jsonb) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;cmd_hash bytea;prior trading.iso_ftr_requests;
 acct_id uuid;bk_id uuid;cp_id uuid;cp_rev integer;fhash bytea;existing trading.iso_ftr_account_book_mappings;new_id uuid;pub integer;outcome jsonb;
BEGIN
 IF req_id IS NULL OR req_id='00000000-0000-0000-0000-000000000000' OR jsonb_typeof(payload) IS DISTINCT FROM 'object'
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 actor:=security.iso_ftr_scope(catalog,'BookTrade',true);
 PERFORM pg_advisory_xact_lock(730849102);
 actor:=security.iso_ftr_scope(catalog,'BookTrade',true);
 cmd_hash:=sha256(convert_to(payload::text,'UTF8'));
 SELECT * INTO prior FROM trading.iso_ftr_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,req_id);
 IF FOUND THEN
  IF prior.kind<>'save_account_mapping' OR prior.command_hash<>cmd_hash THEN RAISE EXCEPTION 'iso_ftr_request_conflict' USING ERRCODE='40001';END IF;
  RETURN prior.outcome||jsonb_build_object('replayed',true);
 END IF;
 acct_id:=(payload->>'isoAccountId')::uuid;
 bk_id:=(payload->>'bookId')::uuid;
 cp_id:=(payload->>'counterpartyId')::uuid;
 cp_rev:=(payload->>'counterpartyRevision')::integer;
 IF NOT EXISTS(SELECT 1 FROM settlement_data.iso_accounts a WHERE(a.catalog_id,a.id)=(catalog,acct_id))
 THEN RAISE EXCEPTION 'iso_ftr_account_missing';END IF;
 IF NOT EXISTS(SELECT 1 FROM trading.books b WHERE(b.catalog_id,b.id)=(catalog,bk_id))
 THEN RAISE EXCEPTION 'iso_ftr_book_missing';END IF;
 IF NOT EXISTS(SELECT 1 FROM trading.counterparties c WHERE(c.catalog_id,c.id,c.revision)=(catalog,cp_id,cp_rev))
 THEN RAISE EXCEPTION 'iso_ftr_party_missing';END IF;
 fhash:=sha256(convert_to(jsonb_build_object('acct',acct_id,'book',bk_id,'cpId',cp_id,'cpRev',cp_rev)::text,'UTF8'));
 SELECT * INTO existing FROM trading.iso_ftr_account_book_mappings m
  WHERE(m.catalog_id,m.iso_account_id,m.book_id,m.counterparty_id,m.counterparty_revision)=(catalog,acct_id,bk_id,cp_id,cp_rev);
 IF FOUND THEN
  outcome:=jsonb_build_object('mappingId',existing.id,'isoAccountId',existing.iso_account_id,'bookId',existing.book_id,'created',false);
 ELSE
  SELECT coalesce(max(publication_order),0)+1 INTO pub FROM trading.publications WHERE catalog_id=catalog;
  INSERT INTO trading.publications VALUES(catalog,pub,pg_current_xact_id());
  new_id:=gen_random_uuid();
  INSERT INTO trading.iso_ftr_account_book_mappings VALUES(catalog,new_id,acct_id,bk_id,cp_id,cp_rev,actor,pub,fhash);
  outcome:=jsonb_build_object('mappingId',new_id,'isoAccountId',acct_id,'bookId',bk_id,'created',true);
 END IF;
 INSERT INTO trading.iso_ftr_requests VALUES(catalog,actor,req_id,'save_account_mapping',cmd_hash,outcome);
 PERFORM security.iso_ftr_scope(catalog,'BookTrade',true);
 RETURN outcome;
EXCEPTION WHEN invalid_text_representation OR check_violation OR not_null_violation
 THEN RAISE EXCEPTION 'iso_ftr_input';
END$$;

-- Book an ISO FTR/CRR/TCR/TCC obligation with atomic D516 Side & Instrument deduplication (D238 idempotent)
CREATE FUNCTION security.iso_ftr_book_obligation(catalog uuid,req_id uuid,payload jsonb,at_time timestamptz) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;cmd_hash bytea;prior trading.iso_ftr_requests;
 v_trade_id uuid;v_binding_id uuid;v_book_id uuid;def_rev uuid;ref_cat uuid;ref_rev uuid;iso_code text;
 acct_id uuid;src_node uuid;sink_node uuid;tou_id uuid;tou_code text;
 d_from date;d_to date;val_policy text;bill_policy text;unit_basis text;
 acq_price numeric;total_mw_price numeric;ccy_code text;mw_qty numeric;
 acq_kind text;settle_basis text;pin_trade uuid;auct_id uuid;ext_award text;
 t_date date;le_id uuid;le_rev integer;cp_id uuid;cp_rev integer;memo_val text;
 inst_version text;inst_hash bytea;inst_canonical text;inst_terms jsonb;
 inst_id uuid;existing_inst uuid;pub integer;inst_effective_at timestamptz;
 side_row jsonb;s_kind text;s_role text;s_coeff numeric;s_ver text;s_hash bytea;s_canon text;s_terms jsonb;s_id uuid;s_slot integer;
 resolved_sides jsonb:='[]'::jsonb;
 booking jsonb;trade_num integer;inst_num integer;outcome jsonb;
BEGIN
 IF req_id IS NULL OR req_id='00000000-0000-0000-0000-000000000000'
  OR jsonb_typeof(payload) IS DISTINCT FROM 'object' OR at_time IS NULL OR NOT isfinite(at_time)
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 actor:=security.iso_ftr_scope(catalog,'BookTrade',true);
 IF security.trading_access(catalog,'BookTrade') IS NOT TRUE THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;
 PERFORM pg_advisory_xact_lock(730849102);
 actor:=security.iso_ftr_scope(catalog,'BookTrade',true);

 cmd_hash:=sha256(convert_to(coalesce(payload->'commandEnvelope',jsonb_build_object('payload',payload,'at',to_char(at_time AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"')))::text,'UTF8'));
 SELECT * INTO prior FROM trading.iso_ftr_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,req_id);
 IF FOUND THEN
  IF prior.kind<>'book_obligation' OR prior.command_hash<>cmd_hash THEN RAISE EXCEPTION 'iso_ftr_request_conflict' USING ERRCODE='40001';END IF;
  RETURN prior.outcome||jsonb_build_object('replayed',true);
 END IF;
 IF EXISTS(SELECT 1 FROM trading.trades t WHERE(t.catalog_id,t.operation_id)=(catalog,req_id))
 THEN RAISE EXCEPTION 'iso_ftr_request_conflict' USING ERRCODE='40001';END IF;
 IF (SELECT count(*) FROM trading.trades t WHERE t.catalog_id=catalog)>=100000
 THEN RAISE EXCEPTION 'trade_limit_reached';END IF;

 v_trade_id:=coalesce(nullif(payload->>'tradeId','')::uuid,gen_random_uuid());
 IF EXISTS(SELECT 1 FROM trading.trades t WHERE(t.catalog_id,t.id)=(catalog,v_trade_id))
 THEN RAISE EXCEPTION 'iso_ftr_trade_conflict' USING ERRCODE='40001';END IF;

 v_book_id:=(payload->>'bookId')::uuid;
 def_rev:=(payload->>'definitionRevisionId')::uuid;
 ref_cat:=(payload->>'isoReferenceCatalogId')::uuid;
 ref_rev:=(payload->>'isoReferenceRevisionId')::uuid;
 iso_code:=payload->>'isoMarketCode';
 acct_id:=(payload->>'isoAccountId')::uuid;
 src_node:=(payload->>'sourceNodeId')::uuid;
 sink_node:=(payload->>'sinkNodeId')::uuid;
 tou_id:=(payload->>'touClassId')::uuid;
 tou_code:=btrim(coalesce(payload->>'touClassCode',''));
 d_from:=(payload->>'deliveryFrom')::date;
 d_to:=(payload->>'deliveryTo')::date;
 val_policy:=payload->>'valuationPolicy';
 bill_policy:=payload->>'billingSchedulePolicy';
 unit_basis:=payload->>'priceUnitBasis';
 acq_price:=(payload->>'acquisitionPrice')::numeric;
 total_mw_price:=(payload->>'totalPerMwPrice')::numeric;
 ccy_code:=payload->>'currencyCode';
 mw_qty:=(payload->>'mwQuantity')::numeric;
 acq_kind:=payload->>'acquisitionKind';
 settle_basis:=nullif(payload->>'entitlementSettlementBasis','');
 pin_trade:=nullif(payload->>'pinnedEntitlementTradeId','')::uuid;
 auct_id:=nullif(payload->>'auctionId','')::uuid;
 ext_award:=nullif(btrim(coalesce(payload->>'externalAwardId','')),'');
 t_date:=(payload->>'tradeDate')::date;
 le_id:=(payload->>'legalEntityId')::uuid;
 le_rev:=(payload->>'legalEntityRevision')::integer;
 cp_id:=(payload->>'counterpartyId')::uuid;
 cp_rev:=(payload->>'counterpartyRevision')::integer;
 memo_val:=nullif(btrim(coalesce(payload->>'memo','')),'');

 IF acq_kind IN('primary_auction','arr_self_schedule_zero_cost') AND mw_qty<=0 THEN RAISE EXCEPTION 'iso_ftr_primary_quantity';END IF;
 IF acq_kind IN('primary_auction','arr_self_schedule_zero_cost') AND bill_policy='secondary_bilateral_v1' THEN RAISE EXCEPTION 'iso_ftr_billing_schedule';END IF;
 IF acq_kind='arr_self_schedule_zero_cost' AND(acq_price<>0 OR total_mw_price<>0) THEN RAISE EXCEPTION 'iso_ftr_arr_cost';END IF;
 IF acq_kind='secondary_transfer' AND settle_basis IS NULL THEN RAISE EXCEPTION 'iso_ftr_settlement_basis';END IF;
 IF settle_basis='iso_funded_passthrough_v1' AND pin_trade IS NULL THEN RAISE EXCEPTION 'iso_ftr_passthrough_pin';END IF;
 IF src_node=sink_node THEN RAISE EXCEPTION 'iso_ftr_path';END IF;

 IF security.reference_access(ref_cat,'ReadMarketData') IS NOT TRUE THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;
 IF NOT EXISTS(SELECT 1 FROM ref_data.iso_markets m JOIN ref_data.revisions rv ON(rv.catalog_id,rv.id)=(m.catalog_id,m.revision_id)
   WHERE(m.catalog_id,m.revision_id,m.code)=(ref_cat,ref_rev,iso_code) AND m.currency_code=ccy_code AND rv.state='sealed')
 THEN RAISE EXCEPTION 'iso_ftr_market_missing';END IF;
 IF NOT EXISTS(SELECT 1 FROM market_data.revisions mr
   WHERE(mr.catalog_id,mr.id)=(catalog,def_rev) AND mr.state='sealed'
    AND(mr.reference_catalog_id,mr.reference_revision_id)=(ref_cat,ref_rev)
    AND security.market_fact_visible(catalog,def_rev,NULL))
 THEN RAISE EXCEPTION 'iso_ftr_definition_missing';END IF;
 IF NOT EXISTS(SELECT 1 FROM trading.books b JOIN trading.portfolios p ON(p.catalog_id,p.id)=(b.catalog_id,b.portfolio_id)
   WHERE(b.catalog_id,b.id)=(catalog,v_book_id) AND b.effective_at<=at_time AND p.effective_at<=at_time)
 THEN RAISE EXCEPTION 'iso_ftr_book_missing';END IF;
 IF NOT EXISTS(SELECT 1 FROM settlement_data.iso_accounts a
   WHERE(a.catalog_id,a.id,a.iso_market_code)=(catalog,acct_id,iso_code))
 THEN RAISE EXCEPTION 'iso_ftr_account_missing';END IF;
 IF NOT EXISTS(SELECT 1 FROM market_data.iso_market_tou_classes tc
   WHERE(tc.catalog_id,tc.id,tc.iso_reference_catalog_id,tc.iso_reference_revision_id,tc.iso_market_code,tc.tou_class_code)=(catalog,tou_id,ref_cat,ref_rev,iso_code,tou_code))
 THEN RAISE EXCEPTION 'iso_ftr_tou_missing';END IF;
 IF NOT EXISTS(SELECT 1 FROM market_data.iso_pricing_nodes n WHERE(n.catalog_id,n.id,n.iso_market_code)=(catalog,src_node,iso_code))
  OR NOT EXISTS(SELECT 1 FROM market_data.iso_pricing_nodes n WHERE(n.catalog_id,n.id,n.iso_market_code)=(catalog,sink_node,iso_code))
 THEN RAISE EXCEPTION 'iso_ftr_node_missing';END IF;
 IF auct_id IS NOT NULL AND NOT EXISTS(SELECT 1 FROM market_data.iso_auctions a WHERE(a.catalog_id,a.id,a.iso_market_code)=(catalog,auct_id,iso_code))
 THEN RAISE EXCEPTION 'iso_ftr_auction_missing';END IF;

 -- Verify pinned entitlement trade when secondary passthrough is selected
 IF settle_basis='iso_funded_passthrough_v1' THEN
  IF NOT EXISTS(SELECT 1 FROM trading.iso_ftr_trade_revisions tr JOIN trading.iso_ftr_instruments ti USING(catalog_id,instrument_id)
    WHERE(tr.catalog_id,tr.trade_id)=(catalog,pin_trade)
     AND tr.acquisition_kind IN('primary_auction','arr_self_schedule_zero_cost')
     AND(ti.iso_market_code,ti.source_node_id,ti.sink_node_id,ti.tou_class_code,ti.delivery_from,ti.delivery_to)=(iso_code,src_node,sink_node,tou_code,d_from,d_to))
  THEN RAISE EXCEPTION 'iso_ftr_passthrough_pin';END IF;
 END IF;

 booking:=jsonb_build_object('tradeDate',to_char(t_date,'YYYY-MM-DD'),'legalEntityId',le_id,'legalEntityRevision',le_rev,'counterpartyId',cp_id,'counterpartyRevision',cp_rev);
 PERFORM security.require_trade_parties(catalog,booking,at_time);

 IF jsonb_typeof(payload->'sides')<>'array' OR jsonb_array_length(payload->'sides') NOT IN(2,3)
 THEN RAISE EXCEPTION 'iso_ftr_composition';END IF;

 -- Verify every curve-marked Side period pins an actual curve member inside the sealed definition revision
 IF EXISTS(
  SELECT 1 FROM jsonb_array_elements(payload->'sides') s(val)
  CROSS JOIN LATERAL jsonb_array_elements(coalesce(s.val->'terms'->'periods','[]'::jsonb)) p(val)
  WHERE nullif(p.val->>'curveCode','') IS NOT NULL
   AND NOT EXISTS(
    SELECT 1 FROM market_data.curve_members cm
    WHERE(cm.catalog_id,cm.revision_id,cm.curve_code,cm.contract_id)=(catalog,def_rev,p.val->>'curveCode',(p.val->>'contractId')::uuid)
   )
 ) THEN RAISE EXCEPTION 'iso_ftr_curve';END IF;

 SELECT coalesce(max(publication_order),0)+1 INTO pub FROM trading.publications WHERE catalog_id=catalog;
 INSERT INTO trading.publications VALUES(catalog,pub,pg_current_xact_id());

 -- Atomic D516 deduplication of each concrete Side by exact canonical economic definition under lock
 s_slot:=0;
 FOR side_row IN SELECT value FROM jsonb_array_elements(payload->'sides') LOOP
  s_kind:=side_row->>'sideKind';
  s_role:=side_row->>'role';
  s_coeff:=(side_row->>'coefficient')::numeric;
  s_ver:=side_row->>'economicVersion';
  s_canon:=side_row->>'economicCanonical';
  s_terms:=side_row->'terms';
  IF s_canon IS NULL OR length(s_canon)<2 THEN RAISE EXCEPTION 'iso_ftr_composition';END IF;
  s_hash:=sha256(convert_to(s_canon,'UTF8'));
  SELECT s.id INTO s_id FROM trading.iso_ftr_sides s
   WHERE s.catalog_id=catalog AND s.side_kind=s_kind AND s.economic_hash=s_hash AND s.economic_canonical=s_canon
   ORDER BY s.id ASC LIMIT 1;
  IF s_id IS NULL THEN
   s_id:=coalesce(nullif(side_row->>'proposedSideId','')::uuid,gen_random_uuid());
   INSERT INTO trading.iso_ftr_sides VALUES(catalog,s_id,s_kind,ref_cat,ref_rev,iso_code,s_ver,s_hash,s_canon,s_terms,actor,pub);
  END IF;
  resolved_sides:=resolved_sides||jsonb_build_array(jsonb_build_object('slot',s_slot,'sideId',s_id,'sideKind',s_kind,'coefficient',s_coeff,'role',s_role));
  s_slot:=s_slot+1;
 END LOOP;

 inst_version:=payload->>'instrumentEconomicVersion';
 inst_canonical:=payload->>'instrumentEconomicCanonical';
 inst_terms:=payload->'instrumentTerms';
 IF inst_canonical IS NULL OR length(inst_canonical)<2 THEN RAISE EXCEPTION 'iso_ftr_composition';END IF;
 inst_hash:=sha256(convert_to(inst_canonical,'UTF8'));

 -- Atomic D516 deduplication of the Instrument by exact canonical definition AND resolved Side memberships
 SELECT h.instrument_id INTO existing_inst
  FROM trading.iso_ftr_instruments h
  JOIN trading.instruments i ON(i.catalog_id,i.id)=(h.catalog_id,h.instrument_id)
  WHERE h.catalog_id=catalog AND h.economic_hash=inst_hash AND h.economic_canonical=inst_canonical
   AND h.definition_revision_id=def_rev AND i.effective_at<=at_time
   AND (SELECT jsonb_agg(jsonb_build_object('slot',m.slot,'sideId',m.side_id,'sideKind',m.side_kind,'coefficient',m.coefficient,'role',m.role) ORDER BY m.slot)
        FROM trading.iso_ftr_memberships m WHERE(m.catalog_id,m.instrument_id)=(h.catalog_id,h.instrument_id)) = resolved_sides
  ORDER BY h.instrument_id ASC LIMIT 1;

 IF existing_inst IS NOT NULL THEN
  inst_id:=existing_inst;
 ELSE
  inst_id:=coalesce(nullif(payload->>'proposedInstrumentId','')::uuid,gen_random_uuid());
  SELECT least(at_time,coalesce(min(effective_from::timestamp AT TIME ZONE 'UTC'),at_time)) INTO inst_effective_at
   FROM market_data.revision_periods WHERE(catalog_id,revision_id)=(catalog,def_rev);
  INSERT INTO trading.instruments VALUES(catalog,inst_id,pub,inst_effective_at);
  INSERT INTO trading.iso_ftr_instruments VALUES(
   catalog,inst_id,ref_cat,ref_rev,iso_code,def_rev,src_node,sink_node,tou_id,tou_code,
   d_from,d_to,val_policy,bill_policy,unit_basis,acq_price,total_mw_price,ccy_code,
   inst_version,inst_hash,inst_canonical,inst_terms,actor,pub);
  FOR side_row IN SELECT value FROM jsonb_array_elements(resolved_sides) LOOP
   INSERT INTO trading.iso_ftr_memberships VALUES(
    catalog,inst_id,(side_row->>'slot')::integer,(side_row->>'sideId')::uuid,
    side_row->>'sideKind',(side_row->>'coefficient')::numeric,side_row->>'role');
  END LOOP;
 END IF;

 v_binding_id:=gen_random_uuid();
 PERFORM security.stamp_trade_booking(catalog);
 INSERT INTO trading.trades(catalog_id,id,book_id,operation_id,actor_id,request,publication_order,effective_at)
  VALUES(catalog,v_trade_id,v_book_id,req_id,actor,payload,pub,at_time);
 INSERT INTO trading.iso_ftr_trade_revisions(
  catalog_id,trade_id,revision,binding_id,instrument_id,book_id,definition_revision_id,iso_account_id,
  mw_quantity,acquisition_kind,entitlement_settlement_basis,pinned_entitlement_trade_id,auction_id,external_award_id,
  trade_date,legal_entity_id,legal_entity_revision,counterparty_id,counterparty_revision,
  executed_at,booking_facts,memo,actor_id,publication_order,effective_at)
 VALUES(
  catalog,v_trade_id,1,v_binding_id,inst_id,v_book_id,def_rev,acct_id,
  mw_qty,acq_kind,settle_basis,pin_trade,auct_id,ext_award,
  t_date,le_id,le_rev,cp_id,cp_rev,
  at_time,jsonb_build_object('implementation','iso_ftr_booking_v1','capturedAt',to_char(at_time AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS"Z"')),
  memo_val,actor,pub,at_time);

 SELECT tr.reference_number,ir.reference_number INTO STRICT trade_num,inst_num
  FROM trading.trade_references tr JOIN trading.instrument_references ir ON(ir.catalog_id,ir.instrument_id)=(tr.catalog_id,inst_id)
  WHERE(tr.catalog_id,tr.trade_id)=(catalog,v_trade_id);

 outcome:=jsonb_build_object(
  'requestId',req_id,'tradeId',v_trade_id,'revision',1,'bindingId',v_binding_id,'instrumentId',inst_id,
  'instrumentReused',existing_inst IS NOT NULL,
  'tradeReference','TR-'||lpad(trade_num::text,greatest(6,length(trade_num::text)),'0'),
  'instrumentReference','IN-'||lpad(inst_num::text,greatest(6,length(inst_num::text)),'0'),
  'sides',resolved_sides,'replayed',false);
 INSERT INTO trading.iso_ftr_requests VALUES(catalog,actor,req_id,'book_obligation',cmd_hash,outcome);
 PERFORM security.iso_ftr_scope(catalog,'BookTrade',true);
 RETURN outcome;
EXCEPTION WHEN invalid_text_representation OR invalid_datetime_format OR check_violation OR not_null_violation
 THEN RAISE EXCEPTION 'iso_ftr_input';
END$$;

-- Stage bulk ISO auction awards (D238 zero-phantom-batch idempotent staging)
CREATE FUNCTION security.iso_ftr_stage_award_batch(catalog uuid,req_id uuid,payload jsonb) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;cmd_hash bytea;prior trading.iso_ftr_requests;
 iso_code text;auct_id uuid;prov text;sha text;rows_arr jsonb;row_el jsonb;
 acct_id uuid;ext_id text;src_n uuid;sink_n uuid;tou_id uuid;tou_c text;
 d_from date;d_to date;mw_q numeric;clr_p numeric;u_basis text;b_pol text;v_pol text;a_kind text;ccy text;
 fhash bytea;existing trading.iso_ftr_award_intake_rows;
 new_count integer:=0;dup_count integer:=0;v_batch_id uuid;first_existing_batch uuid;pub integer;
 seen_keys text[]:=ARRAY[]::text[];k text;outcome jsonb;
BEGIN
 IF req_id IS NULL OR req_id='00000000-0000-0000-0000-000000000000' OR jsonb_typeof(payload) IS DISTINCT FROM 'object'
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 actor:=security.iso_ftr_scope(catalog,'ImportObservations',true);
 PERFORM pg_advisory_xact_lock(730849102);
 actor:=security.iso_ftr_scope(catalog,'ImportObservations',true);
 cmd_hash:=sha256(convert_to(payload::text,'UTF8'));
 SELECT * INTO prior FROM trading.iso_ftr_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,req_id);
 IF FOUND THEN
  IF prior.kind<>'stage_award_batch' OR prior.command_hash<>cmd_hash THEN RAISE EXCEPTION 'iso_ftr_request_conflict' USING ERRCODE='40001';END IF;
  RETURN prior.outcome||jsonb_build_object('replayed',true);
 END IF;

 iso_code:=payload->>'isoMarketCode';
 auct_id:=(payload->>'auctionId')::uuid;
 prov:=payload->>'provenanceKind';
 sha:=payload->>'documentSha256';
 rows_arr:=payload->'rows';
 IF jsonb_typeof(rows_arr)<>'array' OR jsonb_array_length(rows_arr) NOT BETWEEN 1 AND 5000 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 IF NOT EXISTS(SELECT 1 FROM market_data.iso_auctions a WHERE(a.catalog_id,a.id,a.iso_market_code)=(catalog,auct_id,iso_code) AND a.status IN('cleared','finalized'))
 THEN RAISE EXCEPTION 'iso_ftr_auction_not_cleared';END IF;

 -- Pass 1: validate intra-batch uniqueness, parse typed fields, and check duplicates before creating any batch row
 FOR row_el IN SELECT value FROM jsonb_array_elements(rows_arr) LOOP
  acct_id:=(row_el->>'isoAccountId')::uuid;
  ext_id:=btrim(coalesce(row_el->>'externalAwardId',''));
  src_n:=(row_el->>'sourceNodeId')::uuid;
  sink_n:=(row_el->>'sinkNodeId')::uuid;
  tou_id:=(row_el->>'touClassId')::uuid;
  tou_c:=btrim(coalesce(row_el->>'touClassCode',''));
  d_from:=(row_el->>'deliveryFrom')::date;
  d_to:=(row_el->>'deliveryTo')::date;
  mw_q:=(row_el->>'mwQuantity')::numeric;
  clr_p:=(row_el->>'clearingPrice')::numeric;
  u_basis:=btrim(coalesce(row_el->>'priceUnitBasis',''));
  b_pol:=btrim(coalesce(row_el->>'billingSchedulePolicy',''));
  v_pol:=btrim(coalesce(row_el->>'valuationPolicy',''));
  a_kind:=btrim(coalesce(row_el->>'acquisitionKind',''));
  ccy:=btrim(coalesce(row_el->>'currencyCode',''));
  k:=acct_id::text||'|'||ext_id;
  IF k=ANY(seen_keys) THEN RAISE EXCEPTION 'iso_ftr_award_duplicate';END IF;
  seen_keys:=array_append(seen_keys,k);
  fhash:=sha256(convert_to(jsonb_build_object(
   'iso',iso_code,'acct',acct_id,'auct',auct_id,'ext',ext_id,'src',src_n,'sink',sink_n,
   'touId',tou_id,'touCode',tou_c,'from',d_from,'to',d_to,
   'mw',trim_scale(mw_q)::text,'price',trim_scale(clr_p)::text,
   'unit',u_basis,'bill',b_pol,'val',v_pol,'kind',a_kind,'ccy',ccy)::text,'UTF8'));
  SELECT * INTO existing FROM trading.iso_ftr_award_intake_rows r
   WHERE(r.catalog_id,r.iso_account_id,r.auction_id,r.external_award_id)=(catalog,acct_id,auct_id,ext_id);
  IF FOUND THEN
   IF existing.fact_hash<>fhash THEN RAISE EXCEPTION 'iso_ftr_award_conflict' USING ERRCODE='40001';END IF;
   dup_count:=dup_count+1;
   IF first_existing_batch IS NULL THEN first_existing_batch:=existing.batch_id;END IF;
  ELSE
   new_count:=new_count+1;
  END IF;
 END LOOP;

 IF new_count>0 THEN
  SELECT coalesce(max(publication_order),0)+1 INTO pub FROM trading.publications WHERE catalog_id=catalog;
  INSERT INTO trading.publications VALUES(catalog,pub,pg_current_xact_id());
  v_batch_id:=gen_random_uuid();
  INSERT INTO trading.iso_ftr_award_intake_batches VALUES(catalog,v_batch_id,iso_code,auct_id,prov,sha,new_count,actor,pub);
  FOR row_el IN SELECT value FROM jsonb_array_elements(rows_arr) LOOP
   acct_id:=(row_el->>'isoAccountId')::uuid;
   ext_id:=btrim(coalesce(row_el->>'externalAwardId',''));
   IF EXISTS(SELECT 1 FROM trading.iso_ftr_award_intake_rows r
     WHERE(r.catalog_id,r.iso_account_id,r.auction_id,r.external_award_id)=(catalog,acct_id,auct_id,ext_id)) THEN CONTINUE;END IF;
   src_n:=(row_el->>'sourceNodeId')::uuid;
   sink_n:=(row_el->>'sinkNodeId')::uuid;
   tou_id:=(row_el->>'touClassId')::uuid;
   tou_c:=btrim(coalesce(row_el->>'touClassCode',''));
   d_from:=(row_el->>'deliveryFrom')::date;
   d_to:=(row_el->>'deliveryTo')::date;
   mw_q:=(row_el->>'mwQuantity')::numeric;
   clr_p:=(row_el->>'clearingPrice')::numeric;
   u_basis:=btrim(coalesce(row_el->>'priceUnitBasis',''));
   b_pol:=btrim(coalesce(row_el->>'billingSchedulePolicy',''));
   v_pol:=btrim(coalesce(row_el->>'valuationPolicy',''));
   a_kind:=btrim(coalesce(row_el->>'acquisitionKind',''));
   ccy:=btrim(coalesce(row_el->>'currencyCode',''));
   fhash:=sha256(convert_to(jsonb_build_object(
    'iso',iso_code,'acct',acct_id,'auct',auct_id,'ext',ext_id,'src',src_n,'sink',sink_n,
    'touId',tou_id,'touCode',tou_c,'from',d_from,'to',d_to,
    'mw',trim_scale(mw_q)::text,'price',trim_scale(clr_p)::text,
    'unit',u_basis,'bill',b_pol,'val',v_pol,'kind',a_kind,'ccy',ccy)::text,'UTF8'));
   INSERT INTO trading.iso_ftr_award_intake_rows VALUES(
    catalog,gen_random_uuid(),v_batch_id,iso_code,acct_id,auct_id,ext_id,src_n,sink_n,tou_id,tou_c,
    d_from,d_to,mw_q,clr_p,u_basis,b_pol,v_pol,a_kind,ccy,row_el,fhash,pub);
  END LOOP;
 ELSE
  v_batch_id:=first_existing_batch;
 END IF;

 outcome:=jsonb_build_object('batchId',v_batch_id,'insertedRows',new_count,'duplicateRows',dup_count,'replayed',false);
 INSERT INTO trading.iso_ftr_requests VALUES(catalog,actor,req_id,'stage_award_batch',cmd_hash,outcome);
 PERFORM security.iso_ftr_scope(catalog,'ImportObservations',true);
 RETURN outcome;
EXCEPTION WHEN invalid_text_representation OR invalid_datetime_format OR check_violation OR not_null_violation OR foreign_key_violation
 THEN RAISE EXCEPTION 'iso_ftr_input';
END$$;

-- Link a staged auction award row 1:1 to an official FTR trade booked in THIS exact transaction
CREATE FUNCTION security.iso_ftr_link_award_booking(catalog uuid,req_id uuid,p_staged_row_id uuid,p_account_mapping_id uuid,p_trade_id uuid) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;cmd_hash bytea;prior trading.iso_ftr_requests;
 srow trading.iso_ftr_award_intake_rows;amap trading.iso_ftr_account_book_mappings;tr trading.iso_ftr_trade_revisions;ti trading.iso_ftr_instruments;
 pub integer;xid xid8;link_id uuid;outcome jsonb;
BEGIN
 IF req_id IS NULL OR p_staged_row_id IS NULL OR p_account_mapping_id IS NULL OR p_trade_id IS NULL
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 actor:=security.iso_ftr_scope(catalog,'BookTrade',true);
 PERFORM pg_advisory_xact_lock(730849102);
 actor:=security.iso_ftr_scope(catalog,'BookTrade',true);
 cmd_hash:=sha256(convert_to(jsonb_build_object('stagedRowId',p_staged_row_id,'mappingId',p_account_mapping_id,'tradeId',p_trade_id)::text,'UTF8'));
 SELECT * INTO prior FROM trading.iso_ftr_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,req_id);
 IF FOUND THEN
  IF prior.kind<>'link_award_booking' OR prior.command_hash<>cmd_hash THEN RAISE EXCEPTION 'iso_ftr_request_conflict' USING ERRCODE='40001';END IF;
  RETURN prior.outcome||jsonb_build_object('replayed',true);
 END IF;
 SELECT * INTO srow FROM trading.iso_ftr_award_intake_rows r WHERE(r.catalog_id,r.id)=(catalog,p_staged_row_id);
 IF NOT FOUND THEN RAISE EXCEPTION 'iso_ftr_award_missing';END IF;
 IF EXISTS(SELECT 1 FROM trading.iso_ftr_award_bookings b WHERE(b.catalog_id,b.staged_row_id)=(catalog,p_staged_row_id))
 THEN RAISE EXCEPTION 'iso_ftr_award_already_booked' USING ERRCODE='40001';END IF;
 SELECT * INTO amap FROM trading.iso_ftr_account_book_mappings m WHERE(m.catalog_id,m.id)=(catalog,p_account_mapping_id);
 IF NOT FOUND OR amap.iso_account_id<>srow.iso_account_id THEN RAISE EXCEPTION 'iso_ftr_mapping_mismatch';END IF;
 SELECT * INTO tr FROM trading.iso_ftr_trade_revisions r WHERE(r.catalog_id,r.trade_id,r.revision)=(catalog,p_trade_id,1);
 IF NOT FOUND THEN RAISE EXCEPTION 'iso_ftr_award_booking_mismatch';END IF;
 SELECT * INTO ti FROM trading.iso_ftr_instruments i WHERE(i.catalog_id,i.instrument_id)=(catalog,tr.instrument_id);
 IF NOT FOUND
  OR tr.book_id<>amap.book_id OR tr.iso_account_id<>srow.iso_account_id
  OR tr.counterparty_id<>amap.counterparty_id OR tr.counterparty_revision<>amap.counterparty_revision
  OR tr.mw_quantity<>srow.mw_quantity
  OR tr.auction_id IS DISTINCT FROM srow.auction_id OR tr.external_award_id IS DISTINCT FROM srow.external_award_id
  OR tr.acquisition_kind<>srow.acquisition_kind
  OR ti.iso_market_code<>srow.iso_market_code OR ti.source_node_id<>srow.source_node_id OR ti.sink_node_id<>srow.sink_node_id
  OR ti.tou_class_id<>srow.tou_class_id OR ti.tou_class_code<>srow.tou_class_code
  OR ti.delivery_from<>srow.delivery_from OR ti.delivery_to<>srow.delivery_to
  OR ti.acquisition_price<>srow.clearing_price OR ti.price_unit_basis<>srow.price_unit_basis
  OR ti.billing_schedule_policy<>srow.billing_schedule_policy OR ti.valuation_policy<>srow.valuation_policy
  OR ti.currency_code<>srow.currency_code
 THEN RAISE EXCEPTION 'iso_ftr_award_booking_mismatch';END IF;
 SELECT p.publication_xid INTO xid FROM trading.publications p WHERE(p.catalog_id,p.publication_order)=(catalog,tr.publication_order);
 IF xid IS DISTINCT FROM pg_current_xact_id() THEN RAISE EXCEPTION 'iso_ftr_award_same_xact';END IF;

 SELECT coalesce(max(publication_order),0)+1 INTO pub FROM trading.publications WHERE catalog_id=catalog;
 INSERT INTO trading.publications VALUES(catalog,pub,pg_current_xact_id());
 link_id:=gen_random_uuid();
 INSERT INTO trading.iso_ftr_award_bookings(catalog_id,id,staged_row_id,account_mapping_id,trade_id,actor_id,publication_order)
  VALUES(catalog,link_id,p_staged_row_id,p_account_mapping_id,p_trade_id,actor,pub);
 outcome:=jsonb_build_object('bookingId',link_id,'stagedRowId',p_staged_row_id,'tradeId',p_trade_id,'replayed',false);
 INSERT INTO trading.iso_ftr_requests VALUES(catalog,actor,req_id,'link_award_booking',cmd_hash,outcome);
 PERFORM security.iso_ftr_scope(catalog,'BookTrade',true);
 RETURN outcome;
END$$;

-- Record certified hourly congestion funding factors (GCD reduced, 0 <= r <= 1, D238 idempotent)
CREATE FUNCTION security.iso_ftr_record_funding_factors(catalog uuid,req_id uuid,payload jsonb) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;cmd_hash bytea;prior trading.iso_ftr_requests;
 ref_cat uuid;ref_rev uuid;iso_code text;prov text;sha text;rows_arr jsonb;el jsonb;
 h_start timestamptz;h_end timestamptz;f_num bigint;f_den bigint;g bigint;rev_n integer;
 fhash bytea;existing settlement_data.iso_ftr_hourly_funding_factors;pub integer;inserted integer:=0;dups integer:=0;outcome jsonb;
BEGIN
 IF req_id IS NULL OR req_id='00000000-0000-0000-0000-000000000000' OR jsonb_typeof(payload) IS DISTINCT FROM 'object'
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 actor:=security.iso_ftr_scope(catalog,'ImportObservations',true);
 PERFORM pg_advisory_xact_lock(730849102);
 actor:=security.iso_ftr_scope(catalog,'ImportObservations',true);
 cmd_hash:=sha256(convert_to(payload::text,'UTF8'));
 SELECT * INTO prior FROM trading.iso_ftr_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,req_id);
 IF FOUND THEN
  IF prior.kind<>'record_funding_factors' OR prior.command_hash<>cmd_hash THEN RAISE EXCEPTION 'iso_ftr_request_conflict' USING ERRCODE='40001';END IF;
  RETURN prior.outcome||jsonb_build_object('replayed',true);
 END IF;
 ref_cat:=(payload->>'isoReferenceCatalogId')::uuid;
 ref_rev:=(payload->>'isoReferenceRevisionId')::uuid;
 iso_code:=payload->>'isoMarketCode';
 prov:=payload->>'provenanceKind';
 sha:=payload->>'documentSha256';
 rows_arr:=payload->'factors';
 IF security.reference_access(ref_cat,'ReadMarketData') IS NOT TRUE THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;
 IF NOT EXISTS(SELECT 1 FROM ref_data.iso_markets m JOIN ref_data.revisions rv ON(rv.catalog_id,rv.id)=(m.catalog_id,m.revision_id)
   WHERE(m.catalog_id,m.revision_id,m.code)=(ref_cat,ref_rev,iso_code) AND rv.state='sealed')
 THEN RAISE EXCEPTION 'iso_ftr_market_missing';END IF;
 IF jsonb_typeof(rows_arr)<>'array' OR jsonb_array_length(rows_arr) NOT BETWEEN 1 AND 2000 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;

 FOR el IN SELECT value FROM jsonb_array_elements(rows_arr) LOOP
  h_start:=(el->>'hourStartUtc')::timestamptz;
  h_end:=(el->>'hourEndUtc')::timestamptz;
  f_num:=(el->>'fundingNumerator')::bigint;
  f_den:=(el->>'fundingDenominator')::bigint;
  rev_n:=(el->>'revisionNumber')::integer;
  IF f_num<0 OR f_den<=0 OR f_num>f_den OR h_end-h_start<>interval '1 hour' THEN RAISE EXCEPTION 'iso_ftr_funding_ratio';END IF;
  g:=security.iso_ftr_gcd(f_num,f_den);
  f_num:=f_num/g;f_den:=f_den/g;
  fhash:=sha256(convert_to(jsonb_build_object('iso',iso_code,'start',h_start,'end',h_end,'num',f_num,'den',f_den,'rev',rev_n,'prov',prov,'sha',sha)::text,'UTF8'));
  SELECT * INTO existing FROM settlement_data.iso_ftr_hourly_funding_factors f
   WHERE(f.catalog_id,f.iso_market_code,f.hour_start_utc,f.revision_number)=(catalog,iso_code,h_start,rev_n);
  IF FOUND THEN
   IF existing.fact_hash<>fhash THEN RAISE EXCEPTION 'iso_ftr_funding_conflict' USING ERRCODE='40001';END IF;
   dups:=dups+1;
  ELSE
   IF pub IS NULL THEN
    SELECT coalesce(max(publication_order),0)+1 INTO pub FROM trading.publications WHERE catalog_id=catalog;
    INSERT INTO trading.publications VALUES(catalog,pub,pg_current_xact_id());
   END IF;
   INSERT INTO settlement_data.iso_ftr_hourly_funding_factors VALUES(
    catalog,gen_random_uuid(),ref_cat,ref_rev,iso_code,h_start,h_end,f_num,f_den,rev_n,prov,sha,actor,pub,fhash);
   inserted:=inserted+1;
  END IF;
 END LOOP;

 outcome:=jsonb_build_object('inserted',inserted,'duplicates',dups,'replayed',false);
 INSERT INTO trading.iso_ftr_requests VALUES(catalog,actor,req_id,'record_funding_factors',cmd_hash,outcome);
 PERFORM security.iso_ftr_scope(catalog,'ImportObservations',true);
 RETURN outcome;
EXCEPTION WHEN invalid_text_representation OR invalid_datetime_format OR check_violation OR not_null_violation
 THEN RAISE EXCEPTION 'iso_ftr_input';
END$$;

-- Record computed native (ParticipantAccount, OperatingHour) funding determination + per-trade target rows
CREATE FUNCTION security.iso_ftr_record_account_hour_determination(catalog uuid,req_id uuid,payload jsonb) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;cmd_hash bytea;prior trading.iso_ftr_requests;
 acct_id uuid;iso_code text;h_start timestamptz;h_end timestamptz;ff_id uuid;ccy text;attr_pol text;
 gp_num numeric;gp_den numeric;gn_num numeric;gn_den numeric;nt_num numeric;nt_den numeric;
 fd_num numeric;fd_den numeric;sf_num numeric;sf_den numeric;
 existing_det settlement_data.iso_ftr_account_hour_determinations;targets_canon jsonb;
 det_id uuid;pub integer;fhash bytea;t_el jsonb;outcome jsonb;
BEGIN
 IF req_id IS NULL OR req_id='00000000-0000-0000-0000-000000000000' OR jsonb_typeof(payload) IS DISTINCT FROM 'object'
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 actor:=security.iso_ftr_scope(catalog,'AmendTrade',true);
 PERFORM pg_advisory_xact_lock(730849102);
 actor:=security.iso_ftr_scope(catalog,'AmendTrade',true);
 cmd_hash:=sha256(convert_to(coalesce(payload->'commandEnvelope',payload)::text,'UTF8'));
 SELECT * INTO prior FROM trading.iso_ftr_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,req_id);
 IF FOUND THEN
  IF prior.kind<>'record_account_hour_determination' OR prior.command_hash<>cmd_hash THEN RAISE EXCEPTION 'iso_ftr_request_conflict' USING ERRCODE='40001';END IF;
  RETURN prior.outcome||jsonb_build_object('replayed',true);
 END IF;

 acct_id:=(payload->>'isoAccountId')::uuid;
 iso_code:=payload->>'isoMarketCode';
 h_start:=(payload->>'hourStartUtc')::timestamptz;
 h_end:=(payload->>'hourEndUtc')::timestamptz;
 ff_id:=(payload->>'fundingFactorId')::uuid;
 ccy:=payload->>'currencyCode';
 attr_pol:=nullif(payload->>'attributionPolicy','');
 gp_num:=(payload->>'grossPositiveNum')::numeric;gp_den:=(payload->>'grossPositiveDen')::numeric;
 gn_num:=(payload->>'grossNegativeNum')::numeric;gn_den:=(payload->>'grossNegativeDen')::numeric;
 nt_num:=(payload->>'netTargetNum')::numeric;nt_den:=(payload->>'netTargetDen')::numeric;
 fd_num:=(payload->>'fundedNum')::numeric;fd_den:=(payload->>'fundedDen')::numeric;
 sf_num:=(payload->>'shortfallNum')::numeric;sf_den:=(payload->>'shortfallDen')::numeric;
 IF jsonb_typeof(payload->'tradeTargets')<>'array' OR jsonb_array_length(payload->'tradeTargets')=0 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;

 IF NOT EXISTS(SELECT 1 FROM settlement_data.iso_accounts a
   JOIN ref_data.iso_markets m ON(m.catalog_id,m.revision_id,m.code)=(a.iso_reference_catalog_id,a.iso_reference_revision_id,a.iso_market_code)
   WHERE(a.catalog_id,a.id,a.iso_market_code)=(catalog,acct_id,iso_code) AND m.currency_code=ccy)
 THEN RAISE EXCEPTION 'iso_ftr_market_missing';END IF;
 IF NOT EXISTS(SELECT 1 FROM settlement_data.iso_ftr_hourly_funding_factors f
   WHERE(f.catalog_id,f.id,f.iso_market_code,f.hour_start_utc,f.hour_end_utc)=(catalog,ff_id,iso_code,h_start,h_end))
 THEN RAISE EXCEPTION 'iso_ftr_funding_factor_missing';END IF;

 FOR t_el IN SELECT value FROM jsonb_array_elements(payload->'tradeTargets') LOOP
  IF NOT EXISTS(SELECT 1 FROM trading.iso_ftr_trade_revisions tr
    JOIN trading.iso_ftr_instruments ti ON(ti.catalog_id,ti.instrument_id)=(tr.catalog_id,tr.instrument_id)
    WHERE(tr.catalog_id,tr.trade_id,tr.binding_id)=(catalog,(t_el->>'tradeId')::uuid,(t_el->>'bindingId')::uuid)
     AND tr.iso_account_id=acct_id
     AND tr.acquisition_kind IN('primary_auction','arr_self_schedule_zero_cost')
     AND ti.iso_market_code=iso_code
     AND ti.source_node_id=(t_el->>'sourceNodeId')::uuid
     AND ti.sink_node_id=(t_el->>'sinkNodeId')::uuid
     AND tr.mw_quantity=(t_el->>'mwQuantity')::numeric)
  THEN RAISE EXCEPTION 'iso_ftr_target_mismatch';END IF;
 END LOOP;

 SELECT jsonb_agg(jsonb_build_object(
   'bindingId',(t.val->>'bindingId')::uuid,'tradeId',(t.val->>'tradeId')::uuid,
   'sourceNodeId',(t.val->>'sourceNodeId')::uuid,'sinkNodeId',(t.val->>'sinkNodeId')::uuid,
   'mwQuantity',trim_scale((t.val->>'mwQuantity')::numeric)::text,
   'unitPayoffNum',(t.val->>'unitPayoffNum')::numeric::text,'unitPayoffDen',(t.val->>'unitPayoffDen')::numeric::text,
   'targetNum',(t.val->>'targetNum')::numeric::text,'targetDen',(t.val->>'targetDen')::numeric::text,
   'attributedShortfallNum',(t.val->>'attributedShortfallNum')::numeric::text,'attributedShortfallDen',(t.val->>'attributedShortfallDen')::numeric::text)
   ORDER BY (t.val->>'bindingId')::uuid)
  INTO targets_canon
  FROM jsonb_array_elements(payload->'tradeTargets') t(val);

 fhash:=sha256(convert_to(jsonb_build_object(
  'acct',acct_id,'iso',iso_code,'start',h_start,'end',h_end,'ff',ff_id,'ccy',ccy,'attr',attr_pol,
  'gpNum',gp_num::text,'gpDen',gp_den::text,'gnNum',gn_num::text,'gnDen',gn_den::text,
  'ntNum',nt_num::text,'ntDen',nt_den::text,'fdNum',fd_num::text,'fdDen',fd_den::text,
  'sfNum',sf_num::text,'sfDen',sf_den::text,'targets',targets_canon)::text,'UTF8'));

 SELECT * INTO existing_det FROM settlement_data.iso_ftr_account_hour_determinations d
  WHERE(d.catalog_id,d.iso_account_id,d.hour_start_utc,d.funding_factor_id)=(catalog,acct_id,h_start,ff_id)
   AND coalesce(d.attribution_policy,'')=coalesce(attr_pol,'')
  ORDER BY d.publication_order DESC LIMIT 1;
 IF FOUND THEN
  IF existing_det.fact_hash<>fhash THEN RAISE EXCEPTION 'iso_ftr_funding_conflict' USING ERRCODE='40001';END IF;
  outcome:=jsonb_build_object('determinationId',existing_det.id,'isoAccountId',acct_id,'hourStartUtc',h_start,'created',false,'replayed',false);
 ELSE
  SELECT coalesce(max(publication_order),0)+1 INTO pub FROM trading.publications WHERE catalog_id=catalog;
  INSERT INTO trading.publications VALUES(catalog,pub,pg_current_xact_id());
  det_id:=gen_random_uuid();

  INSERT INTO settlement_data.iso_ftr_account_hour_determinations VALUES(
   catalog,det_id,acct_id,iso_code,h_start,h_end,ff_id,ccy,
   gp_num,gp_den,gn_num,gn_den,nt_num,nt_den,fd_num,fd_den,sf_num,sf_den,
   attr_pol,actor,pub,fhash);

  FOR t_el IN SELECT value FROM jsonb_array_elements(payload->'tradeTargets') LOOP
   INSERT INTO settlement_data.iso_ftr_trade_target_determinations(
    catalog_id,determination_id,binding_id,trade_id,source_node_id,sink_node_id,mw_quantity,
    unit_payoff_num,unit_payoff_den,target_num,target_den,attributed_shortfall_num,attributed_shortfall_den)
   VALUES(
    catalog,det_id,(t_el->>'bindingId')::uuid,(t_el->>'tradeId')::uuid,
    (t_el->>'sourceNodeId')::uuid,(t_el->>'sinkNodeId')::uuid,(t_el->>'mwQuantity')::numeric,
    (t_el->>'unitPayoffNum')::numeric,(t_el->>'unitPayoffDen')::numeric,
    (t_el->>'targetNum')::numeric,(t_el->>'targetDen')::numeric,
    (t_el->>'attributedShortfallNum')::numeric,(t_el->>'attributedShortfallDen')::numeric);
  END LOOP;

  outcome:=jsonb_build_object('determinationId',det_id,'isoAccountId',acct_id,'hourStartUtc',h_start,'created',true,'replayed',false);
 END IF;
 INSERT INTO trading.iso_ftr_requests VALUES(catalog,actor,req_id,'record_account_hour_determination',cmd_hash,outcome);
 PERFORM security.iso_ftr_scope(catalog,'AmendTrade',true);
 RETURN outcome;
EXCEPTION WHEN invalid_text_representation OR invalid_datetime_format OR check_violation OR not_null_violation OR foreign_key_violation
 THEN RAISE EXCEPTION 'iso_ftr_input';
END$$;

-- Record separate period-level excess / annual surplus / CRR balancing account allocation
CREATE FUNCTION security.iso_ftr_record_excess_allocation(catalog uuid,req_id uuid,payload jsonb) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;cmd_hash bytea;prior trading.iso_ftr_requests;
 acct_id uuid;iso_code text;p_from date;p_to date;a_kind text;a_num numeric;a_den numeric;ccy text;rev_n integer;prov text;sha text;
 fhash bytea;existing settlement_data.iso_ftr_period_excess_allocations;new_id uuid;pub integer;outcome jsonb;
BEGIN
 IF req_id IS NULL OR req_id='00000000-0000-0000-0000-000000000000' OR jsonb_typeof(payload) IS DISTINCT FROM 'object'
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 actor:=security.iso_ftr_scope(catalog,'AmendTrade',true);
 PERFORM pg_advisory_xact_lock(730849102);
 actor:=security.iso_ftr_scope(catalog,'AmendTrade',true);
 cmd_hash:=sha256(convert_to(payload::text,'UTF8'));
 SELECT * INTO prior FROM trading.iso_ftr_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,req_id);
 IF FOUND THEN
  IF prior.kind<>'record_excess_allocation' OR prior.command_hash<>cmd_hash THEN RAISE EXCEPTION 'iso_ftr_request_conflict' USING ERRCODE='40001';END IF;
  RETURN prior.outcome||jsonb_build_object('replayed',true);
 END IF;

 acct_id:=(payload->>'isoAccountId')::uuid;
 iso_code:=payload->>'isoMarketCode';
 p_from:=(payload->>'periodFrom')::date;
 p_to:=(payload->>'periodTo')::date;
 a_kind:=payload->>'allocationKind';
 a_num:=(payload->>'amountNumerator')::numeric;
 a_den:=(payload->>'amountDenominator')::numeric;
 ccy:=payload->>'currencyCode';
 rev_n:=(payload->>'revisionNumber')::integer;
 prov:=payload->>'provenanceKind';
 sha:=payload->>'documentSha256';
 IF NOT EXISTS(SELECT 1 FROM settlement_data.iso_accounts a
   JOIN ref_data.iso_markets m ON(m.catalog_id,m.revision_id,m.code)=(a.iso_reference_catalog_id,a.iso_reference_revision_id,a.iso_market_code)
   WHERE(a.catalog_id,a.id,a.iso_market_code)=(catalog,acct_id,iso_code) AND m.currency_code=ccy)
 THEN RAISE EXCEPTION 'iso_ftr_market_missing';END IF;
 fhash:=sha256(convert_to(jsonb_build_object('acct',acct_id,'iso',iso_code,'from',p_from,'to',p_to,'kind',a_kind,'num',a_num,'den',a_den,'ccy',ccy,'rev',rev_n,'prov',prov,'sha',sha)::text,'UTF8'));

 SELECT * INTO existing FROM settlement_data.iso_ftr_period_excess_allocations e
  WHERE(e.catalog_id,e.iso_account_id,e.period_from,e.period_to,e.allocation_kind,e.revision_number)=(catalog,acct_id,p_from,p_to,a_kind,rev_n);
 IF FOUND THEN
  IF existing.fact_hash<>fhash THEN RAISE EXCEPTION 'iso_ftr_excess_conflict' USING ERRCODE='40001';END IF;
  outcome:=jsonb_build_object('allocationId',existing.id,'created',false,'replayed',false);
 ELSE
  SELECT coalesce(max(publication_order),0)+1 INTO pub FROM trading.publications WHERE catalog_id=catalog;
  INSERT INTO trading.publications VALUES(catalog,pub,pg_current_xact_id());
  new_id:=gen_random_uuid();
  INSERT INTO settlement_data.iso_ftr_period_excess_allocations VALUES(
   catalog,new_id,acct_id,iso_code,p_from,p_to,a_kind,a_num,a_den,ccy,rev_n,prov,sha,actor,pub,fhash);
  outcome:=jsonb_build_object('allocationId',new_id,'created',true,'replayed',false);
 END IF;
 INSERT INTO trading.iso_ftr_requests VALUES(catalog,actor,req_id,'record_excess_allocation',cmd_hash,outcome);
 PERFORM security.iso_ftr_scope(catalog,'AmendTrade',true);
 RETURN outcome;
EXCEPTION WHEN invalid_text_representation OR invalid_datetime_format OR check_violation OR not_null_violation OR foreign_key_violation
 THEN RAISE EXCEPTION 'iso_ftr_input';
END$$;

-- Record acquisition cost invoice payment allocation (marks ERCOT upfront invoice or PJM installment paid)
CREATE FUNCTION security.iso_ftr_record_payment(catalog uuid,req_id uuid,payload jsonb) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;cmd_hash bytea;prior trading.iso_ftr_requests;
 t_id uuid;b_id uuid;ord integer;pref text;det_at timestamptz;p_at timestamptz;a_num numeric;a_den numeric;ccy text;
 tr_mw numeric;inst_price numeric;acq_coeff numeric;insts jsonb;inst_el jsonb;alloc_num numeric;alloc_den numeric;
 base_cash numeric;cash_scale integer;scale_pow numeric;contract_num numeric;contract_den numeric;
 cum_num numeric;cum_den numeric;p_row record;
 fhash bytea;existing settlement_data.iso_ftr_payments;new_id uuid;pub integer;outcome jsonb;
BEGIN
 IF req_id IS NULL OR req_id='00000000-0000-0000-0000-000000000000' OR jsonb_typeof(payload) IS DISTINCT FROM 'object'
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 actor:=security.iso_ftr_scope(catalog,'AmendTrade',true);
 PERFORM pg_advisory_xact_lock(730849102);
 actor:=security.iso_ftr_scope(catalog,'AmendTrade',true);
 cmd_hash:=sha256(convert_to(payload::text,'UTF8'));
 SELECT * INTO prior FROM trading.iso_ftr_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,req_id);
 IF FOUND THEN
  IF prior.kind<>'record_payment' OR prior.command_hash<>cmd_hash THEN RAISE EXCEPTION 'iso_ftr_request_conflict' USING ERRCODE='40001';END IF;
  RETURN prior.outcome||jsonb_build_object('replayed',true);
 END IF;

 t_id:=(payload->>'tradeId')::uuid;
 b_id:=(payload->>'bindingId')::uuid;
 ord:=(payload->>'installmentOrdinal')::integer;
 pref:=btrim(coalesce(payload->>'paymentReference',''));
 det_at:=(payload->>'determinedAt')::timestamptz;
 p_at:=(payload->>'paidAt')::timestamptz;
 a_num:=(payload->>'amountNumerator')::numeric;
 a_den:=(payload->>'amountDenominator')::numeric;
 ccy:=payload->>'currencyCode';

 SELECT r.mw_quantity,i.total_per_mw_price,m.coefficient,s.terms->'installments'
  INTO tr_mw,inst_price,acq_coeff,insts
  FROM trading.iso_ftr_trade_revisions r
  JOIN trading.iso_ftr_instruments i ON(i.catalog_id,i.instrument_id)=(r.catalog_id,r.instrument_id)
  JOIN trading.iso_ftr_memberships m ON(m.catalog_id,m.instrument_id)=(i.catalog_id,i.instrument_id) AND m.side_kind='acquisition_cost'
  JOIN trading.iso_ftr_sides s ON(s.catalog_id,s.id)=(m.catalog_id,m.side_id)
  WHERE(r.catalog_id,r.trade_id,r.binding_id)=(catalog,t_id,b_id) AND i.currency_code=ccy;
 IF NOT FOUND THEN RAISE EXCEPTION 'iso_ftr_trade_missing';END IF;
 IF jsonb_typeof(insts) IS DISTINCT FROM 'array' OR ord IS NULL OR ord<0 OR ord>=jsonb_array_length(insts)
 THEN RAISE EXCEPTION 'iso_ftr_payment_ordinal';END IF;
 IF a_num IS NULL OR a_den IS NULL OR a_den<=0 OR scale(a_num)<>0 OR scale(a_den)<>0 OR a_num=0
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;

 inst_el:=insts->ord;
 alloc_num:=(inst_el->>'allocationNumerator')::numeric;
 alloc_den:=(inst_el->>'allocationDenominator')::numeric;
 base_cash:=trim_scale(acq_coeff*tr_mw*inst_price);
 cash_scale:=greatest(scale(base_cash),0);
 scale_pow:=trunc(power(10::numeric,cash_scale));
 contract_num:=trunc(base_cash*scale_pow)*alloc_num;
 contract_den:=scale_pow*alloc_den;
 IF contract_num=0 THEN RAISE EXCEPTION 'iso_ftr_payment_conservation';END IF;
 IF (contract_num>0 AND a_num<=0) OR (contract_num<0 AND a_num>=0) THEN RAISE EXCEPTION 'iso_ftr_payment_direction';END IF;

 fhash:=sha256(convert_to(jsonb_build_object('trade',t_id,'binding',b_id,'ord',ord,'ref',pref,'det',det_at,'paid',p_at,'num',a_num,'den',a_den,'ccy',ccy)::text,'UTF8'));

 SELECT * INTO existing FROM settlement_data.iso_ftr_payments p
  WHERE(p.catalog_id,p.trade_id,p.binding_id,p.installment_ordinal,p.payment_reference)=(catalog,t_id,b_id,ord,pref);
 IF FOUND THEN
  IF existing.fact_hash<>fhash THEN RAISE EXCEPTION 'iso_ftr_payment_conflict' USING ERRCODE='40001';END IF;
  outcome:=jsonb_build_object('paymentId',existing.id,'created',false,'replayed',false);
 ELSE
  cum_num:=a_num;
  cum_den:=a_den;
  FOR p_row IN SELECT p.amount_numerator,p.amount_denominator FROM settlement_data.iso_ftr_payments p
   WHERE(p.catalog_id,p.trade_id,p.binding_id,p.installment_ordinal)=(catalog,t_id,b_id,ord)
  LOOP
   cum_num:=cum_num*p_row.amount_denominator+p_row.amount_numerator*cum_den;
   cum_den:=cum_den*p_row.amount_denominator;
  END LOOP;
  IF abs(cum_num)*contract_den>abs(contract_num)*cum_den THEN RAISE EXCEPTION 'iso_ftr_payment_conservation';END IF;

  SELECT coalesce(max(publication_order),0)+1 INTO pub FROM trading.publications WHERE catalog_id=catalog;
  INSERT INTO trading.publications VALUES(catalog,pub,pg_current_xact_id());
  new_id:=gen_random_uuid();
  INSERT INTO settlement_data.iso_ftr_payments(
   catalog_id,id,trade_id,binding_id,installment_ordinal,payment_reference,determined_at,paid_at,
   amount_numerator,amount_denominator,currency_code,actor_id,publication_order,fact_hash)
  VALUES(catalog,new_id,t_id,b_id,ord,pref,det_at,p_at,a_num,a_den,ccy,actor,pub,fhash);
  outcome:=jsonb_build_object('paymentId',new_id,'created',true,'replayed',false);
 END IF;
 INSERT INTO trading.iso_ftr_requests VALUES(catalog,actor,req_id,'record_payment',cmd_hash,outcome);
 PERFORM security.iso_ftr_scope(catalog,'AmendTrade',true);
 RETURN outcome;
EXCEPTION WHEN invalid_text_representation OR invalid_datetime_format OR check_violation OR not_null_violation OR foreign_key_violation
 THEN RAISE EXCEPTION 'iso_ftr_input';
END$$;

-- Blotter / Position Directory / Risk Engine position scope reader (also executable by openetrm_risk_worker)
CREATE FUNCTION security.iso_ftr_position_scope(catalog uuid,books uuid[],portfolios uuid[],trades uuid[]) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE ctx_cat uuid;context uuid;as_of timestamptz;result jsonb;complete boolean;
BEGIN
 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);
 IF books IS NULL OR portfolios IS NULL OR cardinality(books)>128 OR cardinality(portfolios)>128
  OR array_position(books,NULL) IS NOT NULL OR array_position(portfolios,NULL) IS NOT NULL
  OR (trades IS NOT NULL AND(cardinality(trades) NOT BETWEEN 1 AND 256 OR array_position(trades,NULL) IS NOT NULL OR(SELECT count(DISTINCT x) FROM unnest(trades) x)<>cardinality(trades)))
 THEN RAISE EXCEPTION 'iso_ftr_scope';END IF;

 SELECT c.market_catalog_id,c.market_context_id,c.trading_as_of INTO ctx_cat,context,as_of FROM security.request_contexts c
  WHERE c.backend_pid=pg_backend_pid()
   AND c.transaction_id=pg_current_xact_id_if_assigned() AND c.runtime_login=session_user;
 IF context IS NOT NULL THEN
  IF ctx_cat IS DISTINCT FROM catalog THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;
  PERFORM security.require_trading_history(catalog,context);
  IF as_of IS NULL THEN RAISE EXCEPTION 'knowledge_coverage';END IF;
 END IF;

 WITH held AS(
  SELECT DISTINCT ON(r.trade_id) r.* FROM trading.iso_ftr_trade_revisions r
   JOIN trading.books b ON(b.catalog_id,b.id)=(r.catalog_id,r.book_id)
   JOIN trading.portfolios p ON(p.catalog_id,p.id)=(b.catalog_id,b.portfolio_id)
  WHERE r.catalog_id=catalog
   AND CASE WHEN context IS NOT NULL THEN
     security.trading_visible(r.catalog_id,r.publication_order,r.effective_at)
     AND security.trading_visible(b.catalog_id,b.publication_order,b.effective_at)
     AND security.trading_visible(p.catalog_id,p.publication_order,p.effective_at)
    ELSE
     security.iso_ftr_visible(r.catalog_id,r.publication_order)
     AND security.iso_ftr_visible(b.catalog_id,b.publication_order)
     AND security.iso_ftr_visible(p.catalog_id,p.publication_order)
    END
   AND (cardinality(books)=0 OR r.book_id=ANY(books))
   AND (cardinality(portfolios)=0 OR b.portfolio_id=ANY(portfolios))
   AND (trades IS NULL OR r.trade_id=ANY(trades))
  ORDER BY r.trade_id,r.revision DESC
 )
 SELECT coalesce(jsonb_agg(jsonb_build_object(
   'trade_id',r.trade_id,'binding_id',r.binding_id,'instrument_id',r.instrument_id,
   'definition_revision_id',h.definition_revision_id,'book_id',r.book_id,'revision',r.revision,
   'trade_reference',tr.reference_number) ORDER BY tr.reference_number),'[]'),
  coalesce(bool_and(h.instrument_id IS NOT NULL AND tr.reference_number IS NOT NULL
   AND security.market_fact_visible(h.catalog_id,h.definition_revision_id,NULL)
   AND security.reference_access(h.iso_reference_catalog_id,'ReadMarketData')
   AND security.reference_version_visible(h.iso_reference_catalog_id,h.iso_reference_revision_id)),true)
 INTO result,complete
 FROM held r
 LEFT JOIN trading.iso_ftr_instruments h USING(catalog_id,instrument_id)
 LEFT JOIN trading.trade_references tr ON(tr.catalog_id,tr.trade_id)=(r.catalog_id,r.trade_id);

 IF complete IS NOT TRUE THEN RAISE EXCEPTION 'iso_ftr_unavailable' USING ERRCODE='42501';END IF;
 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);
 RETURN result;
END$$;

-- Full FTR position read (joins instrument, memberships, Sides, ISO market, nodes, TOU class, account, and recorded payments)
CREATE FUNCTION security.read_iso_ftr_positions(catalog uuid,books uuid[],portfolios uuid[],trades uuid[]) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE inventory jsonb;result jsonb;
BEGIN
 inventory:=security.iso_ftr_position_scope(catalog,books,portfolios,trades);
 SELECT coalesce(jsonb_agg(jsonb_build_object(
  'head',jsonb_build_object(
   'trade_id',r.trade_id,'revision',r.revision,'binding_id',r.binding_id,'instrument_id',r.instrument_id,
   'book_id',r.book_id,'definition_revision_id',r.definition_revision_id,'iso_account_id',r.iso_account_id,
   'mw_quantity',r.mw_quantity::text,'acquisition_kind',r.acquisition_kind,
   'entitlement_settlement_basis',r.entitlement_settlement_basis,'pinned_entitlement_trade_id',r.pinned_entitlement_trade_id,
   'auction_id',r.auction_id,'external_award_id',r.external_award_id,
   'trade_date',to_char(r.trade_date,'YYYY-MM-DD'),
   'legal_entity_id',r.legal_entity_id,'legal_entity_revision',r.legal_entity_revision,'legal_entity',le.name,
   'counterparty_id',r.counterparty_id,'counterparty_revision',r.counterparty_revision,'counterparty',cp.name,
   'trade_reference',tr.reference_number,'instrument_reference',ir.reference_number,
   'booker_id',bf.booker_id,'booker_name',bf.booker_name,'booker_login',bf.booker_login,
   'executed_at',bf.executed_at,'booking_implementation',bf.implementation,'label_captured_at',bf.label_captured_at,
   'memo',r.memo,'publication_order',r.publication_order,'effective_at',r.effective_at),
  'book',jsonb_build_object('id',bk.id,'name',bk.name,'portfolio_id',bk.portfolio_id,'portfolio',pf.name),
  'instrument',jsonb_build_object(
   'instrument_id',h.instrument_id,'iso_reference_catalog_id',h.iso_reference_catalog_id,
   'iso_reference_revision_id',h.iso_reference_revision_id,'iso_market_code',h.iso_market_code,
   'iso_market_name',m.name,'clock_code',m.clock_code,'currency_code',h.currency_code,'currency',ccy.display_code,
   'energy_quantity_code',m.energy_quantity_code,'power_quantity_code',m.power_quantity_code,
   'power_unit',pu.symbol,'commodity_code',pq.commodity_code,'commodity_name',comm.name,
   'holiday_calendar_code',m.holiday_calendar_code,'da_settlement_minutes',m.da_settlement_minutes,
   'rt_physical_settlement_minutes',m.rt_physical_settlement_minutes,'rt_fmm_minutes',m.rt_fmm_minutes,
   'rt_virtual_settlement_basis',m.rt_virtual_settlement_basis,'lmp_structure',m.lmp_structure,
   'congestion_payoff_sign',m.congestion_payoff_sign,'ftr_settlement_measure',m.ftr_settlement_measure,
   'ftr_supports_options',m.ftr_supports_options,'ftr_billing_style',m.ftr_billing_style,
   'capacity_market_kind',m.capacity_market_kind,'lmp_sum_tolerance',m.lmp_sum_tolerance::text,
   'source_node_id',h.source_node_id,'source_node_code',sn.node_code,'source_node_name',sn.display_name,
   'sink_node_id',h.sink_node_id,'sink_node_code',kn.node_code,'sink_node_name',kn.display_name,
   'tou_class_id',h.tou_class_id,'tou_class_code',h.tou_class_code,'tou_class_display_name',tc.display_name,'tou_selection',tc.tou_selection,
   'tou_product_id',tc.tou_product_id,'tou_product_version',tc.tou_product_version,
   'delivery_from',to_char(h.delivery_from,'YYYY-MM-DD'),'delivery_to',to_char(h.delivery_to,'YYYY-MM-DD'),
   'valuation_policy',h.valuation_policy,'billing_schedule_policy',h.billing_schedule_policy,
   'price_unit_basis',h.price_unit_basis,'acquisition_price',h.acquisition_price::text,
   'total_per_mw_price',h.total_per_mw_price::text,'economic_version',h.economic_version,
   'terms',h.terms),
  'members',(SELECT jsonb_agg(jsonb_build_object(
    'slot',mb.slot,'side_id',mb.side_id,'side_kind',mb.side_kind,'coefficient',mb.coefficient::text,
    'role',mb.role,'economic_version',sd.economic_version,'terms',sd.terms) ORDER BY mb.slot)
    FROM trading.iso_ftr_memberships mb JOIN trading.iso_ftr_sides sd ON(sd.catalog_id,sd.id)=(mb.catalog_id,mb.side_id)
    WHERE(mb.catalog_id,mb.instrument_id)=(h.catalog_id,h.instrument_id)),
  'account',jsonb_build_object('id',ac.id,'external_account_id',ac.external_account_id,'display_name',ac.display_name,'account_role',ac.account_role),
  'payments',coalesce((SELECT jsonb_agg(jsonb_build_object(
    'id',pm.id,'installment_ordinal',pm.installment_ordinal,'payment_reference',pm.payment_reference,
    'determined_at',pm.determined_at,'paid_at',pm.paid_at,
    'known_at',(SELECT kr.known_from FROM trading.knowledge_receipts kr WHERE(kr.catalog_id,kr.publication_order)=(pm.catalog_id,pm.publication_order)),
    'amount_numerator',pm.amount_numerator::text,'amount_denominator',pm.amount_denominator::text,'currency_code',pm.currency_code) ORDER BY pm.paid_at,pm.id)
    FROM settlement_data.iso_ftr_payments pm
    WHERE(pm.catalog_id,pm.trade_id,pm.binding_id)=(r.catalog_id,r.trade_id,r.binding_id)
     AND security.iso_ftr_visible(pm.catalog_id,pm.publication_order)),'[]'::jsonb)
 ) ORDER BY tr.reference_number),'[]'::jsonb)
 INTO result
 FROM jsonb_array_elements(inventory) inv(val)
 JOIN trading.iso_ftr_trade_revisions r ON(r.catalog_id,r.trade_id,r.revision)=(catalog,(inv.val->>'trade_id')::uuid,(inv.val->>'revision')::integer)
 JOIN trading.books bk ON(bk.catalog_id,bk.id)=(r.catalog_id,r.book_id)
 JOIN trading.portfolios pf ON(pf.catalog_id,pf.id)=(bk.catalog_id,bk.portfolio_id)
 JOIN trading.iso_ftr_instruments h ON(h.catalog_id,h.instrument_id)=(r.catalog_id,r.instrument_id)
 JOIN ref_data.iso_markets m ON(m.catalog_id,m.revision_id,m.code)=(h.iso_reference_catalog_id,h.iso_reference_revision_id,h.iso_market_code)
 JOIN ref_data.currencies ccy ON(ccy.catalog_id,ccy.revision_id,ccy.code)=(m.catalog_id,m.revision_id,h.currency_code)
 JOIN ref_data.quantity_specifications pq ON(pq.catalog_id,pq.revision_id,pq.code)=(m.catalog_id,m.revision_id,m.power_quantity_code)
 JOIN ref_data.units pu ON(pu.catalog_id,pu.revision_id,pu.code)=(pq.catalog_id,pq.revision_id,pq.unit_code)
 JOIN ref_data.commodities comm ON(comm.catalog_id,comm.revision_id,comm.code)=(pq.catalog_id,pq.revision_id,pq.commodity_code)
 JOIN market_data.iso_pricing_nodes sn ON(sn.catalog_id,sn.id)=(h.catalog_id,h.source_node_id)
 JOIN market_data.iso_pricing_nodes kn ON(kn.catalog_id,kn.id)=(h.catalog_id,h.sink_node_id)
 JOIN market_data.iso_market_tou_classes tc ON(tc.catalog_id,tc.id)=(h.catalog_id,h.tou_class_id)
 JOIN settlement_data.iso_accounts ac ON(ac.catalog_id,ac.id)=(r.catalog_id,r.iso_account_id)
 JOIN trading.trade_references tr ON(tr.catalog_id,tr.trade_id)=(r.catalog_id,r.trade_id)
 JOIN trading.instrument_references ir ON(ir.catalog_id,ir.instrument_id)=(r.catalog_id,r.instrument_id)
 JOIN trading.booking_facts bf ON(bf.catalog_id,bf.trade_id)=(r.catalog_id,r.trade_id)
 JOIN trading.legal_entities le ON(le.catalog_id,le.id,le.revision)=(r.catalog_id,r.legal_entity_id,r.legal_entity_revision)
 JOIN trading.counterparties cp ON(cp.catalog_id,cp.id,cp.revision)=(r.catalog_id,r.counterparty_id,r.counterparty_revision);

 IF jsonb_array_length(result)<>jsonb_array_length(inventory) THEN RAISE EXCEPTION 'iso_ftr_metadata';END IF;
 PERFORM security.iso_ftr_position_scope(catalog,books,portfolios,trades);
 RETURN result;
END$$;

-- Read visible ISO accounts (ReadTrades / ImportObservations / WriteMarketDefinitions) and trading catalog parties/books/mappings (ReadTrades only)
CREATE FUNCTION security.iso_ftr_read_accounts_and_mappings(catalog uuid,iso_market text DEFAULT NULL) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE can_read_trades boolean;can_read_market boolean;can_read_accounts boolean;is_working boolean;
 accounts_json jsonb;mappings_json jsonb:='[]'::jsonb;
 books_json jsonb:='[]'::jsonb;entities_json jsonb:='[]'::jsonb;parties_json jsonb:='[]'::jsonb;
 primary_trades_json jsonb:='[]'::jsonb;caps_json jsonb;
BEGIN
 PERFORM 1 FROM security.epoch WHERE id=true FOR SHARE;
 can_read_market:=security.market_access(catalog,'ReadMarketData') IS TRUE;
 can_read_trades:=can_read_market AND security.trading_access(catalog,'ReadTrades') IS TRUE;
 can_read_accounts:=can_read_trades
  OR (can_read_market AND (security.has_permission('ImportObservations') IS TRUE OR security.has_permission('WriteMarketDefinitions') IS TRUE));
 IF NOT can_read_accounts
  OR (pg_has_role(session_user,'openetrm_risk_worker','MEMBER') AND risk.worker_read() IS NOT TRUE)
 THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;

 SELECT coalesce(jsonb_agg(jsonb_build_object(
   'id',a.id,'isoReferenceCatalogId',a.iso_reference_catalog_id,'isoReferenceRevisionId',a.iso_reference_revision_id,
   'isoMarketCode',a.iso_market_code,
   'legalEntityId',CASE WHEN can_read_trades THEN a.legal_entity_id ELSE NULL END,
   'legalEntityRevision',CASE WHEN can_read_trades THEN a.legal_entity_revision ELSE NULL END,
   'legalEntityName',CASE WHEN can_read_trades THEN le.name ELSE NULL END,
   'externalAccountId',a.external_account_id,'displayName',a.display_name,
   'accountRole',a.account_role,'effectiveFrom',to_char(a.effective_from,'YYYY-MM-DD'),
   'effectiveTo',CASE WHEN a.effective_to IS NULL THEN NULL ELSE to_char(a.effective_to,'YYYY-MM-DD') END) ORDER BY a.iso_market_code,a.external_account_id),'[]'::jsonb)
  INTO accounts_json
  FROM settlement_data.iso_accounts a
  LEFT JOIN trading.legal_entities le ON can_read_trades
   AND (le.catalog_id,le.id,le.revision)=(a.catalog_id,a.legal_entity_id,a.legal_entity_revision)
   AND security.iso_ftr_visible(le.catalog_id,le.publication_order)
  WHERE a.catalog_id=catalog AND security.iso_ftr_visible(a.catalog_id,a.publication_order)
   AND (NOT can_read_trades OR le.id IS NOT NULL)
   AND security.reference_access(a.iso_reference_catalog_id,'ReadMarketData')
   AND security.reference_version_visible(a.iso_reference_catalog_id,a.iso_reference_revision_id)
   AND (iso_market IS NULL OR a.iso_market_code=iso_market);

 IF can_read_trades THEN
  SELECT coalesce(jsonb_agg(jsonb_build_object(
    'id',m.id,'isoAccountId',m.iso_account_id,'externalAccountId',a.external_account_id,'isoMarketCode',a.iso_market_code,
    'bookId',m.book_id,'bookName',b.name,'counterpartyId',m.counterparty_id,'counterpartyRevision',m.counterparty_revision,
    'counterpartyName',cp.name) ORDER BY a.iso_market_code,a.external_account_id,b.name),'[]'::jsonb)
   INTO mappings_json
   FROM trading.iso_ftr_account_book_mappings m
   JOIN settlement_data.iso_accounts a ON(a.catalog_id,a.id)=(m.catalog_id,m.iso_account_id)
   JOIN trading.books b ON(b.catalog_id,b.id)=(m.catalog_id,m.book_id)
   JOIN trading.counterparties cp ON(cp.catalog_id,cp.id,cp.revision)=(m.catalog_id,m.counterparty_id,m.counterparty_revision)
   WHERE m.catalog_id=catalog AND security.iso_ftr_visible(m.catalog_id,m.publication_order)
    AND security.iso_ftr_visible(a.catalog_id,a.publication_order)
    AND security.iso_ftr_visible(b.catalog_id,b.publication_order)
    AND security.iso_ftr_visible(cp.catalog_id,cp.publication_order)
    AND security.trading_access(m.catalog_id,'ReadTrades') IS TRUE
    AND (iso_market IS NULL OR a.iso_market_code=iso_market);

  SELECT coalesce(jsonb_agg(jsonb_build_object(
    'id',b.id,'name',b.name,'portfolio_id',b.portfolio_id,'portfolio',p.name) ORDER BY b.name,b.id),'[]'::jsonb)
   INTO books_json
   FROM trading.books b
   JOIN trading.portfolios p ON(p.catalog_id,p.id)=(b.catalog_id,b.portfolio_id)
   WHERE b.catalog_id=catalog
    AND security.iso_ftr_visible(b.catalog_id,b.publication_order)
    AND security.iso_ftr_visible(p.catalog_id,p.publication_order);

  SELECT coalesce(jsonb_agg(jsonb_build_object(
    'id',q.id,'revision',q.revision,'code',q.code,'name',q.name) ORDER BY q.name),'[]'::jsonb)
   INTO entities_json
   FROM (
    SELECT DISTINCT ON(le.id) le.id,le.revision,le.code,le.name
    FROM trading.legal_entities le
    WHERE le.catalog_id=catalog AND security.iso_ftr_visible(le.catalog_id,le.publication_order)
    ORDER BY le.id,le.revision DESC
   ) q;

  SELECT coalesce(jsonb_agg(jsonb_build_object(
    'id',q.id,'revision',q.revision,'code',q.code,'name',q.name) ORDER BY q.name),'[]'::jsonb)
   INTO parties_json
   FROM (
    SELECT DISTINCT ON(cp.id) cp.id,cp.revision,cp.code,cp.name
    FROM trading.counterparties cp
    WHERE cp.catalog_id=catalog AND security.iso_ftr_visible(cp.catalog_id,cp.publication_order)
    ORDER BY cp.id,cp.revision DESC
   ) q;

  SELECT coalesce(jsonb_agg(jsonb_build_object(
    'tradeId',q.trade_id,
    'tradeReference','TR-'||lpad(q.reference_number::text,greatest(6,length(q.reference_number::text)),'0'),
    'isoMarketCode',q.iso_market_code,'sourceNodeId',q.source_node_id,'sourceNodeCode',q.source_node_code,
    'sinkNodeId',q.sink_node_id,'sinkNodeCode',q.sink_node_code,'touClassCode',q.tou_class_code,
    'touClassDisplayName',q.tou_class_display_name,
    'deliveryFrom',to_char(q.delivery_from,'YYYY-MM-DD'),'deliveryTo',to_char(q.delivery_to,'YYYY-MM-DD'),
    'mwQuantity',q.mw_quantity::text) ORDER BY q.reference_number DESC),'[]'::jsonb)
   INTO primary_trades_json
   FROM (
    SELECT DISTINCT ON(r.trade_id)
     r.trade_id,tr.reference_number,h.iso_market_code,h.source_node_id,sn.node_code AS source_node_code,
     h.sink_node_id,kn.node_code AS sink_node_code,h.tou_class_code,tc.display_name AS tou_class_display_name,
     h.delivery_from,h.delivery_to,r.mw_quantity
    FROM trading.iso_ftr_trade_revisions r
    JOIN trading.iso_ftr_instruments h ON(h.catalog_id,h.instrument_id)=(r.catalog_id,r.instrument_id)
    JOIN trading.trade_references tr ON(tr.catalog_id,tr.trade_id)=(r.catalog_id,r.trade_id)
    JOIN market_data.iso_pricing_nodes sn ON(sn.catalog_id,sn.id)=(h.catalog_id,h.source_node_id)
    JOIN market_data.iso_pricing_nodes kn ON(kn.catalog_id,kn.id)=(h.catalog_id,h.sink_node_id)
    JOIN market_data.iso_market_tou_classes tc ON(tc.catalog_id,tc.id)=(h.catalog_id,h.tou_class_id)
    WHERE r.catalog_id=catalog
     AND r.acquisition_kind IN('primary_auction','arr_self_schedule_zero_cost')
     AND security.iso_ftr_visible(r.catalog_id,r.publication_order)
     AND (iso_market IS NULL OR h.iso_market_code=iso_market)
    ORDER BY r.trade_id,r.revision DESC
   ) q;
 END IF;

 is_working:=security.current_write_context() IS TRUE;
 caps_json:=jsonb_build_object(
  'canReadTrades',can_read_trades,
  'canSaveAccounts',(can_read_trades AND is_working AND security.has_permission('WriteMarketDefinitions') IS TRUE),
  'canManageMappings',(can_read_trades AND is_working AND security.trading_access(catalog,'BookTrade') IS TRUE),
  'canStageAwards',(can_read_market AND is_working AND security.has_permission('ImportObservations') IS TRUE),
  'canBookAwards',(can_read_trades AND is_working AND security.trading_access(catalog,'BookTrade') IS TRUE),
  'canRecordFundingFactors',(can_read_market AND is_working AND security.has_permission('ImportObservations') IS TRUE),
  'canDetermineFunding',(can_read_trades AND is_working AND security.trading_access(catalog,'AmendTrade') IS TRUE),
  'canRecordExcess',(can_read_trades AND is_working AND security.trading_access(catalog,'AmendTrade') IS TRUE),
  'canRecordPayment',(can_read_trades AND is_working AND security.trading_access(catalog,'AmendTrade') IS TRUE)
 );

 PERFORM 1 FROM security.epoch WHERE id=true FOR SHARE;
 IF NOT ((security.market_access(catalog,'ReadMarketData') IS TRUE AND security.trading_access(catalog,'ReadTrades') IS TRUE)
   OR (security.market_access(catalog,'ReadMarketData') IS TRUE
       AND (security.has_permission('ImportObservations') IS TRUE OR security.has_permission('WriteMarketDefinitions') IS TRUE)))
 THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;
 RETURN jsonb_build_object(
  'accounts',accounts_json,'mappings',mappings_json,'books',books_json,
  'legalEntities',entities_json,'counterparties',parties_json,
  'primaryEntitlementTrades',primary_trades_json,'capabilities',caps_json);
END$$;

-- Read staged auction award batches and rows (with booking status)
CREATE FUNCTION security.iso_ftr_read_award_batches(catalog uuid,iso_market text DEFAULT NULL,auction_filter uuid DEFAULT NULL) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE batches_json jsonb;rows_json jsonb;
BEGIN
 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);
 SELECT coalesce(jsonb_agg(jsonb_build_object(
   'id',b.id,'isoMarketCode',b.iso_market_code,'auctionId',b.auction_id,'auctionCode',a.auction_code,
   'roundNumber',a.round_number,'provenanceKind',b.provenance_kind,'documentSha256',b.document_sha256,
   'rowCount',b.row_count,'publicationOrder',b.publication_order) ORDER BY b.publication_order DESC),'[]'::jsonb)
  INTO batches_json
  FROM trading.iso_ftr_award_intake_batches b
  JOIN market_data.iso_auctions a ON(a.catalog_id,a.id)=(b.catalog_id,b.auction_id)
  WHERE b.catalog_id=catalog AND security.iso_ftr_visible(b.catalog_id,b.publication_order)
   AND (iso_market IS NULL OR b.iso_market_code=iso_market)
   AND (auction_filter IS NULL OR b.auction_id=auction_filter);

 SELECT coalesce(jsonb_agg(jsonb_build_object(
   'id',r.id,'batchId',r.batch_id,'isoMarketCode',r.iso_market_code,'isoAccountId',r.iso_account_id,
   'externalAccountId',ac.external_account_id,'accountDisplayName',ac.display_name,
   'auctionId',r.auction_id,'auctionCode',a.auction_code,'externalAwardId',r.external_award_id,
   'sourceNodeId',r.source_node_id,'sourceNodeCode',sn.node_code,'sinkNodeId',r.sink_node_id,'sinkNodeCode',kn.node_code,
   'touClassId',r.tou_class_id,'touClassCode',r.tou_class_code,'touClassDisplayName',tc.display_name,
   'deliveryFrom',to_char(r.delivery_from,'YYYY-MM-DD'),'deliveryTo',to_char(r.delivery_to,'YYYY-MM-DD'),
   'mwQuantity',r.mw_quantity::text,'clearingPrice',r.clearing_price::text,'priceUnitBasis',r.price_unit_basis,
   'billingSchedulePolicy',r.billing_schedule_policy,'valuationPolicy',r.valuation_policy,
   'acquisitionKind',r.acquisition_kind,'currencyCode',r.currency_code,'payload',r.payload,
   'bookedTradeId',CASE WHEN bk_vis.trade_id IS NULL THEN NULL ELSE bk.trade_id END,
   'bookedTradeReference',CASE WHEN bk_vis.trade_id IS NULL OR tr.reference_number IS NULL THEN NULL ELSE 'TR-'||lpad(tr.reference_number::text,greatest(6,length(tr.reference_number::text)),'0') END)
   ORDER BY r.publication_order DESC,r.external_award_id),'[]'::jsonb)
  INTO rows_json
  FROM trading.iso_ftr_award_intake_rows r
  JOIN settlement_data.iso_accounts ac ON(ac.catalog_id,ac.id)=(r.catalog_id,r.iso_account_id)
  JOIN market_data.iso_auctions a ON(a.catalog_id,a.id)=(r.catalog_id,r.auction_id)
  JOIN market_data.iso_pricing_nodes sn ON(sn.catalog_id,sn.id)=(r.catalog_id,r.source_node_id)
  JOIN market_data.iso_pricing_nodes kn ON(kn.catalog_id,kn.id)=(r.catalog_id,r.sink_node_id)
  JOIN market_data.iso_market_tou_classes tc ON(tc.catalog_id,tc.id)=(r.catalog_id,r.tou_class_id)
  LEFT JOIN trading.iso_ftr_award_bookings bk ON(bk.catalog_id,bk.staged_row_id)=(r.catalog_id,r.id)
   AND security.iso_ftr_visible(bk.catalog_id,bk.publication_order)
  LEFT JOIN LATERAL (
   SELECT trv.trade_id FROM trading.iso_ftr_trade_revisions trv
   WHERE (trv.catalog_id,trv.trade_id)=(bk.catalog_id,bk.trade_id)
    AND security.iso_ftr_visible(trv.catalog_id,trv.publication_order)
    AND security.trading_access(trv.catalog_id,'ReadTrades') IS TRUE
   ORDER BY trv.revision DESC LIMIT 1
  ) bk_vis ON true
  LEFT JOIN trading.trade_references tr ON(tr.catalog_id,tr.trade_id)=(bk.catalog_id,bk_vis.trade_id)
  WHERE r.catalog_id=catalog AND security.iso_ftr_visible(r.catalog_id,r.publication_order)
   AND (iso_market IS NULL OR r.iso_market_code=iso_market)
   AND (auction_filter IS NULL OR r.auction_id=auction_filter);

 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);
 RETURN jsonb_build_object('batches',batches_json,'rows',rows_json);
END$$;

-- Read hourly funding factors, account-hour netted determinations, and separate period excess allocations
CREATE FUNCTION security.iso_ftr_read_funding(catalog uuid,account_filter uuid DEFAULT NULL,iso_market text DEFAULT NULL) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE factors_json jsonb;dets_json jsonb;excess_json jsonb;
BEGIN
 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);

 SELECT coalesce(jsonb_agg(jsonb_build_object(
   'id',f.id,'isoMarketCode',f.iso_market_code,'hourStartUtc',f.hour_start_utc,'hourEndUtc',f.hour_end_utc,
   'fundingNumerator',f.funding_numerator,'fundingDenominator',f.funding_denominator,
   'revisionNumber',f.revision_number,'provenanceKind',f.provenance_kind,'documentSha256',f.document_sha256)
   ORDER BY f.iso_market_code,f.hour_start_utc,f.revision_number DESC),'[]'::jsonb)
  INTO factors_json
  FROM settlement_data.iso_ftr_hourly_funding_factors f
  WHERE f.catalog_id=catalog AND security.iso_ftr_visible(f.catalog_id,f.publication_order)
   AND (iso_market IS NULL OR f.iso_market_code=iso_market);

 SELECT coalesce(jsonb_agg(jsonb_build_object(
   'id',d.id,'isoAccountId',d.iso_account_id,'externalAccountId',ac.external_account_id,'isoMarketCode',d.iso_market_code,
   'hourStartUtc',d.hour_start_utc,'hourEndUtc',d.hour_end_utc,'fundingFactorId',d.funding_factor_id,
   'fundingNumerator',ff.funding_numerator,'fundingDenominator',ff.funding_denominator,'currencyCode',d.currency_code,
   'grossPositiveNum',d.gross_positive_num::text,'grossPositiveDen',d.gross_positive_den::text,
   'grossNegativeNum',d.gross_negative_num::text,'grossNegativeDen',d.gross_negative_den::text,
   'netTargetNum',d.net_target_num::text,'netTargetDen',d.net_target_den::text,
   'fundedNum',d.funded_num::text,'fundedDen',d.funded_den::text,
   'shortfallNum',d.shortfall_num::text,'shortfallDen',d.shortfall_den::text,
   'attributionPolicy',d.attribution_policy,
   'tradeTargets',coalesce((SELECT jsonb_agg(jsonb_build_object(
     'tradeId',t.trade_id,'bindingId',t.binding_id,'sourceNodeId',t.source_node_id,'sinkNodeId',t.sink_node_id,
     'mwQuantity',t.mw_quantity::text,'unitPayoffNum',t.unit_payoff_num::text,'unitPayoffDen',t.unit_payoff_den::text,
     'targetNum',t.target_num::text,'targetDen',t.target_den::text,
     'attributedShortfallNum',t.attributed_shortfall_num::text,'attributedShortfallDen',t.attributed_shortfall_den::text) ORDER BY t.trade_id)
     FROM settlement_data.iso_ftr_trade_target_determinations t
     WHERE (t.catalog_id,t.determination_id)=(d.catalog_id,d.id)
      AND security.trading_access(t.catalog_id,'ReadTrades') IS TRUE),'[]'::jsonb))
   ORDER BY d.hour_start_utc,d.publication_order DESC),'[]'::jsonb)
  INTO dets_json
  FROM settlement_data.iso_ftr_account_hour_determinations d
  JOIN settlement_data.iso_accounts ac ON(ac.catalog_id,ac.id)=(d.catalog_id,d.iso_account_id)
  JOIN settlement_data.iso_ftr_hourly_funding_factors ff ON(ff.catalog_id,ff.id)=(d.catalog_id,d.funding_factor_id)
  WHERE d.catalog_id=catalog AND security.iso_ftr_visible(d.catalog_id,d.publication_order)
   AND (account_filter IS NULL OR d.iso_account_id=account_filter)
   AND (iso_market IS NULL OR d.iso_market_code=iso_market);

 SELECT coalesce(jsonb_agg(jsonb_build_object(
   'id',e.id,'isoAccountId',e.iso_account_id,'externalAccountId',ac.external_account_id,'isoMarketCode',e.iso_market_code,
   'periodFrom',to_char(e.period_from,'YYYY-MM-DD'),'periodTo',to_char(e.period_to,'YYYY-MM-DD'),
   'allocationKind',e.allocation_kind,'amountNumerator',e.amount_numerator::text,'amountDenominator',e.amount_denominator::text,
   'currencyCode',e.currency_code,'revisionNumber',e.revision_number,'provenanceKind',e.provenance_kind,'documentSha256',e.document_sha256)
   ORDER BY e.period_from,e.allocation_kind,e.revision_number DESC),'[]'::jsonb)
  INTO excess_json
  FROM settlement_data.iso_ftr_period_excess_allocations e
  JOIN settlement_data.iso_accounts ac ON(ac.catalog_id,ac.id)=(e.catalog_id,e.iso_account_id)
  WHERE e.catalog_id=catalog AND security.iso_ftr_visible(e.catalog_id,e.publication_order)
   AND (account_filter IS NULL OR e.iso_account_id=account_filter)
   AND (iso_market IS NULL OR e.iso_market_code=iso_market);

 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);
 RETURN jsonb_build_object('fundingFactors',factors_json,'accountHourDeterminations',dets_json,'excessAllocations',excess_json);
END$$;

-- Worker-safe D375-filtered DA hourly actuals and cleared MTA auction mark reader for ISO FTR valuation
CREATE FUNCTION security.read_iso_ftr_node_evidence(
 catalog uuid,
 ref_catalog uuid,
 ref_revision uuid,
 iso_code text,
 target_node_id uuid,
 tou_class_filter text,
 price_measure_filter text,
 from_utc timestamptz,
 to_utc timestamptz,
 include_mta boolean
) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE
 da_src_count integer;
 actuals_json jsonb;
 mta_json jsonb:='[]'::jsonb;
BEGIN
 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);
 IF security.market_access(catalog,'ReadMarketData') IS NOT TRUE
  OR security.reference_access(ref_catalog,'ReadMarketData') IS NOT TRUE
  OR security.reference_version_visible(ref_catalog,ref_revision) IS NOT TRUE
 THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;
 IF target_node_id IS NULL OR iso_code IS NULL OR btrim(iso_code)=''
  OR price_measure_filter NOT IN('congestion_component','settlement_point_price')
  OR from_utc IS NULL OR to_utc IS NULL OR to_utc<=from_utc
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;

 SELECT count(*) INTO da_src_count
 FROM power_data.component_sources s
 WHERE (s.catalog_id,s.iso_reference_catalog_id,s.iso_reference_revision_id,s.iso_market_code,s.node_id)
      =(catalog,ref_catalog,ref_revision,iso_code,target_node_id)
  AND s.market='DA' AND s.series_role='da_hourly_lmp' AND s.interval_minutes=60
  AND security.iso_ftr_visible(s.catalog_id,s.publication_order);
 IF da_src_count>1 THEN RAISE EXCEPTION 'iso_ftr_da_source_ambiguous';END IF;

 WITH da_src AS (
  SELECT s.id
  FROM power_data.component_sources s
  WHERE (s.catalog_id,s.iso_reference_catalog_id,s.iso_reference_revision_id,s.iso_market_code,s.node_id)
       =(catalog,ref_catalog,ref_revision,iso_code,target_node_id)
   AND s.market='DA' AND s.series_role='da_hourly_lmp' AND s.interval_minutes=60
   AND security.iso_ftr_visible(s.catalog_id,s.publication_order)
 ),
 latest_actuals AS (
  SELECT DISTINCT ON(p.starts_at)
   p.starts_at,p.ends_at,p.price,p.provider_revision,p.batch_id,kr.known_from
  FROM power_data.component_prices p
  JOIN da_src s ON s.id=p.source_id
  LEFT JOIN trading.knowledge_receipts kr ON(kr.catalog_id,kr.publication_order)=(p.catalog_id,p.publication_order)
  WHERE p.catalog_id=catalog AND p.price_measure=price_measure_filter
   AND p.starts_at>=from_utc AND p.starts_at<to_utc
   AND security.iso_ftr_visible(p.catalog_id,p.publication_order)
  ORDER BY p.starts_at,p.provider_revision DESC,p.publication_order DESC
 )
 SELECT coalesce(jsonb_agg(jsonb_build_object(
  'startsAtUtc',to_char(a.starts_at,'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
  'endsAtUtc',to_char(a.ends_at,'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
  'price',trim_scale(a.price)::text,
  'knownFrom',CASE WHEN a.known_from IS NULL THEN NULL ELSE to_char(a.known_from,'YYYY-MM-DD"T"HH24:MI:SS.US"Z"') END,
  'batchId',a.batch_id,
  'providerRevision',a.provider_revision
 ) ORDER BY a.starts_at),'[]'::jsonb)
 INTO actuals_json
 FROM latest_actuals a;

 IF include_mta IS TRUE THEN
  WITH latest_mta AS (
   SELECT DISTINCT ON(a.id,p.tou_class_code)
    a.id AS auction_id,a.iso_market_code,a.auction_kind,a.auction_code,a.round_number,
    a.delivery_from,a.delivery_to,a.clearing_known_at,a.status,
    p.id AS mark_id,p.tou_class_code,p.clearing_price,p.price_unit_basis,
    p.currency_code,p.provenance_kind,p.document_sha256
   FROM market_data.iso_auctions a
   JOIN market_data.iso_auction_clearing_prices p ON(p.catalog_id,p.auction_id)=(a.catalog_id,a.id)
   WHERE (a.catalog_id,a.iso_reference_catalog_id,a.iso_reference_revision_id,a.iso_market_code)
        =(catalog,ref_catalog,ref_revision,iso_code)
    AND a.status IN('cleared','finalized') AND a.clearing_known_at IS NOT NULL
    AND p.right_type='obligation' AND p.node_id=target_node_id
    AND (tou_class_filter IS NULL OR p.tou_class_code=tou_class_filter)
    AND security.iso_ftr_visible(a.catalog_id,a.publication_order)
    AND security.iso_ftr_visible(p.catalog_id,p.publication_order)
   ORDER BY a.id,p.tou_class_code,p.publication_order DESC
  )
  SELECT coalesce(jsonb_agg(jsonb_build_object(
   'auctionId',m.auction_id,'isoMarketCode',m.iso_market_code,'auctionKind',m.auction_kind,
   'auctionCode',m.auction_code,'roundNumber',m.round_number,
   'deliveryFrom',to_char(m.delivery_from,'YYYY-MM-DD'),'deliveryTo',to_char(m.delivery_to,'YYYY-MM-DD'),
   'clearingKnownAt',to_char(m.clearing_known_at,'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
   'status',m.status,'markId',m.mark_id,'touClassCode',m.tou_class_code,
   'clearingPrice',trim_scale(m.clearing_price)::text,'priceUnitBasis',m.price_unit_basis,
   'currencyCode',m.currency_code,'provenanceKind',m.provenance_kind,'documentSha256',m.document_sha256
  ) ORDER BY m.clearing_known_at DESC,m.round_number DESC,m.auction_id DESC),'[]'::jsonb)
  INTO mta_json
  FROM latest_mta m;
 END IF;

 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);
 IF security.market_access(catalog,'ReadMarketData') IS NOT TRUE
  OR security.reference_access(ref_catalog,'ReadMarketData') IS NOT TRUE
  OR security.reference_version_visible(ref_catalog,ref_revision) IS NOT TRUE
 THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;
 RETURN jsonb_build_object('actuals',actuals_json,'mtaMarks',mta_json);
END$$;

-- Owner & deterministic privilege grants across all Slice 2 functions
DO $funcs$
DECLARE f regprocedure;
BEGIN
 FOR f IN SELECT p.oid::regprocedure FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
  WHERE n.nspname='security' AND p.proname IN(
   'iso_ftr_scope','iso_ftr_visible','iso_ftr_gcd',
   'iso_ftr_check_request','iso_ftr_record_batch_receipt',
   'iso_ftr_save_account','iso_ftr_save_account_mapping','iso_ftr_book_obligation',
   'iso_ftr_stage_award_batch','iso_ftr_link_award_booking',
   'iso_ftr_record_funding_factors','iso_ftr_record_account_hour_determination',
   'iso_ftr_record_excess_allocation','iso_ftr_record_payment',
   'iso_ftr_position_scope','read_iso_ftr_positions','read_iso_ftr_node_evidence',
   'iso_ftr_read_accounts_and_mappings','iso_ftr_read_award_batches','iso_ftr_read_funding')
  ORDER BY p.oid::regprocedure::text LOOP
  EXECUTE format('ALTER FUNCTION %s OWNER TO openetrm_security_owner',f);
  EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC',f);
 END LOOP;
END$funcs$;

-- Internal helpers stay owner-only (revoked from PUBLIC and openetrm_runtime)
REVOKE EXECUTE ON FUNCTION security.iso_ftr_scope(uuid,text,boolean),security.iso_ftr_visible(uuid,integer),security.iso_ftr_gcd(bigint,bigint) FROM openetrm_runtime;

-- Runtime writers & readers
GRANT EXECUTE ON FUNCTION
 security.iso_ftr_book_obligation(uuid,uuid,jsonb,timestamptz),
 security.iso_ftr_check_request(uuid,text,uuid,text,jsonb),
 security.iso_ftr_link_award_booking(uuid,uuid,uuid,uuid,uuid),
 security.iso_ftr_read_accounts_and_mappings(uuid,text),
 security.iso_ftr_read_award_batches(uuid,text,uuid),
 security.iso_ftr_read_funding(uuid,uuid,text),
 security.iso_ftr_record_account_hour_determination(uuid,uuid,jsonb),
 security.iso_ftr_record_batch_receipt(uuid,uuid,jsonb,jsonb),
 security.iso_ftr_record_excess_allocation(uuid,uuid,jsonb),
 security.iso_ftr_record_funding_factors(uuid,uuid,jsonb),
 security.iso_ftr_record_payment(uuid,uuid,jsonb),
 security.iso_ftr_save_account(uuid,uuid,jsonb),
 security.iso_ftr_save_account_mapping(uuid,uuid,jsonb),
 security.iso_ftr_stage_award_batch(uuid,uuid,jsonb)
TO openetrm_runtime;

-- Position scope, position read, and node evidence read also admit openetrm_risk_worker for durable risk jobs
GRANT EXECUTE ON FUNCTION
 security.iso_ftr_position_scope(uuid,uuid[],uuid[],uuid[]),
 security.read_iso_ftr_positions(uuid,uuid[],uuid[],uuid[]),
 security.read_iso_ftr_node_evidence(uuid,uuid,uuid,text,uuid,text,text,timestamptz,timestamptz,boolean)
TO openetrm_risk_worker,openetrm_runtime;

COMMIT;
