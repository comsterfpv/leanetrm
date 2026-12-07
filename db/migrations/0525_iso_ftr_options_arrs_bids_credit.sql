-- Slice 3: ISO FTR / CRR Options (including ERCOT §7.9.1.2 Resource-Node derating),
-- Auction Revenue Rights (ARRs) with atomic self-schedule conversion to zero-cost FTR
-- obligations, pre-auction bid portfolio staging, and ISO credit analytics support (D560).
-- Current consumers: IsoFtrSlice3Store, IsoFtrSlice3Positions, IsoFtrSlice3Portfolio,
-- IsoFtrSlice3Blotter, IsoFtrSlice3Routes, MarginAnalyticsStore,
-- web/src/ftr-obligation-view.ts, web/src/iso-ftr-ops-view.ts,
-- web/src/margin-workbench.ts, and tools/check_iso_ftr_slice3.py.
BEGIN;
SET LOCAL search_path=pg_catalog;
SET LOCAL lock_timeout='5s';
SELECT 1 FROM security.epoch WHERE id=true FOR UPDATE;
SELECT pg_advisory_xact_lock(730849102);

-- 1. D516 deduplicated economic Sides for FTR / CRR Options (path_congestion_option, acquisition_cost)
CREATE TABLE trading.iso_ftr_option_sides(
 catalog_id uuid NOT NULL,
 id uuid NOT NULL,
 side_kind text NOT NULL CHECK(side_kind IN('path_congestion_option','acquisition_cost')),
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
CREATE INDEX iso_ftr_option_sides_hash_idx ON trading.iso_ftr_option_sides(catalog_id,side_kind,economic_hash);

-- 2. D516 deduplicated economic Instruments for FTR / CRR Options (IsoTransmissionRightInstrument, right_kind='option')
CREATE TABLE trading.iso_ftr_option_instruments(
 catalog_id uuid NOT NULL,
 instrument_id uuid NOT NULL,
 iso_reference_catalog_id uuid NOT NULL,
 iso_reference_revision_id uuid NOT NULL,
 iso_market_code ref_data.code NOT NULL,
 definition_revision_id uuid NOT NULL,
 source_node_id uuid NOT NULL,
 sink_node_id uuid NOT NULL,
 sink_settlement_point_type text CHECK(sink_settlement_point_type IS NULL OR sink_settlement_point_type IN('HU','SH','AH','LZ','LZ_DC','RN','PCCRN','LCCRN','PUN')),
 tou_class_id uuid NOT NULL,
 tou_class_code text NOT NULL CHECK(tou_class_code=btrim(tou_class_code) AND length(tou_class_code) BETWEEN 1 AND 64),
 delivery_from date NOT NULL CHECK(delivery_from BETWEEN DATE '2000-01-01' AND DATE '2100-01-01'),
 delivery_to date NOT NULL CHECK(delivery_to>delivery_from AND delivery_to<=DATE '2100-01-01'),
 valuation_policy text NOT NULL CHECK(valuation_policy IN('bachelier_hourly_spread_option_v1','mark_to_auction_option_v1','path_option_mark_v1')),
 option_settlement_policy text NOT NULL CHECK(option_settlement_policy IN('standard_da_spread_option_v1','ercot_crr_option_hub_lz_v1','ercot_rn_ptp_option_derated_v1')),
 volatility_input_mode text CHECK(volatility_input_mode IS NULL OR volatility_input_mode IN('path_normal_spread_vol_v1','nodal_normal_vol_with_correlation_v1')),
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
 CHECK((valuation_policy='bachelier_hourly_spread_option_v1' AND volatility_input_mode IS NOT NULL)
    OR (valuation_policy<>'bachelier_hourly_spread_option_v1' AND volatility_input_mode IS NULL)),
 CHECK((option_settlement_policy='ercot_crr_option_hub_lz_v1' AND iso_market_code='ercot' AND sink_settlement_point_type IN('HU','SH','AH','LZ','LZ_DC'))
    OR (option_settlement_policy='ercot_rn_ptp_option_derated_v1' AND iso_market_code='ercot' AND sink_settlement_point_type IN('RN','PCCRN','LCCRN','PUN'))
    OR (option_settlement_policy='standard_da_spread_option_v1' AND iso_market_code<>'ercot')),
 FOREIGN KEY(catalog_id,instrument_id) REFERENCES trading.instruments(catalog_id,id),
 FOREIGN KEY(iso_reference_catalog_id,iso_reference_revision_id,iso_market_code) REFERENCES ref_data.iso_markets(catalog_id,revision_id,code),
 FOREIGN KEY(catalog_id,definition_revision_id) REFERENCES market_data.revisions(catalog_id,id),
 FOREIGN KEY(catalog_id,source_node_id,iso_market_code) REFERENCES market_data.iso_pricing_nodes(catalog_id,id,iso_market_code),
 FOREIGN KEY(catalog_id,sink_node_id,iso_market_code) REFERENCES market_data.iso_pricing_nodes(catalog_id,id,iso_market_code),
 FOREIGN KEY(catalog_id,tou_class_id) REFERENCES market_data.iso_market_tou_classes(catalog_id,id),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
CREATE INDEX iso_ftr_option_instruments_hash_idx ON trading.iso_ftr_option_instruments(catalog_id,economic_hash);

-- 3. Ordered signed Side memberships per FTR / CRR Option instrument
CREATE TABLE trading.iso_ftr_option_memberships(
 catalog_id uuid NOT NULL,
 instrument_id uuid NOT NULL,
 slot integer NOT NULL CHECK(slot BETWEEN 0 AND 1),
 side_id uuid NOT NULL,
 side_kind text NOT NULL CHECK(side_kind IN('path_congestion_option','acquisition_cost')),
 coefficient ref_data.exact_number NOT NULL CHECK(coefficient IN(-1,1)),
 role text NOT NULL CHECK(role IN('path_congestion_option','acquisition_cost')),
 PRIMARY KEY(catalog_id,instrument_id,slot),
 UNIQUE(catalog_id,instrument_id,side_kind),
 CHECK((slot=0 AND side_kind='path_congestion_option' AND role='path_congestion_option' AND coefficient=1)
    OR (slot=1 AND side_kind='acquisition_cost' AND role='acquisition_cost' AND coefficient=-1)),
 FOREIGN KEY(catalog_id,instrument_id) REFERENCES trading.iso_ftr_option_instruments(catalog_id,instrument_id),
 FOREIGN KEY(catalog_id,side_id,side_kind) REFERENCES trading.iso_ftr_option_sides(catalog_id,id,side_kind)
);

-- 4. Official FTR / CRR Option trade revisions (D542 official FK to trading_ledger.trades)
CREATE TABLE trading.iso_ftr_option_trade_revisions(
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
 acquisition_kind text NOT NULL CHECK(acquisition_kind IN('primary_auction','secondary_transfer')),
 entitlement_settlement_basis text,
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
 CHECK(acquisition_kind<>'primary_auction' OR mw_quantity>0),
 CHECK((acquisition_kind='secondary_transfer' AND entitlement_settlement_basis='gross_target_allocation_v1')
    OR (acquisition_kind<>'secondary_transfer' AND entitlement_settlement_basis IS NULL)),
 FOREIGN KEY(catalog_id,trade_id,official) REFERENCES trading_ledger.trades(catalog_id,id,official),
 FOREIGN KEY(catalog_id,instrument_id) REFERENCES trading.iso_ftr_option_instruments(catalog_id,instrument_id),
 FOREIGN KEY(catalog_id,book_id) REFERENCES trading.books(catalog_id,id),
 FOREIGN KEY(catalog_id,definition_revision_id) REFERENCES market_data.revisions(catalog_id,id),
 FOREIGN KEY(catalog_id,iso_account_id) REFERENCES settlement_data.iso_accounts(catalog_id,id),
 FOREIGN KEY(catalog_id,auction_id) REFERENCES market_data.iso_auctions(catalog_id,id),
 FOREIGN KEY(catalog_id,legal_entity_id,legal_entity_revision) REFERENCES trading.legal_entities(catalog_id,id,revision),
 FOREIGN KEY(catalog_id,counterparty_id,counterparty_revision) REFERENCES trading.counterparties(catalog_id,id,revision),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
CREATE INDEX iso_ftr_option_trade_revisions_account_idx ON trading.iso_ftr_option_trade_revisions(catalog_id,iso_account_id,trade_id);
CREATE INDEX iso_ftr_option_trade_revisions_book_idx ON trading.iso_ftr_option_trade_revisions(catalog_id,book_id,trade_id);

-- 5. Certified ISO hourly billing determinants (ERCOT Nodal Protocols §7.9.1.2 RN PTP Option DeratingAmount & HedgeValue)
CREATE TABLE settlement_data.iso_billing_determinants(
 catalog_id uuid NOT NULL,
 id uuid NOT NULL,
 iso_reference_catalog_id uuid NOT NULL,
 iso_reference_revision_id uuid NOT NULL,
 iso_market_code ref_data.code NOT NULL,
 determinant_kind text NOT NULL CHECK(determinant_kind IN('ercot_rn_ptp_option_derating_v1')),
 source_node_id uuid NOT NULL,
 sink_node_id uuid NOT NULL,
 hour_start_utc ref_data.instant NOT NULL,
 hour_end_utc ref_data.instant NOT NULL,
 derating_amount_per_mw ref_data.exact_number NOT NULL CHECK(derating_amount_per_mw>=0),
 hedge_value_per_mw ref_data.exact_number NOT NULL CHECK(hedge_value_per_mw>=0),
 currency_code ref_data.code NOT NULL,
 revision_number integer NOT NULL CHECK(revision_number>=1),
 provenance_kind text NOT NULL CHECK(provenance_kind IN('OfficialIsoApi','OperatorRetainedFile','SyntheticFixture')),
 document_sha256 text NOT NULL CHECK(document_sha256 ~ '^[0-9a-f]{64}$'),
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 publication_order integer NOT NULL,
 fact_hash bytea NOT NULL,
 PRIMARY KEY(catalog_id,id),
 UNIQUE(catalog_id,iso_market_code,determinant_kind,source_node_id,sink_node_id,hour_start_utc,revision_number),
 CHECK(source_node_id<>sink_node_id),
 CHECK(date_trunc('hour',hour_start_utc)=hour_start_utc),
 CHECK(hour_end_utc-hour_start_utc=interval '1 hour'),
 FOREIGN KEY(catalog_id) REFERENCES market_data.catalogs(id),
 FOREIGN KEY(iso_reference_catalog_id,iso_reference_revision_id,iso_market_code) REFERENCES ref_data.iso_markets(catalog_id,revision_id,code),
 FOREIGN KEY(catalog_id,source_node_id,iso_market_code) REFERENCES market_data.iso_pricing_nodes(catalog_id,id,iso_market_code),
 FOREIGN KEY(catalog_id,sink_node_id,iso_market_code) REFERENCES market_data.iso_pricing_nodes(catalog_id,id,iso_market_code),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
CREATE INDEX iso_billing_determinants_path_idx ON settlement_data.iso_billing_determinants(catalog_id,iso_market_code,determinant_kind,source_node_id,sink_node_id,hour_start_utc,revision_number DESC);

-- 6. D516 deduplicated economic Sides & Instruments for Auction Revenue Rights (ARRs)
CREATE TABLE trading.iso_arr_sides(
 catalog_id uuid NOT NULL,
 id uuid NOT NULL,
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
 FOREIGN KEY(catalog_id) REFERENCES market_data.catalogs(id),
 FOREIGN KEY(iso_reference_catalog_id,iso_reference_revision_id,iso_market_code) REFERENCES ref_data.iso_markets(catalog_id,revision_id,code),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
CREATE INDEX iso_arr_sides_hash_idx ON trading.iso_arr_sides(catalog_id,economic_hash);

CREATE TABLE trading.iso_arr_instruments(
 catalog_id uuid NOT NULL,
 instrument_id uuid NOT NULL,
 side_id uuid NOT NULL,
 iso_reference_catalog_id uuid NOT NULL,
 iso_reference_revision_id uuid NOT NULL,
 iso_market_code ref_data.code NOT NULL,
 definition_revision_id uuid NOT NULL,
 source_node_id uuid NOT NULL,
 sink_node_id uuid NOT NULL,
 tou_class_id uuid NOT NULL,
 tou_class_code text NOT NULL CHECK(tou_class_code=btrim(tou_class_code) AND length(tou_class_code) BETWEEN 1 AND 64),
 stage_code text NOT NULL CHECK(stage_code=btrim(stage_code) AND length(stage_code) BETWEEN 1 AND 32),
 linked_auction_id uuid NOT NULL,
 delivery_from date NOT NULL CHECK(delivery_from BETWEEN DATE '2000-01-01' AND DATE '2100-01-01'),
 delivery_to date NOT NULL CHECK(delivery_to>delivery_from AND delivery_to<=DATE '2100-01-01'),
 currency_code ref_data.code NOT NULL,
 economic_version text NOT NULL CHECK(economic_version=btrim(economic_version) AND length(economic_version) BETWEEN 1 AND 80),
 economic_hash bytea NOT NULL,
 economic_canonical text NOT NULL CHECK(length(economic_canonical) BETWEEN 2 AND 131072),
 terms jsonb NOT NULL,
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 publication_order integer NOT NULL,
 PRIMARY KEY(catalog_id,instrument_id),
 CHECK(source_node_id<>sink_node_id),
 FOREIGN KEY(catalog_id,instrument_id) REFERENCES trading.instruments(catalog_id,id),
 FOREIGN KEY(catalog_id,side_id) REFERENCES trading.iso_arr_sides(catalog_id,id),
 FOREIGN KEY(iso_reference_catalog_id,iso_reference_revision_id,iso_market_code) REFERENCES ref_data.iso_markets(catalog_id,revision_id,code),
 FOREIGN KEY(catalog_id,definition_revision_id) REFERENCES market_data.revisions(catalog_id,id),
 FOREIGN KEY(catalog_id,source_node_id,iso_market_code) REFERENCES market_data.iso_pricing_nodes(catalog_id,id,iso_market_code),
 FOREIGN KEY(catalog_id,sink_node_id,iso_market_code) REFERENCES market_data.iso_pricing_nodes(catalog_id,id,iso_market_code),
 FOREIGN KEY(catalog_id,tou_class_id) REFERENCES market_data.iso_market_tou_classes(catalog_id,id),
 FOREIGN KEY(catalog_id,linked_auction_id) REFERENCES market_data.iso_auctions(catalog_id,id),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
CREATE INDEX iso_arr_instruments_hash_idx ON trading.iso_arr_instruments(catalog_id,economic_hash);

-- 7. Official LSE-allocated ARR entitlements (D542 official FK to trading_ledger.trades)
CREATE TABLE trading.iso_arr_allocations(
 catalog_id uuid NOT NULL,
 trade_id uuid NOT NULL,
 revision integer NOT NULL CHECK(revision>=1),
 official boolean NOT NULL DEFAULT true CHECK(official),
 binding_id uuid NOT NULL,
 instrument_id uuid NOT NULL,
 book_id uuid NOT NULL,
 definition_revision_id uuid NOT NULL,
 iso_account_id uuid NOT NULL,
 external_allocation_id text CHECK(external_allocation_id IS NULL OR(external_allocation_id=btrim(external_allocation_id) AND length(external_allocation_id) BETWEEN 1 AND 80)),
 allocated_mw ref_data.exact_number NOT NULL CHECK(allocated_mw>0),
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
 UNIQUE(catalog_id,trade_id),
 UNIQUE(catalog_id,binding_id),
 FOREIGN KEY(catalog_id,trade_id,official) REFERENCES trading_ledger.trades(catalog_id,id,official),
 FOREIGN KEY(catalog_id,instrument_id) REFERENCES trading.iso_arr_instruments(catalog_id,instrument_id),
 FOREIGN KEY(catalog_id,book_id) REFERENCES trading.books(catalog_id,id),
 FOREIGN KEY(catalog_id,definition_revision_id) REFERENCES market_data.revisions(catalog_id,id),
 FOREIGN KEY(catalog_id,iso_account_id) REFERENCES settlement_data.iso_accounts(catalog_id,id),
 FOREIGN KEY(catalog_id,legal_entity_id,legal_entity_revision) REFERENCES trading.legal_entities(catalog_id,id,revision),
 FOREIGN KEY(catalog_id,counterparty_id,counterparty_revision) REFERENCES trading.counterparties(catalog_id,id,revision),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
CREATE INDEX iso_arr_allocations_account_idx ON trading.iso_arr_allocations(catalog_id,iso_account_id,trade_id);

-- 8. Immutable ARR -> zero-cost FTR Obligation self-schedule conversions (strict MW conservation)
CREATE TABLE trading.iso_arr_conversions(
 catalog_id uuid NOT NULL,
 id uuid NOT NULL,
 arr_trade_id uuid NOT NULL,
 converted_mw ref_data.exact_number NOT NULL CHECK(converted_mw>0),
 linked_ftr_trade_id uuid NOT NULL,
 linked_ftr_binding_id uuid NOT NULL,
 official boolean NOT NULL DEFAULT true CHECK(official),
 converted_at ref_data.instant NOT NULL,
 memo text CHECK(memo IS NULL OR(memo=btrim(memo) AND length(memo) BETWEEN 1 AND 500)),
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 publication_order integer NOT NULL,
 fact_hash bytea NOT NULL,
 PRIMARY KEY(catalog_id,id),
 UNIQUE(catalog_id,linked_ftr_trade_id),
 UNIQUE(catalog_id,linked_ftr_binding_id),
 FOREIGN KEY(catalog_id,arr_trade_id) REFERENCES trading.iso_arr_allocations(catalog_id,trade_id),
 FOREIGN KEY(catalog_id,linked_ftr_trade_id,official) REFERENCES trading_ledger.trades(catalog_id,id,official),
 FOREIGN KEY(catalog_id,linked_ftr_binding_id) REFERENCES trading.iso_ftr_trade_revisions(catalog_id,binding_id),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
CREATE INDEX iso_arr_conversions_arr_idx ON trading.iso_arr_conversions(catalog_id,arr_trade_id,publication_order);

-- 9. Pre-auction bid portfolio staging & immutable bid blocks
CREATE TABLE trading.iso_auction_bid_portfolios(
 catalog_id uuid NOT NULL,
 id uuid NOT NULL,
 iso_reference_catalog_id uuid NOT NULL,
 iso_reference_revision_id uuid NOT NULL,
 iso_market_code ref_data.code NOT NULL,
 iso_account_id uuid NOT NULL,
 book_id uuid NOT NULL,
 auction_id uuid NOT NULL,
 portfolio_code text NOT NULL CHECK(portfolio_code=btrim(portfolio_code) AND length(portfolio_code) BETWEEN 1 AND 80),
 revision_number integer NOT NULL CHECK(revision_number>=1),
 credit_limit ref_data.exact_number CHECK(credit_limit IS NULL OR credit_limit>=0),
 currency_code ref_data.code NOT NULL,
 memo text CHECK(memo IS NULL OR(memo=btrim(memo) AND length(memo) BETWEEN 1 AND 500)),
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 publication_order integer NOT NULL,
 fact_hash bytea NOT NULL,
 PRIMARY KEY(catalog_id,id),
 UNIQUE(catalog_id,iso_account_id,auction_id,portfolio_code,revision_number),
 FOREIGN KEY(catalog_id) REFERENCES market_data.catalogs(id),
 FOREIGN KEY(iso_reference_catalog_id,iso_reference_revision_id,iso_market_code) REFERENCES ref_data.iso_markets(catalog_id,revision_id,code),
 FOREIGN KEY(catalog_id,iso_account_id,iso_market_code) REFERENCES settlement_data.iso_accounts(catalog_id,id,iso_market_code),
 FOREIGN KEY(catalog_id,book_id) REFERENCES trading.books(catalog_id,id),
 FOREIGN KEY(catalog_id,auction_id) REFERENCES market_data.iso_auctions(catalog_id,id),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
CREATE INDEX iso_auction_bid_portfolios_acct_idx ON trading.iso_auction_bid_portfolios(catalog_id,iso_market_code,auction_id,iso_account_id,revision_number DESC);

CREATE TABLE trading.iso_auction_bids(
 catalog_id uuid NOT NULL,
 id uuid NOT NULL,
 bid_portfolio_id uuid NOT NULL,
 bid_ordinal integer NOT NULL CHECK(bid_ordinal>=0),
 bid_code text NOT NULL CHECK(bid_code=btrim(bid_code) AND length(bid_code) BETWEEN 1 AND 80),
 iso_market_code ref_data.code NOT NULL,
 source_node_id uuid NOT NULL,
 sink_node_id uuid NOT NULL,
 tou_class_id uuid NOT NULL,
 tou_class_code text NOT NULL CHECK(tou_class_code=btrim(tou_class_code) AND length(tou_class_code) BETWEEN 1 AND 64),
 right_kind text NOT NULL CHECK(right_kind IN('obligation','option')),
 bid_mw ref_data.exact_number NOT NULL CHECK(bid_mw>0),
 bid_price_per_mw ref_data.exact_number NOT NULL,
 price_unit_basis text NOT NULL CHECK(price_unit_basis IN('per_mw_hour','per_mw_period','per_mw_calendar_day')),
 estimated_credit_required ref_data.exact_number NOT NULL CHECK(estimated_credit_required>=0),
 PRIMARY KEY(catalog_id,id),
 UNIQUE(catalog_id,bid_portfolio_id,bid_ordinal),
 UNIQUE(catalog_id,bid_portfolio_id,bid_code),
 CHECK(source_node_id<>sink_node_id),
 FOREIGN KEY(catalog_id,bid_portfolio_id) REFERENCES trading.iso_auction_bid_portfolios(catalog_id,id),
 FOREIGN KEY(catalog_id,source_node_id,iso_market_code) REFERENCES market_data.iso_pricing_nodes(catalog_id,id,iso_market_code),
 FOREIGN KEY(catalog_id,sink_node_id,iso_market_code) REFERENCES market_data.iso_pricing_nodes(catalog_id,id,iso_market_code),
 FOREIGN KEY(catalog_id,tou_class_id) REFERENCES market_data.iso_market_tou_classes(catalog_id,id)
);

-- 10. D238 first-outcome request idempotency table for all Slice 3 commands
CREATE TABLE trading.iso_slice3_requests(
 catalog_id uuid NOT NULL,
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 request_id uuid NOT NULL,
 kind text NOT NULL CHECK(kind IN('book_option','record_billing_determinants','allocate_arr','convert_arr_to_ftr','save_bid_portfolio')),
 command_hash bytea NOT NULL,
 outcome jsonb NOT NULL,
 PRIMARY KEY(catalog_id,actor_id,request_id),
 FOREIGN KEY(catalog_id) REFERENCES market_data.catalogs(id)
);

-- Enforce owner, FORCE RLS, private_storage deny policy, deterministic grants, and append-only triggers across all 12 tables
DO $rls$
DECLARE tbl text;
BEGIN
 FOREACH tbl IN ARRAY ARRAY[
  'trading.iso_ftr_option_sides',
  'trading.iso_ftr_option_instruments',
  'trading.iso_ftr_option_memberships',
  'trading.iso_ftr_option_trade_revisions',
  'settlement_data.iso_billing_determinants',
  'trading.iso_arr_sides',
  'trading.iso_arr_instruments',
  'trading.iso_arr_allocations',
  'trading.iso_arr_conversions',
  'trading.iso_auction_bid_portfolios',
  'trading.iso_auction_bids',
  'trading.iso_slice3_requests'
 ] LOOP
  EXECUTE format('ALTER TABLE %s OWNER TO openetrm_security_owner',tbl);
  EXECUTE format('ALTER TABLE %s ENABLE ROW LEVEL SECURITY',tbl);
  EXECUTE format('ALTER TABLE %s FORCE ROW LEVEL SECURITY',tbl);
  EXECUTE format('CREATE POLICY private_storage ON %s FOR SELECT TO openetrm_runtime USING(false)',tbl);
  EXECUTE format('CREATE POLICY owner_access ON %s FOR ALL TO openetrm_security_owner USING(true) WITH CHECK(true)',tbl);
  EXECUTE format('REVOKE ALL ON %s FROM PUBLIC',tbl);
  EXECUTE format('REVOKE ALL ON %s FROM openetrm_risk_worker',tbl);
  EXECUTE format('GRANT SELECT ON %s TO openetrm_runtime',tbl);
  EXECUTE format('GRANT SELECT,INSERT ON %s TO openetrm_security_owner',tbl);
  EXECUTE format('CREATE TRIGGER immutable_record BEFORE UPDATE OR DELETE ON %s FOR EACH ROW EXECUTE FUNCTION market_data.guard_knowledge_receipt()',tbl);
 END LOOP;
END$rls$;

-- Upfront D238 replay/conflict check for Slice 3 commands
CREATE FUNCTION security.iso_slice3_check_request(catalog uuid,perm text,req_id uuid,expected_kind text,envelope jsonb) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;cmd_hash bytea;prior trading.iso_slice3_requests;
BEGIN
 IF req_id IS NULL OR req_id='00000000-0000-0000-0000-000000000000' OR expected_kind IS NULL OR jsonb_typeof(envelope) IS DISTINCT FROM 'object'
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 IF expected_kind NOT IN('book_option','record_billing_determinants','allocate_arr','convert_arr_to_ftr','save_bid_portfolio')
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 IF (expected_kind IN('book_option','allocate_arr','convert_arr_to_ftr','save_bid_portfolio') AND perm IS DISTINCT FROM 'BookTrade')
  OR (expected_kind='record_billing_determinants' AND perm IS DISTINCT FROM 'ImportObservations')
 THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;
 actor:=security.iso_ftr_scope(catalog,perm,true);
 cmd_hash:=sha256(convert_to(envelope::text,'UTF8'));
 SELECT * INTO prior FROM trading.iso_slice3_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,req_id);
 IF NOT FOUND THEN RETURN NULL;END IF;
 IF prior.kind<>expected_kind OR prior.command_hash<>cmd_hash THEN RAISE EXCEPTION 'iso_ftr_request_conflict' USING ERRCODE='40001';END IF;
 RETURN prior.outcome||jsonb_build_object('replayed',true);
END$$;

-- Book an ISO FTR / CRR Option with market capability & ERCOT settlement-point admission checks and D516 deduplication
CREATE FUNCTION security.iso_ftr_book_option(catalog uuid,req_id uuid,payload jsonb,at_time timestamptz) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;cmd_hash bytea;prior trading.iso_slice3_requests;
 v_trade_id uuid;v_binding_id uuid;v_book_id uuid;def_rev uuid;ref_cat uuid;ref_rev uuid;iso_code text;
 acct_id uuid;src_node uuid;sink_node uuid;sink_sp text;tou_id uuid;tou_code text;
 d_from date;d_to date;val_policy text;opt_settle_policy text;vol_mode text;bill_policy text;unit_basis text;
 acq_price numeric;total_mw_price numeric;ccy_code text;mw_qty numeric;
 acq_kind text;settle_basis text;auct_id uuid;ext_award text;
 t_date date;le_id uuid;le_rev integer;cp_id uuid;cp_rev integer;memo_val text;
 supports_opt boolean;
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
 SELECT * INTO prior FROM trading.iso_slice3_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,req_id);
 IF FOUND THEN
  IF prior.kind<>'book_option' OR prior.command_hash<>cmd_hash THEN RAISE EXCEPTION 'iso_ftr_request_conflict' USING ERRCODE='40001';END IF;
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
 opt_settle_policy:=payload->>'optionSettlementPolicy';
 vol_mode:=nullif(payload->>'volatilityInputMode','');
 bill_policy:=payload->>'billingSchedulePolicy';
 unit_basis:=payload->>'priceUnitBasis';
 acq_price:=(payload->>'acquisitionPrice')::numeric;
 total_mw_price:=(payload->>'totalPerMwPrice')::numeric;
 ccy_code:=payload->>'currencyCode';
 mw_qty:=(payload->>'mwQuantity')::numeric;
 acq_kind:=payload->>'acquisitionKind';
 settle_basis:=nullif(payload->>'entitlementSettlementBasis','');
 auct_id:=nullif(payload->>'auctionId','')::uuid;
 ext_award:=nullif(btrim(coalesce(payload->>'externalAwardId','')),'');
 t_date:=(payload->>'tradeDate')::date;
 le_id:=(payload->>'legalEntityId')::uuid;
 le_rev:=(payload->>'legalEntityRevision')::integer;
 cp_id:=(payload->>'counterpartyId')::uuid;
 cp_rev:=(payload->>'counterpartyRevision')::integer;
 memo_val:=nullif(btrim(coalesce(payload->>'memo','')),'');

 IF opt_settle_policy='ercot_ptp_option_with_refund_v1' THEN RAISE EXCEPTION 'ercot_ptp_option_with_refund_unsupported';END IF;
 IF acq_kind='arr_self_schedule_zero_cost' THEN RAISE EXCEPTION 'iso_ftr_option_arr_unsupported';END IF;
 IF acq_kind NOT IN('primary_auction','secondary_transfer') THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 IF acq_kind='primary_auction' AND mw_qty<=0 THEN RAISE EXCEPTION 'iso_ftr_primary_quantity';END IF;
 IF acq_kind='primary_auction' AND (acq_price<0 OR total_mw_price<0) THEN RAISE EXCEPTION 'iso_ftr_acquisition';END IF;
 IF acq_kind='primary_auction' AND bill_policy='secondary_bilateral_v1' THEN RAISE EXCEPTION 'iso_ftr_billing_schedule';END IF;
 IF acq_kind='secondary_transfer' AND settle_basis IS DISTINCT FROM 'gross_target_allocation_v1' THEN RAISE EXCEPTION 'iso_ftr_settlement_basis';END IF;
 IF src_node=sink_node THEN RAISE EXCEPTION 'iso_ftr_path';END IF;

 IF security.reference_access(ref_cat,'ReadMarketData') IS NOT TRUE THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;
 SELECT m.ftr_supports_options INTO supports_opt
  FROM ref_data.iso_markets m JOIN ref_data.revisions rv ON(rv.catalog_id,rv.id)=(m.catalog_id,m.revision_id)
  WHERE(m.catalog_id,m.revision_id,m.code)=(ref_cat,ref_rev,iso_code) AND m.currency_code=ccy_code AND rv.state='sealed';
 IF NOT FOUND THEN RAISE EXCEPTION 'iso_ftr_market_missing';END IF;
 IF supports_opt IS NOT TRUE THEN RAISE EXCEPTION 'iso_ftr_options_unsupported';END IF;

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
 THEN RAISE EXCEPTION 'iso_ftr_node_missing';END IF;
 SELECT n.settlement_point_type INTO sink_sp FROM market_data.iso_pricing_nodes n WHERE(n.catalog_id,n.id,n.iso_market_code)=(catalog,sink_node,iso_code);
 IF NOT FOUND THEN RAISE EXCEPTION 'iso_ftr_node_missing';END IF;

 -- Explicit ERCOT vs non-ERCOT option settlement policy & Resource-Node admission bounds
 IF iso_code='ercot' THEN
  IF opt_settle_policy='ercot_crr_option_hub_lz_v1' THEN
   IF sink_sp IN('RN','PCCRN','LCCRN','PUN') THEN RAISE EXCEPTION 'ercot_resource_node_option_derating_unsupported';END IF;
   IF sink_sp NOT IN('HU','SH','AH','LZ','LZ_DC') THEN RAISE EXCEPTION 'ercot_option_settlement_point';END IF;
  ELSIF opt_settle_policy='ercot_rn_ptp_option_derated_v1' THEN
   IF sink_sp NOT IN('RN','PCCRN','LCCRN','PUN') THEN RAISE EXCEPTION 'ercot_rn_option_settlement_point';END IF;
  ELSE
   RAISE EXCEPTION 'iso_ftr_option_settlement_policy';
  END IF;
 ELSE
  IF opt_settle_policy<>'standard_da_spread_option_v1' THEN RAISE EXCEPTION 'iso_ftr_option_settlement_policy';END IF;
 END IF;

 IF auct_id IS NOT NULL AND NOT EXISTS(SELECT 1 FROM market_data.iso_auctions a WHERE(a.catalog_id,a.id,a.iso_market_code)=(catalog,auct_id,iso_code))
 THEN RAISE EXCEPTION 'iso_ftr_auction_missing';END IF;

 booking:=jsonb_build_object('tradeDate',to_char(t_date,'YYYY-MM-DD'),'legalEntityId',le_id,'legalEntityRevision',le_rev,'counterpartyId',cp_id,'counterpartyRevision',cp_rev);
 PERFORM security.require_trade_parties(catalog,booking,at_time);

 IF jsonb_typeof(payload->'sides')<>'array' OR jsonb_array_length(payload->'sides')<>2
 THEN RAISE EXCEPTION 'iso_ftr_composition';END IF;

 -- Verify every curve-marked option period pins an actual curve member inside the sealed definition revision
 IF EXISTS(
  SELECT 1 FROM jsonb_array_elements(payload->'sides') s(val)
  CROSS JOIN LATERAL jsonb_array_elements(coalesce(s.val->'terms'->'periods','[]'::jsonb)) p(val)
  WHERE (nullif(p.val->>'pathCurveCode','') IS NOT NULL AND NOT EXISTS(
    SELECT 1 FROM market_data.curve_members cm
    WHERE(cm.catalog_id,cm.revision_id,cm.curve_code,cm.contract_id)=(catalog,def_rev,p.val->>'pathCurveCode',(p.val->>'pathContractId')::uuid)))
   OR (nullif(p.val->>'sinkCurveCode','') IS NOT NULL AND NOT EXISTS(
    SELECT 1 FROM market_data.curve_members cm
    WHERE(cm.catalog_id,cm.revision_id,cm.curve_code,cm.contract_id)=(catalog,def_rev,p.val->>'sinkCurveCode',(p.val->>'sinkContractId')::uuid)))
   OR (nullif(p.val->>'sourceCurveCode','') IS NOT NULL AND NOT EXISTS(
    SELECT 1 FROM market_data.curve_members cm
    WHERE(cm.catalog_id,cm.revision_id,cm.curve_code,cm.contract_id)=(catalog,def_rev,p.val->>'sourceCurveCode',(p.val->>'sourceContractId')::uuid)))
 ) THEN RAISE EXCEPTION 'iso_ftr_curve';END IF;

 SELECT coalesce(max(publication_order),0)+1 INTO pub FROM trading.publications WHERE catalog_id=catalog;
 INSERT INTO trading.publications VALUES(catalog,pub,pg_current_xact_id());

 -- Atomic D516 deduplication of option Sides under lock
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
  SELECT s.id INTO s_id FROM trading.iso_ftr_option_sides s
   WHERE s.catalog_id=catalog AND s.side_kind=s_kind AND s.economic_hash=s_hash AND s.economic_canonical=s_canon
   ORDER BY s.id ASC LIMIT 1;
  IF s_id IS NULL THEN
   s_id:=coalesce(nullif(side_row->>'proposedSideId','')::uuid,gen_random_uuid());
   INSERT INTO trading.iso_ftr_option_sides VALUES(catalog,s_id,s_kind,ref_cat,ref_rev,iso_code,s_ver,s_hash,s_canon,s_terms,actor,pub);
  END IF;
  resolved_sides:=resolved_sides||jsonb_build_array(jsonb_build_object('slot',s_slot,'sideId',s_id,'sideKind',s_kind,'coefficient',s_coeff,'role',s_role));
  s_slot:=s_slot+1;
 END LOOP;

 inst_version:=payload->>'instrumentEconomicVersion';
 inst_canonical:=payload->>'instrumentEconomicCanonical';
 inst_terms:=payload->'instrumentTerms';
 IF inst_canonical IS NULL OR length(inst_canonical)<2 THEN RAISE EXCEPTION 'iso_ftr_composition';END IF;
 inst_hash:=sha256(convert_to(inst_canonical,'UTF8'));

 SELECT h.instrument_id INTO existing_inst
  FROM trading.iso_ftr_option_instruments h
  JOIN trading.instruments i ON(i.catalog_id,i.id)=(h.catalog_id,h.instrument_id)
  WHERE h.catalog_id=catalog AND h.economic_hash=inst_hash AND h.economic_canonical=inst_canonical
   AND h.definition_revision_id=def_rev AND i.effective_at<=at_time
   AND (SELECT jsonb_agg(jsonb_build_object('slot',m.slot,'sideId',m.side_id,'sideKind',m.side_kind,'coefficient',m.coefficient,'role',m.role) ORDER BY m.slot)
        FROM trading.iso_ftr_option_memberships m WHERE(m.catalog_id,m.instrument_id)=(h.catalog_id,h.instrument_id)) = resolved_sides
  ORDER BY h.instrument_id ASC LIMIT 1;

 IF existing_inst IS NOT NULL THEN
  inst_id:=existing_inst;
 ELSE
  inst_id:=coalesce(nullif(payload->>'proposedInstrumentId','')::uuid,gen_random_uuid());
  SELECT least(at_time,coalesce(min(effective_from::timestamp AT TIME ZONE 'UTC'),at_time)) INTO inst_effective_at
   FROM market_data.revision_periods WHERE(catalog_id,revision_id)=(catalog,def_rev);
  INSERT INTO trading.instruments VALUES(catalog,inst_id,pub,inst_effective_at);
  INSERT INTO trading.iso_ftr_option_instruments VALUES(
   catalog,inst_id,ref_cat,ref_rev,iso_code,def_rev,src_node,sink_node,sink_sp,tou_id,tou_code,
   d_from,d_to,val_policy,opt_settle_policy,vol_mode,bill_policy,unit_basis,acq_price,total_mw_price,ccy_code,
   inst_version,inst_hash,inst_canonical,inst_terms,actor,pub);
  FOR side_row IN SELECT value FROM jsonb_array_elements(resolved_sides) LOOP
   INSERT INTO trading.iso_ftr_option_memberships VALUES(
    catalog,inst_id,(side_row->>'slot')::integer,(side_row->>'sideId')::uuid,
    side_row->>'sideKind',(side_row->>'coefficient')::numeric,side_row->>'role');
  END LOOP;
 END IF;

 v_binding_id:=gen_random_uuid();
 PERFORM security.stamp_trade_booking(catalog);
 INSERT INTO trading.trades(catalog_id,id,book_id,operation_id,actor_id,request,publication_order,effective_at)
  VALUES(catalog,v_trade_id,v_book_id,req_id,actor,payload,pub,at_time);
 INSERT INTO trading.iso_ftr_option_trade_revisions(
  catalog_id,trade_id,revision,binding_id,instrument_id,book_id,definition_revision_id,iso_account_id,
  mw_quantity,acquisition_kind,entitlement_settlement_basis,auction_id,external_award_id,
  trade_date,legal_entity_id,legal_entity_revision,counterparty_id,counterparty_revision,
  executed_at,booking_facts,memo,actor_id,publication_order,effective_at)
 VALUES(
  catalog,v_trade_id,1,v_binding_id,inst_id,v_book_id,def_rev,acct_id,
  mw_qty,acq_kind,settle_basis,auct_id,ext_award,
  t_date,le_id,le_rev,cp_id,cp_rev,
  at_time,jsonb_build_object('implementation','iso_ftr_option_booking_v1','capturedAt',to_char(at_time AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS"Z"')),
  memo_val,actor,pub,at_time);

 SELECT tr.reference_number,ir.reference_number INTO STRICT trade_num,inst_num
  FROM trading.trade_references tr JOIN trading.instrument_references ir ON(ir.catalog_id,ir.instrument_id)=(tr.catalog_id,inst_id)
  WHERE(tr.catalog_id,tr.trade_id)=(catalog,v_trade_id);

 outcome:=jsonb_build_object(
  'requestId',req_id,'tradeId',v_trade_id,'revision',1,'bindingId',v_binding_id,'instrumentId',inst_id,
  'instrumentReused',existing_inst IS NOT NULL,
  'tradeReference','TR-'||lpad(trade_num::text,greatest(6,length(trade_num::text)),'0'),
  'instrumentReference','IN-'||lpad(inst_num::text,greatest(6,length(inst_num::text)),'0'),
  'optionSettlementPolicy',opt_settle_policy,'sinkSettlementPointType',sink_sp,
  'sides',resolved_sides,'replayed',false);
 INSERT INTO trading.iso_slice3_requests VALUES(catalog,actor,req_id,'book_option',cmd_hash,outcome);
 PERFORM security.iso_ftr_scope(catalog,'BookTrade',true);
 RETURN outcome;
EXCEPTION WHEN invalid_text_representation OR invalid_datetime_format OR check_violation OR not_null_violation
 THEN RAISE EXCEPTION 'iso_ftr_input';
END$$;

-- Record certified ISO hourly billing determinants (ERCOT §7.9.1.2 RN option derating, D238 idempotent)
CREATE FUNCTION security.iso_ftr_record_billing_determinants(catalog uuid,req_id uuid,payload jsonb) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;cmd_hash bytea;prior trading.iso_slice3_requests;
 ref_cat uuid;ref_rev uuid;iso_code text;det_kind text;prov text;sha text;ccy text;
 rows_arr jsonb;row_el jsonb;src_n uuid;sink_n uuid;sink_sp text;h_start timestamptz;h_end timestamptz;
 der_amt numeric;hdg_val numeric;rev_no integer;fhash bytea;existing settlement_data.iso_billing_determinants;
 pub integer:=NULL;inserted_cnt integer:=0;idempotent_cnt integer:=0;outcome jsonb;
BEGIN
 IF req_id IS NULL OR req_id='00000000-0000-0000-0000-000000000000' OR jsonb_typeof(payload) IS DISTINCT FROM 'object'
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 actor:=security.iso_ftr_scope(catalog,'ImportObservations',true);
 PERFORM pg_advisory_xact_lock(730849102);
 actor:=security.iso_ftr_scope(catalog,'ImportObservations',true);

 cmd_hash:=sha256(convert_to(payload::text,'UTF8'));
 SELECT * INTO prior FROM trading.iso_slice3_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,req_id);
 IF FOUND THEN
  IF prior.kind<>'record_billing_determinants' OR prior.command_hash<>cmd_hash THEN RAISE EXCEPTION 'iso_ftr_request_conflict' USING ERRCODE='40001';END IF;
  RETURN prior.outcome||jsonb_build_object('replayed',true);
 END IF;

 ref_cat:=(payload->>'isoReferenceCatalogId')::uuid;
 ref_rev:=(payload->>'isoReferenceRevisionId')::uuid;
 iso_code:=payload->>'isoMarketCode';
 det_kind:=payload->>'determinantKind';
 prov:=payload->>'provenanceKind';
 sha:=payload->>'documentSha256';
 ccy:=payload->>'currencyCode';
 rows_arr:=payload->'rows';
 IF det_kind<>'ercot_rn_ptp_option_derating_v1' OR iso_code<>'ercot' THEN RAISE EXCEPTION 'ercot_rn_option_determinants';END IF;
 IF jsonb_typeof(rows_arr)<>'array' OR jsonb_array_length(rows_arr) NOT BETWEEN 1 AND 5000 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 IF security.reference_access(ref_cat,'ReadMarketData') IS NOT TRUE THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;
 IF NOT EXISTS(SELECT 1 FROM ref_data.iso_markets m JOIN ref_data.revisions rv ON(rv.catalog_id,rv.id)=(m.catalog_id,m.revision_id)
   WHERE(m.catalog_id,m.revision_id,m.code)=(ref_cat,ref_rev,iso_code) AND m.currency_code=ccy AND rv.state='sealed')
 THEN RAISE EXCEPTION 'iso_ftr_market_missing';END IF;

 FOR row_el IN SELECT value FROM jsonb_array_elements(rows_arr) LOOP
  src_n:=(row_el->>'sourceNodeId')::uuid;
  sink_n:=(row_el->>'sinkNodeId')::uuid;
  h_start:=(row_el->>'hourStartUtc')::timestamptz;
  h_end:=(row_el->>'hourEndUtc')::timestamptz;
  der_amt:=(row_el->>'deratingAmountPerMw')::numeric;
  hdg_val:=(row_el->>'hedgeValuePerMw')::numeric;
  rev_no:=coalesce((row_el->>'revisionNumber')::integer,1);
  IF src_n=sink_n OR der_amt<0 OR hdg_val<0 OR date_trunc('hour',h_start)<>h_start OR h_end-h_start<>interval '1 hour' THEN RAISE EXCEPTION 'ercot_rn_option_determinants';END IF;
  IF NOT EXISTS(SELECT 1 FROM market_data.iso_pricing_nodes n WHERE(n.catalog_id,n.id,n.iso_market_code)=(catalog,src_n,iso_code))
  THEN RAISE EXCEPTION 'iso_ftr_node_missing';END IF;
  SELECT n.settlement_point_type INTO sink_sp FROM market_data.iso_pricing_nodes n WHERE(n.catalog_id,n.id,n.iso_market_code)=(catalog,sink_n,iso_code);
  IF NOT FOUND THEN RAISE EXCEPTION 'iso_ftr_node_missing';END IF;
  IF sink_sp NOT IN('RN','PCCRN','LCCRN','PUN') THEN RAISE EXCEPTION 'ercot_rn_option_settlement_point';END IF;

  fhash:=sha256(convert_to(jsonb_build_object('iso',iso_code,'kind',det_kind,'src',src_n,'sink',sink_n,'start',to_char(h_start AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS"Z"'),'der',trim_scale(der_amt)::text,'hdg',trim_scale(hdg_val)::text,'ccy',ccy,'rev',rev_no,'prov',prov,'sha',sha)::text,'UTF8'));
  SELECT * INTO existing FROM settlement_data.iso_billing_determinants d
   WHERE(d.catalog_id,d.iso_market_code,d.determinant_kind,d.source_node_id,d.sink_node_id,d.hour_start_utc,d.revision_number)=(catalog,iso_code,det_kind,src_n,sink_n,h_start,rev_no);
  IF FOUND THEN
   IF existing.fact_hash<>fhash THEN RAISE EXCEPTION 'iso_ftr_determinant_conflict' USING ERRCODE='40001';END IF;
   idempotent_cnt:=idempotent_cnt+1;
  ELSE
   IF pub IS NULL THEN
    SELECT coalesce(max(publication_order),0)+1 INTO pub FROM trading.publications WHERE catalog_id=catalog;
    INSERT INTO trading.publications VALUES(catalog,pub,pg_current_xact_id());
   END IF;
   INSERT INTO settlement_data.iso_billing_determinants VALUES(
    catalog,gen_random_uuid(),ref_cat,ref_rev,iso_code,det_kind,src_n,sink_n,h_start,h_end,
    der_amt,hdg_val,ccy,rev_no,prov,sha,actor,pub,fhash);
   inserted_cnt:=inserted_cnt+1;
  END IF;
 END LOOP;

 outcome:=jsonb_build_object('isoMarketCode',iso_code,'determinantKind',det_kind,'insertedCount',inserted_cnt,'idempotentCount',idempotent_cnt,'replayed',false);
 INSERT INTO trading.iso_slice3_requests VALUES(catalog,actor,req_id,'record_billing_determinants',cmd_hash,outcome);
 PERFORM security.iso_ftr_scope(catalog,'ImportObservations',true);
 RETURN outcome;
EXCEPTION WHEN invalid_text_representation OR invalid_datetime_format OR check_violation OR not_null_violation
 THEN RAISE EXCEPTION 'iso_ftr_input';
END$$;

-- Allocate an LSE Auction Revenue Right (ARR) with D516 deduplication and D542 official trade-ledger registration
CREATE FUNCTION security.iso_arr_allocate(catalog uuid,req_id uuid,payload jsonb,at_time timestamptz) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;cmd_hash bytea;prior trading.iso_slice3_requests;
 v_trade_id uuid;v_binding_id uuid;v_book_id uuid;def_rev uuid;ref_cat uuid;ref_rev uuid;iso_code text;
 acct_id uuid;src_node uuid;sink_node uuid;tou_id uuid;tou_code text;stage_c text;auct_id uuid;
 d_from date;d_to date;ccy_code text;alloc_mw numeric;ext_alloc text;
 t_date date;le_id uuid;le_rev integer;cp_id uuid;cp_rev integer;memo_val text;
 s_ver text;s_canon text;s_hash bytea;s_terms jsonb;s_id uuid;
 inst_ver text;inst_canon text;inst_hash bytea;inst_terms jsonb;inst_id uuid;existing_inst uuid;
 pub integer;inst_effective_at timestamptz;booking jsonb;trade_num integer;inst_num integer;outcome jsonb;
BEGIN
 IF req_id IS NULL OR req_id='00000000-0000-0000-0000-000000000000'
  OR jsonb_typeof(payload) IS DISTINCT FROM 'object' OR at_time IS NULL OR NOT isfinite(at_time)
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 actor:=security.iso_ftr_scope(catalog,'BookTrade',true);
 IF security.trading_access(catalog,'BookTrade') IS NOT TRUE THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;
 PERFORM pg_advisory_xact_lock(730849102);
 actor:=security.iso_ftr_scope(catalog,'BookTrade',true);

 cmd_hash:=sha256(convert_to(coalesce(payload->'commandEnvelope',jsonb_build_object('payload',payload,'at',to_char(at_time AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"')))::text,'UTF8'));
 SELECT * INTO prior FROM trading.iso_slice3_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,req_id);
 IF FOUND THEN
  IF prior.kind<>'allocate_arr' OR prior.command_hash<>cmd_hash THEN RAISE EXCEPTION 'iso_ftr_request_conflict' USING ERRCODE='40001';END IF;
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
 stage_c:=btrim(coalesce(payload->>'stageCode',''));
 auct_id:=(payload->>'linkedAuctionId')::uuid;
 d_from:=(payload->>'deliveryFrom')::date;
 d_to:=(payload->>'deliveryTo')::date;
 ccy_code:=payload->>'currencyCode';
 alloc_mw:=(payload->>'allocatedMw')::numeric;
 ext_alloc:=nullif(btrim(coalesce(payload->>'externalAllocationId','')),'');
 t_date:=(payload->>'tradeDate')::date;
 le_id:=(payload->>'legalEntityId')::uuid;
 le_rev:=(payload->>'legalEntityRevision')::integer;
 cp_id:=(payload->>'counterpartyId')::uuid;
 cp_rev:=(payload->>'counterpartyRevision')::integer;
 memo_val:=nullif(btrim(coalesce(payload->>'memo','')),'');

 IF alloc_mw<=0 THEN RAISE EXCEPTION 'iso_arr_quantity';END IF;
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
 IF NOT EXISTS(SELECT 1 FROM settlement_data.iso_accounts a WHERE(a.catalog_id,a.id,a.iso_market_code)=(catalog,acct_id,iso_code))
 THEN RAISE EXCEPTION 'iso_ftr_account_missing';END IF;
 IF NOT EXISTS(SELECT 1 FROM market_data.iso_market_tou_classes tc
   WHERE(tc.catalog_id,tc.id,tc.iso_reference_catalog_id,tc.iso_reference_revision_id,tc.iso_market_code,tc.tou_class_code)=(catalog,tou_id,ref_cat,ref_rev,iso_code,tou_code))
 THEN RAISE EXCEPTION 'iso_ftr_tou_missing';END IF;
 IF NOT EXISTS(SELECT 1 FROM market_data.iso_pricing_nodes n WHERE(n.catalog_id,n.id,n.iso_market_code)=(catalog,src_node,iso_code))
  OR NOT EXISTS(SELECT 1 FROM market_data.iso_pricing_nodes n WHERE(n.catalog_id,n.id,n.iso_market_code)=(catalog,sink_node,iso_code))
 THEN RAISE EXCEPTION 'iso_ftr_node_missing';END IF;
 IF NOT EXISTS(SELECT 1 FROM market_data.iso_auctions a
   WHERE(a.catalog_id,a.id,a.iso_reference_catalog_id,a.iso_reference_revision_id,a.iso_market_code)=(catalog,auct_id,ref_cat,ref_rev,iso_code)
    AND a.delivery_from<=d_from AND a.delivery_to>=d_to)
 THEN RAISE EXCEPTION 'iso_ftr_auction_missing';END IF;

 booking:=jsonb_build_object('tradeDate',to_char(t_date,'YYYY-MM-DD'),'legalEntityId',le_id,'legalEntityRevision',le_rev,'counterpartyId',cp_id,'counterpartyRevision',cp_rev);
 PERFORM security.require_trade_parties(catalog,booking,at_time);

 s_ver:=payload->>'sideEconomicVersion';
 s_canon:=payload->>'sideEconomicCanonical';
 s_terms:=payload->'sideTerms';
 inst_ver:=payload->>'instrumentEconomicVersion';
 inst_canon:=payload->>'instrumentEconomicCanonical';
 inst_terms:=payload->'instrumentTerms';
 IF s_canon IS NULL OR length(s_canon)<2 OR inst_canon IS NULL OR length(inst_canon)<2 THEN RAISE EXCEPTION 'iso_ftr_composition';END IF;
 s_hash:=sha256(convert_to(s_canon,'UTF8'));
 inst_hash:=sha256(convert_to(inst_canon,'UTF8'));

 SELECT coalesce(max(publication_order),0)+1 INTO pub FROM trading.publications WHERE catalog_id=catalog;
 INSERT INTO trading.publications VALUES(catalog,pub,pg_current_xact_id());

 SELECT s.id INTO s_id FROM trading.iso_arr_sides s
  WHERE s.catalog_id=catalog AND s.economic_hash=s_hash AND s.economic_canonical=s_canon
  ORDER BY s.id ASC LIMIT 1;
 IF s_id IS NULL THEN
  s_id:=coalesce(nullif(payload->>'proposedSideId','')::uuid,gen_random_uuid());
  INSERT INTO trading.iso_arr_sides VALUES(catalog,s_id,ref_cat,ref_rev,iso_code,s_ver,s_hash,s_canon,s_terms,actor,pub);
 END IF;

 SELECT h.instrument_id INTO existing_inst
  FROM trading.iso_arr_instruments h JOIN trading.instruments i ON(i.catalog_id,i.id)=(h.catalog_id,h.instrument_id)
  WHERE h.catalog_id=catalog AND h.side_id=s_id AND h.economic_hash=inst_hash AND h.economic_canonical=inst_canon
   AND h.definition_revision_id=def_rev AND i.effective_at<=at_time
  ORDER BY h.instrument_id ASC LIMIT 1;

 IF existing_inst IS NOT NULL THEN
  inst_id:=existing_inst;
 ELSE
  inst_id:=coalesce(nullif(payload->>'proposedInstrumentId','')::uuid,gen_random_uuid());
  SELECT least(at_time,coalesce(min(effective_from::timestamp AT TIME ZONE 'UTC'),at_time)) INTO inst_effective_at
   FROM market_data.revision_periods WHERE(catalog_id,revision_id)=(catalog,def_rev);
  INSERT INTO trading.instruments VALUES(catalog,inst_id,pub,inst_effective_at);
  INSERT INTO trading.iso_arr_instruments VALUES(
   catalog,inst_id,s_id,ref_cat,ref_rev,iso_code,def_rev,src_node,sink_node,tou_id,tou_code,
   stage_c,auct_id,d_from,d_to,ccy_code,inst_ver,inst_hash,inst_canon,inst_terms,actor,pub);
 END IF;

 v_binding_id:=gen_random_uuid();
 PERFORM security.stamp_trade_booking(catalog);
 INSERT INTO trading.trades(catalog_id,id,book_id,operation_id,actor_id,request,publication_order,effective_at)
  VALUES(catalog,v_trade_id,v_book_id,req_id,actor,payload,pub,at_time);
 INSERT INTO trading.iso_arr_allocations(
  catalog_id,trade_id,revision,binding_id,instrument_id,book_id,definition_revision_id,iso_account_id,
  external_allocation_id,allocated_mw,trade_date,legal_entity_id,legal_entity_revision,
  counterparty_id,counterparty_revision,executed_at,booking_facts,memo,actor_id,publication_order,effective_at)
 VALUES(
  catalog,v_trade_id,1,v_binding_id,inst_id,v_book_id,def_rev,acct_id,
  ext_alloc,alloc_mw,t_date,le_id,le_rev,cp_id,cp_rev,at_time,
  jsonb_build_object('implementation','iso_arr_allocation_v1','capturedAt',to_char(at_time AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS"Z"')),
  memo_val,actor,pub,at_time);

 SELECT tr.reference_number,ir.reference_number INTO STRICT trade_num,inst_num
  FROM trading.trade_references tr JOIN trading.instrument_references ir ON(ir.catalog_id,ir.instrument_id)=(tr.catalog_id,inst_id)
  WHERE(tr.catalog_id,tr.trade_id)=(catalog,v_trade_id);

 outcome:=jsonb_build_object(
  'requestId',req_id,'tradeId',v_trade_id,'bindingId',v_binding_id,'instrumentId',inst_id,'sideId',s_id,
  'instrumentReused',existing_inst IS NOT NULL,
  'tradeReference','TR-'||lpad(trade_num::text,greatest(6,length(trade_num::text)),'0'),
  'instrumentReference','IN-'||lpad(inst_num::text,greatest(6,length(inst_num::text)),'0'),
  'allocatedMw',trim_scale(alloc_mw)::text,'convertedMw','0','remainingCashArrMw',trim_scale(alloc_mw)::text,'replayed',false);
 INSERT INTO trading.iso_slice3_requests VALUES(catalog,actor,req_id,'allocate_arr',cmd_hash,outcome);
 PERFORM security.iso_ftr_scope(catalog,'BookTrade',true);
 RETURN outcome;
EXCEPTION WHEN invalid_text_representation OR invalid_datetime_format OR check_violation OR not_null_violation
 THEN RAISE EXCEPTION 'iso_ftr_input';
END$$;

-- Atomic ARR self-schedule conversion into a linked zero-cost FTR Obligation with strict MW conservation
CREATE FUNCTION security.iso_arr_convert_to_ftr(catalog uuid,req_id uuid,payload jsonb,at_time timestamptz) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;cmd_hash bytea;prior trading.iso_slice3_requests;
 v_arr_trade_id uuid;convert_mw numeric;memo_val text;ftr_payload jsonb;
 arr_row trading.iso_arr_allocations;arr_inst trading.iso_arr_instruments;
 already_converted numeric;remaining_mw numeric;child_req_id uuid;ftr_outcome jsonb;
 ftr_trade_id uuid;ftr_binding_id uuid;conv_id uuid;pub integer;fhash bytea;outcome jsonb;
BEGIN
 IF req_id IS NULL OR req_id='00000000-0000-0000-0000-000000000000'
  OR jsonb_typeof(payload) IS DISTINCT FROM 'object' OR at_time IS NULL OR NOT isfinite(at_time)
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 actor:=security.iso_ftr_scope(catalog,'BookTrade',true);
 IF security.trading_access(catalog,'BookTrade') IS NOT TRUE THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;
 PERFORM pg_advisory_xact_lock(730849102);
 actor:=security.iso_ftr_scope(catalog,'BookTrade',true);

 cmd_hash:=sha256(convert_to(coalesce(payload->'commandEnvelope',jsonb_build_object('payload',payload,'at',to_char(at_time AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"')))::text,'UTF8'));
 SELECT * INTO prior FROM trading.iso_slice3_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,req_id);
 IF FOUND THEN
  IF prior.kind<>'convert_arr_to_ftr' OR prior.command_hash<>cmd_hash THEN RAISE EXCEPTION 'iso_ftr_request_conflict' USING ERRCODE='40001';END IF;
  RETURN prior.outcome||jsonb_build_object('replayed',true);
 END IF;
 IF EXISTS(SELECT 1 FROM trading.trades t WHERE(t.catalog_id,t.operation_id)=(catalog,req_id))
  OR EXISTS(SELECT 1 FROM trading.iso_ftr_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,req_id))
 THEN RAISE EXCEPTION 'iso_ftr_request_conflict' USING ERRCODE='40001';END IF;

 v_arr_trade_id:=(payload->>'arrTradeId')::uuid;
 convert_mw:=(payload->>'convertMw')::numeric;
 memo_val:=nullif(btrim(coalesce(payload->>'memo','')),'');
 ftr_payload:=payload->'ftrBookingPayload';

 IF convert_mw<=0 THEN RAISE EXCEPTION 'iso_arr_conversion_quantity';END IF;
 IF jsonb_typeof(ftr_payload) IS DISTINCT FROM 'object' THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 IF ftr_payload->>'acquisitionKind' IS DISTINCT FROM 'arr_self_schedule_zero_cost'
  OR (ftr_payload->>'mwQuantity')::numeric<>convert_mw
  OR (ftr_payload->>'acquisitionPrice')::numeric<>0
  OR (ftr_payload->>'totalPerMwPrice')::numeric<>0
 THEN RAISE EXCEPTION 'iso_arr_conversion_terms';END IF;

 SELECT * INTO arr_row FROM trading.iso_arr_allocations a WHERE(a.catalog_id,a.trade_id)=(catalog,v_arr_trade_id);
 IF NOT FOUND THEN RAISE EXCEPTION 'iso_arr_missing';END IF;
 IF at_time<arr_row.effective_at THEN RAISE EXCEPTION 'iso_arr_conversion_terms';END IF;
 SELECT * INTO arr_inst FROM trading.iso_arr_instruments i WHERE(i.catalog_id,i.instrument_id)=(catalog,arr_row.instrument_id);
 IF NOT FOUND THEN RAISE EXCEPTION 'iso_arr_missing';END IF;

 -- Verify FTR booking matches the ARR's exact path, market, TOU class, window, account, book, reference revision, definition, and linked auction
 IF (ftr_payload->>'isoMarketCode')<>arr_inst.iso_market_code
  OR (ftr_payload->>'isoReferenceCatalogId')::uuid<>arr_inst.iso_reference_catalog_id
  OR (ftr_payload->>'isoReferenceRevisionId')::uuid<>arr_inst.iso_reference_revision_id
  OR (ftr_payload->>'definitionRevisionId')::uuid<>arr_inst.definition_revision_id
  OR nullif(ftr_payload->>'auctionId','')::uuid IS DISTINCT FROM arr_inst.linked_auction_id
  OR (ftr_payload->>'sourceNodeId')::uuid<>arr_inst.source_node_id
  OR (ftr_payload->>'sinkNodeId')::uuid<>arr_inst.sink_node_id
  OR (ftr_payload->>'touClassId')::uuid<>arr_inst.tou_class_id
  OR (ftr_payload->>'deliveryFrom')::date<>arr_inst.delivery_from
  OR (ftr_payload->>'deliveryTo')::date<>arr_inst.delivery_to
  OR (ftr_payload->>'isoAccountId')::uuid<>arr_row.iso_account_id
  OR (ftr_payload->>'bookId')::uuid<>arr_row.book_id
 THEN RAISE EXCEPTION 'iso_arr_conversion_terms';END IF;

 -- Atomic MW conservation under lock: SUM(converted_mw) + convert_mw <= allocated_mw
 SELECT coalesce(sum(c.converted_mw),0) INTO already_converted
  FROM trading.iso_arr_conversions c WHERE(c.catalog_id,c.arr_trade_id)=(catalog,v_arr_trade_id);
 IF already_converted+convert_mw>arr_row.allocated_mw THEN
  RAISE EXCEPTION 'iso_arr_over_conversion';
 END IF;

 child_req_id:=gen_random_uuid();
 ftr_outcome:=security.iso_ftr_book_obligation(catalog,child_req_id,ftr_payload,at_time);
 ftr_trade_id:=(ftr_outcome->>'tradeId')::uuid;
 ftr_binding_id:=(ftr_outcome->>'bindingId')::uuid;

 SELECT coalesce(max(publication_order),0)+1 INTO pub FROM trading.publications WHERE catalog_id=catalog;
 INSERT INTO trading.publications VALUES(catalog,pub,pg_current_xact_id());
 conv_id:=gen_random_uuid();
 fhash:=sha256(convert_to(jsonb_build_object('arr',v_arr_trade_id,'mw',trim_scale(convert_mw)::text,'ftr',ftr_trade_id,'at',to_char(at_time AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"'))::text,'UTF8'));
 INSERT INTO trading.iso_arr_conversions VALUES(
  catalog,conv_id,v_arr_trade_id,convert_mw,ftr_trade_id,ftr_binding_id,true,at_time,memo_val,actor,pub,fhash);

 remaining_mw:=arr_row.allocated_mw-(already_converted+convert_mw);
 outcome:=jsonb_build_object(
  'requestId',req_id,'conversionId',conv_id,'arrTradeId',v_arr_trade_id,
  'allocatedMw',trim_scale(arr_row.allocated_mw)::text,
  'convertedMw',trim_scale(convert_mw)::text,
  'totalConvertedMw',trim_scale(already_converted+convert_mw)::text,
  'remainingCashArrMw',trim_scale(remaining_mw)::text,
  'linkedFtrTradeId',ftr_trade_id,'linkedFtrBindingId',ftr_binding_id,
  'linkedFtrTradeReference',ftr_outcome->>'tradeReference',
  'linkedFtrInstrumentId',ftr_outcome->>'instrumentId',
  'replayed',false);
 INSERT INTO trading.iso_slice3_requests VALUES(catalog,actor,req_id,'convert_arr_to_ftr',cmd_hash,outcome);
 PERFORM security.iso_ftr_scope(catalog,'BookTrade',true);
 RETURN outcome;
EXCEPTION WHEN invalid_text_representation OR invalid_datetime_format OR check_violation OR not_null_violation
 THEN RAISE EXCEPTION 'iso_ftr_input';
END$$;

-- Save an immutable pre-auction bid portfolio revision and bid blocks (D238 idempotent)
CREATE FUNCTION security.iso_ftr_save_bid_portfolio(catalog uuid,req_id uuid,payload jsonb) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;cmd_hash bytea;prior trading.iso_slice3_requests;
 ref_cat uuid;ref_rev uuid;iso_code text;acct_id uuid;bk_id uuid;auct_id uuid;
 port_code text;rev_no integer;cred_lim numeric;ccy text;memo_val text;
 supports_opt boolean;bids_arr jsonb;bid_el jsonb;b_ord integer:=0;
 b_code text;src_n uuid;sink_n uuid;tou_id uuid;tou_c text;r_kind text;b_mw numeric;b_px numeric;u_basis text;est_cr numeric;
 fhash bytea;existing trading.iso_auction_bid_portfolios;port_id uuid;pub integer;outcome jsonb;
BEGIN
 IF req_id IS NULL OR req_id='00000000-0000-0000-0000-000000000000' OR jsonb_typeof(payload) IS DISTINCT FROM 'object'
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 actor:=security.iso_ftr_scope(catalog,'BookTrade',true);
 IF security.trading_access(catalog,'BookTrade') IS NOT TRUE THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;
 PERFORM pg_advisory_xact_lock(730849102);
 actor:=security.iso_ftr_scope(catalog,'BookTrade',true);

 cmd_hash:=sha256(convert_to(payload::text,'UTF8'));
 SELECT * INTO prior FROM trading.iso_slice3_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,req_id);
 IF FOUND THEN
  IF prior.kind<>'save_bid_portfolio' OR prior.command_hash<>cmd_hash THEN RAISE EXCEPTION 'iso_ftr_request_conflict' USING ERRCODE='40001';END IF;
  RETURN prior.outcome||jsonb_build_object('replayed',true);
 END IF;

 ref_cat:=(payload->>'isoReferenceCatalogId')::uuid;
 ref_rev:=(payload->>'isoReferenceRevisionId')::uuid;
 iso_code:=payload->>'isoMarketCode';
 acct_id:=(payload->>'isoAccountId')::uuid;
 bk_id:=(payload->>'bookId')::uuid;
 auct_id:=(payload->>'auctionId')::uuid;
 port_code:=btrim(coalesce(payload->>'portfolioCode',''));
 rev_no:=coalesce((payload->>'revisionNumber')::integer,1);
 cred_lim:=nullif(payload->>'creditLimit','')::numeric;
 ccy:=payload->>'currencyCode';
 memo_val:=nullif(btrim(coalesce(payload->>'memo','')),'');
 bids_arr:=payload->'bids';

 IF jsonb_typeof(bids_arr)<>'array' OR jsonb_array_length(bids_arr) NOT BETWEEN 1 AND 500 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
 IF security.reference_access(ref_cat,'ReadMarketData') IS NOT TRUE THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;
 SELECT m.ftr_supports_options INTO supports_opt
  FROM ref_data.iso_markets m JOIN ref_data.revisions rv ON(rv.catalog_id,rv.id)=(m.catalog_id,m.revision_id)
  WHERE(m.catalog_id,m.revision_id,m.code)=(ref_cat,ref_rev,iso_code) AND m.currency_code=ccy AND rv.state='sealed';
 IF NOT FOUND THEN RAISE EXCEPTION 'iso_ftr_market_missing';END IF;
 IF NOT EXISTS(SELECT 1 FROM settlement_data.iso_accounts a WHERE(a.catalog_id,a.id,a.iso_market_code)=(catalog,acct_id,iso_code))
 THEN RAISE EXCEPTION 'iso_ftr_account_missing';END IF;
 IF NOT EXISTS(SELECT 1 FROM trading.books b WHERE(b.catalog_id,b.id)=(catalog,bk_id))
 THEN RAISE EXCEPTION 'iso_ftr_book_missing';END IF;
 IF NOT EXISTS(SELECT 1 FROM market_data.iso_auctions a
   WHERE(a.catalog_id,a.id,a.iso_reference_catalog_id,a.iso_reference_revision_id,a.iso_market_code)=(catalog,auct_id,ref_cat,ref_rev,iso_code))
 THEN RAISE EXCEPTION 'iso_ftr_auction_missing';END IF;

 fhash:=sha256(convert_to(jsonb_build_object('iso',iso_code,'acct',acct_id,'book',bk_id,'auct',auct_id,'code',port_code,'rev',rev_no,'limit',CASE WHEN cred_lim IS NULL THEN NULL ELSE trim_scale(cred_lim)::text END,'ccy',ccy,'memo',memo_val,'bids',bids_arr)::text,'UTF8'));
 SELECT * INTO existing FROM trading.iso_auction_bid_portfolios p
  WHERE(p.catalog_id,p.iso_account_id,p.auction_id,p.portfolio_code,p.revision_number)=(catalog,acct_id,auct_id,port_code,rev_no);
 IF FOUND THEN
  IF existing.fact_hash<>fhash THEN RAISE EXCEPTION 'iso_ftr_bid_conflict' USING ERRCODE='40001';END IF;
  outcome:=jsonb_build_object('bidPortfolioId',existing.id,'portfolioCode',existing.portfolio_code,'revisionNumber',existing.revision_number,'bidCount',jsonb_array_length(bids_arr),'created',false,'replayed',false);
 ELSE
  SELECT coalesce(max(publication_order),0)+1 INTO pub FROM trading.publications WHERE catalog_id=catalog;
  INSERT INTO trading.publications VALUES(catalog,pub,pg_current_xact_id());
  port_id:=gen_random_uuid();
  INSERT INTO trading.iso_auction_bid_portfolios VALUES(
   catalog,port_id,ref_cat,ref_rev,iso_code,acct_id,bk_id,auct_id,port_code,rev_no,cred_lim,ccy,memo_val,actor,pub,fhash);

  FOR bid_el IN SELECT value FROM jsonb_array_elements(bids_arr) LOOP
   b_code:=btrim(coalesce(bid_el->>'bidCode',''));
   src_n:=(bid_el->>'sourceNodeId')::uuid;
   sink_n:=(bid_el->>'sinkNodeId')::uuid;
   tou_id:=(bid_el->>'touClassId')::uuid;
   tou_c:=btrim(coalesce(bid_el->>'touClassCode',''));
   r_kind:=bid_el->>'rightKind';
   b_mw:=(bid_el->>'bidMw')::numeric;
   b_px:=(bid_el->>'bidPricePerMw')::numeric;
   u_basis:=bid_el->>'priceUnitBasis';
   est_cr:=(bid_el->>'estimatedCreditRequired')::numeric;
   IF r_kind='option' AND supports_opt IS NOT TRUE THEN RAISE EXCEPTION 'iso_ftr_options_unsupported';END IF;
   IF b_code='' OR src_n=sink_n OR b_mw<=0 OR est_cr<0 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
   IF EXISTS(SELECT 1 FROM trading.iso_auction_bids b WHERE(b.catalog_id,b.bid_portfolio_id,b.bid_code)=(catalog,port_id,b_code))
   THEN RAISE EXCEPTION 'iso_ftr_input';END IF;
   IF NOT EXISTS(SELECT 1 FROM market_data.iso_pricing_nodes n WHERE(n.catalog_id,n.id,n.iso_market_code)=(catalog,src_n,iso_code))
    OR NOT EXISTS(SELECT 1 FROM market_data.iso_pricing_nodes n WHERE(n.catalog_id,n.id,n.iso_market_code)=(catalog,sink_n,iso_code))
   THEN RAISE EXCEPTION 'iso_ftr_node_missing';END IF;
   IF NOT EXISTS(SELECT 1 FROM market_data.iso_market_tou_classes tc
     WHERE(tc.catalog_id,tc.id,tc.iso_reference_catalog_id,tc.iso_reference_revision_id,tc.iso_market_code,tc.tou_class_code)=(catalog,tou_id,ref_cat,ref_rev,iso_code,tou_c))
   THEN RAISE EXCEPTION 'iso_ftr_tou_missing';END IF;
   INSERT INTO trading.iso_auction_bids VALUES(
    catalog,gen_random_uuid(),port_id,b_ord,b_code,iso_code,src_n,sink_n,tou_id,tou_c,r_kind,b_mw,b_px,u_basis,est_cr);
   b_ord:=b_ord+1;
  END LOOP;
  outcome:=jsonb_build_object('bidPortfolioId',port_id,'portfolioCode',port_code,'revisionNumber',rev_no,'bidCount',b_ord,'created',true,'replayed',false);
 END IF;

 INSERT INTO trading.iso_slice3_requests VALUES(catalog,actor,req_id,'save_bid_portfolio',cmd_hash,outcome);
 PERFORM security.iso_ftr_scope(catalog,'BookTrade',true);
 RETURN outcome;
EXCEPTION WHEN invalid_text_representation OR check_violation OR not_null_violation
 THEN RAISE EXCEPTION 'iso_ftr_input';
END$$;

-- Option position inventory scope (runtime + durable risk worker)
CREATE FUNCTION security.iso_ftr_option_position_scope(catalog uuid,books uuid[],portfolios uuid[],trades uuid[]) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE ctx_cat uuid;context uuid;as_of timestamptz;result jsonb;complete boolean;
BEGIN
 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);
 IF books IS NULL OR portfolios IS NULL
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
  SELECT DISTINCT ON(r.trade_id) r.* FROM trading.iso_ftr_option_trade_revisions r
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
 LEFT JOIN trading.iso_ftr_option_instruments h USING(catalog_id,instrument_id)
 LEFT JOIN trading.trade_references tr ON(tr.catalog_id,tr.trade_id)=(r.catalog_id,r.trade_id);

 IF complete IS NOT TRUE THEN RAISE EXCEPTION 'iso_ftr_unavailable' USING ERRCODE='42501';END IF;
 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);
 RETURN result;
END$$;

-- Full FTR / CRR Option position read (runtime + durable risk worker)
CREATE FUNCTION security.read_iso_ftr_option_positions(catalog uuid,books uuid[],portfolios uuid[],trades uuid[]) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE inventory jsonb;result jsonb;
BEGIN
 inventory:=security.iso_ftr_option_position_scope(catalog,books,portfolios,trades);
 SELECT coalesce(jsonb_agg(jsonb_build_object(
  'head',jsonb_build_object(
   'trade_id',r.trade_id,'revision',r.revision,'binding_id',r.binding_id,'instrument_id',r.instrument_id,
   'book_id',r.book_id,'definition_revision_id',r.definition_revision_id,'iso_account_id',r.iso_account_id,
   'mw_quantity',r.mw_quantity::text,'acquisition_kind',r.acquisition_kind,
   'entitlement_settlement_basis',r.entitlement_settlement_basis,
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
   'sink_settlement_point_type',h.sink_settlement_point_type,
   'tou_class_id',h.tou_class_id,'tou_class_code',h.tou_class_code,'tou_class_display_name',tc.display_name,'tou_selection',tc.tou_selection,
   'tou_product_id',tc.tou_product_id,'tou_product_version',tc.tou_product_version,
   'delivery_from',to_char(h.delivery_from,'YYYY-MM-DD'),'delivery_to',to_char(h.delivery_to,'YYYY-MM-DD'),
   'valuation_policy',h.valuation_policy,'option_settlement_policy',h.option_settlement_policy,
   'volatility_input_mode',h.volatility_input_mode,'billing_schedule_policy',h.billing_schedule_policy,
   'price_unit_basis',h.price_unit_basis,'acquisition_price',h.acquisition_price::text,
   'total_per_mw_price',h.total_per_mw_price::text,'economic_version',h.economic_version,'terms',h.terms),
  'members',(SELECT jsonb_agg(jsonb_build_object(
    'slot',mb.slot,'side_id',mb.side_id,'side_kind',mb.side_kind,'coefficient',mb.coefficient::text,
    'role',mb.role,'economic_version',sd.economic_version,'terms',sd.terms) ORDER BY mb.slot)
    FROM trading.iso_ftr_option_memberships mb JOIN trading.iso_ftr_option_sides sd ON(sd.catalog_id,sd.id)=(mb.catalog_id,mb.side_id)
    WHERE(mb.catalog_id,mb.instrument_id)=(h.catalog_id,h.instrument_id)),
  'account',jsonb_build_object('id',ac.id,'external_account_id',ac.external_account_id,'display_name',ac.display_name,'account_role',ac.account_role)
 ) ORDER BY tr.reference_number),'[]'::jsonb)
 INTO result
 FROM jsonb_array_elements(inventory) inv(val)
 JOIN trading.iso_ftr_option_trade_revisions r ON(r.catalog_id,r.trade_id,r.revision)=(catalog,(inv.val->>'trade_id')::uuid,(inv.val->>'revision')::integer)
 JOIN trading.books bk ON(bk.catalog_id,bk.id)=(r.catalog_id,r.book_id)
 JOIN trading.portfolios pf ON(pf.catalog_id,pf.id)=(bk.catalog_id,bk.portfolio_id)
 JOIN trading.iso_ftr_option_instruments h ON(h.catalog_id,h.instrument_id)=(r.catalog_id,r.instrument_id)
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
 PERFORM security.iso_ftr_option_position_scope(catalog,books,portfolios,trades);
 RETURN result;
END$$;

-- Worker-safe D375-filtered option MTA marks and ERCOT §7.9.1.2 billing determinants for one option path
CREATE FUNCTION security.read_iso_ftr_option_evidence(
 catalog uuid,
 ref_catalog uuid,
 ref_revision uuid,
 p_iso_code text,
 p_src_node_id uuid,
 p_sink_node_id uuid,
 p_tou_class_filter text,
 p_from_utc timestamptz,
 p_to_utc timestamptz,
 include_mta boolean,
 include_determinants boolean
) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE mta_json jsonb:='[]'::jsonb;dets_json jsonb:='[]'::jsonb;
BEGIN
 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);
 IF security.market_access(catalog,'ReadMarketData') IS NOT TRUE
  OR security.reference_access(ref_catalog,'ReadMarketData') IS NOT TRUE
  OR security.reference_version_visible(ref_catalog,ref_revision) IS NOT TRUE
 THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;
 IF p_src_node_id IS NULL OR p_sink_node_id IS NULL OR p_src_node_id=p_sink_node_id
  OR p_iso_code IS NULL OR btrim(p_iso_code)='' OR p_from_utc IS NULL OR p_to_utc IS NULL OR p_to_utc<=p_from_utc
 THEN RAISE EXCEPTION 'iso_ftr_input';END IF;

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
        =(catalog,ref_catalog,ref_revision,p_iso_code)
    AND a.status IN('cleared','finalized') AND a.clearing_known_at IS NOT NULL
    AND p.right_type='option' AND p.source_node_id=p_src_node_id AND p.sink_node_id=p_sink_node_id
    AND (p_tou_class_filter IS NULL OR p.tou_class_code=p_tou_class_filter)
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

 IF include_determinants IS TRUE THEN
  WITH latest_dets AS (
   SELECT DISTINCT ON(d.hour_start_utc)
    d.id,d.hour_start_utc,d.hour_end_utc,d.derating_amount_per_mw,d.hedge_value_per_mw,
    d.currency_code,d.revision_number,d.provenance_kind,d.document_sha256,kr.known_from
   FROM settlement_data.iso_billing_determinants d
   LEFT JOIN trading.knowledge_receipts kr ON(kr.catalog_id,kr.publication_order)=(d.catalog_id,d.publication_order)
   WHERE d.catalog_id=catalog AND d.iso_market_code=p_iso_code
    AND d.iso_reference_catalog_id=ref_catalog AND d.iso_reference_revision_id=ref_revision
    AND d.determinant_kind='ercot_rn_ptp_option_derating_v1'
    AND d.source_node_id=p_src_node_id AND d.sink_node_id=p_sink_node_id
    AND d.hour_start_utc>=p_from_utc AND d.hour_start_utc<p_to_utc
    AND security.iso_ftr_visible(d.catalog_id,d.publication_order)
   ORDER BY d.hour_start_utc,d.revision_number DESC,d.publication_order DESC
  )
  SELECT coalesce(jsonb_agg(jsonb_build_object(
   'id',d.id,'hourStartUtc',to_char(d.hour_start_utc,'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
   'hourEndUtc',to_char(d.hour_end_utc,'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
   'deratingAmountPerMw',trim_scale(d.derating_amount_per_mw)::text,
   'hedgeValuePerMw',trim_scale(d.hedge_value_per_mw)::text,
   'currencyCode',d.currency_code,'revisionNumber',d.revision_number,
   'provenanceKind',d.provenance_kind,'documentSha256',d.document_sha256,
   'knownFrom',CASE WHEN d.known_from IS NULL THEN NULL ELSE to_char(d.known_from,'YYYY-MM-DD"T"HH24:MI:SS.US"Z"') END
  ) ORDER BY d.hour_start_utc),'[]'::jsonb)
  INTO dets_json
  FROM latest_dets d;
 END IF;

 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);
 RETURN jsonb_build_object('mtaMarks',mta_json,'determinants',dets_json);
END$$;

-- ARR position inventory scope (runtime + durable risk worker)
CREATE FUNCTION security.iso_arr_position_scope(catalog uuid,books uuid[],portfolios uuid[],trades uuid[]) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE ctx_cat uuid;context uuid;as_of timestamptz;result jsonb;complete boolean;
BEGIN
 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);
 IF books IS NULL OR portfolios IS NULL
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
  SELECT DISTINCT ON(r.trade_id) r.* FROM trading.iso_arr_allocations r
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
 LEFT JOIN trading.iso_arr_instruments h USING(catalog_id,instrument_id)
 LEFT JOIN trading.trade_references tr ON(tr.catalog_id,tr.trade_id)=(r.catalog_id,r.trade_id);

 IF complete IS NOT TRUE THEN RAISE EXCEPTION 'iso_ftr_unavailable' USING ERRCODE='42501';END IF;
 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);
 RETURN result;
END$$;

-- Full ARR allocation position read with D375-visible conversions and remaining cash-settled MW
CREATE FUNCTION security.read_iso_arr_positions(catalog uuid,books uuid[],portfolios uuid[],trades uuid[]) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE inventory jsonb;context uuid;result jsonb;
BEGIN
 inventory:=security.iso_arr_position_scope(catalog,books,portfolios,trades);
 SELECT c.market_context_id INTO context FROM security.request_contexts c
  WHERE c.backend_pid=pg_backend_pid()
   AND c.transaction_id=pg_current_xact_id_if_assigned() AND c.runtime_login=session_user;
 SELECT coalesce(jsonb_agg(jsonb_build_object(
  'head',jsonb_build_object(
   'trade_id',r.trade_id,'revision',r.revision,'binding_id',r.binding_id,'instrument_id',r.instrument_id,
   'book_id',r.book_id,'definition_revision_id',r.definition_revision_id,'iso_account_id',r.iso_account_id,
   'external_allocation_id',r.external_allocation_id,
   'allocated_mw',trim_scale(r.allocated_mw)::text,
   'converted_mw',trim_scale(coalesce(conv.total_converted,0))::text,
   'remaining_cash_arr_mw',trim_scale(r.allocated_mw-coalesce(conv.total_converted,0))::text,
   'trade_date',to_char(r.trade_date,'YYYY-MM-DD'),
   'legal_entity_id',r.legal_entity_id,'legal_entity_revision',r.legal_entity_revision,'legal_entity',le.name,
   'counterparty_id',r.counterparty_id,'counterparty_revision',r.counterparty_revision,'counterparty',cp.name,
   'trade_reference',tr.reference_number,'instrument_reference',ir.reference_number,
   'booker_id',bf.booker_id,'booker_name',bf.booker_name,'booker_login',bf.booker_login,
   'executed_at',bf.executed_at,'booking_implementation',bf.implementation,'label_captured_at',bf.label_captured_at,
   'memo',r.memo,'publication_order',r.publication_order,'effective_at',r.effective_at),
  'book',jsonb_build_object('id',bk.id,'name',bk.name,'portfolio_id',bk.portfolio_id,'portfolio',pf.name),
  'instrument',jsonb_build_object(
   'instrument_id',h.instrument_id,'side_id',h.side_id,'iso_reference_catalog_id',h.iso_reference_catalog_id,
   'iso_reference_revision_id',h.iso_reference_revision_id,'iso_market_code',h.iso_market_code,
   'iso_market_name',m.name,'clock_code',m.clock_code,'currency_code',h.currency_code,'currency',ccy.display_code,
   'energy_quantity_code',m.energy_quantity_code,'power_quantity_code',m.power_quantity_code,
   'power_unit',pu.symbol,'commodity_code',pq.commodity_code,'commodity_name',comm.name,
   'source_node_id',h.source_node_id,'source_node_code',sn.node_code,'source_node_name',sn.display_name,
   'sink_node_id',h.sink_node_id,'sink_node_code',kn.node_code,'sink_node_name',kn.display_name,
   'tou_class_id',h.tou_class_id,'tou_class_code',h.tou_class_code,'tou_class_display_name',tc.display_name,
   'stage_code',h.stage_code,'linked_auction_id',h.linked_auction_id,'linked_auction_code',au.auction_code,
   'delivery_from',to_char(h.delivery_from,'YYYY-MM-DD'),'delivery_to',to_char(h.delivery_to,'YYYY-MM-DD'),
   'economic_version',h.economic_version,'side_terms',sd.terms,'terms',h.terms),
  'account',jsonb_build_object('id',ac.id,'external_account_id',ac.external_account_id,'display_name',ac.display_name,'account_role',ac.account_role),
  'conversions',coalesce(conv.items,'[]'::jsonb)
 ) ORDER BY tr.reference_number),'[]'::jsonb)
 INTO result
 FROM jsonb_array_elements(inventory) inv(val)
 JOIN trading.iso_arr_allocations r ON(r.catalog_id,r.trade_id,r.revision)=(catalog,(inv.val->>'trade_id')::uuid,(inv.val->>'revision')::integer)
 JOIN trading.books bk ON(bk.catalog_id,bk.id)=(r.catalog_id,r.book_id)
 JOIN trading.portfolios pf ON(pf.catalog_id,pf.id)=(bk.catalog_id,bk.portfolio_id)
 JOIN trading.iso_arr_instruments h ON(h.catalog_id,h.instrument_id)=(r.catalog_id,r.instrument_id)
 JOIN trading.iso_arr_sides sd ON(sd.catalog_id,sd.id)=(h.catalog_id,h.side_id)
 JOIN ref_data.iso_markets m ON(m.catalog_id,m.revision_id,m.code)=(h.iso_reference_catalog_id,h.iso_reference_revision_id,h.iso_market_code)
 JOIN ref_data.currencies ccy ON(ccy.catalog_id,ccy.revision_id,ccy.code)=(m.catalog_id,m.revision_id,h.currency_code)
 JOIN ref_data.quantity_specifications pq ON(pq.catalog_id,pq.revision_id,pq.code)=(m.catalog_id,m.revision_id,m.power_quantity_code)
 JOIN ref_data.units pu ON(pu.catalog_id,pu.revision_id,pu.code)=(pq.catalog_id,pq.revision_id,pq.unit_code)
 JOIN ref_data.commodities comm ON(comm.catalog_id,comm.revision_id,comm.code)=(pq.catalog_id,pq.revision_id,pq.commodity_code)
 JOIN market_data.iso_pricing_nodes sn ON(sn.catalog_id,sn.id)=(h.catalog_id,h.source_node_id)
 JOIN market_data.iso_pricing_nodes kn ON(kn.catalog_id,kn.id)=(h.catalog_id,h.sink_node_id)
 JOIN market_data.iso_market_tou_classes tc ON(tc.catalog_id,tc.id)=(h.catalog_id,h.tou_class_id)
 JOIN market_data.iso_auctions au ON(au.catalog_id,au.id)=(h.catalog_id,h.linked_auction_id)
 JOIN settlement_data.iso_accounts ac ON(ac.catalog_id,ac.id)=(r.catalog_id,r.iso_account_id)
 JOIN trading.trade_references tr ON(tr.catalog_id,tr.trade_id)=(r.catalog_id,r.trade_id)
 JOIN trading.instrument_references ir ON(ir.catalog_id,ir.instrument_id)=(r.catalog_id,r.instrument_id)
 JOIN trading.booking_facts bf ON(bf.catalog_id,bf.trade_id)=(r.catalog_id,r.trade_id)
 JOIN trading.legal_entities le ON(le.catalog_id,le.id,le.revision)=(r.catalog_id,r.legal_entity_id,r.legal_entity_revision)
 JOIN trading.counterparties cp ON(cp.catalog_id,cp.id,cp.revision)=(r.catalog_id,r.counterparty_id,r.counterparty_revision)
 LEFT JOIN LATERAL (
  SELECT sum(c.converted_mw) AS total_converted,
   jsonb_agg(jsonb_build_object(
    'id',c.id,'convertedMw',trim_scale(c.converted_mw)::text,
    'linkedFtrTradeId',c.linked_ftr_trade_id,'linkedFtrBindingId',c.linked_ftr_binding_id,
    'linkedFtrTradeReference','TR-'||lpad(ftr_tr.reference_number::text,greatest(6,length(ftr_tr.reference_number::text)),'0'),
    'convertedAtUtc',to_char(c.converted_at,'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),'memo',c.memo
   ) ORDER BY c.publication_order) AS items
  FROM trading.iso_arr_conversions c
  JOIN trading.trade_references ftr_tr ON(ftr_tr.catalog_id,ftr_tr.trade_id)=(c.catalog_id,c.linked_ftr_trade_id)
  WHERE(c.catalog_id,c.arr_trade_id)=(r.catalog_id,r.trade_id)
   AND CASE WHEN context IS NOT NULL
    THEN security.trading_visible(c.catalog_id,c.publication_order,c.converted_at)
    ELSE security.iso_ftr_visible(c.catalog_id,c.publication_order)
   END
 ) conv ON true;

 IF jsonb_array_length(result)<>jsonb_array_length(inventory) THEN RAISE EXCEPTION 'iso_ftr_metadata';END IF;
 PERFORM security.iso_arr_position_scope(catalog,books,portfolios,trades);
 RETURN result;
END$$;

-- Worker-safe D375-filtered linked auction clearing prices for ARR valuation
CREATE FUNCTION security.read_iso_arr_clearing_evidence(
 catalog uuid,
 ref_catalog uuid,
 ref_revision uuid,
 p_iso_code text,
 p_linked_auction_id uuid,
 p_src_node_id uuid,
 p_sink_node_id uuid,
 p_tou_class_filter text
) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE auct_json jsonb;marks_json jsonb:='[]'::jsonb;
BEGIN
 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);
 IF security.market_access(catalog,'ReadMarketData') IS NOT TRUE
  OR security.reference_access(ref_catalog,'ReadMarketData') IS NOT TRUE
  OR security.reference_version_visible(ref_catalog,ref_revision) IS NOT TRUE
 THEN RAISE EXCEPTION 'iso_ftr_denied' USING ERRCODE='42501';END IF;

 SELECT jsonb_build_object(
  'auctionId',a.id,'isoMarketCode',a.iso_market_code,'auctionKind',a.auction_kind,
  'auctionCode',a.auction_code,'roundNumber',a.round_number,
  'deliveryFrom',to_char(a.delivery_from,'YYYY-MM-DD'),'deliveryTo',to_char(a.delivery_to,'YYYY-MM-DD'),
  'clearingKnownAt',CASE WHEN a.clearing_known_at IS NULL THEN NULL ELSE to_char(a.clearing_known_at,'YYYY-MM-DD"T"HH24:MI:SS.US"Z"') END,
  'status',a.status)
 INTO auct_json
 FROM market_data.iso_auctions a
 WHERE(a.catalog_id,a.id,a.iso_reference_catalog_id,a.iso_reference_revision_id,a.iso_market_code)=(catalog,p_linked_auction_id,ref_catalog,ref_revision,p_iso_code)
  AND security.iso_ftr_visible(a.catalog_id,a.publication_order);

 IF auct_json IS NOT NULL THEN
  WITH latest_marks AS (
   SELECT DISTINCT ON(p.node_id,p.source_node_id,p.sink_node_id,p.tou_class_code)
    p.id,p.node_id,p.source_node_id,p.sink_node_id,p.tou_class_code,p.clearing_price,
    p.price_unit_basis,p.currency_code,p.provenance_kind,p.document_sha256
   FROM market_data.iso_auction_clearing_prices p
   WHERE(p.catalog_id,p.auction_id)=(catalog,p_linked_auction_id)
    AND p.right_type='obligation' AND p.tou_class_code=p_tou_class_filter
    AND (p.node_id IN(p_src_node_id,p_sink_node_id) OR (p.source_node_id=p_src_node_id AND p.sink_node_id=p_sink_node_id))
    AND security.iso_ftr_visible(p.catalog_id,p.publication_order)
   ORDER BY p.node_id,p.source_node_id,p.sink_node_id,p.tou_class_code,p.publication_order DESC
  )
  SELECT coalesce(jsonb_agg(jsonb_build_object(
   'markId',m.id,'nodeId',m.node_id,'sourceNodeId',m.source_node_id,'sinkNodeId',m.sink_node_id,
   'touClassCode',m.tou_class_code,'clearingPrice',trim_scale(m.clearing_price)::text,
   'priceUnitBasis',m.price_unit_basis,'currencyCode',m.currency_code,
   'provenanceKind',m.provenance_kind,'documentSha256',m.document_sha256
  )),'[]'::jsonb)
  INTO marks_json
  FROM latest_marks m;
 END IF;

 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);
 RETURN jsonb_build_object('auction',auct_json,'marks',marks_json);
END$$;

-- Read pre-auction bid portfolios and nested bid blocks (D375-visible)
CREATE FUNCTION security.iso_ftr_read_bid_portfolios(catalog uuid,iso_market text DEFAULT NULL,auction_filter uuid DEFAULT NULL) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE portfolios_json jsonb;
BEGIN
 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);
 SELECT coalesce(jsonb_agg(jsonb_build_object(
  'id',p.id,'isoMarketCode',p.iso_market_code,'isoAccountId',p.iso_account_id,
  'externalAccountId',ac.external_account_id,'accountDisplayName',ac.display_name,
  'bookId',p.book_id,'bookName',bk.name,
  'auctionId',p.auction_id,'auctionCode',au.auction_code,'roundNumber',au.round_number,
  'portfolioCode',p.portfolio_code,'revisionNumber',p.revision_number,
  'creditLimit',CASE WHEN p.credit_limit IS NULL THEN NULL ELSE trim_scale(p.credit_limit)::text END,
  'currencyCode',p.currency_code,'memo',p.memo,'publicationOrder',p.publication_order,
  'bids',coalesce((SELECT jsonb_agg(jsonb_build_object(
    'id',b.id,'bidOrdinal',b.bid_ordinal,'bidCode',b.bid_code,
    'sourceNodeId',b.source_node_id,'sourceNodeCode',sn.node_code,
    'sinkNodeId',b.sink_node_id,'sinkNodeCode',kn.node_code,
    'touClassId',b.tou_class_id,'touClassCode',b.tou_class_code,'touClassDisplayName',tc.display_name,
    'rightKind',b.right_kind,'bidMw',trim_scale(b.bid_mw)::text,
    'bidPricePerMw',trim_scale(b.bid_price_per_mw)::text,'priceUnitBasis',b.price_unit_basis,
    'estimatedCreditRequired',trim_scale(b.estimated_credit_required)::text
   ) ORDER BY b.bid_ordinal)
   FROM trading.iso_auction_bids b
   JOIN market_data.iso_pricing_nodes sn ON(sn.catalog_id,sn.id)=(b.catalog_id,b.source_node_id)
   JOIN market_data.iso_pricing_nodes kn ON(kn.catalog_id,kn.id)=(b.catalog_id,b.sink_node_id)
   JOIN market_data.iso_market_tou_classes tc ON(tc.catalog_id,tc.id)=(b.catalog_id,b.tou_class_id)
   WHERE(b.catalog_id,b.bid_portfolio_id)=(p.catalog_id,p.id)),'[]'::jsonb)
 ) ORDER BY p.publication_order DESC,p.portfolio_code),'[]'::jsonb)
 INTO portfolios_json
 FROM trading.iso_auction_bid_portfolios p
 JOIN settlement_data.iso_accounts ac ON(ac.catalog_id,ac.id)=(p.catalog_id,p.iso_account_id)
 JOIN trading.books bk ON(bk.catalog_id,bk.id)=(p.catalog_id,p.book_id)
 JOIN market_data.iso_auctions au ON(au.catalog_id,au.id)=(p.catalog_id,p.auction_id)
 WHERE p.catalog_id=catalog AND security.iso_ftr_visible(p.catalog_id,p.publication_order)
  AND security.reference_access(p.iso_reference_catalog_id,'ReadMarketData')
  AND security.reference_version_visible(p.iso_reference_catalog_id,p.iso_reference_revision_id)
  AND (iso_market IS NULL OR p.iso_market_code=iso_market)
  AND (auction_filter IS NULL OR p.auction_id=auction_filter);

 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);
 RETURN jsonb_build_object('portfolios',portfolios_json);
END$$;

-- Read certified ERCOT §7.9.1.2 billing determinants for UI inspection (D375-visible)
CREATE FUNCTION security.iso_ftr_read_billing_determinants(catalog uuid,iso_market text DEFAULT NULL) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE rows_json jsonb;
BEGIN
 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);
 SELECT coalesce(jsonb_agg(jsonb_build_object(
  'id',d.id,'isoMarketCode',d.iso_market_code,'determinantKind',d.determinant_kind,
  'sourceNodeId',d.source_node_id,'sourceNodeCode',sn.node_code,
  'sinkNodeId',d.sink_node_id,'sinkNodeCode',kn.node_code,'sinkSettlementPointType',kn.settlement_point_type,
  'hourStartUtc',to_char(d.hour_start_utc,'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
  'hourEndUtc',to_char(d.hour_end_utc,'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
  'deratingAmountPerMw',trim_scale(d.derating_amount_per_mw)::text,
  'hedgeValuePerMw',trim_scale(d.hedge_value_per_mw)::text,
  'currencyCode',d.currency_code,'revisionNumber',d.revision_number,
  'provenanceKind',d.provenance_kind,'documentSha256',d.document_sha256
 ) ORDER BY d.hour_start_utc DESC,d.revision_number DESC),'[]'::jsonb)
 INTO rows_json
 FROM settlement_data.iso_billing_determinants d
 JOIN market_data.iso_pricing_nodes sn ON(sn.catalog_id,sn.id)=(d.catalog_id,d.source_node_id)
 JOIN market_data.iso_pricing_nodes kn ON(kn.catalog_id,kn.id)=(d.catalog_id,d.sink_node_id)
 WHERE d.catalog_id=catalog AND security.iso_ftr_visible(d.catalog_id,d.publication_order)
  AND security.reference_access(d.iso_reference_catalog_id,'ReadMarketData')
  AND security.reference_version_visible(d.iso_reference_catalog_id,d.iso_reference_revision_id)
  AND (iso_market IS NULL OR d.iso_market_code=iso_market);

 PERFORM security.iso_ftr_scope(catalog,'ReadTrades',false);
 RETURN jsonb_build_object('determinants',rows_json);
END$$;

-- Owner & deterministic privilege grants across all Slice 3 functions
DO $funcs$
DECLARE f regprocedure;
BEGIN
 FOR f IN SELECT p.oid::regprocedure FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
  WHERE n.nspname='security' AND p.proname IN(
   'iso_slice3_check_request','iso_ftr_book_option','iso_ftr_record_billing_determinants',
   'iso_arr_allocate','iso_arr_convert_to_ftr','iso_ftr_save_bid_portfolio',
   'iso_ftr_option_position_scope','read_iso_ftr_option_positions','read_iso_ftr_option_evidence',
   'iso_arr_position_scope','read_iso_arr_positions','read_iso_arr_clearing_evidence',
   'iso_ftr_read_bid_portfolios','iso_ftr_read_billing_determinants')
  ORDER BY p.oid::regprocedure::text LOOP
  EXECUTE format('ALTER FUNCTION %s OWNER TO openetrm_security_owner',f);
  EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC',f);
 END LOOP;
END$funcs$;

-- Runtime writers & interactive operational readers (revoked from PUBLIC and openetrm_risk_worker)
GRANT EXECUTE ON FUNCTION
 security.iso_slice3_check_request(uuid,text,uuid,text,jsonb),
 security.iso_ftr_book_option(uuid,uuid,jsonb,timestamptz),
 security.iso_ftr_record_billing_determinants(uuid,uuid,jsonb),
 security.iso_arr_allocate(uuid,uuid,jsonb,timestamptz),
 security.iso_arr_convert_to_ftr(uuid,uuid,jsonb,timestamptz),
 security.iso_ftr_save_bid_portfolio(uuid,uuid,jsonb),
 security.iso_ftr_read_bid_portfolios(uuid,text,uuid),
 security.iso_ftr_read_billing_determinants(uuid,text)
TO openetrm_runtime;

-- Option and ARR position & evidence readers also admit openetrm_risk_worker for durable risk jobs
GRANT EXECUTE ON FUNCTION
 security.iso_ftr_option_position_scope(uuid,uuid[],uuid[],uuid[]),
 security.read_iso_ftr_option_positions(uuid,uuid[],uuid[],uuid[]),
 security.read_iso_ftr_option_evidence(uuid,uuid,uuid,text,uuid,uuid,text,timestamptz,timestamptz,boolean,boolean),
 security.iso_arr_position_scope(uuid,uuid[],uuid[],uuid[]),
 security.read_iso_arr_positions(uuid,uuid[],uuid[],uuid[]),
 security.read_iso_arr_clearing_evidence(uuid,uuid,uuid,text,uuid,uuid,uuid,text)
TO openetrm_risk_worker,openetrm_runtime;

COMMIT;
