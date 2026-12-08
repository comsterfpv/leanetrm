-- D565: Bookable FX Forward (2 CurrencyCashSides) and FX Swap (4 CurrencyCashSides) hedge instruments,
-- D542 official trade ledger table + view (trading_ledger.fx_trade_revisions / trading.fx_trade_revisions),
-- D516 atomic canonical economic deduplication, D238 idempotent booking receipts, and durable risk-job
-- FX valuation pinning (instrument_fx_v1) + FX-only sensitivity runs.
BEGIN;
SET LOCAL lock_timeout='5s';
SET LOCAL search_path=pg_catalog;
SELECT 1 FROM security.epoch WHERE id FOR UPDATE;
SELECT pg_advisory_xact_lock(730849102);

-- 1. Predecessor guards on all patched risk functions and constraints.
DO $guard$
DECLARE
 p pg_proc;
BEGIN
 SELECT * INTO STRICT p FROM pg_proc WHERE oid='risk.guard_run()'::regprocedure;
 IF encode(sha256(convert_to(pg_get_functiondef(p.oid),'UTF8')),'hex')<>'c608190d8bb1e1349f62f93aafa1d7ad4b916ad7b7d25816ec9e4f78799507fb'
  OR p.proowner<>'openetrm_security_owner'::regrole OR NOT p.prosecdef OR p.provolatile<>'v'
  OR p.proacl::text IS DISTINCT FROM '{openetrm_security_owner=X/openetrm_security_owner}'
  OR p.proconfig IS DISTINCT FROM ARRAY['search_path=pg_catalog']
 THEN RAISE EXCEPTION 'fx_instruments_upgrade: unexpected risk.guard_run()' USING ERRCODE='55000'; END IF;

 SELECT * INTO STRICT p FROM pg_proc WHERE oid='risk.retain_axes(risk.jobs,jsonb)'::regprocedure;
 IF encode(sha256(convert_to(pg_get_functiondef(p.oid),'UTF8')),'hex')<>'c7d44af0e923a529ba1d9034c66aedecb8d1af80188d0c6cee1f01ba41db7756'
  OR p.proowner<>'openetrm_security_owner'::regrole OR NOT p.prosecdef OR p.provolatile<>'v'
  OR p.proacl::text IS DISTINCT FROM '{openetrm_security_owner=X/openetrm_security_owner}'
  OR p.proconfig IS DISTINCT FROM ARRAY['search_path=pg_catalog']
 THEN RAISE EXCEPTION 'fx_instruments_upgrade: unexpected risk.retain_axes(risk.jobs,jsonb)' USING ERRCODE='55000'; END IF;

 SELECT * INTO STRICT p FROM pg_proc WHERE oid='risk.retain_fx_tables()'::regprocedure;
 IF encode(sha256(convert_to(pg_get_functiondef(p.oid),'UTF8')),'hex')<>'e862c116cc717e7329007f7676e4180530c939481247cb0cc48636bec448e82e'
  OR p.proowner<>'openetrm_security_owner'::regrole OR NOT p.prosecdef OR p.provolatile<>'v'
  OR p.proacl::text IS DISTINCT FROM '{openetrm_security_owner=X/openetrm_security_owner}'
  OR p.proconfig IS DISTINCT FROM ARRAY['search_path=pg_catalog','TimeZone=UTC']
 THEN RAISE EXCEPTION 'fx_instruments_upgrade: unexpected risk.retain_fx_tables()' USING ERRCODE='55000'; END IF;

 SELECT * INTO STRICT p FROM pg_proc WHERE oid='risk.read_job_fx_tables(uuid,uuid)'::regprocedure;
 IF encode(sha256(convert_to(pg_get_functiondef(p.oid),'UTF8')),'hex')<>'2bd1bfe3d3b72f612595994dd00646ba5cbe6fbb441f04668e91c652882ed468'
  OR p.proowner<>'openetrm_security_owner'::regrole OR NOT p.prosecdef OR p.provolatile<>'v'
  OR p.proacl::text IS DISTINCT FROM '{openetrm_security_owner=X/openetrm_security_owner,openetrm_risk_worker=X/openetrm_security_owner}'
  OR p.proconfig IS DISTINCT FROM ARRAY['search_path=pg_catalog','TimeZone=UTC']
 THEN RAISE EXCEPTION 'fx_instruments_upgrade: unexpected risk.read_job_fx_tables(uuid,uuid)' USING ERRCODE='55000'; END IF;

 IF NOT EXISTS(
  SELECT 1 FROM pg_constraint
  WHERE conrelid='risk.job_fx_tables'::regclass AND conname='job_fx_tables_purpose_check' AND convalidated
   AND encode(sha256(convert_to(pg_get_constraintdef(oid),'UTF8')),'hex')='f2b11f197c188c3eab8a05e18349b08803a8fe0fbc4c8df2ef208337016f27c2'
 ) THEN RAISE EXCEPTION 'fx_instruments_upgrade: unexpected job_fx_tables_purpose_check' USING ERRCODE='55000'; END IF;
END$guard$;

-- 2. Immutable FX instrument catalog table (D516 canonical economic identity).
CREATE TABLE trading.fx_instruments(
 catalog_id uuid NOT NULL,
 instrument_id uuid NOT NULL,
 reference_catalog_id uuid NOT NULL,
 reference_revision_id uuid NOT NULL,
 instrument_kind text NOT NULL CHECK(instrument_kind IN('fx_forward','fx_swap')),
 base_currency_code text NOT NULL,
 quote_currency_code text NOT NULL,
 valuation_currency_code text NOT NULL,
 valuation_policy text NOT NULL CHECK(valuation_policy IN('fx_two_curve_spot_pv_v1','fx_observed_forward_pv_v1')),
 near_value_date date NOT NULL,
 near_rate ref_data.exact_number NOT NULL CHECK(near_rate>0),
 far_value_date date,
 far_rate ref_data.exact_number CHECK(far_rate IS NULL OR far_rate>0),
 far_base_ratio_num numeric CHECK(far_base_ratio_num IS NULL OR(far_base_ratio_num>0 AND far_base_ratio_num=trunc(far_base_ratio_num))),
 far_base_ratio_den numeric CHECK(far_base_ratio_den IS NULL OR(far_base_ratio_den>0 AND far_base_ratio_den=trunc(far_base_ratio_den))),
 discounting boolean NOT NULL,
 economic_terms jsonb NOT NULL CHECK(jsonb_typeof(economic_terms)='object'),
 economic_hash bytea NOT NULL CHECK(octet_length(economic_hash)=32),
 PRIMARY KEY(catalog_id,instrument_id),
 CHECK(base_currency_code<>quote_currency_code),
 CHECK(valuation_currency_code IN(base_currency_code,quote_currency_code)),
 CHECK(near_value_date>=date '1901-01-01' AND near_value_date<=date '2199-12-31'),
 CHECK(far_value_date IS NULL OR(far_value_date>=date '1901-01-01' AND far_value_date<=date '2199-12-31')),
 CHECK(
  (instrument_kind='fx_forward' AND far_value_date IS NULL AND far_rate IS NULL AND far_base_ratio_num IS NULL AND far_base_ratio_den IS NULL)
  OR
  (instrument_kind='fx_swap' AND far_value_date IS NOT NULL AND far_value_date>near_value_date AND far_rate IS NOT NULL AND far_base_ratio_num IS NOT NULL AND far_base_ratio_den IS NOT NULL)
 ),
 FOREIGN KEY(catalog_id,instrument_id) REFERENCES trading.instruments(catalog_id,id),
 FOREIGN KEY(reference_catalog_id,reference_revision_id,base_currency_code) REFERENCES ref_data.currencies(catalog_id,revision_id,code),
 FOREIGN KEY(reference_catalog_id,reference_revision_id,quote_currency_code) REFERENCES ref_data.currencies(catalog_id,revision_id,code),
 FOREIGN KEY(reference_catalog_id,reference_revision_id,valuation_currency_code) REFERENCES ref_data.currencies(catalog_id,revision_id,code)
);
CREATE INDEX fx_instruments_economic_idx ON trading.fx_instruments(catalog_id,economic_hash);
ALTER TABLE trading.fx_instruments ENABLE ROW LEVEL SECURITY;
ALTER TABLE trading.fx_instruments FORCE ROW LEVEL SECURITY;
CREATE POLICY fx_instruments_internal_content ON trading.fx_instruments TO openetrm_security_owner USING(true) WITH CHECK(true);
REVOKE ALL ON trading.fx_instruments FROM PUBLIC;
GRANT SELECT,INSERT ON trading.fx_instruments TO openetrm_security_owner;
CREATE TRIGGER immutable_record BEFORE UPDATE OR DELETE ON trading.fx_instruments FOR EACH ROW EXECUTE FUNCTION market_data.guard_knowledge_receipt();

-- 3. D542 official trade ledger table + official view for FX Forward and FX Swap trades.
CREATE TABLE trading_ledger.fx_trade_revisions(
 catalog_id uuid NOT NULL,
 trade_id uuid NOT NULL,
 revision integer NOT NULL CHECK(revision=1),
 instrument_id uuid NOT NULL,
 binding_id uuid NOT NULL CHECK(binding_id<>'00000000-0000-0000-0000-000000000000'::uuid),
 book_id uuid NOT NULL,
 operation_id uuid NOT NULL,
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 signed_base_notional ref_data.exact_number NOT NULL CHECK(signed_base_notional<>0),
 far_base_notional ref_data.exact_number CHECK(far_base_notional IS NULL OR far_base_notional>0),
 trade_date date NOT NULL,
 legal_entity_id uuid NOT NULL,
 legal_entity_revision integer NOT NULL CHECK(legal_entity_revision>0),
 counterparty_id uuid NOT NULL,
 counterparty_revision integer NOT NULL CHECK(counterparty_revision>0),
 publication_order integer NOT NULL,
 effective_at timestamptz NOT NULL,
 trade_facts jsonb NOT NULL CHECK(jsonb_typeof(trade_facts)='object'),
 official boolean NOT NULL DEFAULT true,
 PRIMARY KEY(catalog_id,trade_id,revision),
 UNIQUE(catalog_id,binding_id),
 CONSTRAINT fx_trade_revisions_official_class FOREIGN KEY(catalog_id,trade_id,official) REFERENCES trading_ledger.trades(catalog_id,id,official),
 FOREIGN KEY(catalog_id,instrument_id) REFERENCES trading.fx_instruments(catalog_id,instrument_id),
 FOREIGN KEY(catalog_id,book_id) REFERENCES trading.books(catalog_id,id),
 FOREIGN KEY(catalog_id,legal_entity_id,legal_entity_revision) REFERENCES trading.legal_entities(catalog_id,id,revision),
 FOREIGN KEY(catalog_id,counterparty_id,counterparty_revision) REFERENCES trading.counterparties(catalog_id,id,revision),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
CREATE INDEX fx_trade_revisions_book_idx ON trading_ledger.fx_trade_revisions(catalog_id,book_id,publication_order);
ALTER TABLE trading_ledger.fx_trade_revisions ENABLE ROW LEVEL SECURITY;
ALTER TABLE trading_ledger.fx_trade_revisions FORCE ROW LEVEL SECURITY;
CREATE POLICY fx_trade_internal_content ON trading_ledger.fx_trade_revisions TO openetrm_security_owner USING(true) WITH CHECK(true);
REVOKE ALL ON trading_ledger.fx_trade_revisions FROM PUBLIC;
GRANT SELECT,INSERT ON trading_ledger.fx_trade_revisions TO openetrm_security_owner;
CREATE TRIGGER immutable_record BEFORE UPDATE OR DELETE ON trading_ledger.fx_trade_revisions FOR EACH ROW EXECUTE FUNCTION market_data.guard_knowledge_receipt();

CREATE VIEW trading.fx_trade_revisions WITH(security_invoker=true) AS
 SELECT catalog_id,trade_id,revision,instrument_id,binding_id,book_id,operation_id,actor_id,
  signed_base_notional,far_base_notional,trade_date,legal_entity_id,legal_entity_revision,
  counterparty_id,counterparty_revision,publication_order,effective_at,trade_facts
 FROM trading_ledger.fx_trade_revisions
 WHERE official;
REVOKE ALL ON trading.fx_trade_revisions FROM PUBLIC;
GRANT SELECT,INSERT ON trading.fx_trade_revisions TO openetrm_security_owner;

-- 4. D238 operation receipts table for FX trade bookings.
CREATE TABLE trading.fx_booking_requests(
 catalog_id uuid NOT NULL,
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 operation_id uuid NOT NULL,
 command jsonb NOT NULL,
 outcome jsonb NOT NULL,
 PRIMARY KEY(catalog_id,actor_id,operation_id),
 FOREIGN KEY(catalog_id) REFERENCES market_data.catalogs(id)
);
ALTER TABLE trading.fx_booking_requests ENABLE ROW LEVEL SECURITY;
ALTER TABLE trading.fx_booking_requests FORCE ROW LEVEL SECURITY;
CREATE POLICY internal_content ON trading.fx_booking_requests TO openetrm_security_owner USING(true) WITH CHECK(true);
REVOKE ALL ON trading.fx_booking_requests FROM PUBLIC;
GRANT SELECT,INSERT ON trading.fx_booking_requests TO openetrm_security_owner;
CREATE TRIGGER immutable_record BEFORE UPDATE OR DELETE ON trading.fx_booking_requests FOR EACH ROW EXECUTE FUNCTION market_data.guard_knowledge_receipt();

-- 5. Security RPCs (accessing trading.fx_trade_revisions official view only).
CREATE FUNCTION security.fx_trade_scope(catalog uuid,writing boolean) RETURNS uuid
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE actor uuid;BEGIN
 PERFORM 1 FROM security.epoch WHERE id=true FOR SHARE;
 IF security.trading_access(catalog,'ReadTrades') IS NOT TRUE OR security.market_access(catalog,'ReadMarketData') IS NOT TRUE
  OR(writing AND(security.trading_access(catalog,'BookTrade') IS NOT TRUE OR security.current_write_context() IS NOT TRUE))
  OR(pg_has_role(session_user,'openetrm_risk_worker','MEMBER') AND risk.worker_read() IS NOT TRUE)
 THEN RAISE EXCEPTION 'fx_trade_denied' USING ERRCODE='42501';END IF;
 SELECT q.actor_id INTO actor FROM security.request_contexts q WHERE q.backend_pid=pg_backend_pid()
  AND q.transaction_id=pg_current_xact_id_if_assigned() AND q.runtime_login=session_user AND q.expires_at>clock_timestamp();
 IF actor IS NULL THEN RAISE EXCEPTION 'fx_trade_denied' USING ERRCODE='42501';END IF;
 RETURN actor;
END$$;

CREATE FUNCTION security.fx_trade_owner(catalog uuid) RETURNS text
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
BEGIN
 IF security.trading_access(catalog,'ReadTrades') IS NOT TRUE THEN RAISE EXCEPTION 'fx_trade_denied' USING ERRCODE='42501';END IF;
 RETURN presentation.preference_owner(security.presentation_actor(),'fx-trade:'||catalog::text);
END$$;

CREATE FUNCTION security.fx_trade_booking_status(catalog uuid,operation uuid) RETURNS jsonb
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE actor uuid;result jsonb;BEGIN
 actor=security.fx_trade_scope(catalog,false);
 SELECT r.outcome INTO result FROM trading.fx_booking_requests r WHERE(r.catalog_id,r.actor_id,r.operation_id)=(catalog,actor,operation);
 PERFORM security.fx_trade_scope(catalog,false);RETURN result;
END$$;

CREATE FUNCTION security.fx_trade_booking_replay(catalog uuid,body jsonb) RETURNS jsonb
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE actor uuid;r trading.fx_booking_requests;BEGIN
 actor=security.fx_trade_scope(catalog,false);
 IF body->>'ownerId' IS DISTINCT FROM security.fx_trade_owner(catalog) THEN RAISE EXCEPTION 'fx_trade_owner_changed';END IF;
 SELECT * INTO r FROM trading.fx_booking_requests WHERE(catalog_id,actor_id,operation_id)=(catalog,actor,(body->>'operationId')::uuid);
 IF NOT FOUND THEN RETURN NULL;END IF;
 IF r.command IS DISTINCT FROM body THEN RAISE EXCEPTION 'fx_trade_request_conflict';END IF;
 PERFORM security.fx_trade_scope(catalog,false);RETURN r.outcome;
END$$;

CREATE FUNCTION security.book_fx_trade(catalog uuid,request jsonb,prepared jsonb,at_time timestamptz) RETURNS jsonb
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE
 actor uuid;operation uuid;trade uuid;book uuid;binding uuid;instrument uuid;existing_instrument uuid;
 prior trading.fx_booking_requests;existing trading.fx_trade_revisions;
 t jsonb;booking jsonb;econ_terms jsonb;econ_hash bytea;trade_facts jsonb;
 ref_cat uuid;ref_rev uuid;kind text;base_ccy text;quote_ccy text;val_ccy text;val_policy text;
 dir_sign integer;base_notional numeric;signed_notional numeric;near_vd date;near_rate numeric;
 far_vd date;far_rate numeric;far_notional numeric;ratio_num numeric;ratio_den numeric;disc boolean;
 publication integer;trade_number integer;instrument_number integer;outcome jsonb;
 expected_keys constant text[]:=ARRAY['bookId','context','counterpartyId','counterpartyRevision','legalEntityId','legalEntityRevision','operationId','ownerId','terms','tradeDate','tradeId'];
 term_keys constant text[]:=ARRAY['baseCurrency','baseNotional','direction','discounting','farBaseNotional','farBaseRatioDen','farBaseRatioNum','farRate','farValueDate','instrumentKind','nearRate','nearValueDate','quoteCurrency','referenceCatalogId','referenceRevisionId','valuationCurrency','valuationPolicy'];
BEGIN
 actor=security.fx_trade_scope(catalog,true);
 IF jsonb_typeof(request) IS DISTINCT FROM 'object' OR pg_column_size(request)>32768
  OR (SELECT array_agg(k ORDER BY k COLLATE "C") FROM jsonb_object_keys(request) k) IS DISTINCT FROM expected_keys
  OR EXISTS(SELECT 1 FROM jsonb_each(request) e WHERE jsonb_typeof(e.value) IS DISTINCT FROM CASE
   WHEN e.key IN('context','terms') THEN 'object'
   WHEN e.key IN('legalEntityRevision','counterpartyRevision') THEN 'number'
   ELSE 'string' END)
  OR jsonb_typeof(request->'context') IS DISTINCT FROM 'object'
  OR request#>>'{context,convention}' IS DISTINCT FROM 'fx_trade_v1'
  OR (request->'context')-ARRAY['snapshotId','convention','knowledgeMode','contextId']<>'{}'::jsonb
  OR NOT(request->'context' ?& ARRAY['snapshotId','convention','knowledgeMode'])
  OR EXISTS(SELECT 1 FROM jsonb_each(request->'context') e WHERE jsonb_typeof(e.value) IS DISTINCT FROM CASE WHEN e.key='contextId' THEN 'null' ELSE 'string' END)
  OR request#>>'{context,knowledgeMode}' IS DISTINCT FROM 'current'
  OR nullif(request#>>'{context,contextId}','') IS NOT NULL
  OR request->>'legalEntityRevision' !~ '^[1-9][0-9]{0,9}$'
  OR request->>'counterpartyRevision' !~ '^[1-9][0-9]{0,9}$'
  OR request->>'tradeDate' !~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$'
  OR at_time IS NULL OR NOT isfinite(at_time) OR at_time>clock_timestamp()
  OR request->>'ownerId' IS DISTINCT FROM security.fx_trade_owner(catalog)
 THEN RAISE EXCEPTION 'fx_trade_input';END IF;
 IF (request#>>'{context,snapshotId}')::uuid='00000000-0000-0000-0000-000000000000'::uuid THEN RAISE EXCEPTION 'fx_trade_input';END IF;
 operation=(request->>'operationId')::uuid;trade=(request->>'tradeId')::uuid;book=(request->>'bookId')::uuid;
 IF operation IS NULL OR trade IS NULL OR book IS NULL
  OR operation='00000000-0000-0000-0000-000000000000'::uuid
  OR trade='00000000-0000-0000-0000-000000000000'::uuid
  OR book='00000000-0000-0000-0000-000000000000'::uuid
 THEN RAISE EXCEPTION 'fx_trade_input';END IF;

 PERFORM pg_advisory_xact_lock(730849102);
 PERFORM security.fx_trade_scope(catalog,true);
 SELECT * INTO prior FROM trading.fx_booking_requests WHERE(catalog_id,actor_id,operation_id)=(catalog,actor,operation);
 IF FOUND THEN
  IF prior.command IS DISTINCT FROM request THEN RAISE EXCEPTION 'fx_trade_request_conflict';END IF;
  RETURN prior.outcome;
 END IF;
 IF EXISTS(SELECT 1 FROM trading.trades WHERE(catalog_id,operation_id)=(catalog,operation)) THEN RAISE EXCEPTION 'fx_trade_request_conflict';END IF;

 t=request->'terms';
 IF (SELECT array_agg(k ORDER BY k COLLATE "C") FROM jsonb_object_keys(t) k) IS DISTINCT FROM term_keys
  OR jsonb_typeof(t->'discounting')<>'boolean'
 THEN RAISE EXCEPTION 'fx_trade_input';END IF;
 kind=t->>'instrumentKind';
 IF kind NOT IN('fx_forward','fx_swap') THEN RAISE EXCEPTION 'fx_trade_input';END IF;
 ref_cat=(t->>'referenceCatalogId')::uuid;ref_rev=(t->>'referenceRevisionId')::uuid;
 base_ccy=t->>'baseCurrency';quote_ccy=t->>'quoteCurrency';val_ccy=t->>'valuationCurrency';val_policy=t->>'valuationPolicy';
 IF ref_cat IS NULL OR ref_rev IS NULL OR base_ccy IS NULL OR quote_ccy IS NULL OR val_ccy IS NULL
  OR base_ccy=quote_ccy OR val_ccy NOT IN(base_ccy,quote_ccy)
  OR val_policy NOT IN('fx_two_curve_spot_pv_v1','fx_observed_forward_pv_v1')
 THEN RAISE EXCEPTION 'fx_trade_input';END IF;
 IF security.reference_access(ref_cat,'ReadMarketData') IS NOT TRUE
  OR security.reference_version_visible(ref_cat,ref_rev) IS NOT TRUE
  OR NOT EXISTS(SELECT 1 FROM ref_data.currencies c WHERE(c.catalog_id,c.revision_id,c.code)=(ref_cat,ref_rev,base_ccy))
  OR NOT EXISTS(SELECT 1 FROM ref_data.currencies c WHERE(c.catalog_id,c.revision_id,c.code)=(ref_cat,ref_rev,quote_ccy))
 THEN RAISE EXCEPTION 'fx_trade_source' USING ERRCODE='42501';END IF;

 dir_sign=CASE t->>'direction' WHEN 'buy_base' THEN 1 WHEN 'sell_base' THEN -1 END;
 IF dir_sign IS NULL THEN RAISE EXCEPTION 'fx_trade_input';END IF;
 IF jsonb_typeof(t->'baseNotional')<>'string' OR jsonb_typeof(t->'nearRate')<>'string'
  OR jsonb_typeof(t->'nearValueDate')<>'string' OR t->>'nearValueDate' !~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$'
 THEN RAISE EXCEPTION 'fx_trade_input';END IF;
 base_notional=trim_scale((t->>'baseNotional')::numeric);
 near_rate=trim_scale((t->>'nearRate')::numeric);
 near_vd=(t->>'nearValueDate')::date;
 disc=(t->'discounting')::boolean;
 IF base_notional IS NULL OR base_notional<=0 OR base_notional>=1e24 OR scale(base_notional)>18
  OR near_rate IS NULL OR near_rate<=0 OR near_rate>=1e24 OR scale(near_rate)>18
  OR near_vd<date '1901-01-01' OR near_vd>date '2199-12-31'
 THEN RAISE EXCEPTION 'fx_trade_input';END IF;
 IF near_vd<(at_time AT TIME ZONE 'UTC')::date THEN RAISE EXCEPTION 'fx_delivery_due';END IF;
 signed_notional=trim_scale(dir_sign*base_notional);

 IF kind='fx_forward' THEN
  IF t->'farValueDate'<>'null'::jsonb OR t->'farRate'<>'null'::jsonb OR t->'farBaseNotional'<>'null'::jsonb
   OR t->'farBaseRatioNum'<>'null'::jsonb OR t->'farBaseRatioDen'<>'null'::jsonb
  THEN RAISE EXCEPTION 'fx_trade_input';END IF;
  far_vd=NULL;far_rate=NULL;far_notional=NULL;ratio_num=NULL;ratio_den=NULL;
 ELSE
  IF jsonb_typeof(t->'farValueDate')<>'string' OR t->>'farValueDate' !~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$'
   OR jsonb_typeof(t->'farRate')<>'string' OR jsonb_typeof(t->'farBaseNotional')<>'string'
   OR jsonb_typeof(t->'farBaseRatioNum')<>'string' OR jsonb_typeof(t->'farBaseRatioDen')<>'string'
   OR t->>'farBaseRatioNum' !~ '^[1-9][0-9]{0,38}$' OR t->>'farBaseRatioDen' !~ '^[1-9][0-9]{0,38}$'
  THEN RAISE EXCEPTION 'fx_trade_input';END IF;
  far_vd=(t->>'farValueDate')::date;
  far_rate=trim_scale((t->>'farRate')::numeric);
  far_notional=trim_scale((t->>'farBaseNotional')::numeric);
  ratio_num=(t->>'farBaseRatioNum')::numeric;
  ratio_den=(t->>'farBaseRatioDen')::numeric;
  IF far_vd<=near_vd OR far_vd>date '2199-12-31'
   OR far_rate IS NULL OR far_rate<=0 OR far_rate>=1e24 OR scale(far_rate)>18
   OR far_notional IS NULL OR far_notional<=0 OR far_notional>=1e24 OR scale(far_notional)>18
   OR gcd(ratio_num,ratio_den)<>1
   OR far_notional*ratio_den<>base_notional*ratio_num
  THEN RAISE EXCEPTION 'fx_trade_input';END IF;
 END IF;

 IF jsonb_typeof(prepared) IS DISTINCT FROM 'object' OR jsonb_typeof(prepared->'instrumentId')<>'string' THEN
  RAISE EXCEPTION 'fx_trade_input';
 END IF;
 instrument=(prepared->>'instrumentId')::uuid;
 IF instrument IS NULL OR instrument='00000000-0000-0000-0000-000000000000'::uuid THEN RAISE EXCEPTION 'fx_trade_input';END IF;

 -- Canonical instrument-level economics (excludes trade notional, direction, book, tradeDate and parties).
 econ_terms=jsonb_build_object(
  'instrumentKind',kind,
  'referenceCatalogId',ref_cat,
  'referenceRevisionId',ref_rev,
  'baseCurrency',base_ccy,
  'quoteCurrency',quote_ccy,
  'valuationCurrency',val_ccy,
  'valuationPolicy',val_policy,
  'nearValueDate',to_char(near_vd,'YYYY-MM-DD'),
  'nearRate',near_rate::text,
  'farValueDate',CASE WHEN far_vd IS NULL THEN NULL ELSE to_char(far_vd,'YYYY-MM-DD') END,
  'farRate',CASE WHEN far_rate IS NULL THEN NULL ELSE far_rate::text END,
  'farBaseRatioNum',CASE WHEN ratio_num IS NULL THEN NULL ELSE ratio_num::text END,
  'farBaseRatioDen',CASE WHEN ratio_den IS NULL THEN NULL ELSE ratio_den::text END,
  'discounting',disc
 );
 econ_hash=sha256(convert_to(econ_terms::text,'UTF8'));
 trade_facts=jsonb_build_object(
  'bookId',book,'tradeDate',(request->>'tradeDate')::date,
  'legalEntityId',(request->>'legalEntityId')::uuid,'legalEntityRevision',(request->>'legalEntityRevision')::integer,
  'counterpartyId',(request->>'counterpartyId')::uuid,'counterpartyRevision',(request->>'counterpartyRevision')::integer,
  'signedBaseNotional',signed_notional::text,
  'farBaseNotional',CASE WHEN far_notional IS NULL THEN NULL ELSE far_notional::text END,
  'economicTerms',econ_terms
 );

 -- D238 stable tradeId idempotency / conflict detection.
 SELECT * INTO existing FROM trading.fx_trade_revisions WHERE(catalog_id,trade_id)=(catalog,trade);
 IF FOUND THEN
  IF existing.actor_id<>actor OR existing.trade_facts IS DISTINCT FROM trade_facts THEN
   RAISE EXCEPTION 'fx_trade_revision_conflict';
  END IF;
  SELECT tr.reference_number,ir.reference_number INTO STRICT trade_number,instrument_number
   FROM trading.trade_references tr JOIN trading.instrument_references ir ON(ir.catalog_id,ir.instrument_id)=(tr.catalog_id,existing.instrument_id)
   WHERE(tr.catalog_id,tr.trade_id)=(catalog,trade);
  outcome=jsonb_build_object('operationId',operation,'tradeId',trade,'revision',1,'instrumentId',existing.instrument_id,'bindingId',existing.binding_id,
   'tradeReference','TR-'||lpad(trade_number::text,greatest(6,length(trade_number::text)),'0'),
   'instrumentReference','IN-'||lpad(instrument_number::text,greatest(6,length(instrument_number::text)),'0'),'changed',false);
  INSERT INTO trading.fx_booking_requests VALUES(catalog,actor,operation,request,outcome);
  PERFORM security.fx_trade_scope(catalog,true);RETURN outcome;
 END IF;
 IF EXISTS(SELECT 1 FROM trading.trades WHERE(catalog_id,id)=(catalog,trade)) THEN RAISE EXCEPTION 'fx_trade_revision_conflict';END IF;

 booking=request-ARRAY['context','operationId','tradeId','ownerId','bookId','terms'];
 PERFORM security.require_trade_parties(catalog,booking,at_time);
 IF NOT EXISTS(SELECT 1 FROM trading.books b JOIN trading.portfolios p ON(p.catalog_id,p.id)=(b.catalog_id,b.portfolio_id)
  WHERE(b.catalog_id,b.id)=(catalog,book) AND b.effective_at<=at_time AND p.effective_at<=at_time)
 THEN RAISE EXCEPTION 'fx_trade_book';END IF;

 SELECT coalesce(max(publication_order),0)+1 INTO publication FROM trading.publications WHERE catalog_id=catalog;
 INSERT INTO trading.publications VALUES(catalog,publication,pg_current_xact_id());
 binding=gen_random_uuid();

 -- D516 atomic canonical economic deduplication across trades, books and booking instants (immutable catalog identity; trade visibility gated by fx_trade_revisions).
 SELECT h.instrument_id INTO existing_instrument
  FROM trading.fx_instruments h JOIN trading.instruments i ON(i.catalog_id,i.id)=(h.catalog_id,h.instrument_id)
  WHERE h.catalog_id=catalog AND h.economic_hash=econ_hash AND h.economic_terms=econ_terms
  ORDER BY h.instrument_id ASC LIMIT 1;
 IF existing_instrument IS NOT NULL THEN
  instrument=existing_instrument;
 ELSE
  INSERT INTO trading.instruments VALUES(catalog,instrument,publication,TIMESTAMPTZ '0001-01-01 00:00:00+00');
  INSERT INTO trading.fx_instruments(
   catalog_id,instrument_id,reference_catalog_id,reference_revision_id,instrument_kind,
   base_currency_code,quote_currency_code,valuation_currency_code,valuation_policy,
   near_value_date,near_rate,far_value_date,far_rate,far_base_ratio_num,far_base_ratio_den,
   discounting,economic_terms,economic_hash
  ) VALUES (
   catalog,instrument,ref_cat,ref_rev,kind,
   base_ccy,quote_ccy,val_ccy,val_policy,
   near_vd,near_rate,far_vd,far_rate,ratio_num,ratio_den,
   disc,econ_terms,econ_hash
  );
 END IF;

 PERFORM security.stamp_trade_booking(catalog);
 INSERT INTO trading.trades VALUES(catalog,trade,book,operation,actor,request,publication,at_time);
 INSERT INTO trading.fx_trade_revisions(
  catalog_id,trade_id,revision,instrument_id,binding_id,book_id,operation_id,actor_id,
  signed_base_notional,far_base_notional,trade_date,legal_entity_id,legal_entity_revision,
  counterparty_id,counterparty_revision,publication_order,effective_at,trade_facts
 ) VALUES (
  catalog,trade,1,instrument,binding,book,operation,actor,
  signed_notional,far_notional,(request->>'tradeDate')::date,(request->>'legalEntityId')::uuid,(request->>'legalEntityRevision')::integer,
  (request->>'counterpartyId')::uuid,(request->>'counterpartyRevision')::integer,publication,at_time,trade_facts
 );

 SELECT tr.reference_number,ir.reference_number INTO STRICT trade_number,instrument_number
  FROM trading.trade_references tr JOIN trading.instrument_references ir ON(ir.catalog_id,ir.instrument_id)=(tr.catalog_id,instrument)
  WHERE(tr.catalog_id,tr.trade_id)=(catalog,trade);
 outcome=jsonb_build_object('operationId',operation,'tradeId',trade,'revision',1,'instrumentId',instrument,'bindingId',binding,
  'tradeReference','TR-'||lpad(trade_number::text,greatest(6,length(trade_number::text)),'0'),
  'instrumentReference','IN-'||lpad(instrument_number::text,greatest(6,length(instrument_number::text)),'0'),'changed',true);
 INSERT INTO trading.fx_booking_requests VALUES(catalog,actor,operation,request,outcome);
 PERFORM security.fx_trade_scope(catalog,true);RETURN outcome;
EXCEPTION WHEN invalid_text_representation OR invalid_datetime_format OR datetime_field_overflow OR numeric_value_out_of_range OR null_value_not_allowed
 THEN RAISE EXCEPTION 'fx_trade_input';
END$$;

CREATE FUNCTION security.fx_trade_position_scope(catalog uuid,books uuid[],portfolios uuid[],trades uuid[]) RETURNS jsonb
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE context uuid;result jsonb;complete boolean;BEGIN
 PERFORM security.fx_trade_scope(catalog,false);
 IF books IS NULL OR portfolios IS NULL OR cardinality(books)>128 OR cardinality(portfolios)>128
  OR array_position(books,NULL) IS NOT NULL OR array_position(portfolios,NULL) IS NOT NULL
  OR(trades IS NOT NULL AND(cardinality(trades) NOT BETWEEN 1 AND 256 OR array_position(trades,NULL) IS NOT NULL OR(SELECT count(DISTINCT x) FROM unnest(trades)x)<>cardinality(trades)))
 THEN RAISE EXCEPTION 'fx_trade_scope';END IF;
 SELECT c.market_context_id INTO context FROM security.request_contexts c JOIN security.operation_trading t ON(t.catalog_id,t.context_id)=(c.market_catalog_id,c.market_context_id)
  WHERE c.market_catalog_id=catalog AND c.backend_pid=pg_backend_pid() AND c.transaction_id=pg_current_xact_id_if_assigned()
   AND c.runtime_login=session_user AND c.trading_as_of IS NOT NULL;
 IF context IS NULL THEN RAISE EXCEPTION 'knowledge_coverage';END IF;
 PERFORM security.require_trading_history(catalog,context);
 WITH held AS(
  SELECT r.* FROM trading.fx_trade_revisions r
  JOIN trading.books b ON(b.catalog_id,b.id)=(r.catalog_id,r.book_id)
  JOIN trading.portfolios p ON(p.catalog_id,p.id)=(b.catalog_id,b.portfolio_id)
  WHERE r.catalog_id=catalog AND security.trading_visible(r.catalog_id,r.publication_order,r.effective_at)
   AND security.trading_visible(b.catalog_id,b.publication_order,b.effective_at)
   AND security.trading_visible(p.catalog_id,p.publication_order,p.effective_at)
   AND(cardinality(books)=0 OR r.book_id=ANY(books))
   AND(cardinality(portfolios)=0 OR b.portfolio_id=ANY(portfolios))
   AND(trades IS NULL OR r.trade_id=ANY(trades))
 )
 SELECT coalesce(jsonb_agg(jsonb_build_object(
   'trade_id',r.trade_id,'binding_id',r.binding_id,'instrument_id',r.instrument_id,
   'instrument_kind',h.instrument_kind,'reference_catalog_id',h.reference_catalog_id,'reference_revision_id',h.reference_revision_id,
   'book_id',r.book_id,'revision',r.revision,'trade_reference',tr.reference_number) ORDER BY tr.reference_number),'[]'),
  coalesce(bool_and(h.instrument_id IS NOT NULL AND tr.reference_number IS NOT NULL
   AND security.reference_access(h.reference_catalog_id,'ReadMarketData')
   AND security.reference_version_visible(h.reference_catalog_id,h.reference_revision_id)),true)
 INTO result,complete
 FROM held r
 LEFT JOIN trading.fx_instruments h USING(catalog_id,instrument_id)
 LEFT JOIN trading.trade_references tr ON(tr.catalog_id,tr.trade_id)=(r.catalog_id,r.trade_id);
 IF complete IS NOT TRUE THEN RAISE EXCEPTION 'fx_trade_unavailable' USING ERRCODE='42501';END IF;
 PERFORM security.fx_trade_scope(catalog,false);RETURN result;
END$$;

CREATE FUNCTION security.read_fx_trade_positions(catalog uuid,books uuid[],portfolios uuid[],trades uuid[]) RETURNS jsonb
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE inventory jsonb;result jsonb;BEGIN
 inventory=security.fx_trade_position_scope(catalog,books,portfolios,trades);
 SELECT coalesce(jsonb_agg(jsonb_build_object('head',to_jsonb(x)) ORDER BY x.trade_reference),'[]')
 INTO result FROM(
  SELECT r.catalog_id,r.trade_id,r.revision,r.instrument_id,r.binding_id,r.book_id,r.operation_id,r.actor_id,
   r.signed_base_notional::text AS signed_base_notional,
   CASE WHEN r.far_base_notional IS NULL THEN NULL ELSE r.far_base_notional::text END AS far_base_notional,
   to_char(r.trade_date,'YYYY-MM-DD') AS trade_date,
   r.legal_entity_id,r.legal_entity_revision,r.counterparty_id,r.counterparty_revision,
   r.publication_order,r.effective_at,
   h.reference_catalog_id,h.reference_revision_id,h.instrument_kind,
   h.base_currency_code,bc.display_code AS base_currency_label,
   h.quote_currency_code,qc.display_code AS quote_currency_label,
   h.valuation_currency_code,vc.display_code AS valuation_currency_label,
   h.valuation_policy,
   to_char(h.near_value_date,'YYYY-MM-DD') AS near_value_date,
   h.near_rate::text AS near_rate,
   CASE WHEN h.far_value_date IS NULL THEN NULL ELSE to_char(h.far_value_date,'YYYY-MM-DD') END AS far_value_date,
   CASE WHEN h.far_rate IS NULL THEN NULL ELSE h.far_rate::text END AS far_rate,
   CASE WHEN h.far_base_ratio_num IS NULL THEN NULL ELSE h.far_base_ratio_num::text END AS far_base_ratio_num,
   CASE WHEN h.far_base_ratio_den IS NULL THEN NULL ELSE h.far_base_ratio_den::text END AS far_base_ratio_den,
   h.discounting,
   t.request,
   tr.reference_number AS trade_reference,ir.reference_number AS instrument_reference,
   bf.booker_id,bf.booker_name,bf.booker_login,bf.executed_at,bf.implementation AS booking_implementation,bf.label_captured_at,
   le.name AS legal_entity,cp.name AS counterparty
  FROM trading.fx_trade_revisions r
  JOIN trading.fx_instruments h USING(catalog_id,instrument_id)
  JOIN trading.trades t ON(t.catalog_id,t.id)=(r.catalog_id,r.trade_id)
  JOIN trading.trade_references tr ON(tr.catalog_id,tr.trade_id)=(r.catalog_id,r.trade_id)
  JOIN trading.instrument_references ir ON(ir.catalog_id,ir.instrument_id)=(r.catalog_id,r.instrument_id)
  JOIN trading.booking_facts bf ON(bf.catalog_id,bf.trade_id)=(r.catalog_id,r.trade_id)
  JOIN trading.legal_entities le ON(le.catalog_id,le.id,le.revision)=(r.catalog_id,r.legal_entity_id,r.legal_entity_revision)
  JOIN trading.counterparties cp ON(cp.catalog_id,cp.id,cp.revision)=(r.catalog_id,r.counterparty_id,r.counterparty_revision)
  JOIN ref_data.currencies bc ON(bc.catalog_id,bc.revision_id,bc.code)=(h.reference_catalog_id,h.reference_revision_id,h.base_currency_code)
  JOIN ref_data.currencies qc ON(qc.catalog_id,qc.revision_id,qc.code)=(h.reference_catalog_id,h.reference_revision_id,h.quote_currency_code)
  JOIN ref_data.currencies vc ON(vc.catalog_id,vc.revision_id,vc.code)=(h.reference_catalog_id,h.reference_revision_id,h.valuation_currency_code)
  WHERE r.catalog_id=catalog AND r.trade_id IN(SELECT (value->>'trade_id')::uuid FROM jsonb_array_elements(inventory))
 ) x;
 IF jsonb_array_length(result)<>jsonb_array_length(inventory) THEN RAISE EXCEPTION 'fx_trade_metadata';END IF;
 PERFORM security.fx_trade_position_scope(catalog,books,portfolios,trades);RETURN result;
END$$;

DO $$DECLARE f regprocedure;BEGIN
 FOR f IN SELECT p.oid::regprocedure FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
  WHERE n.nspname='security' AND p.proname IN(
   'fx_trade_scope','fx_trade_owner','fx_trade_booking_status','fx_trade_booking_replay',
   'book_fx_trade','fx_trade_position_scope','read_fx_trade_positions'
  ) LOOP
  EXECUTE format('ALTER FUNCTION %s OWNER TO openetrm_security_owner',f);
  EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC',f);
 END LOOP;
END$$;
GRANT EXECUTE ON FUNCTION security.fx_trade_owner(uuid),security.fx_trade_booking_status(uuid,uuid),security.fx_trade_booking_replay(uuid,jsonb),security.book_fx_trade(uuid,jsonb,jsonb,timestamptz) TO openetrm_runtime;
GRANT EXECUTE ON FUNCTION security.fx_trade_position_scope(uuid,uuid[],uuid[],uuid[]),security.read_fx_trade_positions(uuid,uuid[],uuid[],uuid[]) TO openetrm_runtime,openetrm_risk_worker;

-- 6. Extend risk.job_fx_tables to support instrument_fx_v1, fxValuation pinning, and FX-only sensitivity runs.
ALTER TABLE risk.job_fx_tables DROP CONSTRAINT job_fx_tables_purpose_check;
ALTER TABLE risk.job_fx_tables ADD CONSTRAINT job_fx_tables_purpose_check
 CHECK(purpose IN('reporting_fx_v1','custom_curve_fx_v1','instrument_fx_v1'));

CREATE OR REPLACE FUNCTION risk.retain_fx_tables() RETURNS trigger
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE
 reporting_fx jsonb:=NULLIF(NEW.request->'reportingFx','null'::jsonb);
 fx_val jsonb:=NULLIF(NEW.request->'fxValuation','null'::jsonb);
 fx_bumps jsonb:=NULLIF(NEW.request->'fxBumps','null'::jsonb);
 pins jsonb:=NULLIF(NEW.frame->'fxTablePins','null'::jsonb);
 has_fx_bumps boolean:=false;
 cut security.operation_read_inputs;
 pin_rec record;
 pin jsonb;
 tbl market_data.fx_tables;
 known timestamptz;
 rr_state text;
 bump jsonb;
 bump_size numeric;
 bump_vd date;
 path_el jsonb;
 leg_el jsonb;
 tbl_sel jsonb;
 reporting_ccy_cat uuid;
 reporting_ccy_rev uuid;
 reporting_ccy_code text;
 val_tbl_id uuid;
 val_tbl_rev integer;
 bump_ref_cat uuid;
 bump_ref_rev uuid;
 reporting_pin_count integer:=0;
 custom_pin_count integer:=0;
 instrument_pin_count integer:=0;
 req_src record;
 src_code text;
 src_rev integer;
 matched_count integer;
 pin_keys constant text[]:=ARRAY['code','purpose','referenceCatalogId','referenceRevisionId','revision','tableId','tableRevisionId'];
BEGIN
 IF NEW.request->>'convention' IS DISTINCT FROM 'portfolio_instrument_repricing_v1' THEN
  IF reporting_fx IS NOT NULL OR fx_val IS NOT NULL OR fx_bumps IS NOT NULL OR pins IS NOT NULL THEN
   RAISE EXCEPTION 'risk_job_input';
  END IF;
  RETURN NULL;
 END IF;

 IF fx_bumps IS NOT NULL THEN
  IF jsonb_typeof(fx_bumps)<>'array' OR jsonb_array_length(fx_bumps)>64 THEN
   RAISE EXCEPTION 'fx_bump';
  END IF;
  has_fx_bumps:=jsonb_array_length(fx_bumps)>0;
 END IF;

 IF reporting_fx IS NOT NULL OR fx_val IS NOT NULL OR has_fx_bumps THEN
  IF NULLIF(NEW.request->'joint','null'::jsonb) IS NOT NULL
   OR NULLIF(NEW.request->'parametric','null'::jsonb) IS NOT NULL
   OR NULLIF(NEW.request->'historical','null'::jsonb) IS NOT NULL
   OR NULLIF(NEW.request->'monteCarlo','null'::jsonb) IS NOT NULL
   OR NULLIF(NEW.request->'economic','null'::jsonb) IS NOT NULL
  THEN RAISE EXCEPTION 'fx_risk_mode_unsupported'; END IF;
 END IF;

 IF reporting_fx IS NOT NULL THEN
  IF jsonb_typeof(reporting_fx)<>'object'
   OR reporting_fx->>'valuePolicy' IS DISTINCT FROM 'fx_declared_current_pv_v1'
   OR reporting_fx->>'numericalPolicy' IS DISTINCT FROM 'fx_reporting_leaf_half_even_18_v1'
   OR jsonb_typeof(reporting_fx->'currency')<>'object'
   OR jsonb_typeof(reporting_fx#>'{currency,revision}')<>'object'
   OR jsonb_typeof(reporting_fx->'paths')<>'array' OR jsonb_array_length(reporting_fx->'paths')<>0
   OR jsonb_typeof(reporting_fx->'table')<>'object'
  THEN RAISE EXCEPTION 'fx_reporting_selection'; END IF;
  BEGIN
   reporting_ccy_cat:=(reporting_fx#>>'{currency,revision,catalogId}')::uuid;
   reporting_ccy_rev:=(reporting_fx#>>'{currency,revision,revisionId}')::uuid;
  EXCEPTION WHEN invalid_text_representation THEN
   RAISE EXCEPTION 'fx_reporting_selection';
  END;
  reporting_ccy_code:=reporting_fx#>>'{currency,code}';
  IF reporting_ccy_cat IS NULL OR reporting_ccy_rev IS NULL OR coalesce(trim(reporting_ccy_code),'')='' THEN
   RAISE EXCEPTION 'fx_reporting_selection';
  END IF;
  tbl_sel:=reporting_fx->'table';
  IF jsonb_typeof(tbl_sel->'paths')<>'array' OR jsonb_array_length(tbl_sel->'paths')>32
   OR coalesce(tbl_sel->>'tableId','') !~ '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
   OR coalesce(tbl_sel->>'revision','') !~ '^[1-9][0-9]{0,8}$'
  THEN RAISE EXCEPTION 'fx_reporting_selection'; END IF;
  IF (SELECT count(DISTINCT (p->'currency')::text) FROM jsonb_array_elements(tbl_sel->'paths') p)<>jsonb_array_length(tbl_sel->'paths') THEN
   RAISE EXCEPTION 'fx_reporting_selection';
  END IF;
  FOR path_el IN SELECT value FROM jsonb_array_elements(tbl_sel->'paths') LOOP
   IF jsonb_typeof(path_el)<>'object' OR jsonb_typeof(path_el->'currency')<>'object'
    OR jsonb_typeof(path_el->'legs')<>'array' OR jsonb_array_length(path_el->'legs') NOT BETWEEN 1 AND 2
    OR coalesce(path_el#>>'{currency,revision,catalogId}','') !~ '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
    OR coalesce(path_el#>>'{currency,revision,revisionId}','') !~ '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
    OR (path_el#>>'{currency,revision,catalogId}')::uuid IS DISTINCT FROM reporting_ccy_cat
    OR (path_el#>>'{currency,revision,revisionId}')::uuid IS DISTINCT FROM reporting_ccy_rev
    OR coalesce(trim(path_el#>>'{currency,code}'),'')=''
    OR (path_el#>>'{currency,code}')=reporting_ccy_code
   THEN RAISE EXCEPTION 'fx_reporting_selection'; END IF;
   FOR leg_el IN SELECT value FROM jsonb_array_elements(path_el->'legs') LOOP
    IF jsonb_typeof(leg_el)<>'object'
     OR coalesce(trim(leg_el->>'baseCurrency'),'')='' OR coalesce(trim(leg_el->>'quoteCurrency'),'')=''
     OR leg_el->>'baseCurrency'=leg_el->>'quoteCurrency'
     OR jsonb_typeof(leg_el->'inverse')<>'boolean'
    THEN RAISE EXCEPTION 'fx_reporting_selection'; END IF;
   END LOOP;
  END LOOP;
 END IF;

 IF fx_val IS NOT NULL THEN
  IF jsonb_typeof(fx_val)<>'object'
   OR coalesce(fx_val->>'tableId','') !~ '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
   OR coalesce(fx_val->>'revision','') !~ '^[1-9][0-9]{0,8}$'
   OR jsonb_typeof(fx_val->'paths')<>'array' OR jsonb_array_length(fx_val->'paths')>64
  THEN RAISE EXCEPTION 'fx_reporting_selection'; END IF;
  val_tbl_id:=(fx_val->>'tableId')::uuid;
  val_tbl_rev:=(fx_val->>'revision')::integer;
  IF (SELECT count(DISTINCT (coalesce(p->>'fromCurrency',''), coalesce(p->>'toCurrency','')))
      FROM jsonb_array_elements(fx_val->'paths') p)<>jsonb_array_length(fx_val->'paths') THEN
   RAISE EXCEPTION 'fx_reporting_selection';
  END IF;
  FOR path_el IN SELECT value FROM jsonb_array_elements(fx_val->'paths') LOOP
   IF jsonb_typeof(path_el)<>'object'
    OR coalesce(trim(path_el->>'fromCurrency'),'')='' OR coalesce(trim(path_el->>'toCurrency'),'')=''
    OR path_el->>'fromCurrency'=path_el->>'toCurrency'
    OR jsonb_typeof(path_el->'legs')<>'array' OR jsonb_array_length(path_el->'legs') NOT BETWEEN 1 AND 2
   THEN RAISE EXCEPTION 'fx_reporting_selection'; END IF;
   FOR leg_el IN SELECT value FROM jsonb_array_elements(path_el->'legs') LOOP
    IF jsonb_typeof(leg_el)<>'object'
     OR coalesce(trim(leg_el->>'baseCurrency'),'')='' OR coalesce(trim(leg_el->>'quoteCurrency'),'')=''
     OR leg_el->>'baseCurrency'=leg_el->>'quoteCurrency'
     OR jsonb_typeof(leg_el->'inverse')<>'boolean'
    THEN RAISE EXCEPTION 'fx_reporting_selection'; END IF;
   END LOOP;
  END LOOP;
 END IF;

 IF has_fx_bumps THEN
  FOR bump IN SELECT value FROM jsonb_array_elements(fx_bumps) LOOP
   IF jsonb_typeof(bump)<>'object'
    OR coalesce(trim(bump->>'baseCurrency'),'')='' OR coalesce(trim(bump->>'quoteCurrency'),'')=''
    OR bump->>'baseCurrency'=bump->>'quoteCurrency'
    OR bump->>'convention' NOT IN('symmetric_absolute_fx_rate_bump_v1','symmetric_relative_fx_rate_bump_v1')
    OR coalesce(trim(bump->>'size'),'')=''
   THEN RAISE EXCEPTION 'fx_bump'; END IF;
   BEGIN
    bump_size:=(bump->>'size')::numeric;
   EXCEPTION WHEN invalid_text_representation OR numeric_value_out_of_range THEN
    RAISE EXCEPTION 'fx_bump';
   END;
   IF bump_size IS NULL OR bump_size IN('NaN'::numeric,'Infinity'::numeric,'-Infinity'::numeric)
    OR bump_size<=0 OR bump_size>=1e24 OR scale(bump_size)>18
    OR (bump->>'convention'='symmetric_relative_fx_rate_bump_v1' AND bump_size>=1)
   THEN RAISE EXCEPTION 'fx_bump'; END IF;
   IF NULLIF(bump->'valueDate','null'::jsonb) IS NOT NULL THEN
    IF jsonb_typeof(bump->'valueDate')<>'string' OR bump->>'valueDate' !~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$' THEN
     RAISE EXCEPTION 'fx_bump';
    END IF;
    BEGIN
     bump_vd:=(bump->>'valueDate')::date;
    EXCEPTION WHEN datetime_field_overflow OR invalid_datetime_format THEN
     RAISE EXCEPTION 'fx_bump';
    END;
   END IF;
  END LOOP;
 END IF;

 IF pins IS NOT NULL THEN
  IF jsonb_typeof(pins)<>'array' OR jsonb_array_length(pins) NOT BETWEEN 1 AND 64 THEN
   RAISE EXCEPTION 'risk_job_input';
  END IF;
  BEGIN
   SELECT * INTO STRICT cut FROM security.operation_read_inputs i WHERE (i.catalog_id,i.id)=(NEW.catalog_id,NEW.context_id);
  EXCEPTION WHEN no_data_found THEN
   RAISE EXCEPTION 'fx_table_context';
  END;
  FOR pin_rec IN SELECT value, ordinality::integer AS ord FROM jsonb_array_elements(pins) WITH ORDINALITY LOOP
   pin:=pin_rec.value;
   IF jsonb_typeof(pin)<>'object'
    OR (SELECT array_agg(k ORDER BY k COLLATE "C") FROM jsonb_object_keys(pin) k) IS DISTINCT FROM pin_keys
    OR pin->>'purpose' NOT IN('reporting_fx_v1','custom_curve_fx_v1','instrument_fx_v1')
   THEN RAISE EXCEPTION 'risk_job_input'; END IF;
   BEGIN
    SELECT * INTO tbl FROM market_data.fx_tables t
    WHERE (t.catalog_id,t.id)=(NEW.catalog_id,(pin->>'tableRevisionId')::uuid);
   EXCEPTION WHEN invalid_text_representation THEN
    RAISE EXCEPTION 'risk_job_input';
   END;
   IF tbl.id IS NULL
    OR tbl.table_id IS DISTINCT FROM (pin->>'tableId')::uuid
    OR tbl.revision IS DISTINCT FROM (pin->>'revision')::integer
    OR tbl.code IS DISTINCT FROM (pin->>'code')
    OR tbl.reference_catalog_id IS DISTINCT FROM (pin->>'referenceCatalogId')::uuid
    OR tbl.reference_revision_id IS DISTINCT FROM (pin->>'referenceRevisionId')::uuid
   THEN RAISE EXCEPTION 'fx_bundle_missing'; END IF;
   SELECT k.known_from INTO known FROM trading.knowledge_receipts k
    WHERE (k.catalog_id,k.publication_order)=(NEW.catalog_id,tbl.publication_order);
   SELECT rr.state INTO rr_state FROM ref_data.revisions rr
    WHERE (rr.catalog_id,rr.id)=(tbl.reference_catalog_id,tbl.reference_revision_id);
   IF known IS NULL OR rr_state IS DISTINCT FROM 'sealed'
    OR tbl.publication_order>cut.trading_prefix OR known>cut.known_at
    OR NOT security.reference_access(tbl.reference_catalog_id,'ReadMarketData')
    OR NOT EXISTS(
     SELECT 1 FROM market_data.revisions mr
     JOIN market_data.knowledge_events ke ON (ke.catalog_id,ke.revision_id)=(mr.catalog_id,mr.id) AND ke.observation_id IS NULL
     JOIN market_data.market_knowledge_receipts mk ON (mk.catalog_id,mk.event_order,mk.publication_xid)=(ke.catalog_id,ke.event_order,ke.publication_xid)
     JOIN market_data.revision_periods p ON (p.catalog_id,p.revision_id)=(mr.catalog_id,mr.id)
     WHERE mr.catalog_id=NEW.catalog_id AND mr.state='sealed'
      AND (mr.reference_catalog_id,mr.reference_revision_id)=(tbl.reference_catalog_id,tbl.reference_revision_id)
      AND ke.event_order<=cut.market_prefix AND mk.known_from<=cut.known_at
      AND p.effective_from<=cut.effective_on AND cut.effective_on<p.effective_to)
   THEN RAISE EXCEPTION 'fx_bundle_missing'; END IF;

   INSERT INTO risk.job_fx_tables(
    catalog_id,job_id,ordinal,purpose,table_id,table_revision_id,revision,code,reference_catalog_id,reference_revision_id
   ) VALUES (
    NEW.catalog_id,NEW.id,pin_rec.ord,pin->>'purpose',tbl.table_id,tbl.id,tbl.revision,tbl.code,tbl.reference_catalog_id,tbl.reference_revision_id
   );
   IF pin->>'purpose'='reporting_fx_v1' THEN
    reporting_pin_count:=reporting_pin_count+1;
   ELSIF pin->>'purpose'='instrument_fx_v1' THEN
    instrument_pin_count:=instrument_pin_count+1;
   ELSE
    custom_pin_count:=custom_pin_count+1;
   END IF;
  END LOOP;
 END IF;

 IF has_fx_bumps AND reporting_fx IS NULL AND fx_val IS NULL AND custom_pin_count=0 THEN
  RAISE EXCEPTION 'fx_risk_input';
 END IF;

 IF reporting_fx IS NOT NULL THEN
  IF reporting_pin_count<>1
   OR NOT EXISTS(
    SELECT 1 FROM risk.job_fx_tables x
    WHERE (x.catalog_id,x.job_id,x.purpose)=(NEW.catalog_id,NEW.id,'reporting_fx_v1')
     AND x.table_id=(reporting_fx#>>'{table,tableId}')::uuid
     AND x.revision=(reporting_fx#>>'{table,revision}')::integer
     AND x.reference_catalog_id=reporting_ccy_cat
     AND x.reference_revision_id=reporting_ccy_rev)
  THEN RAISE EXCEPTION 'fx_bundle'; END IF;
  IF NOT EXISTS(
   SELECT 1 FROM ref_data.currencies c
   WHERE (c.catalog_id,c.revision_id,c.code)=(reporting_ccy_cat,reporting_ccy_rev,reporting_ccy_code)
  ) THEN RAISE EXCEPTION 'fx_reporting_selection'; END IF;
 ELSIF reporting_pin_count<>0 THEN
  RAISE EXCEPTION 'risk_job_input';
 END IF;

 IF fx_val IS NOT NULL THEN
  IF instrument_pin_count<>1
   OR NOT EXISTS(
    SELECT 1 FROM risk.job_fx_tables x
    WHERE (x.catalog_id,x.job_id,x.purpose)=(NEW.catalog_id,NEW.id,'instrument_fx_v1')
     AND x.table_id=val_tbl_id AND x.revision=val_tbl_rev)
  THEN RAISE EXCEPTION 'fx_bundle'; END IF;
 ELSIF instrument_pin_count<>0 THEN
  RAISE EXCEPTION 'risk_job_input';
 END IF;

 IF has_fx_bumps THEN
  IF reporting_fx IS NOT NULL THEN
   bump_ref_cat:=reporting_ccy_cat; bump_ref_rev:=reporting_ccy_rev;
  ELSE
   SELECT x.reference_catalog_id, x.reference_revision_id INTO bump_ref_cat, bump_ref_rev
    FROM risk.job_fx_tables x
    WHERE (x.catalog_id,x.job_id)=(NEW.catalog_id,NEW.id)
    ORDER BY CASE x.purpose WHEN 'instrument_fx_v1' THEN 0 ELSE 1 END, x.ordinal ASC
    LIMIT 1;
  END IF;
  IF bump_ref_cat IS NULL OR bump_ref_rev IS NULL THEN
   RAISE EXCEPTION 'fx_risk_input';
  END IF;
  FOR bump IN SELECT value FROM jsonb_array_elements(fx_bumps) LOOP
   IF NOT EXISTS(SELECT 1 FROM ref_data.currencies c WHERE (c.catalog_id,c.revision_id,c.code)=(bump_ref_cat,bump_ref_rev,bump->>'baseCurrency'))
    OR NOT EXISTS(SELECT 1 FROM ref_data.currencies c WHERE (c.catalog_id,c.revision_id,c.code)=(bump_ref_cat,bump_ref_rev,bump->>'quoteCurrency'))
   THEN RAISE EXCEPTION 'fx_bump'; END IF;
  END LOOP;
 END IF;

 matched_count:=0;
 FOR req_src IN
  WITH RECURSIVE curves(curve_id, version, depth) AS (
   SELECT DISTINCT jc.curve_id, jc.version, 0
   FROM risk.job_custom_curves jc
   WHERE (jc.catalog_id,jc.job_id)=(NEW.catalog_id,NEW.id)
   UNION
   SELECT ps.source_curve_id, ps.source_version, c.depth+1
   FROM curves c
   JOIN market_data.custom_curve_node_published_sources ps
     ON (ps.catalog_id,ps.curve_id,ps.version)=(NEW.catalog_id,c.curve_id,c.version)
   WHERE c.depth<32
  )
  SELECT DISTINCT n.parameters->>'fxSource' AS fx_source
  FROM curves c
  JOIN market_data.custom_curve_nodes n
    ON (n.catalog_id,n.curve_id,n.version)=(NEW.catalog_id,c.curve_id,c.version)
  WHERE n.kind='fx_convert' AND coalesce(n.parameters->>'fxSource','')<>''
 LOOP
  matched_count:=matched_count+1;
  IF strpos(req_src.fx_source,'@')>0 THEN
   src_code:=split_part(req_src.fx_source,'@',1);
   src_rev:=split_part(req_src.fx_source,'@',2)::integer;
   IF NOT EXISTS(
    SELECT 1 FROM risk.job_fx_tables x
    WHERE (x.catalog_id,x.job_id,x.purpose,x.code,x.revision)=(NEW.catalog_id,NEW.id,'custom_curve_fx_v1',src_code,src_rev)
   ) THEN RAISE EXCEPTION 'fx_bundle_missing'; END IF;
  ELSE
   src_code:=req_src.fx_source;
   IF (SELECT count(*) FROM risk.job_fx_tables x
       WHERE (x.catalog_id,x.job_id,x.purpose,x.code)=(NEW.catalog_id,NEW.id,'custom_curve_fx_v1',src_code))<>1
   THEN RAISE EXCEPTION 'fx_bundle_missing'; END IF;
   IF (SELECT count(*) FROM market_data.fx_tables t
       JOIN trading.knowledge_receipts k ON (k.catalog_id,k.publication_order)=(t.catalog_id,t.publication_order)
       JOIN ref_data.revisions rr ON (rr.catalog_id,rr.id)=(t.reference_catalog_id,t.reference_revision_id)
       WHERE (t.catalog_id,t.code)=(NEW.catalog_id,src_code)
        AND rr.state='sealed' AND t.publication_order<=cut.trading_prefix AND k.known_from<=cut.known_at
        AND security.reference_access(t.reference_catalog_id,'ReadMarketData')
        AND EXISTS(
         SELECT 1 FROM market_data.revisions mr
         JOIN market_data.knowledge_events ke ON (ke.catalog_id,ke.revision_id)=(mr.catalog_id,mr.id) AND ke.observation_id IS NULL
         JOIN market_data.market_knowledge_receipts mk ON (mk.catalog_id,mk.event_order,mk.publication_xid)=(ke.catalog_id,ke.event_order,ke.publication_xid)
         JOIN market_data.revision_periods p ON (p.catalog_id,p.revision_id)=(mr.catalog_id,mr.id)
         WHERE mr.catalog_id=NEW.catalog_id AND mr.state='sealed'
          AND (mr.reference_catalog_id,mr.reference_revision_id)=(t.reference_catalog_id,t.reference_revision_id)
          AND ke.event_order<=cut.market_prefix AND mk.known_from<=cut.known_at
          AND p.effective_from<=cut.effective_on AND cut.effective_on<p.effective_to))<>1
   THEN RAISE EXCEPTION 'fx_bundle_missing'; END IF;
  END IF;
 END LOOP;

 IF matched_count=0 AND custom_pin_count<>0 THEN
  RAISE EXCEPTION 'risk_job_input';
 END IF;
 IF custom_pin_count>0 AND EXISTS(
  SELECT 1 FROM risk.job_fx_tables x
  WHERE (x.catalog_id,x.job_id,x.purpose)=(NEW.catalog_id,NEW.id,'custom_curve_fx_v1')
   AND NOT EXISTS(
    WITH RECURSIVE curves(curve_id, version, depth) AS (
     SELECT DISTINCT jc.curve_id, jc.version, 0
     FROM risk.job_custom_curves jc
     WHERE (jc.catalog_id,jc.job_id)=(NEW.catalog_id,NEW.id)
     UNION
     SELECT ps.source_curve_id, ps.source_version, c.depth+1
     FROM curves c
     JOIN market_data.custom_curve_node_published_sources ps
       ON (ps.catalog_id,ps.curve_id,ps.version)=(NEW.catalog_id,c.curve_id,c.version)
     WHERE c.depth<32
    )
    SELECT 1
    FROM curves c
    JOIN market_data.custom_curve_nodes n
      ON (n.catalog_id,n.curve_id,n.version)=(NEW.catalog_id,c.curve_id,c.version)
    WHERE n.kind='fx_convert'
     AND (n.parameters->>'fxSource'=x.code || '@' || x.revision::text OR n.parameters->>'fxSource'=x.code))
 ) THEN RAISE EXCEPTION 'risk_job_input'; END IF;

 RETURN NULL;
END$$;
ALTER FUNCTION risk.retain_fx_tables() OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION risk.retain_fx_tables() FROM PUBLIC;

CREATE OR REPLACE FUNCTION risk.read_job_fx_tables(job_id uuid, token uuid) RETURNS jsonb
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE
 job risk.jobs;
 cut security.operation_read_coordinates;
 rec record;
 tbl market_data.fx_tables;
 known timestamptz;
 rr_state text;
 reporting_fx jsonb;
 fx_val jsonb;
 reporting_count integer:=0;
 instrument_count integer:=0;
 result jsonb:='[]'::jsonb;
BEGIN
 job:=risk.owned_attempt(job_id,token,false,false);
 IF job.request->>'convention' IS DISTINCT FROM 'portfolio_instrument_repricing_v1' THEN
  RAISE EXCEPTION 'risk_job_input';
 END IF;
 IF NOT security.principal_has_permission(job.actor_id,job.tenant_id,job.workspace_id,'RunScenario',clock_timestamp())
  OR NOT security.principal_has_permission(job.actor_id,job.tenant_id,job.workspace_id,'ReadMarketData',clock_timestamp())
  OR NOT security.principal_has_permission(job.actor_id,job.tenant_id,job.workspace_id,'ReadTrades',clock_timestamp())
 THEN RAISE EXCEPTION 'risk_job_authority_changed' USING ERRCODE='42501'; END IF;

 cut:=security.coordinates_from_inputs(job.catalog_id,job.input_business_on,job.input_known_at,job.input_system_id,job.input_timeline);
 FOR rec IN SELECT * FROM risk.job_fx_tables x WHERE (x.catalog_id,x.job_id)=(job.catalog_id,job.id) ORDER BY x.ordinal LOOP
  SELECT * INTO tbl FROM market_data.fx_tables t WHERE (t.catalog_id,t.id)=(job.catalog_id,rec.table_revision_id);
  IF tbl.id IS NULL
   OR tbl.table_id IS DISTINCT FROM rec.table_id
   OR tbl.revision IS DISTINCT FROM rec.revision
   OR tbl.code IS DISTINCT FROM rec.code
   OR tbl.reference_catalog_id IS DISTINCT FROM rec.reference_catalog_id
   OR tbl.reference_revision_id IS DISTINCT FROM rec.reference_revision_id
  THEN RAISE EXCEPTION 'risk_job_input'; END IF;
  SELECT k.known_from INTO known FROM trading.knowledge_receipts k
   WHERE (k.catalog_id,k.publication_order)=(job.catalog_id,tbl.publication_order);
  SELECT rr.state INTO rr_state FROM ref_data.revisions rr
   WHERE (rr.catalog_id,rr.id)=(tbl.reference_catalog_id,tbl.reference_revision_id);
  IF known IS NULL OR rr_state IS DISTINCT FROM 'sealed'
   OR tbl.publication_order>cut.trading_prefix OR known>cut.known_at
   OR NOT security.reference_access(tbl.reference_catalog_id,'ReadMarketData')
   OR NOT EXISTS(
    SELECT 1 FROM market_data.revisions mr
    JOIN market_data.knowledge_events ke ON (ke.catalog_id,ke.revision_id)=(mr.catalog_id,mr.id) AND ke.observation_id IS NULL
    JOIN market_data.market_knowledge_receipts mk ON (mk.catalog_id,mk.event_order,mk.publication_xid)=(ke.catalog_id,ke.event_order,ke.publication_xid)
    JOIN market_data.revision_periods p ON (p.catalog_id,p.revision_id)=(mr.catalog_id,mr.id)
    WHERE mr.catalog_id=job.catalog_id AND mr.state='sealed'
     AND (mr.reference_catalog_id,mr.reference_revision_id)=(tbl.reference_catalog_id,tbl.reference_revision_id)
     AND ke.event_order<=cut.market_prefix AND mk.known_from<=cut.known_at
     AND p.effective_from<=cut.effective_on AND cut.effective_on<p.effective_to)
  THEN RAISE EXCEPTION 'fx_bundle_missing'; END IF;
  IF rec.purpose='reporting_fx_v1' THEN reporting_count:=reporting_count+1; END IF;
  IF rec.purpose='instrument_fx_v1' THEN instrument_count:=instrument_count+1; END IF;
  result:=result||jsonb_build_array(jsonb_build_object(
   'purpose',rec.purpose,
   'tableRevisionId',tbl.id,
   'id',tbl.id,
   'tableId',tbl.table_id,
   'code',tbl.code,
   'name',tbl.name,
   'revision',tbl.revision,
   'previousId',tbl.previous_id,
   'referenceCatalogId',tbl.reference_catalog_id,
   'referenceRevisionId',tbl.reference_revision_id,
   'spotDate',to_char(tbl.spot_date,'YYYY-MM-DD'),
   'interpolationPolicy',tbl.interpolation_policy,
   'extrapolationPolicy',tbl.extrapolation_policy,
   'effectiveAt',tbl.effective_at,
   'knownAt',known,
   'reason',tbl.reason,
   'entries',market_data.fx_table_entries_json(job.catalog_id,tbl.id)
  ));
 END LOOP;

 reporting_fx:=NULLIF(job.request->'reportingFx','null'::jsonb);
 fx_val:=NULLIF(job.request->'fxValuation','null'::jsonb);
 IF (reporting_fx IS NOT NULL AND reporting_count<>1) OR (reporting_fx IS NULL AND reporting_count<>0)
  OR (fx_val IS NOT NULL AND instrument_count<>1) OR (fx_val IS NULL AND instrument_count<>0) THEN
  RAISE EXCEPTION 'risk_job_input';
 END IF;
 RETURN result;
END$$;
ALTER FUNCTION risk.read_job_fx_tables(uuid,uuid) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION risk.read_job_fx_tables(uuid,uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION risk.read_job_fx_tables(uuid,uuid) TO openetrm_risk_worker;

-- 7. Patch risk.retain_axes to allow FX-only sensitivity runs (empty curve bumps & scenarioAxes when fxBumps is nonempty).
DO $patch_retain_axes$
DECLARE
 body text;
 needle text;
 replacement text;
BEGIN
 body:=pg_get_functiondef('risk.retain_axes(risk.jobs,jsonb)'::regprocedure);
 needle:=$old$ IF jsonb_typeof(axes) IS DISTINCT FROM 'array' OR jsonb_array_length(axes) NOT BETWEEN (CASE WHEN job.request#>>'{economic,policy,implementation}'='economic_lifecycle_no_variable_factors_v1'
     OR (jsonb_typeof(job.request#>'{joint,scenarios}')='object' OR jsonb_array_length(coalesce(commands->'volatilityBumps','[]'::jsonb))>0)
      AND commands->'bumps'='[]'::jsonb AND commands->'stress'='[]'::jsonb THEN 0 ELSE 1 END) AND 4112
  OR jsonb_typeof(commands->'bumps') IS DISTINCT FROM 'array'
  OR jsonb_array_length(commands->'bumps') NOT BETWEEN (CASE WHEN jsonb_typeof(job.request->'economic')='object' OR jsonb_typeof(job.request->'joint')='object' OR jsonb_typeof(job.request->'historical')='object' OR jsonb_typeof(job.request->'monteCarlo')='object' OR jsonb_array_length(coalesce(commands->'volatilityBumps','[]'::jsonb))>0 THEN 0 ELSE 1 END) AND 4096$old$;
 replacement:=$new$ IF jsonb_typeof(axes) IS DISTINCT FROM 'array' OR jsonb_array_length(axes) NOT BETWEEN (CASE WHEN job.request#>>'{economic,policy,implementation}'='economic_lifecycle_no_variable_factors_v1'
     OR (jsonb_typeof(job.request#>'{joint,scenarios}')='object' OR jsonb_array_length(coalesce(commands->'volatilityBumps','[]'::jsonb))>0 OR (CASE WHEN jsonb_typeof(job.request->'fxBumps')='array' THEN jsonb_array_length(job.request->'fxBumps') ELSE 0 END)>0)
      AND commands->'bumps'='[]'::jsonb AND commands->'stress'='[]'::jsonb THEN 0 ELSE 1 END) AND 4112
  OR jsonb_typeof(commands->'bumps') IS DISTINCT FROM 'array'
  OR jsonb_array_length(commands->'bumps') NOT BETWEEN (CASE WHEN jsonb_typeof(job.request->'economic')='object' OR jsonb_typeof(job.request->'joint')='object' OR jsonb_typeof(job.request->'historical')='object' OR jsonb_typeof(job.request->'monteCarlo')='object' OR jsonb_array_length(coalesce(commands->'volatilityBumps','[]'::jsonb))>0 OR (CASE WHEN jsonb_typeof(job.request->'fxBumps')='array' THEN jsonb_array_length(job.request->'fxBumps') ELSE 0 END)>0 THEN 0 ELSE 1 END) AND 4096$new$;
 IF (length(body)-length(replace(body,needle,'')))/length(needle)<>1 THEN
  RAISE EXCEPTION 'fx_instruments_upgrade: retain_axes patch mismatch' USING ERRCODE='55000';
 END IF;
 EXECUTE replace(body,needle,replacement);
END$patch_retain_axes$;

-- 8. Patch risk.guard_run() to include fxValuation consistency across multipart runs.
DO $patch_guard_run$
DECLARE
 body text;
 needle text;
 replacement text;
BEGIN
 body:=pg_get_functiondef('risk.guard_run()'::regprocedure);
 needle:=$old$   OR NULLIF(j.request->'reportingFx','null'::jsonb) IS DISTINCT FROM NULLIF(NEW.request->'reportingFx','null'::jsonb)
   OR NULLIF(j.request->'fxBumps','null'::jsonb) IS DISTINCT FROM NULLIF(NEW.request->'fxBumps','null'::jsonb)$old$;
 replacement:=$new$   OR NULLIF(j.request->'reportingFx','null'::jsonb) IS DISTINCT FROM NULLIF(NEW.request->'reportingFx','null'::jsonb)
   OR NULLIF(j.request->'fxValuation','null'::jsonb) IS DISTINCT FROM NULLIF(NEW.request->'fxValuation','null'::jsonb)
   OR NULLIF(j.request->'fxBumps','null'::jsonb) IS DISTINCT FROM NULLIF(NEW.request->'fxBumps','null'::jsonb)$new$;
 IF (length(body)-length(replace(body,needle,'')))/length(needle)<>1 THEN
  RAISE EXCEPTION 'fx_instruments_upgrade: guard_run patch mismatch' USING ERRCODE='55000';
 END IF;
 EXECUTE replace(body,needle,replacement);
END$patch_guard_run$;

-- 9. Register the FX entry and trade panels as prompt and setting scopes (D562 relational catalog).
INSERT INTO assistant.prompt_panel_scopes(panel_kind,module_code) VALUES('blotter_new_fx','core'),('blotter_fx_trade','core');

COMMIT;
