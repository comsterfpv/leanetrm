-- D556: Explicit positive quote_multiplier on staged exchange settlements and STP
-- executions, exact multiplier admission matching, and explicit refusal of bare "therm".
-- Additive over 0523: existing staged rows receive exact quote_multiplier = 1 and retain
-- backward-compatible D238 fact hashes; new rows must supply quoteMultiplier > 0 explicitly.
BEGIN;
SET LOCAL lock_timeout='5s';
SET LOCAL search_path=pg_catalog;
SELECT 1 FROM security.epoch WHERE id FOR UPDATE;
SELECT pg_advisory_xact_lock(730849102);

-- 1. Predecessor SHA-256 + owner/ACL/config guards on all 8 touched market_data functions.
DO $guard$
DECLARE
 spec record;
 p pg_proc;
BEGIN
 FOR spec IN SELECT * FROM (VALUES
  ('market_data.record_exchange_settlement_batch(uuid,uuid,jsonb)',
   'bf09b8889ab1b866c2c646ca702f6fa833d5f4c51fc66ccd0eac8e0fb5d1941d',true,
   '{openetrm_security_owner=X/openetrm_security_owner,openetrm_runtime=X/openetrm_security_owner}'),
  ('market_data.read_exchange_intake(uuid)',
   'fc296f117a03681122591216c69ec8e44b66cd41a87227fd61aa22416dc28e37',true,
   '{openetrm_security_owner=X/openetrm_security_owner,openetrm_runtime=X/openetrm_security_owner}'),
  ('market_data.promote_exchange_settlement(uuid,uuid,jsonb)',
   '314ae57dca068f83709a8826e77c13c6ef63f50d12f546cb414c199e671cdaa6',true,
   '{openetrm_security_owner=X/openetrm_security_owner,openetrm_runtime=X/openetrm_security_owner}'),
  ('market_data.record_exchange_execution_batch(uuid,uuid,jsonb)',
   '63ed41be3dde261056021608c2f6ce39741bc0aa8e721943d91594b6d3ae95d4',true,
   '{openetrm_security_owner=X/openetrm_security_owner,openetrm_runtime=X/openetrm_security_owner}'),
  ('market_data.read_exchange_stp(uuid,timestamp with time zone,integer)',
   '1cfbdf25a64c8325c112fccb27ca48e395996a250ecd3abf9fc7eaf1d54463a9',true,
   '{openetrm_security_owner=X/openetrm_security_owner,openetrm_runtime=X/openetrm_security_owner}'),
  ('market_data.prepare_exchange_execution_booking(uuid,uuid,jsonb)',
   '9846cdfc6490ee7d54270e62e20faa7edb627eb06c9dc9293bd40a5a8f4db82d',true,
   '{openetrm_security_owner=X/openetrm_security_owner,openetrm_runtime=X/openetrm_security_owner}'),
  ('market_data.complete_exchange_execution_booking(uuid,uuid,jsonb)',
   '8cb05d91591d673e5617c383872932b9c508aed3e8c5169245292c87d35afee8',true,
   '{openetrm_security_owner=X/openetrm_security_owner,openetrm_runtime=X/openetrm_security_owner}'),
  ('market_data.exchange_amendment_plan(uuid,jsonb,integer)',
   'b3235d7c5b76cd6f1a4a9b0d2ce0493304f86aa4789b60c5f16c0f1278c31be8',false,
   '{openetrm_security_owner=X/openetrm_security_owner}')
 ) v(signature, expected_sha, expected_secdef, expected_acl) LOOP
  SELECT * INTO STRICT p FROM pg_proc WHERE oid=to_regprocedure(spec.signature);
  IF encode(sha256(convert_to(pg_get_functiondef(p.oid),'UTF8')),'hex')<>spec.expected_sha
   OR p.proowner<>'openetrm_security_owner'::regrole
   OR p.prosecdef IS DISTINCT FROM spec.expected_secdef
   OR p.proacl::text IS DISTINCT FROM spec.expected_acl
   OR p.proconfig IS DISTINCT FROM ARRAY['search_path=pg_catalog','TimeZone=UTC']
  THEN
   RAISE EXCEPTION 'regional_exchange_intake_upgrade: unexpected function %', spec.signature USING ERRCODE='55000';
  END IF;
 END LOOP;
END$guard$;

-- 2. Add explicit positive quote_multiplier to staged settlement & execution revision tables.
-- Existing rows backfill atomically to 1 (matching pre-0524 multiplier=1 admission); DROP DEFAULT
-- ensures all future rows must declare quote_multiplier explicitly.
ALTER TABLE market_data.exchange_settlement_revisions
 ADD COLUMN quote_multiplier ref_data.exact_number NOT NULL DEFAULT 1 CHECK(quote_multiplier>0);
ALTER TABLE market_data.exchange_settlement_revisions
 ALTER COLUMN quote_multiplier DROP DEFAULT;

ALTER TABLE market_data.exchange_execution_revisions
 ADD COLUMN quote_multiplier ref_data.exact_number NOT NULL DEFAULT 1 CHECK(quote_multiplier>0);
ALTER TABLE market_data.exchange_execution_revisions
 ALTER COLUMN quote_multiplier DROP DEFAULT;

-- 3. Update settlement & execution batch writers to require explicit positive quoteMultiplier,
-- refuse bare "therm", and preserve D238 fact_hash compatibility for quote_multiplier = 1.
CREATE OR REPLACE FUNCTION market_data.record_exchange_settlement_batch(catalog uuid,request uuid,body jsonb) RETURNS jsonb
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;prior market_data.exchange_intake_requests;existing_batch market_data.exchange_intake_batches;
 existing_row market_data.exchange_settlement_revisions;
 receipt jsonb;prices jsonb;item jsonb;cmd_hash bytea;f_payload jsonb;f_hash bytea;
 ordinal int;b_id uuid;first_existing_batch uuid;s_id uuid;
 inserted_count int:=0;duplicate_count int:=0;new_needed int:=0;ids jsonb:='[]'::jsonb;
 opt_right text;strike ref_data.exact_number;vol ref_data.exact_number;oi ref_data.exact_number;obs timestamptz;rev_num int;
 price_val ref_data.exact_number;q_mult ref_data.exact_number;unit_code text;
 item_key text;seen_keys text[]:=ARRAY[]::text[];result jsonb;
BEGIN
 PERFORM 1 FROM security.epoch FOR SHARE;
 PERFORM pg_advisory_xact_lock(730849102);
 actor=security.custom_curve_actor(catalog,'ImportObservations');
 IF actor IS NULL OR NOT security.current_write_context() THEN
  RAISE EXCEPTION 'exchange_denied' USING ERRCODE='42501';
 END IF;
 IF request IS NULL OR request='00000000-0000-0000-0000-000000000000' OR body IS NULL OR jsonb_typeof(body)<>'object' OR pg_column_size(body)>1048576 THEN
  RAISE EXCEPTION 'exchange_intake_input' USING ERRCODE='22023';
 END IF;
 receipt=body->'receipt';prices=body->'prices';
 IF jsonb_typeof(receipt)<>'object' OR jsonb_typeof(prices)<>'array' OR jsonb_array_length(prices)<1 OR jsonb_array_length(prices)>500
  OR (receipt->>'requestId')::uuid IS DISTINCT FROM request THEN
  RAISE EXCEPTION 'exchange_intake_input' USING ERRCODE='22023';
 END IF;
 cmd_hash=sha256(convert_to(jsonb_build_object(
  'connectorId',receipt->>'connectorId','providerCode',receipt->>'providerCode','provenanceKind',receipt->>'provenanceKind',
  'inputSha256',receipt->>'inputSha256','outputSha256',receipt->>'outputSha256','prices',prices)::text,'UTF8'));
 SELECT * INTO prior FROM market_data.exchange_intake_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,request);
 IF FOUND THEN
  IF prior.kind<>'settlements' OR prior.command_hash<>cmd_hash THEN RAISE EXCEPTION 'exchange_request_conflict' USING ERRCODE='40001'; END IF;
  RETURN prior.outcome||jsonb_build_object('replayed',true);
 END IF;
 SELECT * INTO existing_batch FROM market_data.exchange_intake_batches b WHERE(b.catalog_id,b.request_id)=(catalog,request);
 IF FOUND THEN
  RAISE EXCEPTION 'exchange_request_conflict' USING ERRCODE='40001';
 END IF;

 -- Pass 1: validate explicit quoteMultiplier, bare "therm" refusal, intra-batch uniqueness and D238 no-op guard.
 FOR item IN SELECT t.value FROM jsonb_array_elements(prices) WITH ORDINALITY AS t(value,ord) ORDER BY (t.value->>'revisionNumber')::int ASC,t.ord ASC LOOP
  unit_code=btrim(coalesce(item->>'quoteUnitCode',''));
  IF unit_code='' OR lower(unit_code)='therm' THEN
   RAISE EXCEPTION 'exchange_intake_input' USING ERRCODE='22023';
  END IF;
  IF NULLIF(btrim(coalesce(item->>'quoteMultiplier','')),'') IS NULL THEN
   RAISE EXCEPTION 'exchange_intake_input' USING ERRCODE='22023';
  END IF;
  BEGIN
   q_mult=trim_scale((item->>'quoteMultiplier')::numeric);
  EXCEPTION WHEN invalid_text_representation OR numeric_value_out_of_range OR check_violation THEN
   RAISE EXCEPTION 'exchange_intake_input' USING ERRCODE='22023';
  END;
  IF q_mult IS NULL OR q_mult<=0 THEN
   RAISE EXCEPTION 'exchange_intake_input' USING ERRCODE='22023';
  END IF;
  opt_right=NULLIF(item->>'optionRight','');
  strike=CASE WHEN NULLIF(item->>'strikePrice','') IS NULL THEN NULL ELSE trim_scale((item->>'strikePrice')::numeric) END;
  rev_num=(item->>'revisionNumber')::int;
  item_key=coalesce(item->>'providerCode','')||'|'||coalesce(item->>'exchangeCode','')||'|'||coalesce(item->>'productCode','')||'|'||
   coalesce(item->>'contractCode','')||'|'||coalesce(item->>'maturityPeriod','')||'|'||coalesce(item->>'instrumentKind','')||'|'||
   coalesce(opt_right,'')||'|'||coalesce(trim_scale(strike)::text,'')||'|'||coalesce(item->>'businessDate','')||'|'||coalesce(item->>'role','')||'|'||coalesce(rev_num::text,'');
  IF item_key = ANY(seen_keys) THEN
   RAISE EXCEPTION 'exchange_intake_input' USING ERRCODE='22023';
  END IF;
  seen_keys=array_append(seen_keys,item_key);
  SELECT * INTO existing_row FROM market_data.exchange_settlement_revisions s
  WHERE s.catalog_id=catalog
   AND(s.provider_code,s.exchange_code,s.product_code,s.contract_code,s.maturity_period,s.instrument_kind,coalesce(s.option_right,''),coalesce(trim_scale(s.strike_price)::text,''),s.business_date,s.role,s.revision_number)=
    (item->>'providerCode',item->>'exchangeCode',item->>'productCode',item->>'contractCode',item->>'maturityPeriod',item->>'instrumentKind',coalesce(opt_right,''),coalesce(trim_scale(strike)::text,''),(item->>'businessDate')::date,item->>'role',rev_num);
  IF NOT FOUND THEN
   new_needed=new_needed+1;
  ELSIF first_existing_batch IS NULL THEN
   first_existing_batch=existing_row.batch_id;
  END IF;
 END LOOP;

 IF new_needed>0 THEN
  SELECT coalesce(max(publication_order),0)+1 INTO ordinal FROM trading.publications WHERE catalog_id=catalog;
  INSERT INTO trading.publications VALUES(catalog,ordinal,pg_current_xact_id());
  b_id=gen_random_uuid();
  INSERT INTO market_data.exchange_intake_batches VALUES(
   catalog,b_id,receipt->>'connectorId',receipt->>'providerCode',receipt->>'provenanceKind','settlements',
   request,(receipt->>'startedAtUtc')::timestamptz,(receipt->>'completedAtUtc')::timestamptz,
   receipt->>'inputSha256',receipt->>'outputSha256',receipt->'documents',false,new_needed,actor,ordinal);
 ELSE
  b_id=first_existing_batch;
 END IF;

 FOR item IN SELECT t.value FROM jsonb_array_elements(prices) WITH ORDINALITY AS t(value,ord) ORDER BY (t.value->>'revisionNumber')::int ASC,t.ord ASC LOOP
  opt_right=NULLIF(item->>'optionRight','');
  strike=CASE WHEN NULLIF(item->>'strikePrice','') IS NULL THEN NULL ELSE trim_scale((item->>'strikePrice')::numeric) END;
  vol=CASE WHEN NULLIF(item->>'volume','') IS NULL THEN NULL ELSE trim_scale((item->>'volume')::numeric) END;
  oi=CASE WHEN NULLIF(item->>'openInterest','') IS NULL THEN NULL ELSE trim_scale((item->>'openInterest')::numeric) END;
  obs=CASE WHEN NULLIF(item->>'observedAtUtc','') IS NULL THEN NULL ELSE (item->>'observedAtUtc')::timestamptz END;
  rev_num=(item->>'revisionNumber')::int;
  price_val=trim_scale((item->>'price')::numeric);
  q_mult=trim_scale((item->>'quoteMultiplier')::numeric);
  f_payload=jsonb_build_object(
   'providerCode',item->>'providerCode','exchangeCode',item->>'exchangeCode','productCode',item->>'productCode',
   'contractCode',item->>'contractCode','maturityPeriod',item->>'maturityPeriod','instrumentKind',item->>'instrumentKind',
   'optionRight',opt_right,'strikePrice',trim_scale(strike)::text,'businessDate',item->>'businessDate','observedAtUtc',obs,
   'role',item->>'role','publicationState',item->>'publicationState','revisionNumber',rev_num,
   'price',price_val::text,'currencyCode',item->>'currencyCode','quoteUnitCode',item->>'quoteUnitCode',
   'volume',vol::text,'openInterest',oi::text);
  IF q_mult<>1 THEN
   f_payload=f_payload||jsonb_build_object('quoteMultiplier',q_mult::text);
  END IF;
  f_hash=sha256(convert_to(f_payload::text,'UTF8'));
  SELECT * INTO existing_row FROM market_data.exchange_settlement_revisions s
  WHERE s.catalog_id=catalog
   AND(s.provider_code,s.exchange_code,s.product_code,s.contract_code,s.maturity_period,s.instrument_kind,coalesce(s.option_right,''),coalesce(trim_scale(s.strike_price)::text,''),s.business_date,s.role,s.revision_number)=
    (item->>'providerCode',item->>'exchangeCode',item->>'productCode',item->>'contractCode',item->>'maturityPeriod',item->>'instrumentKind',coalesce(opt_right,''),coalesce(trim_scale(strike)::text,''),(item->>'businessDate')::date,item->>'role',rev_num);
  IF FOUND THEN
   IF existing_row.fact_hash<>f_hash OR existing_row.quote_multiplier IS DISTINCT FROM q_mult THEN
    RAISE EXCEPTION 'exchange_settlement_conflict' USING ERRCODE='40001';
   END IF;
   duplicate_count=duplicate_count+1;
   ids=ids||jsonb_build_array(existing_row.id);
  ELSE
   IF rev_num>1 AND NOT EXISTS(
    SELECT 1 FROM market_data.exchange_settlement_revisions p
    WHERE p.catalog_id=catalog
     AND(p.provider_code,p.exchange_code,p.product_code,p.contract_code,p.maturity_period,p.instrument_kind,coalesce(p.option_right,''),coalesce(trim_scale(p.strike_price)::text,''),p.business_date,p.role,p.revision_number)=
      (item->>'providerCode',item->>'exchangeCode',item->>'productCode',item->>'contractCode',item->>'maturityPeriod',item->>'instrumentKind',coalesce(opt_right,''),coalesce(trim_scale(strike)::text,''),(item->>'businessDate')::date,item->>'role',rev_num-1)) THEN
    RAISE EXCEPTION 'exchange_settlement_predecessor' USING ERRCODE='40001';
   END IF;
   s_id=gen_random_uuid();
   INSERT INTO market_data.exchange_settlement_revisions(
    catalog_id,id,batch_id,provider_code,exchange_code,product_code,contract_code,
    maturity_period,instrument_kind,option_right,strike_price,business_date,observed_at,
    role,publication_state,revision_number,price,currency_code,quote_unit_code,
    volume,open_interest,document_sha256,fact_hash,publication_order,quote_multiplier
   ) VALUES(
    catalog,s_id,b_id,item->>'providerCode',item->>'exchangeCode',item->>'productCode',item->>'contractCode',
    item->>'maturityPeriod',item->>'instrumentKind',opt_right,strike,(item->>'businessDate')::date,obs,
    item->>'role',item->>'publicationState',rev_num,price_val,item->>'currencyCode',item->>'quoteUnitCode',
    vol,oi,item->>'documentSha256',f_hash,ordinal,q_mult);
   inserted_count=inserted_count+1;
   ids=ids||jsonb_build_array(s_id);
  END IF;
 END LOOP;
 IF security.custom_curve_actor(catalog,'ImportObservations') IS DISTINCT FROM actor THEN
  RAISE EXCEPTION 'exchange_denied' USING ERRCODE='42501';
 END IF;
 result=jsonb_build_object('batchId',b_id,'insertedCount',inserted_count,'duplicateCount',duplicate_count,'settlementIds',ids,'replayed',false);
 INSERT INTO market_data.exchange_intake_requests VALUES(catalog,actor,request,'settlements',cmd_hash,result);
 RETURN result;
END$$;
ALTER FUNCTION market_data.record_exchange_settlement_batch(uuid,uuid,jsonb) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION market_data.record_exchange_settlement_batch(uuid,uuid,jsonb) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION market_data.record_exchange_settlement_batch(uuid,uuid,jsonb) TO openetrm_runtime;

CREATE OR REPLACE FUNCTION market_data.record_exchange_execution_batch(catalog uuid,request uuid,body jsonb) RETURNS jsonb
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE actor uuid;prior market_data.exchange_intake_requests;existing_batch market_data.exchange_intake_batches;
 existing_row market_data.exchange_execution_revisions;
 receipt jsonb;executions jsonb;item jsonb;cmd_hash bytea;f_payload jsonb;f_hash bytea;
 ordinal int;b_id uuid;first_existing_batch uuid;e_id uuid;
 inserted_count int:=0;duplicate_count int:=0;new_needed int:=0;ids jsonb:='[]'::jsonb;
 opt_right text;strike ref_data.exact_number;qty ref_data.exact_number;px ref_data.exact_number;q_mult ref_data.exact_number;
 pos_eff text;supersedes text;exec_brk text;cpty text;rev_num int;exec_at timestamptz;unit_code text;
 item_key text;seen_keys text[]:=ARRAY[]::text[];result jsonb;
BEGIN
 PERFORM 1 FROM security.epoch FOR SHARE;
 PERFORM pg_advisory_xact_lock(730849102);
 actor=security.custom_curve_actor(catalog,'ImportObservations');
 IF actor IS NULL OR NOT security.current_write_context() THEN
  RAISE EXCEPTION 'exchange_denied' USING ERRCODE='42501';
 END IF;
 IF request IS NULL OR request='00000000-0000-0000-0000-000000000000' OR body IS NULL OR jsonb_typeof(body)<>'object' OR pg_column_size(body)>1048576 THEN
  RAISE EXCEPTION 'exchange_intake_input' USING ERRCODE='22023';
 END IF;
 receipt=body->'receipt';executions=body->'executions';
 IF jsonb_typeof(receipt)<>'object' OR jsonb_typeof(executions)<>'array' OR jsonb_array_length(executions)<1 OR jsonb_array_length(executions)>500
  OR (receipt->>'requestId')::uuid IS DISTINCT FROM request THEN
  RAISE EXCEPTION 'exchange_intake_input' USING ERRCODE='22023';
 END IF;
 cmd_hash=sha256(convert_to(jsonb_build_object(
  'connectorId',receipt->>'connectorId','providerCode',receipt->>'providerCode','provenanceKind',receipt->>'provenanceKind',
  'inputSha256',receipt->>'inputSha256','outputSha256',receipt->>'outputSha256','executions',executions)::text,'UTF8'));
 SELECT * INTO prior FROM market_data.exchange_intake_requests r WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,request);
 IF FOUND THEN
  IF prior.kind<>'executions' OR prior.command_hash<>cmd_hash THEN RAISE EXCEPTION 'exchange_request_conflict' USING ERRCODE='40001'; END IF;
  RETURN prior.outcome||jsonb_build_object('replayed',true);
 END IF;
 SELECT * INTO existing_batch FROM market_data.exchange_intake_batches b WHERE(b.catalog_id,b.request_id)=(catalog,request);
 IF FOUND THEN
  RAISE EXCEPTION 'exchange_request_conflict' USING ERRCODE='40001';
 END IF;

 -- Pass 1: validate explicit quoteMultiplier, bare "therm" refusal, intra-batch uniqueness and D238 no-op guard.
 FOR item IN SELECT t.value FROM jsonb_array_elements(executions) WITH ORDINALITY AS t(value,ord) ORDER BY (t.value->>'revisionNumber')::int ASC,t.ord ASC LOOP
  unit_code=btrim(coalesce(item->>'priceUnitCode',''));
  IF unit_code='' OR lower(unit_code)='therm' THEN
   RAISE EXCEPTION 'exchange_intake_input' USING ERRCODE='22023';
  END IF;
  IF NULLIF(btrim(coalesce(item->>'quoteMultiplier','')),'') IS NULL THEN
   RAISE EXCEPTION 'exchange_intake_input' USING ERRCODE='22023';
  END IF;
  BEGIN
   q_mult=trim_scale((item->>'quoteMultiplier')::numeric);
  EXCEPTION WHEN invalid_text_representation OR numeric_value_out_of_range OR check_violation THEN
   RAISE EXCEPTION 'exchange_intake_input' USING ERRCODE='22023';
  END;
  IF q_mult IS NULL OR q_mult<=0 THEN
   RAISE EXCEPTION 'exchange_intake_input' USING ERRCODE='22023';
  END IF;
  rev_num=(item->>'revisionNumber')::int;
  item_key=coalesce(item->>'providerCode','')||'|'||coalesce(item->>'exchangeCode','')||'|'||coalesce(item->>'executionId','')||'|'||coalesce(rev_num::text,'');
  IF item_key = ANY(seen_keys) THEN
   RAISE EXCEPTION 'exchange_intake_input' USING ERRCODE='22023';
  END IF;
  seen_keys=array_append(seen_keys,item_key);
  SELECT * INTO existing_row FROM market_data.exchange_execution_revisions e
  WHERE (e.catalog_id,e.provider_code,e.exchange_code,e.execution_id,e.revision_number)=
   (catalog,item->>'providerCode',item->>'exchangeCode',item->>'executionId',rev_num);
  IF NOT FOUND THEN
   new_needed=new_needed+1;
  ELSIF first_existing_batch IS NULL THEN
   first_existing_batch=existing_row.batch_id;
  END IF;
 END LOOP;

 IF new_needed>0 THEN
  SELECT coalesce(max(publication_order),0)+1 INTO ordinal FROM trading.publications WHERE catalog_id=catalog;
  INSERT INTO trading.publications VALUES(catalog,ordinal,pg_current_xact_id());
  b_id=gen_random_uuid();
  INSERT INTO market_data.exchange_intake_batches VALUES(
   catalog,b_id,receipt->>'connectorId',receipt->>'providerCode',receipt->>'provenanceKind','trade_executions',
   request,(receipt->>'startedAtUtc')::timestamptz,(receipt->>'completedAtUtc')::timestamptz,
   receipt->>'inputSha256',receipt->>'outputSha256',receipt->'documents',false,new_needed,actor,ordinal);
 ELSE
  b_id=first_existing_batch;
 END IF;

 FOR item IN SELECT t.value FROM jsonb_array_elements(executions) WITH ORDINALITY AS t(value,ord) ORDER BY (t.value->>'revisionNumber')::int ASC,t.ord ASC LOOP
  opt_right=NULLIF(item->>'optionRight','');
  strike=CASE WHEN NULLIF(item->>'strikePrice','') IS NULL THEN NULL ELSE trim_scale((item->>'strikePrice')::numeric) END;
  qty=trim_scale((item->>'quantityLots')::numeric);
  px=trim_scale((item->>'executionPrice')::numeric);
  q_mult=trim_scale((item->>'quoteMultiplier')::numeric);
  pos_eff=NULLIF(item->>'positionEffect','');
  supersedes=NULLIF(item->>'supersedesExecutionId','');
  exec_brk=NULLIF(item->>'executingBrokerCode','');
  cpty=NULLIF(item->>'counterpartyCode','');
  rev_num=(item->>'revisionNumber')::int;
  exec_at=(item->>'executedAtUtc')::timestamptz;
  f_payload=jsonb_build_object(
   'providerCode',item->>'providerCode','exchangeCode',item->>'exchangeCode','clearingHouseCode',item->>'clearingHouseCode',
   'executionId',item->>'executionId','revisionNumber',rev_num,'supersedesExecutionId',supersedes,
   'tradeDate',item->>'tradeDate','executedAtUtc',exec_at,'instrumentKind',item->>'instrumentKind',
   'productCode',item->>'productCode','contractCode',item->>'contractCode','maturityPeriod',item->>'maturityPeriod',
   'optionRight',opt_right,'strikePrice',trim_scale(strike)::text,'side',item->>'side',
   'quantityLots',qty::text,'executionPrice',px::text,'currencyCode',item->>'currencyCode','priceUnitCode',item->>'priceUnitCode',
   'positionEffect',pos_eff,'accountCode',item->>'accountCode','clearingFirmCode',item->>'clearingFirmCode',
   'executingBrokerCode',exec_brk,'counterpartyCode',cpty,'status',item->>'status');
  IF q_mult<>1 THEN
   f_payload=f_payload||jsonb_build_object('quoteMultiplier',q_mult::text);
  END IF;
  f_hash=sha256(convert_to(f_payload::text,'UTF8'));
  SELECT * INTO existing_row FROM market_data.exchange_execution_revisions e
  WHERE (e.catalog_id,e.provider_code,e.exchange_code,e.execution_id,e.revision_number)=
   (catalog,item->>'providerCode',item->>'exchangeCode',item->>'executionId',rev_num);
  IF FOUND THEN
   IF existing_row.fact_hash<>f_hash OR existing_row.quote_multiplier IS DISTINCT FROM q_mult
    OR existing_row.economic_payload_sha256<>(item->>'economicPayloadSha256') THEN
    RAISE EXCEPTION 'exchange_execution_conflict' USING ERRCODE='40001';
   END IF;
   duplicate_count=duplicate_count+1;
   ids=ids||jsonb_build_array(existing_row.id);
  ELSE
   IF rev_num>1 AND NOT EXISTS(
    SELECT 1 FROM market_data.exchange_execution_revisions p
    WHERE (p.catalog_id,p.provider_code,p.exchange_code,p.execution_id,p.revision_number)=
     (catalog,item->>'providerCode',item->>'exchangeCode',item->>'executionId',rev_num-1)) THEN
    RAISE EXCEPTION 'exchange_execution_predecessor' USING ERRCODE='40001';
   END IF;
   e_id=gen_random_uuid();
   INSERT INTO market_data.exchange_execution_revisions(
    catalog_id,id,batch_id,provider_code,exchange_code,clearing_house_code,
    execution_id,revision_number,supersedes_execution_id,trade_date,executed_at,
    instrument_kind,product_code,contract_code,maturity_period,option_right,strike_price,
    side,quantity_lots,execution_price,currency_code,price_unit_code,position_effect,
    account_code,clearing_firm_code,executing_broker_code,counterparty_code,status,
    document_sha256,dedup_key,economic_payload_sha256,fact_hash,publication_order,quote_multiplier
   ) VALUES(
    catalog,e_id,b_id,item->>'providerCode',item->>'exchangeCode',item->>'clearingHouseCode',
    item->>'executionId',rev_num,supersedes,(item->>'tradeDate')::date,exec_at,
    item->>'instrumentKind',item->>'productCode',item->>'contractCode',item->>'maturityPeriod',opt_right,strike,
    item->>'side',qty,px,item->>'currencyCode',item->>'priceUnitCode',pos_eff,
    item->>'accountCode',item->>'clearingFirmCode',exec_brk,cpty,item->>'status',
    item->>'documentSha256',item->>'dedupKey',item->>'economicPayloadSha256',f_hash,ordinal,q_mult);
   inserted_count=inserted_count+1;
   ids=ids||jsonb_build_array(e_id);
  END IF;
 END LOOP;
 IF security.custom_curve_actor(catalog,'ImportObservations') IS DISTINCT FROM actor THEN
  RAISE EXCEPTION 'exchange_denied' USING ERRCODE='42501';
 END IF;
 result=jsonb_build_object('batchId',b_id,'insertedCount',inserted_count,'duplicateCount',duplicate_count,'executionIds',ids,'replayed',false);
 INSERT INTO market_data.exchange_intake_requests VALUES(catalog,actor,request,'executions',cmd_hash,result);
 RETURN result;
END$$;
ALTER FUNCTION market_data.record_exchange_execution_batch(uuid,uuid,jsonb) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION market_data.record_exchange_execution_batch(uuid,uuid,jsonb) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION market_data.record_exchange_execution_batch(uuid,uuid,jsonb) TO openetrm_runtime;

-- 4. Patch the 2 readers (expose quoteMultiplier) and 4 admission functions (exact quote_multiplier
-- matching + explicit refusal of bare "therm", preserving owners, grants, and function settings).
DO $patch$
DECLARE
 patch_rec record;
 body text;
 occ integer;
BEGIN
 FOR patch_rec IN
  SELECT * FROM (VALUES
   (
    'read_exchange_intake_multiplier',
    'market_data.read_exchange_intake(uuid)'::regprocedure,
    $old$'currencyCode',s.currency_code,'quoteUnitCode',s.quote_unit_code,$old$,
    $new$'currencyCode',s.currency_code,'quoteUnitCode',s.quote_unit_code,'quoteMultiplier',trim_scale(s.quote_multiplier)::text,$new$,
    1
   ),
   (
    'read_exchange_stp_multiplier',
    'market_data.read_exchange_stp(uuid,timestamp with time zone,integer)'::regprocedure,
    $old$'currencyCode',e.currency_code,'priceUnitCode',e.price_unit_code,'positionEffect',e.position_effect,$old$,
    $new$'currencyCode',e.currency_code,'priceUnitCode',e.price_unit_code,'quoteMultiplier',trim_scale(e.quote_multiplier)::text,'positionEffect',e.position_effect,$new$,
    1
   ),
   (
    'promote_exchange_settlement_multiplier',
    'market_data.promote_exchange_settlement(uuid,uuid,jsonb)'::regprocedure,
    $old$IF q_multiplier IS DISTINCT FROM 1$old$,
    $new$IF q_multiplier<=0 OR staged.quote_multiplier<=0 OR q_multiplier IS DISTINCT FROM staged.quote_multiplier OR lower(staged.quote_unit_code)='therm'$new$,
    1
   ),
   (
    'prepare_exchange_execution_multiplier',
    'market_data.prepare_exchange_execution_booking(uuid,uuid,jsonb)'::regprocedure,
    $old$IF q_multiplier IS DISTINCT FROM 1$old$,
    $new$IF q_multiplier<=0 OR staged.quote_multiplier<=0 OR q_multiplier IS DISTINCT FROM staged.quote_multiplier OR lower(staged.price_unit_code)='therm'$new$,
    1
   ),
   (
    'complete_exchange_execution_multiplier',
    'market_data.complete_exchange_execution_booking(uuid,uuid,jsonb)'::regprocedure,
    $old$IF q_multiplier IS DISTINCT FROM 1$old$,
    $new$IF q_multiplier<=0 OR staged.quote_multiplier<=0 OR q_multiplier IS DISTINCT FROM staged.quote_multiplier OR lower(staged.price_unit_code)='therm'$new$,
    1
   ),
   (
    'exchange_amendment_plan_multiplier_guard',
    'market_data.exchange_amendment_plan(uuid,jsonb,integer)'::regprocedure,
    $old$IF (staged.trade_date,staged.instrument_kind,staged.product_code,staged.contract_code,staged.maturity_period)
  IS DISTINCT FROM (booked.trade_date,booked.instrument_kind,booked.product_code,booked.contract_code,booked.maturity_period) THEN$old$,
    $new$IF (staged.trade_date,staged.instrument_kind,staged.product_code,staged.contract_code,staged.maturity_period,staged.quote_multiplier)
  IS DISTINCT FROM (booked.trade_date,booked.instrument_kind,booked.product_code,booked.contract_code,booked.maturity_period,booked.quote_multiplier) THEN$new$,
    1
   ),
   (
    'exchange_amendment_plan_multiplier',
    'market_data.exchange_amendment_plan(uuid,jsonb,integer)'::regprocedure,
    $old$IF q_multiplier IS DISTINCT FROM 1$old$,
    $new$IF q_multiplier<=0 OR staged.quote_multiplier<=0 OR q_multiplier IS DISTINCT FROM staged.quote_multiplier OR lower(staged.price_unit_code)='therm'$new$,
    1
   )
  ) v(label, fn_sig, needle, replacement, expected_count)
 LOOP
  body:=pg_get_functiondef(patch_rec.fn_sig);
  occ:=(length(body)-length(replace(body,patch_rec.needle,'')))/length(patch_rec.needle);
  IF occ<>patch_rec.expected_count THEN
   RAISE EXCEPTION 'regional_exchange_intake_upgrade: patch mismatch % (expected %, found %)',
    patch_rec.label, patch_rec.expected_count, occ USING ERRCODE='55000';
  END IF;
  EXECUTE replace(body,patch_rec.needle,patch_rec.replacement);
 END LOOP;
END$patch$;

COMMIT;
