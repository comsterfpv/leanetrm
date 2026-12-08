-- F4: late freight revisions and linked dispatch/stock cost adjustment bridges.
-- Revisions replace a claim line's total against its exact predecessor without
-- overwriting earlier determinations, retained statements or commercial invoices.
BEGIN;
SET LOCAL search_path=pg_catalog;
SET LOCAL lock_timeout='5s';
SELECT 1 FROM security.epoch WHERE id=true FOR UPDATE;
SELECT pg_advisory_xact_lock(730849102);

DO $upgrade$
DECLARE spec record;p record;acl_sorted text[];BEGIN
 FOR spec IN SELECT * FROM(VALUES
  ('accounting.crude_cost_command(jsonb)','63c2ce9a4d09b26cb18ed9153a682dad','jsonb','plpgsql','i',false,0,
   ARRAY['body'],ARRAY['openetrm_security_owner=X/openetrm_security_owner']),
  ('accounting.crude_cost_manifest(uuid,uuid,boolean)','ae307099d5b3c037d3eef92acc322153','jsonb','plpgsql','v',false,1,
   ARRAY['catalog','parcel','include_current_xact'],ARRAY['openetrm_security_owner=X/openetrm_security_owner']),
  ('accounting.prepare_crude_cost(uuid,uuid,jsonb,timestamp with time zone)','7894e37969949b423a332c81021027f8','jsonb','plpgsql','v',false,0,
   ARRAY['catalog','operation','body','at_time'],ARRAY['openetrm_security_owner=X/openetrm_security_owner']),
  ('accounting.prepare_crude_cost_statement(uuid,uuid,uuid)','c13f68ac41900eced7512dd53f279145','accounting.crude_cost_determinations','plpgsql','v',false,0,
   ARRAY['catalog','parcel','determination'],ARRAY['openetrm_security_owner=X/openetrm_security_owner']),
  ('accounting.crude_cost_fact(jsonb,timestamp with time zone)','03c7bea8dc66a720d6b81f9018623b0a','jsonb','sql','i',false,0,
   ARRAY['body','at_time'],ARRAY['openetrm_security_owner=X/openetrm_security_owner']),
  ('security.recover_crude_cost(uuid,uuid,jsonb,timestamp with time zone,uuid)','719d63eac1baf2443ca329c83d2ae59a','jsonb','plpgsql','v',true,0,
   ARRAY['catalog','operation','body','at_time','context'],
   ARRAY['openetrm_runtime=X/openetrm_security_owner','openetrm_security_owner=X/openetrm_security_owner']),
  ('security.preview_crude_cost(uuid,uuid,jsonb,timestamp with time zone,uuid)','5c3e9fe860bf50197c7a28e4f54a2d30','jsonb','plpgsql','v',true,0,
   ARRAY['catalog','operation','body','at_time','context'],
   ARRAY['openetrm_runtime=X/openetrm_security_owner','openetrm_security_owner=X/openetrm_security_owner']),
  ('security.record_crude_cost(uuid,uuid,jsonb,jsonb,timestamp with time zone,uuid)','9197e216fba6982235b849d66ffa6f7c','jsonb','plpgsql','v',true,0,
   ARRAY['catalog','operation','body','computed','at_time','context'],
   ARRAY['openetrm_runtime=X/openetrm_security_owner','openetrm_security_owner=X/openetrm_security_owner']),
  ('security.read_crude_cost_assessment(uuid,uuid)','65759dc5b3749f7f7e796bf2afa80648','jsonb','plpgsql','v',true,0,
   ARRAY['catalog','parcel'],
   ARRAY['openetrm_runtime=X/openetrm_security_owner','openetrm_security_owner=X/openetrm_security_owner']),
  ('security.read_crude_cost_statement(uuid,uuid,uuid)','10717d77169fe1281f167000539eaaaf','jsonb','plpgsql','v',true,0,
   ARRAY['catalog','parcel','statement'],
   ARRAY['openetrm_runtime=X/openetrm_security_owner','openetrm_security_owner=X/openetrm_security_owner'])
 )v(signature,source_hash,ret_type,lang,vol,definer,n_defaults,arg_names,acl_items) LOOP
  SELECT f.*,l.lanname INTO p FROM pg_proc f JOIN pg_language l ON l.oid=f.prolang WHERE f.oid=to_regprocedure(spec.signature);
  IF NOT FOUND THEN RAISE EXCEPTION 'crude_cost_freight_upgrade: unexpected helper %',spec.signature;END IF;
  SELECT array_agg(a::text ORDER BY a::text COLLATE "C") INTO acl_sorted FROM unnest(coalesce(p.proacl,acldefault('f',p.proowner))) a;
  IF md5(p.prosrc) IS DISTINCT FROM spec.source_hash OR p.lanname IS DISTINCT FROM spec.lang
   OR p.proowner<>'openetrm_security_owner'::regrole OR p.prosecdef IS DISTINCT FROM spec.definer
   OR p.prorettype<>spec.ret_type::regtype OR p.prokind<>'f' OR p.proretset OR p.proisstrict OR p.proleakproof
   OR p.provolatile::text IS DISTINCT FROM spec.vol OR p.proparallel<>'u'
   OR p.proconfig IS DISTINCT FROM ARRAY['search_path=pg_catalog']
   OR p.proargnames IS DISTINCT FROM spec.arg_names OR p.proargmodes IS NOT NULL OR p.proallargtypes IS NOT NULL
   OR p.provariadic<>0 OR p.pronargs<>cardinality(spec.arg_names)
   OR p.pronargdefaults IS DISTINCT FROM spec.n_defaults
   OR (spec.n_defaults=0 AND p.proargdefaults IS NOT NULL)
   OR (spec.n_defaults>0 AND pg_get_expr(p.proargdefaults,0) IS DISTINCT FROM 'false')
   OR p.probin IS NOT NULL OR p.prosqlbody IS NOT NULL OR p.procost<>100 OR p.prorows<>0
   OR p.prosupport<>0 OR p.protrftypes IS NOT NULL OR acl_sorted IS DISTINCT FROM spec.acl_items
  THEN RAISE EXCEPTION 'crude_cost_freight_upgrade: unexpected helper %',spec.signature;END IF;
 END LOOP;
END$upgrade$;

-- Existing F3 revision-1 freight rows stay intact with NULL cause/reason/document_date.
-- Revisions 2..10000 require an exact linear predecessor, documentary cause, reason,
-- and an explicit document date whenever recorded as actual.
ALTER TABLE accounting.crude_freight_revisions
 DROP CONSTRAINT crude_freight_revisions_revision_check,
 DROP CONSTRAINT crude_freight_revisions_previous_id_check,
 ADD COLUMN cause text,
 ADD COLUMN reason text,
 ADD COLUMN document_date date,
 ADD CHECK(revision BETWEEN 1 AND 10000),
 ADD CHECK((revision=1)=(previous_id IS NULL)),
 ADD CHECK(previous_id IS DISTINCT FROM id),
 ADD CHECK((revision=1)=(cause IS NULL)),
 ADD CHECK((revision=1)=(reason IS NULL)),
 ADD CHECK(cause IS NULL OR cause IN('estimate_revision','actualization','actual_correction')),
 ADD CHECK(cause IS NULL OR ((state='estimate')=(cause='estimate_revision'))),
 ADD CHECK(reason IS NULL OR length(reason) BETWEEN 1 AND 500),
 ADD CHECK(revision=1 OR state<>'actual' OR document_date IS NOT NULL),
 ADD CHECK(document_date IS NULL OR document_date BETWEEN DATE '0001-01-01' AND DATE '9999-12-30'),
 ADD UNIQUE(catalog_id,claim_id,id),
 ADD UNIQUE(catalog_id,claim_id,previous_id),
 ADD FOREIGN KEY(catalog_id,claim_id,previous_id) REFERENCES accounting.crude_freight_revisions(catalog_id,claim_id,id);

CREATE INDEX crude_cost_fact_catalog ON accounting.crude_cost_commands(catalog_id,md5(fact::text));

CREATE TABLE accounting.crude_freight_adjustments(
 catalog_id uuid NOT NULL,determination_id uuid NOT NULL,enrollment_id uuid NOT NULL,claim_id uuid NOT NULL,
 previous_revision_id uuid NOT NULL,revision_id uuid NOT NULL,
 previous_amount ref_data.exact_number NOT NULL CHECK(previous_amount>=0 AND scale(trim_scale(previous_amount))<=2),
 replacement_amount ref_data.exact_number NOT NULL CHECK(replacement_amount>=0 AND scale(trim_scale(replacement_amount))<=2),
 total_delta ref_data.exact_number NOT NULL CHECK(total_delta=replacement_amount-previous_amount AND scale(trim_scale(total_delta))<=2),
 previous_remaining_cost ref_data.exact_number NOT NULL CHECK(previous_remaining_cost>=0 AND previous_remaining_cost<=previous_amount AND scale(trim_scale(previous_remaining_cost))<=2),
 replacement_remaining_cost ref_data.exact_number NOT NULL CHECK(replacement_remaining_cost>=0 AND replacement_remaining_cost<=replacement_amount AND scale(trim_scale(replacement_remaining_cost))<=2),
 remaining_cost_delta ref_data.exact_number NOT NULL CHECK(remaining_cost_delta=replacement_remaining_cost-previous_remaining_cost AND scale(trim_scale(remaining_cost_delta))<=2),
 effective_at ref_data.instant NOT NULL,publication_order integer NOT NULL,
 PRIMARY KEY(catalog_id,determination_id),UNIQUE(catalog_id,revision_id),
 CHECK(previous_revision_id<>revision_id),
 FOREIGN KEY(catalog_id,enrollment_id,determination_id) REFERENCES accounting.crude_cost_determinations(catalog_id,enrollment_id,id),
 FOREIGN KEY(catalog_id,enrollment_id,claim_id) REFERENCES accounting.crude_freight_claims(catalog_id,enrollment_id,id),
 FOREIGN KEY(catalog_id,claim_id,previous_revision_id) REFERENCES accounting.crude_freight_revisions(catalog_id,claim_id,id),
 FOREIGN KEY(catalog_id,claim_id,revision_id) REFERENCES accounting.crude_freight_revisions(catalog_id,claim_id,id),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
CREATE INDEX crude_freight_adjustments_enrollment ON accounting.crude_freight_adjustments(catalog_id,enrollment_id,publication_order);

CREATE TABLE accounting.crude_freight_adjustment_allocations(
 catalog_id uuid NOT NULL,determination_id uuid NOT NULL,dispatch_id uuid,
 previous_amount ref_data.exact_number NOT NULL CHECK(previous_amount>=0 AND scale(trim_scale(previous_amount))<=2),
 replacement_amount ref_data.exact_number NOT NULL CHECK(replacement_amount>=0 AND scale(trim_scale(replacement_amount))<=2),
 delta_amount ref_data.exact_number NOT NULL CHECK(delta_amount=replacement_amount-previous_amount AND scale(trim_scale(delta_amount))<=2),
 UNIQUE NULLS NOT DISTINCT(catalog_id,determination_id,dispatch_id),
 FOREIGN KEY(catalog_id,determination_id) REFERENCES accounting.crude_freight_adjustments(catalog_id,determination_id),
 FOREIGN KEY(catalog_id,determination_id,dispatch_id) REFERENCES accounting.crude_cost_dispatches(catalog_id,determination_id,dispatch_id)
);

DO $$DECLARE t regclass;BEGIN
 FOREACH t IN ARRAY ARRAY['accounting.crude_freight_adjustments'::regclass,'accounting.crude_freight_adjustment_allocations'::regclass] LOOP
  EXECUTE format('ALTER TABLE %s OWNER TO openetrm_security_owner',t);
  EXECUTE format('ALTER TABLE %s ENABLE ROW LEVEL SECURITY',t);
  EXECUTE format('ALTER TABLE %s FORCE ROW LEVEL SECURITY',t);
  EXECUTE format('CREATE POLICY owner_access ON %s TO openetrm_security_owner USING(true) WITH CHECK(true)',t);
  EXECUTE format('CREATE TRIGGER immutable_record BEFORE UPDATE OR DELETE ON %s FOR EACH ROW EXECUTE FUNCTION market_data.guard_knowledge_receipt()',t);
 END LOOP;
END$$;

-- Evaluate both predecessor and replacement allocations independently over the
-- exact same complete dispatch manifest before subtracting; never allocate the delta.
CREATE FUNCTION accounting.crude_freight_adjustment_result(input jsonb) RETURNS jsonb
LANGUAGE plpgsql IMMUTABLE SET search_path=pg_catalog AS $$
DECLARE correction jsonb=input->'freightCorrection';previous jsonb;replacement jsonb;
 quantity numeric=(input->>'receiptQuantity')::numeric;reserved numeric=(input->>'reservedQuantity')::numeric;
 dispatched numeric;prev_amount numeric;repl_amount numeric;prev_remaining numeric;repl_remaining numeric;
 dispatches jsonb;result jsonb;
BEGIN
 IF quantity IS NULL OR reserved IS NULL OR quantity<=0 OR reserved<0 OR jsonb_array_length(input->'dispatches')>10000
  OR (jsonb_array_length(input->'dispatches')+1)*2>100000 THEN RAISE EXCEPTION 'crude_cost_budget';END IF;
 IF quantity>=1e24 OR reserved>=1e24 OR scale(trim_scale(quantity))>18 OR scale(trim_scale(reserved))>18 THEN RAISE EXCEPTION 'crude_cost_amount';END IF;
 IF correction IS NULL OR jsonb_typeof(correction) IS DISTINCT FROM 'object'
  OR jsonb_typeof(correction->'previous') IS DISTINCT FROM 'object'
  OR jsonb_typeof(correction->'replacement') IS DISTINCT FROM 'object'
 THEN RAISE EXCEPTION 'crude_cost_manifest';END IF;
 previous=correction->'previous';replacement=correction->'replacement';
 IF previous->>'kind' IS DISTINCT FROM 'freight' OR replacement->>'kind' IS DISTINCT FROM 'freight'
  OR previous->>'state' IS NULL OR previous->>'state' NOT IN('estimate','actual')
  OR replacement->>'state' IS NULL OR replacement->>'state' NOT IN('estimate','actual')
  OR (previous->>'state'='actual' AND replacement->>'state'<>'actual')
  OR previous->>'componentId' IS NULL OR replacement->>'componentId' IS NULL
  OR previous->>'revisionId' IS NULL OR replacement->>'revisionId' IS NULL
  OR replacement->>'predecessorId' IS NULL
  OR (previous->>'componentId')::uuid='00000000-0000-0000-0000-000000000000'
  OR (previous->>'revisionId')::uuid='00000000-0000-0000-0000-000000000000'
  OR (replacement->>'revisionId')::uuid='00000000-0000-0000-0000-000000000000'
  OR ((previous->>'predecessorId') IS NOT NULL
   AND ((previous->>'predecessorId')::uuid='00000000-0000-0000-0000-000000000000'
    OR (previous->>'predecessorId')::uuid=(previous->>'revisionId')::uuid))
  OR (previous->>'componentId')::uuid IS DISTINCT FROM (replacement->>'componentId')::uuid
  OR (replacement->>'predecessorId')::uuid IS DISTINCT FROM (previous->>'revisionId')::uuid
  OR (replacement->>'revisionId')::uuid=(previous->>'revisionId')::uuid
 THEN RAISE EXCEPTION 'crude_cost_predecessor';END IF;
 IF previous->>'amount' IS NULL OR replacement->>'amount' IS NULL THEN RAISE EXCEPTION 'crude_cost_amount';END IF;
 prev_amount=(previous->>'amount')::numeric;repl_amount=(replacement->>'amount')::numeric;
 IF prev_amount<0 OR prev_amount>=1e24 OR scale(trim_scale(prev_amount))>2
  OR repl_amount<0 OR repl_amount>=1e24 OR scale(trim_scale(repl_amount))>2
 THEN RAISE EXCEPTION 'crude_cost_amount';END IF;
 IF EXISTS(SELECT 1 FROM jsonb_array_elements(input->'dispatches') WITH ORDINALITY x(v,n)
  WHERE (v->>'ordinal')::integer IS DISTINCT FROM n
   OR v->>'dispatchId' IS NULL OR (v->>'dispatchId')::uuid='00000000-0000-0000-0000-000000000000'
   OR v->>'saleTradeId' IS NULL OR (v->>'saleTradeId')::uuid='00000000-0000-0000-0000-000000000000'
   OR (v->>'saleRevision')::integer IS DISTINCT FROM 1
   OR (v->>'quantity') IS NULL OR (v->>'quantity')::numeric<=0 OR (v->>'quantity')::numeric>=1e24
   OR scale(trim_scale((v->>'quantity')::numeric))>18)
  OR (SELECT count(DISTINCT (v->>'dispatchId')::uuid) FROM jsonb_array_elements(input->'dispatches') x(v))<>jsonb_array_length(input->'dispatches')
 THEN RAISE EXCEPTION 'crude_cost_manifest';END IF;
 SELECT coalesce(sum((v->>'quantity')::numeric),0) INTO dispatched FROM jsonb_array_elements(input->'dispatches') x(v);
 IF dispatched+reserved>quantity THEN RAISE EXCEPTION 'crude_cost_manifest';END IF;
 prev_remaining=prev_amount-accounting.crude_cost_cumulative(prev_amount,dispatched,quantity);
 repl_remaining=repl_amount-accounting.crude_cost_cumulative(repl_amount,dispatched,quantity);
 WITH moves AS MATERIALIZED(
  SELECT v,n,(v->>'quantity')::numeric AS qty,sum((v->>'quantity')::numeric) OVER(ORDER BY n ROWS UNBOUNDED PRECEDING) AS cumulative
  FROM jsonb_array_elements(input->'dispatches') WITH ORDINALITY x(v,n)
 ),cells AS(
  SELECT m.v,m.n,
   accounting.crude_cost_cumulative(prev_amount,m.cumulative,quantity)-accounting.crude_cost_cumulative(prev_amount,m.cumulative-m.qty,quantity) AS prev_cost,
   accounting.crude_cost_cumulative(repl_amount,m.cumulative,quantity)-accounting.crude_cost_cumulative(repl_amount,m.cumulative-m.qty,quantity) AS repl_cost
  FROM moves m
 )
 SELECT coalesce(jsonb_agg(jsonb_build_object(
   'dispatchId',v->'dispatchId','saleTradeId',v->'saleTradeId','saleRevision',v->'saleRevision','ordinal',v->'ordinal',
   'previousCost',trim_scale(prev_cost)::text,'cost',trim_scale(repl_cost)::text,'delta',trim_scale(repl_cost-prev_cost)::text
  ) ORDER BY n),'[]') INTO dispatches FROM cells;
 result=jsonb_build_object(
  'componentId',previous->'componentId',
  'previousRevisionId',previous->'revisionId',
  'revisionId',replacement->'revisionId',
  'previousAmount',trim_scale(prev_amount)::text,
  'amount',trim_scale(repl_amount)::text,
  'total',trim_scale(repl_amount-prev_amount)::text,
  'previousRemainingCost',trim_scale(prev_remaining)::text,
  'remainingCost',trim_scale(repl_remaining)::text,
  'remainingCostDelta',trim_scale(repl_remaining-prev_remaining)::text,
  'dispatches',dispatches);
 IF octet_length(result::text)>16777216 THEN RAISE EXCEPTION 'crude_cost_budget';END IF;
 RETURN result;
END$$;

CREATE FUNCTION accounting.crude_freight_adjustment_view(catalog uuid,determination uuid) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SET search_path=pg_catalog AS $$
DECLARE a accounting.crude_freight_adjustments;l accounting.crude_freight_claims;
 prev accounting.crude_freight_revisions;repl accounting.crude_freight_revisions;
 dispatches jsonb;known_at timestamptz;BEGIN
 SELECT * INTO a FROM accounting.crude_freight_adjustments x WHERE(x.catalog_id,x.determination_id)=(catalog,determination);
 IF NOT FOUND THEN RETURN NULL;END IF;
 SELECT * INTO STRICT l FROM accounting.crude_freight_claims x WHERE(x.catalog_id,x.id)=(catalog,a.claim_id);
 SELECT * INTO STRICT prev FROM accounting.crude_freight_revisions x WHERE(x.catalog_id,x.id)=(catalog,a.previous_revision_id);
 SELECT * INTO STRICT repl FROM accounting.crude_freight_revisions x WHERE(x.catalog_id,x.id)=(catalog,a.revision_id);
 SELECT k.known_from INTO known_at FROM trading.knowledge_receipts k WHERE(k.catalog_id,k.publication_order)=(catalog,a.publication_order);
 SELECT coalesce(jsonb_agg(jsonb_build_object(
   'dispatchId',d.dispatch_id,'saleTradeId',pd.sale_trade_id,'saleRevision',pd.sale_revision,'ordinal',d.ordinal,
   'previousCost',trim_scale(al.previous_amount)::text,'cost',trim_scale(al.replacement_amount)::text,'delta',trim_scale(al.delta_amount)::text
  ) ORDER BY d.ordinal),'[]') INTO dispatches
 FROM accounting.crude_freight_adjustment_allocations al
 JOIN accounting.crude_cost_dispatches d ON(d.catalog_id,d.determination_id,d.dispatch_id)=(al.catalog_id,al.determination_id,al.dispatch_id)
 JOIN trading.crude_parcel_cost_dispatches pd ON(pd.catalog_id,pd.dispatch_id)=(d.catalog_id,d.dispatch_id)
 WHERE(al.catalog_id,al.determination_id)=(catalog,determination) AND al.dispatch_id IS NOT NULL;
 RETURN jsonb_build_object(
  'determinationId',a.determination_id,'componentId',a.claim_id,'claimKey',l.claim_key,'serviceKey',l.service_key,
  'supplierId',l.supplier_id,'supplierRevision',l.supplier_revision,
  'serviceFrom',to_char(l.service_from AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
  'serviceTo',to_char(l.service_to AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
  'previousRevisionId',a.previous_revision_id,'revisionId',a.revision_id,
  'previousRevision',prev.revision,'revision',repl.revision,
  'previousState',prev.state,'state',repl.state,'cause',repl.cause,'reason',repl.reason,'evidence',repl.evidence,
  'previousDocumentKey',prev.document_key,'previousDocumentRevision',prev.document_revision,
  'previousLineKey',prev.line_key,'previousDocumentDate',to_char(prev.document_date,'YYYY-MM-DD'),
  'documentKey',repl.document_key,'documentRevision',repl.document_revision,
  'lineKey',repl.line_key,'documentDate',to_char(repl.document_date,'YYYY-MM-DD'),
  'effectiveAt',to_char(a.effective_at AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
  'knownAt',to_char(known_at AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
  'previousAmount',trim_scale(a.previous_amount)::text,'amount',trim_scale(a.replacement_amount)::text,'total',trim_scale(a.total_delta)::text,
  'previousRemainingCost',trim_scale(a.previous_remaining_cost)::text,'remainingCost',trim_scale(a.replacement_remaining_cost)::text,
  'remainingCostDelta',trim_scale(a.remaining_cost_delta)::text,'dispatches',dispatches);
END$$;

CREATE FUNCTION accounting.crude_cost_statement_adjustments(
 catalog uuid,enrollment uuid,max_revision integer,max_effective timestamptz,max_publication integer,estimate_known boolean DEFAULT false
) RETURNS jsonb
LANGUAGE sql VOLATILE SET search_path=pg_catalog AS $$
 SELECT coalesce(jsonb_agg(jsonb_build_object(
   'determinationId',a.determination_id,'determinationRevision',ad.revision,'componentId',a.claim_id,
   'claimKey',l.claim_key,'serviceKey',l.service_key,'supplierId',l.supplier_id,'supplierRevision',l.supplier_revision,
   'serviceFrom',to_char(l.service_from AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
   'serviceTo',to_char(l.service_to AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
   'previousRevisionId',a.previous_revision_id,'revisionId',a.revision_id,
   'previousRevision',prev.revision,'revision',repl.revision,
   'previousState',prev.state,'state',repl.state,'cause',repl.cause,'reason',repl.reason,
   'documentKey',repl.document_key,'documentRevision',repl.document_revision,'lineKey',repl.line_key,
   'documentDate',to_char(repl.document_date,'YYYY-MM-DD'),
   'effectiveAt',to_char(a.effective_at AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
   'knownAt',to_char(coalesce(k.known_from,CASE WHEN estimate_known THEN a.effective_at END) AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
   'previousAmount',trim_scale(a.previous_amount)::text,'amount',trim_scale(a.replacement_amount)::text,'total',trim_scale(a.total_delta)::text,
   'dispatchedDelta',trim_scale(a.total_delta-a.remaining_cost_delta)::text,
   'previousRemainingCost',trim_scale(a.previous_remaining_cost)::text,'remainingCost',trim_scale(a.replacement_remaining_cost)::text,
   'remainingCostDelta',trim_scale(a.remaining_cost_delta)::text
  ) ORDER BY ad.revision),'[]')
 FROM accounting.crude_freight_adjustments a
 JOIN accounting.crude_cost_determinations ad ON(ad.catalog_id,ad.id)=(a.catalog_id,a.determination_id)
 JOIN accounting.crude_freight_claims l ON(l.catalog_id,l.id)=(a.catalog_id,a.claim_id)
 JOIN accounting.crude_freight_revisions prev ON(prev.catalog_id,prev.id)=(a.catalog_id,a.previous_revision_id)
 JOIN accounting.crude_freight_revisions repl ON(repl.catalog_id,repl.id)=(a.catalog_id,a.revision_id)
 LEFT JOIN trading.knowledge_receipts k ON(k.catalog_id,k.publication_order)=(a.catalog_id,a.publication_order)
 WHERE(a.catalog_id,a.enrollment_id)=(catalog,enrollment)
  AND ad.revision<=max_revision AND ad.effective_at<=max_effective AND ad.publication_order<=max_publication
$$;

CREATE FUNCTION accounting.require_crude_cost_parcel_access(
 catalog uuid,parcel uuid,include_current_xact boolean DEFAULT false
) RETURNS void
LANGUAGE plpgsql VOLATILE SET search_path=pg_catalog AS $$
DECLARE bound security.request_contexts;p trading.crude_parcels;pinned record;dir integer;
BEGIN
 bound=trading.crude_parcel_bound(catalog);
 SELECT * INTO p FROM trading.crude_parcels x WHERE(x.catalog_id,x.id)=(catalog,parcel)
  AND trading.crude_parcel_known(catalog,x.publication_order,bound.market_context_id,include_current_xact)
  AND x.effective_at<=bound.trading_as_of;
 IF NOT FOUND THEN RAISE EXCEPTION 'crude_parcel_source';END IF;
 IF security.reference_access(p.delivery_reference_catalog_id,'ReadMarketData') IS NOT TRUE
  OR security.reference_version_visible(p.delivery_reference_catalog_id,p.delivery_reference_revision_id) IS NOT TRUE
 THEN RAISE EXCEPTION 'crude_parcel_denied' USING ERRCODE='42501';END IF;
 IF NOT EXISTS(SELECT 1 FROM trading.legal_entities le
  WHERE(le.catalog_id,le.id,le.revision)=(catalog,p.legal_entity_id,p.legal_entity_revision)
   AND trading.crude_parcel_known(catalog,le.publication_order,bound.market_context_id,false)
   AND le.effective_at<=bound.trading_as_of)
 THEN RAISE EXCEPTION 'crude_parcel_source';END IF;
 IF include_current_xact AND NOT trading.crude_parcel_known(catalog,p.publication_order,bound.market_context_id,false)
 THEN RAISE EXCEPTION 'crude_cost_source' USING ERRCODE='42501';END IF;
 FOR pinned IN
  SELECT DISTINCT l.trade_id,l.trade_revision AS revision
   FROM trading.crude_parcel_allocation_plans ap
   JOIN trading.crude_parcel_allocations l ON(l.catalog_id,l.plan_id)=(ap.catalog_id,ap.id)
   WHERE(ap.catalog_id,ap.parcel_id)=(catalog,parcel) AND l.trade_id IS NOT NULL
    AND trading.crude_parcel_known(catalog,ap.publication_order,bound.market_context_id,include_current_xact)
    AND ap.effective_at<=bound.trading_as_of
 LOOP
  SELECT tv.direction INTO dir
   FROM trading.crude_parcel_trade_visible(catalog,pinned.trade_id,pinned.revision,bound.market_context_id,bound.trading_as_of) tv;
  IF NOT FOUND THEN RAISE EXCEPTION 'crude_parcel_denied' USING ERRCODE='42501';END IF;
  PERFORM trading.crude_parcel_trade_other_allocated(
   catalog,pinned.trade_id,pinned.revision,dir,parcel,
   bound.market_context_id,bound.trading_as_of,include_current_xact,true);
  IF include_current_xact THEN
   PERFORM security.require_crude_lifecycle(catalog,pinned.trade_id,false);
   IF NOT EXISTS(SELECT 1 FROM trading.crude_parcel_trade_visible(catalog,pinned.trade_id,1,bound.market_context_id,bound.trading_as_of))
   THEN RAISE EXCEPTION 'crude_cost_source' USING ERRCODE='42501';END IF;
  END IF;
 END LOOP;
END$$;

ALTER FUNCTION accounting.crude_freight_adjustment_result(jsonb) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION accounting.crude_freight_adjustment_result(jsonb) FROM PUBLIC,openetrm_runtime;
ALTER FUNCTION accounting.crude_freight_adjustment_view(uuid,uuid) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION accounting.crude_freight_adjustment_view(uuid,uuid) FROM PUBLIC,openetrm_runtime;
ALTER FUNCTION accounting.crude_cost_statement_adjustments(uuid,uuid,integer,timestamptz,integer,boolean) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION accounting.crude_cost_statement_adjustments(uuid,uuid,integer,timestamptz,integer,boolean) FROM PUBLIC,openetrm_runtime;
ALTER FUNCTION accounting.require_crude_cost_parcel_access(uuid,uuid,boolean) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION accounting.require_crude_cost_parcel_access(uuid,uuid,boolean) FROM PUBLIC,openetrm_runtime;

CREATE OR REPLACE FUNCTION accounting.crude_cost_command(body jsonb) RETURNS jsonb
LANGUAGE plpgsql IMMUTABLE SET search_path=pg_catalog AS $$
DECLARE kind text=body->>'kind';fields text[];field text;value jsonb;claim jsonb;claims jsonb='[]';
 amount ref_data.exact_number;raw_text text;parsed_date date;BEGIN
 fields=ARRAY['kind','parcelId','planId','expectedHeadId','sourceVersion','evidence'];
 IF kind='adopt_acquisition' THEN fields=fields||ARRAY['previousEvidenceId','sourceKind','invoiceId','goodsCoverage'];
 ELSIF kind='adopt_freight' THEN fields=fields||ARRAY['coverage','currencyCatalogId','currencyRevisionId','currencyCode','claims'];
 ELSIF kind='revise_freight' THEN fields=fields||ARRAY['claimId','previousRevisionId','currencyCatalogId','currencyRevisionId','currencyCode',
  'state','amount','cause','reason','documentKey','documentRevision','lineKey','documentDate'];
 ELSIF kind='retain_statement' THEN fields=ARRAY['kind','parcelId','determinationId','evidence'];
 ELSIF kind IS DISTINCT FROM 'record_determination' THEN RAISE EXCEPTION 'crude_cost_input';END IF;
 IF body IS NULL OR octet_length(body::text)>262144 THEN RAISE EXCEPTION 'crude_cost_budget';END IF;
 PERFORM trading.crude_parcel_require_keys(body,fields);
 FOR field,value IN SELECT key,v FROM jsonb_each(body) x(key,v) LOOP
  IF field='claims' THEN CONTINUE;END IF;
  IF field='documentDate' THEN
   IF value='null'::jsonb THEN CONTINUE;END IF;
   IF jsonb_typeof(value) IS DISTINCT FROM 'string' THEN RAISE EXCEPTION 'crude_cost_input';END IF;
   raw_text=btrim(value#>>'{}',E' \t\r\n');
   IF raw_text !~ '^[0-9]{4}-(0[1-9]|1[0-2])-(0[1-9]|[12][0-9]|3[01])$' THEN RAISE EXCEPTION 'crude_cost_input';END IF;
   BEGIN
    parsed_date=raw_text::date;
   EXCEPTION WHEN datetime_field_overflow OR invalid_datetime_format THEN
    RAISE EXCEPTION 'crude_cost_input';
   END;
   IF parsed_date<DATE '0001-01-01' OR parsed_date>DATE '9999-12-30' THEN RAISE EXCEPTION 'crude_cost_input';END IF;
   body=jsonb_set(body,ARRAY[field],to_jsonb(to_char(parsed_date,'YYYY-MM-DD')));
  ELSIF field='amount' THEN
   IF jsonb_typeof(value) IS DISTINCT FROM 'string' THEN RAISE EXCEPTION 'crude_cost_input';END IF;
   raw_text=btrim(value#>>'{}',E' \t\r\n');
   IF length(raw_text) NOT BETWEEN 1 AND 128 THEN RAISE EXCEPTION 'crude_cost_input';END IF;
   IF raw_text !~ '^-?(0|[1-9][0-9]*)([.][0-9]+)?$' THEN RAISE EXCEPTION 'crude_cost_amount';END IF;
   BEGIN
    amount=raw_text::ref_data.exact_number;
   EXCEPTION WHEN check_violation OR numeric_value_out_of_range THEN
    RAISE EXCEPTION 'crude_cost_amount';
   END;
   IF amount<0 OR scale(trim_scale(amount))>2 THEN RAISE EXCEPTION 'crude_cost_amount';END IF;
   body=jsonb_set(body,ARRAY[field],to_jsonb(trim_scale(amount)::text));
  ELSIF field LIKE '%Id' THEN
   IF ((field='expectedHeadId' AND kind<>'revise_freight') OR field IN('previousEvidenceId','invoiceId')) AND value='null'::jsonb THEN CONTINUE;END IF;
   IF jsonb_typeof(value) IS DISTINCT FROM 'string' OR (value#>>'{}')::uuid='00000000-0000-0000-0000-000000000000' THEN RAISE EXCEPTION 'crude_cost_input';END IF;
   body=jsonb_set(body,ARRAY[field],to_jsonb((value#>>'{}')::uuid));
  ELSE
   IF jsonb_typeof(value) IS DISTINCT FROM 'string' THEN RAISE EXCEPTION 'crude_cost_input';END IF;
   raw_text=CASE WHEN kind='revise_freight' THEN btrim(value#>>'{}',E' \t\r\n') ELSE btrim(value#>>'{}') END;
   IF length(raw_text) NOT BETWEEN 1 AND (CASE WHEN field IN('evidence','reason') THEN 500 ELSE 128 END)
   THEN RAISE EXCEPTION 'crude_cost_input';END IF;
   body=jsonb_set(body,ARRAY[field],to_jsonb(raw_text));
  END IF;
 END LOOP;
 IF kind<>'retain_statement' THEN
  IF body->>'sourceVersion' !~ '^[0-9a-fA-F]{64}$' THEN RAISE EXCEPTION 'crude_cost_input';END IF;
  body=jsonb_set(body,'{sourceVersion}',to_jsonb(lower(body->>'sourceVersion')));
 END IF;
 IF kind='adopt_acquisition' AND (body->>'sourceKind' NOT IN('receipt','invoice') OR body->>'goodsCoverage'<>'goods_only_v1'
  OR (body->>'sourceKind'='invoice')<>((body->>'invoiceId') IS NOT NULL)) THEN RAISE EXCEPTION 'crude_cost_input';END IF;
 IF kind='revise_freight' THEN
  IF body->>'state' NOT IN('estimate','actual')
   OR (body->>'state'='estimate' AND body->>'cause' IS DISTINCT FROM 'estimate_revision')
   OR (body->>'state'='actual' AND (body->>'cause' NOT IN('actualization','actual_correction') OR (body->>'documentDate') IS NULL))
  THEN RAISE EXCEPTION 'crude_cost_input';END IF;
 END IF;
 IF kind='adopt_freight' THEN
  IF jsonb_typeof(body->'claims') IS DISTINCT FROM 'array' OR jsonb_array_length(body->'claims')>100
   OR body->>'coverage' NOT IN('no_freight','selected_claims')
   OR (body->>'coverage'='selected_claims')<>(jsonb_array_length(body->'claims')>0) THEN RAISE EXCEPTION 'crude_cost_coverage';END IF;
  FOR claim IN SELECT v FROM jsonb_array_elements(body->'claims') x(v) LOOP
   PERFORM trading.crude_parcel_require_keys(claim,ARRAY['claimId','claimKey','supplierId','supplierRevision','supplierRole','serviceKey','serviceFrom','serviceTo',
    'scope','state','amount','documentKey','documentRevision','lineKey','liabilityEvidence','evidence']);
   FOR field,value IN SELECT key,v FROM jsonb_each(claim) x(key,v) LOOP
    IF field='supplierRevision' THEN
     IF jsonb_typeof(value) IS DISTINCT FROM 'number' OR (value#>>'{}') !~ '^[1-9][0-9]*$' THEN RAISE EXCEPTION 'crude_cost_input';END IF;
     claim=jsonb_set(claim,ARRAY[field],to_jsonb((value#>>'{}')::integer));
    ELSE
     IF jsonb_typeof(value) IS DISTINCT FROM 'string' OR length(btrim(value#>>'{}')) NOT BETWEEN 1 AND (CASE WHEN field IN('evidence','liabilityEvidence') THEN 500 ELSE 128 END)
     THEN RAISE EXCEPTION 'crude_cost_input';END IF;
     value=to_jsonb(btrim(value#>>'{}'));
     IF field LIKE '%Id' THEN
      IF (value#>>'{}')::uuid='00000000-0000-0000-0000-000000000000' THEN RAISE EXCEPTION 'crude_cost_input';END IF;
      value=to_jsonb((value#>>'{}')::uuid);
     ELSIF field IN('serviceFrom','serviceTo') THEN
      -- PostgreSQL rounds excess fractional digits. Admit only lossless UTC
      -- microseconds (including the managed formatter's seventh trailing zero).
      IF (value#>>'{}') !~ '^[0-9]{4}-(0[1-9]|1[0-2])-(0[1-9]|[12][0-9]|3[01])T([01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]([.][0-9]{1,6}0?)?Z$'
       OR (value#>>'{}')::timestamptz<'0001-01-01T00:00:00Z'::timestamptz
       OR (value#>>'{}')::timestamptz>='9999-12-31T00:00:00Z'::timestamptz
      THEN RAISE EXCEPTION 'crude_cost_input';END IF;
      value=to_jsonb(to_char((value#>>'{}')::ref_data.instant AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"'));
     ELSIF field='amount' THEN
      amount=(value#>>'{}')::ref_data.exact_number;
      IF amount<0 OR scale(trim_scale(amount))>2 THEN RAISE EXCEPTION 'crude_cost_amount';END IF;
      value=to_jsonb(trim_scale(amount)::text);
     END IF;
     claim=jsonb_set(claim,ARRAY[field],value);
    END IF;
   END LOOP;
   IF claim->>'supplierRole'<>'service_vendor' OR claim->>'scope'<>'incurred_inbound_owner_v1' OR claim->>'state' NOT IN('estimate','actual')
    OR (claim->>'serviceFrom')::timestamptz >= (claim->>'serviceTo')::timestamptz THEN RAISE EXCEPTION 'crude_cost_coverage';END IF;
   claims=claims||jsonb_build_array(claim);
  END LOOP;
  IF (SELECT count(DISTINCT v->>'claimId') FROM jsonb_array_elements(claims) x(v))<>jsonb_array_length(claims)
   OR (SELECT count(DISTINCT v->>'serviceKey') FROM jsonb_array_elements(claims) x(v))<>jsonb_array_length(claims)
   OR EXISTS(SELECT 1 FROM jsonb_array_elements(claims) x(v) GROUP BY v->>'supplierId',v->>'claimKey' HAVING count(*)>1)
   THEN RAISE EXCEPTION 'crude_cost_coverage';END IF;
  IF EXISTS(SELECT 1 FROM jsonb_array_elements(claims) x(v) WHERE v->>'state'='actual'
   GROUP BY v->>'supplierId',v->>'documentKey',v->>'lineKey' HAVING count(*)>1)
  THEN RAISE EXCEPTION 'crude_cost_source_reuse';END IF;
  SELECT coalesce(jsonb_agg(v ORDER BY(v->>'claimId')::uuid),'[]') INTO claims FROM jsonb_array_elements(claims) x(v);
  body=jsonb_set(body,'{claims}',claims);
 END IF;
 RETURN body;
END$$;

CREATE OR REPLACE FUNCTION accounting.crude_cost_manifest(catalog uuid,parcel uuid,include_current_xact boolean DEFAULT false) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SET search_path=pg_catalog AS $$
DECLARE bound security.request_contexts;e trading.crude_parcel_cost_enrollments;c accounting.book_coverage_revisions;
 a accounting.crude_acquisition_evidence;f accounting.crude_freight_coverage;head accounting.crude_cost_determinations;
 plan uuid;dispatches jsonb;components jsonb;events jsonb;active_invoices jsonb;voids jsonb;input jsonb;claim record;
 reserved numeric;dispatched numeric;amount numeric;status text;counted integer;BEGIN
 bound=trading.crude_parcel_bound(catalog);
 -- Read authority follows the plan visible at the certified cutoff. Only write
 -- preparation may include its transaction's newly published source facts.
 PERFORM accounting.require_crude_cost_parcel_access(catalog,parcel,include_current_xact);
 SELECT p.id INTO STRICT plan FROM trading.crude_parcel_allocation_plans p WHERE(p.catalog_id,p.parcel_id)=(catalog,parcel)
  AND p.effective_at<=bound.trading_as_of AND trading.crude_parcel_known(catalog,p.publication_order,bound.market_context_id,include_current_xact) ORDER BY p.revision DESC LIMIT 1;
 IF NOT include_current_xact THEN PERFORM accounting.require_parcel_finance_sources(catalog,parcel,plan);END IF;
 SELECT * INTO e FROM trading.crude_parcel_cost_enrollments x WHERE(x.catalog_id,x.parcel_id)=(catalog,parcel)
  AND x.effective_at<=bound.trading_as_of AND trading.crude_parcel_known(catalog,x.publication_order,bound.market_context_id,include_current_xact);
 IF e.id IS NULL THEN RAISE EXCEPTION 'crude_cost_scope';END IF;
 PERFORM accounting.require_coverage_sources(catalog,e.coverage_id);
 SELECT * INTO STRICT c FROM accounting.book_coverage_revisions x WHERE(x.catalog_id,x.id)=(catalog,e.coverage_id);
 IF (SELECT count(*) FROM(SELECT 1 FROM trading.crude_parcel_cost_dispatches d
  JOIN trading.crude_operational_events v ON(v.catalog_id,v.id)=(d.catalog_id,d.dispatch_id)
  WHERE(d.catalog_id,d.enrollment_id)=(catalog,e.id) AND v.effective_at<=bound.trading_as_of
   AND trading.crude_parcel_known(catalog,v.publication_order,bound.market_context_id,include_current_xact) LIMIT 10001) limited)>10000
 THEN RAISE EXCEPTION 'crude_cost_budget';END IF;
 SELECT coalesce(jsonb_agg(jsonb_build_object('dispatchId',d.dispatch_id,'saleTradeId',d.sale_trade_id,'saleRevision',d.sale_revision,
  'ordinal',d.ordinal,'quantity',trim_scale(n.quantity)::text) ORDER BY d.ordinal),'[]'),coalesce(sum(n.quantity),0)
 INTO dispatches,dispatched FROM trading.crude_parcel_cost_dispatches d JOIN trading.crude_dispatches n ON(n.catalog_id,n.id)=(d.catalog_id,d.dispatch_id)
 JOIN trading.crude_operational_events v ON(v.catalog_id,v.id)=(d.catalog_id,d.dispatch_id)
 WHERE(d.catalog_id,d.enrollment_id)=(catalog,e.id) AND v.effective_at<=bound.trading_as_of
  AND trading.crude_parcel_known(catalog,v.publication_order,bound.market_context_id,include_current_xact);
 SELECT coalesce(sum(r.quantity),0)-dispatched INTO reserved FROM trading.crude_inventory_allocations r
 JOIN trading.crude_operational_events v ON(v.catalog_id,v.id)=(r.catalog_id,r.id)
 WHERE(r.catalog_id,r.receipt_id)=(catalog,e.receipt_id) AND v.effective_at<=bound.trading_as_of
  AND trading.crude_parcel_known(catalog,v.publication_order,bound.market_context_id,include_current_xact);
 SELECT coalesce(jsonb_agg(jsonb_build_object('id',v.id,'kind',v.kind,'version',v.version,'effectiveAt',
  to_char(v.effective_at AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"')) ORDER BY v.version),'[]') INTO events
 FROM trading.crude_operational_events v WHERE(v.catalog_id,v.trade_id)=(catalog,e.purchase_trade_id)
  AND v.kind IN('receipt','allocation','dispatch','invoice','invoice_void') AND v.effective_at<=bound.trading_as_of
  AND trading.crude_parcel_known(catalog,v.publication_order,bound.market_context_id,include_current_xact);
 IF jsonb_array_length(events)>20000 THEN RAISE EXCEPTION 'crude_cost_budget';END IF;
 SELECT coalesce(jsonb_agg(i.id ORDER BY i.ordinal),'[]') INTO active_invoices FROM trading.crude_invoices i
 JOIN trading.crude_operational_events v ON(v.catalog_id,v.id)=(i.catalog_id,i.id)
 WHERE(i.catalog_id,i.receipt_id,i.trade_id,i.slot)=(catalog,e.receipt_id,e.purchase_trade_id,1)
  AND v.effective_at<=bound.trading_as_of AND trading.crude_parcel_known(catalog,v.publication_order,bound.market_context_id,include_current_xact)
  AND NOT EXISTS(SELECT 1 FROM trading.crude_invoice_voids w JOIN trading.crude_operational_events wv ON(wv.catalog_id,wv.id)=(w.catalog_id,w.id)
   WHERE(w.catalog_id,w.invoice_id)=(catalog,i.id) AND wv.effective_at<=bound.trading_as_of AND trading.crude_parcel_known(catalog,wv.publication_order,bound.market_context_id,include_current_xact));
 SELECT coalesce(jsonb_agg(w.id ORDER BY v.version),'[]') INTO voids FROM trading.crude_invoice_voids w
 JOIN trading.crude_invoices i ON(i.catalog_id,i.id)=(w.catalog_id,w.invoice_id)
 JOIN trading.crude_operational_events v ON(v.catalog_id,v.id)=(w.catalog_id,w.id)
 WHERE(i.catalog_id,i.receipt_id,i.trade_id,i.slot)=(catalog,e.receipt_id,e.purchase_trade_id,1)
  AND v.effective_at<=bound.trading_as_of AND trading.crude_parcel_known(catalog,v.publication_order,bound.market_context_id,include_current_xact);
 SELECT * INTO a FROM accounting.crude_acquisition_evidence x WHERE(x.catalog_id,x.enrollment_id)=(catalog,e.id)
  AND x.effective_at<=bound.trading_as_of AND trading.crude_parcel_known(catalog,x.publication_order,bound.market_context_id,include_current_xact) ORDER BY x.revision DESC LIMIT 1;
 status=CASE WHEN a.id IS NULL THEN 'unadopted' WHEN a.source_kind='receipt' AND a.void_id IS DISTINCT FROM(voids->>-1)::uuid THEN 'invoice_void'
  WHEN a.source_kind='receipt' AND jsonb_array_length(active_invoices)>0 THEN 'invoice_confirmation_pending'
  WHEN a.source_kind='invoice' AND NOT active_invoices@>jsonb_build_array(a.invoice_id) THEN 'invoice_void' ELSE 'accepted' END;
 amount=CASE WHEN status='accepted' THEN a.amount END;
 components=jsonb_build_array(jsonb_build_object('componentId',e.id,'revisionId',coalesce(a.id,e.id),'kind','acquisition',
  'state',CASE WHEN amount IS NULL THEN 'missing' ELSE 'actual' END,'amount',trim_scale(amount)::text));
 SELECT * INTO f FROM accounting.crude_freight_coverage x WHERE(x.catalog_id,x.enrollment_id)=(catalog,e.id)
  AND x.effective_at<=bound.trading_as_of AND trading.crude_parcel_known(catalog,x.publication_order,bound.market_context_id,include_current_xact);
 counted=0;
 IF f.id IS NOT NULL THEN
  FOR claim IN SELECT l.*,r.id AS revision_id,r.state,r.amount FROM accounting.crude_freight_claims l
   JOIN LATERAL (
    SELECT r.id,r.state,r.amount FROM accounting.crude_freight_revisions r
    WHERE(r.catalog_id,r.claim_id)=(l.catalog_id,l.id)
     AND r.effective_at<=bound.trading_as_of
     AND trading.crude_parcel_known(catalog,r.publication_order,bound.market_context_id,include_current_xact)
    ORDER BY r.revision DESC LIMIT 1
   ) r ON true
   WHERE(l.catalog_id,l.enrollment_id)=(catalog,e.id) ORDER BY l.id LOOP
   PERFORM accounting.crude_cost_supplier(catalog,claim.supplier_id,claim.supplier_revision,include_current_xact);
   components=components||jsonb_build_array(jsonb_build_object('componentId',claim.id,'revisionId',claim.revision_id,'kind','freight',
    'state',claim.state,'amount',trim_scale(claim.amount)::text));counted=counted+1;
  END LOOP;
  IF counted<>f.claim_count THEN RAISE EXCEPTION 'crude_cost_manifest';END IF;
 END IF;
 IF (jsonb_array_length(dispatches)+1)*jsonb_array_length(components)>100000 THEN RAISE EXCEPTION 'crude_cost_budget';END IF;
 SELECT * INTO head FROM accounting.crude_cost_determinations x WHERE(x.catalog_id,x.enrollment_id)=(catalog,e.id)
  AND x.effective_at<=bound.trading_as_of AND trading.crude_parcel_known(catalog,x.publication_order,bound.market_context_id,include_current_xact) ORDER BY x.revision DESC LIMIT 1;
 input=jsonb_build_object('enrollmentId',e.id,'coverageId',e.coverage_id,'planId',plan,'receiptId',e.receipt_id,
  'implementation',c.profile,'decimalPlaces',2,'rounding','ties_to_even',
  'currency',jsonb_build_object('catalogId',c.currency_catalog_id,'revisionId',c.currency_revision_id,'code',c.currency_code),
  'quantitySpecification',jsonb_build_object('catalogId',c.quantity_catalog_id,'revisionId',c.quantity_revision_id,'code',c.quantity_code),
  'receiptQuantity',trim_scale(e.quantity)::text,'reservedQuantity',trim_scale(reserved)::text,'dispatches',dispatches,'components',components,
  'acquisitionEvidenceId',a.id,'acquisitionStatus',status,'freightCoverageId',f.id,'freightCoverage',coalesce(f.mode,'unselected'),
  'nativeEvents',events,'activeInvoiceIds',active_invoices,'voidIds',voids,
  'stateVersion',trading.crude_parcel_state_version(catalog,parcel,bound.market_context_id,bound.trading_as_of,include_current_xact),
  'withdrawalId',(SELECT w.id FROM accounting.book_coverage_withdrawals w WHERE(w.catalog_id,w.coverage_id)=(catalog,e.coverage_id)
   AND w.effective_at<=bound.trading_as_of AND trading.crude_parcel_known(catalog,w.publication_order,bound.market_context_id,include_current_xact)));
 IF octet_length(input::text)>4194304 THEN RAISE EXCEPTION 'crude_cost_budget';END IF;
 RETURN input||jsonb_build_object('sourceVersion',encode(sha256(convert_to(input::text,'UTF8')),'hex'),'headId',head.id);
END$$;

CREATE OR REPLACE FUNCTION accounting.prepare_crude_cost(catalog uuid,operation uuid,body jsonb,at_time timestamptz) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SET search_path=pg_catalog AS $$
DECLARE input jsonb;e trading.crude_parcel_cost_enrollments;bound security.request_contexts;
 a accounting.crude_acquisition_evidence;i trading.crude_invoices;amount numeric;claim jsonb;components jsonb;kind text=body->>'kind';
 freight_claim accounting.crude_freight_claims;prev_rev accounting.crude_freight_revisions;component_index integer;
BEGIN
 bound=trading.crude_parcel_bound(catalog);
 input=accounting.crude_cost_manifest(catalog,(body->>'parcelId')::uuid,true);
 SELECT * INTO STRICT e FROM trading.crude_parcel_cost_enrollments x WHERE(x.catalog_id,x.id)=(catalog,(input->>'enrollmentId')::uuid);
 IF (body->>'expectedHeadId')::uuid IS DISTINCT FROM(input->>'headId')::uuid OR body->>'sourceVersion' IS DISTINCT FROM input->>'sourceVersion'
  OR (body->>'planId')::uuid IS DISTINCT FROM(input->>'planId')::uuid THEN RAISE EXCEPTION 'crude_cost_stale';END IF;
 IF EXISTS(SELECT 1 FROM accounting.crude_cost_determinations history
  WHERE(history.catalog_id,history.enrollment_id)=(catalog,e.id) AND history.revision>=20000)
 THEN RAISE EXCEPTION 'crude_cost_budget';END IF;
 -- An old context cannot admit around a newer source, even if its amounts match.
 IF EXISTS(SELECT 1 FROM trading.crude_operational_events v WHERE(v.catalog_id,v.trade_id)=(catalog,e.purchase_trade_id)
   AND v.kind IN('receipt','allocation','dispatch','invoice','invoice_void')
   AND (v.effective_at>at_time OR NOT trading.crude_parcel_known(catalog,v.publication_order,bound.market_context_id,true)))
  OR trading.crude_parcel_latest_effective(catalog,e.parcel_id)>at_time
  OR trading.crude_parcel_state_version(catalog,e.parcel_id,NULL,NULL,true)<>(input->>'stateVersion')::integer
  OR EXISTS(SELECT 1 FROM accounting.crude_cost_determinations d WHERE(d.catalog_id,d.enrollment_id)=(catalog,e.id)
   AND(d.effective_at>at_time OR NOT trading.crude_parcel_known(catalog,d.publication_order,bound.market_context_id,true)))
  OR EXISTS(SELECT 1 FROM accounting.crude_freight_revisions r WHERE(r.catalog_id,r.enrollment_id)=(catalog,e.id)
   AND(r.effective_at>at_time OR NOT trading.crude_parcel_known(catalog,r.publication_order,bound.market_context_id,true)))
 THEN RAISE EXCEPTION 'crude_cost_stale';END IF;
 IF e.effective_at>at_time OR EXISTS(SELECT 1 FROM accounting.book_coverage_withdrawals w WHERE(w.catalog_id,w.coverage_id)=(catalog,e.coverage_id))
  OR NOT EXISTS(SELECT 1 FROM accounting.book_coverage_acceptances approval WHERE(approval.catalog_id,approval.coverage_id)=(catalog,e.coverage_id)
   AND approval.effective_at<=at_time AND trading.crude_parcel_known(catalog,approval.publication_order,bound.market_context_id,true))
 THEN RAISE EXCEPTION 'crude_cost_policy';END IF;
 IF kind='adopt_acquisition' THEN
  SELECT * INTO a FROM accounting.crude_acquisition_evidence x WHERE(x.catalog_id,x.enrollment_id)=(catalog,e.id) ORDER BY x.revision DESC LIMIT 1;
  IF a.id IS DISTINCT FROM(body->>'previousEvidenceId')::uuid THEN RAISE EXCEPTION 'crude_cost_stale';END IF;
  IF coalesce(a.revision,0)>=10000 THEN RAISE EXCEPTION 'crude_cost_budget';END IF;
  amount=accounting.crude_acquisition_amount(catalog,e.id);
  IF a.id IS NOT NULL AND a.amount<>amount THEN RAISE EXCEPTION 'crude_cost_acquisition';END IF;
  IF body->>'sourceKind'='receipt' THEN
   IF jsonb_array_length(input->'activeInvoiceIds')<>0 THEN RAISE EXCEPTION 'crude_cost_acquisition';END IF;
  ELSE
   SELECT * INTO i FROM trading.crude_invoices x WHERE(x.catalog_id,x.id)=(catalog,(body->>'invoiceId')::uuid);
   IF i.id IS NULL OR input->'activeInvoiceIds'<>jsonb_build_array(i.id)
    OR (i.receipt_id,i.trade_id,i.slot,i.quantity,i.cumulative_quantity,i.direction,i.amount,i.decimal_places,i.rounding_policy)
      IS DISTINCT FROM(e.receipt_id,e.purchase_trade_id,1,e.quantity,e.quantity,-1,amount,2,'crude_cumulative_receipt_cash_v1'::text)
    OR (i.reference_catalog_id,i.reference_revision_id,i.currency_code) IS DISTINCT FROM
      ((input->'currency'->>'catalogId')::uuid,(input->'currency'->>'revisionId')::uuid,input->'currency'->>'code')
    OR i.instrument_id IS DISTINCT FROM(SELECT t.instrument_id FROM trading.crude_trade_revisions t
      WHERE(t.catalog_id,t.trade_id,t.revision)=(catalog,e.purchase_trade_id,e.purchase_revision))
   THEN RAISE EXCEPTION 'crude_cost_acquisition';END IF;
  END IF;
  input=input||jsonb_build_object('acquisitionEvidenceId',operation,'acquisitionStatus','accepted');
  input=jsonb_set(input,'{components,0}',jsonb_build_object('componentId',e.id,'revisionId',operation,'kind','acquisition','state','actual','amount',trim_scale(amount)::text));
 ELSIF kind='adopt_freight' THEN
  IF input->>'freightCoverageId' IS NOT NULL THEN RAISE EXCEPTION 'crude_cost_coverage';END IF;
  IF (body->>'currencyCatalogId',body->>'currencyRevisionId',body->>'currencyCode') IS DISTINCT FROM
   (input->'currency'->>'catalogId',input->'currency'->>'revisionId',input->'currency'->>'code') THEN RAISE EXCEPTION 'crude_cost_amount';END IF;
  components=input->'components';
  FOR claim IN SELECT v FROM jsonb_array_elements(body->'claims') x(v) LOOP
   PERFORM accounting.crude_cost_supplier(catalog,(claim->>'supplierId')::uuid,(claim->>'supplierRevision')::integer,true);
   IF (claim->>'serviceTo')::timestamptz>at_time THEN RAISE EXCEPTION 'crude_cost_coverage';END IF;
   IF EXISTS(SELECT 1 FROM accounting.crude_freight_claims l WHERE(l.catalog_id,l.id)=(catalog,(claim->>'claimId')::uuid))
    OR(claim->>'state'='actual' AND EXISTS(SELECT 1 FROM accounting.crude_freight_revisions r
     WHERE(r.catalog_id,r.supplier_id,r.document_key,r.line_key,r.state)=
      (catalog,(claim->>'supplierId')::uuid,claim->>'documentKey',claim->>'lineKey','actual')))
   THEN RAISE EXCEPTION 'crude_cost_source_reuse';END IF;
   components=components||jsonb_build_array(jsonb_build_object('componentId',(claim->>'claimId')::uuid,'revisionId',(claim->>'claimId')::uuid,
    'kind','freight','state',claim->>'state','amount',claim->>'amount'));
  END LOOP;
  input=input||jsonb_build_object('freightCoverageId',operation,'freightCoverage',body->>'coverage','components',components);
 ELSIF kind='revise_freight' THEN
  IF input->>'freightCoverageId' IS NULL OR input->>'freightCoverage'<>'selected_claims' THEN RAISE EXCEPTION 'crude_cost_coverage';END IF;
  IF (body->>'currencyCatalogId',body->>'currencyRevisionId',body->>'currencyCode') IS DISTINCT FROM
   (input->'currency'->>'catalogId',input->'currency'->>'revisionId',input->'currency'->>'code') THEN RAISE EXCEPTION 'crude_cost_amount';END IF;
  SELECT * INTO freight_claim FROM accounting.crude_freight_claims l
   WHERE(l.catalog_id,l.enrollment_id,l.id)=(catalog,e.id,(body->>'claimId')::uuid);
  IF freight_claim.id IS NULL THEN RAISE EXCEPTION 'crude_cost_coverage';END IF;
  PERFORM accounting.crude_cost_supplier(catalog,freight_claim.supplier_id,freight_claim.supplier_revision,true);
  IF freight_claim.service_to>at_time THEN RAISE EXCEPTION 'crude_cost_coverage';END IF;
  SELECT * INTO prev_rev FROM accounting.crude_freight_revisions r
   WHERE(r.catalog_id,r.claim_id)=(catalog,freight_claim.id) ORDER BY r.revision DESC LIMIT 1;
  IF prev_rev.id IS NULL OR prev_rev.id IS DISTINCT FROM (body->>'previousRevisionId')::uuid
   OR prev_rev.effective_at>at_time THEN RAISE EXCEPTION 'crude_cost_stale';END IF;
  IF (prev_rev.state='actual' AND body->>'state'<>'actual')
   OR (prev_rev.state='estimate' AND body->>'state'='actual' AND body->>'cause'<>'actualization')
   OR (prev_rev.state='actual' AND body->>'state'='actual' AND body->>'cause'<>'actual_correction')
   OR (prev_rev.state='estimate' AND body->>'state'='estimate' AND body->>'cause'<>'estimate_revision')
  THEN RAISE EXCEPTION 'crude_cost_predecessor';END IF;
  IF (SELECT count(*) FROM accounting.crude_freight_revisions r WHERE(r.catalog_id,r.enrollment_id)=(catalog,e.id))>=10000
  THEN RAISE EXCEPTION 'crude_cost_budget';END IF;
  IF operation=e.id
   OR EXISTS(SELECT 1 FROM accounting.crude_freight_revisions r WHERE(r.catalog_id,r.id)=(catalog,operation))
   OR EXISTS(SELECT 1 FROM accounting.crude_freight_claims l WHERE(l.catalog_id,l.id)=(catalog,operation))
   OR EXISTS(SELECT 1 FROM accounting.crude_freight_coverage fc WHERE(fc.catalog_id,fc.id)=(catalog,operation))
   OR EXISTS(SELECT 1 FROM accounting.crude_acquisition_evidence ax WHERE(ax.catalog_id,ax.id)=(catalog,operation))
   OR EXISTS(SELECT 1 FROM accounting.crude_cost_determinations cd WHERE(cd.catalog_id,cd.id)=(catalog,operation))
  THEN RAISE EXCEPTION 'crude_cost_manifest';END IF;
  IF body->>'state'='actual' AND EXISTS(SELECT 1 FROM accounting.crude_freight_revisions r
   WHERE(r.catalog_id,r.supplier_id,r.document_key,r.line_key,r.state)=
    (catalog,freight_claim.supplier_id,body->>'documentKey',body->>'lineKey','actual'))
  THEN RAISE EXCEPTION 'crude_cost_source_reuse';END IF;
  SELECT (n::integer-1) INTO component_index FROM jsonb_array_elements(input->'components') WITH ORDINALITY x(v,n)
   WHERE (v->>'componentId')::uuid=freight_claim.id AND v->>'kind'='freight';
  IF component_index IS NULL THEN RAISE EXCEPTION 'crude_cost_manifest';END IF;
  input=jsonb_set(input,ARRAY['components',component_index::text],jsonb_build_object(
   'componentId',freight_claim.id,'revisionId',operation,'kind','freight','state',body->>'state','amount',body->>'amount'));
 ELSIF kind<>'record_determination' THEN RAISE EXCEPTION 'crude_cost_input';END IF;
 input=input-ARRAY['sourceVersion','headId'];
 IF octet_length(input::text)>4194304 OR (jsonb_array_length(input->'dispatches')+1)*jsonb_array_length(input->'components')>100000
 THEN RAISE EXCEPTION 'crude_cost_budget';END IF;
 input=input||jsonb_build_object('sourceVersion',encode(sha256(convert_to(input::text,'UTF8')),'hex'));
 IF kind='revise_freight' THEN
  input=input||jsonb_build_object('freightCorrection',jsonb_build_object(
   'previous',jsonb_build_object('componentId',freight_claim.id,'revisionId',prev_rev.id,'predecessorId',prev_rev.previous_id,
    'kind','freight','state',prev_rev.state,'amount',trim_scale(prev_rev.amount)::text),
   'replacement',jsonb_build_object('componentId',freight_claim.id,'revisionId',operation,'predecessorId',prev_rev.id,
    'kind','freight','state',body->>'state','amount',body->>'amount')));
 END IF;
 RETURN input;
END$$;

CREATE OR REPLACE FUNCTION accounting.prepare_crude_cost_statement(catalog uuid,parcel uuid,determination uuid)
RETURNS accounting.crude_cost_determinations LANGUAGE plpgsql VOLATILE SET search_path=pg_catalog AS $$
DECLARE d accounting.crude_cost_determinations;e trading.crude_parcel_cost_enrollments;payload jsonb;BEGIN
 PERFORM accounting.require_crude_cost_determination(catalog,determination,true);
 SELECT * INTO STRICT d FROM accounting.crude_cost_determinations x WHERE(x.catalog_id,x.id)=(catalog,determination);
 SELECT * INTO STRICT e FROM trading.crude_parcel_cost_enrollments x WHERE(x.catalog_id,x.id)=(catalog,d.enrollment_id);
 IF e.parcel_id<>parcel THEN RAISE EXCEPTION 'crude_cost_source' USING ERRCODE='42501';END IF;
 IF EXISTS(SELECT 1 FROM accounting.book_coverage_withdrawals w WHERE(w.catalog_id,w.coverage_id)=(catalog,e.coverage_id))
 THEN RAISE EXCEPTION 'crude_cost_policy';END IF;
 IF (SELECT count(*) FROM accounting.crude_cost_statements s JOIN accounting.crude_cost_determinations r ON(r.catalog_id,r.id)=(s.catalog_id,s.determination_id)
  WHERE(r.catalog_id,r.enrollment_id)=(catalog,e.id))>=10000 THEN RAISE EXCEPTION 'crude_cost_budget';END IF;
 -- Guarantee the retained statement fits within the 16 MiB read budget before committing.
 payload=jsonb_build_object('statementId',d.id,'determinationId',d.id,'input',d.input,'assessment',d.result,
  'effectiveAt',d.effective_at,'sourceKnownAt',d.source_known_at,
  'acceptedKnownAt',d.effective_at,'statementKnownAt',d.effective_at,
  'freightAdjustment',accounting.crude_freight_adjustment_view(catalog,d.id),
  'freightAdjustments',accounting.crude_cost_statement_adjustments(catalog,d.enrollment_id,d.revision,d.effective_at,d.publication_order,true));
 IF octet_length(payload::text)>16777216-4096 THEN RAISE EXCEPTION 'crude_cost_budget';END IF;
 RETURN d;
END$$;

CREATE OR REPLACE FUNCTION accounting.crude_cost_fact(body jsonb,at_time timestamptz) RETURNS jsonb
LANGUAGE sql IMMUTABLE SET search_path=pg_catalog AS $$
 SELECT jsonb_build_object('command',body-'expectedHeadId'-CASE WHEN body->>'kind' IN('adopt_acquisition','adopt_freight','revise_freight') THEN 'sourceVersion' ELSE '__unused' END,
  'effectiveAt',to_char(at_time AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"'))
$$;

CREATE OR REPLACE FUNCTION security.recover_crude_cost(catalog uuid,operation uuid,body jsonb,at_time timestamptz,context uuid) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE deadline timestamptz;bound security.request_contexts;r accounting.crude_cost_commands;request_value jsonb;fact_value jsonb;BEGIN
 deadline=security.crude_cost_source_authority(catalog,true);body=accounting.crude_cost_command(body);
 PERFORM accounting.bind_crude_cost_write(catalog,at_time,context);bound=trading.crude_parcel_bound(catalog);
 request_value=jsonb_build_object('command',body,'effectiveAt',to_char(at_time AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"'));
 SELECT * INTO r FROM accounting.crude_cost_commands x WHERE(x.catalog_id,x.operation_id)=(catalog,operation);
 IF FOUND THEN
  PERFORM accounting.require_crude_cost_determination(catalog,r.determination_id,true);
  IF r.actor_id<>bound.actor_id OR r.delegation_id IS DISTINCT FROM bound.delegation_id OR r.request<>request_value THEN RAISE EXCEPTION 'crude_cost_conflict';END IF;
 ELSE
  fact_value=accounting.crude_cost_fact(body,at_time);
  SELECT * INTO r FROM accounting.crude_cost_commands x WHERE x.catalog_id=catalog AND md5(x.fact::text)=md5(fact_value::text) AND x.fact=fact_value
   ORDER BY x.publication_order,x.operation_id LIMIT 1;
  IF r.operation_id IS NOT NULL THEN PERFORM accounting.require_crude_cost_determination(catalog,r.determination_id,true);END IF;
 END IF;
 PERFORM security.require_crude_cost_source_commit(catalog,true,deadline);
 RETURN CASE WHEN r.operation_id IS NULL THEN jsonb_build_object('found',false) ELSE jsonb_build_object('found',true,'outcome',r.outcome) END;
END$$;

CREATE OR REPLACE FUNCTION security.preview_crude_cost(catalog uuid,operation uuid,body jsonb,at_time timestamptz,context uuid) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE deadline timestamptz;input jsonb;d accounting.crude_cost_determinations;BEGIN
 deadline=security.crude_cost_source_authority(catalog,true);body=accounting.crude_cost_command(body);
 IF operation IS NULL OR operation='00000000-0000-0000-0000-000000000000' THEN RAISE EXCEPTION 'crude_cost_input';END IF;
 PERFORM accounting.bind_crude_cost_write(catalog,at_time,context);
 IF body->>'kind'='retain_statement' THEN
  d=accounting.prepare_crude_cost_statement(catalog,(body->>'parcelId')::uuid,(body->>'determinationId')::uuid);
  input=d.input;
 ELSE input=accounting.prepare_crude_cost(catalog,operation,body,at_time);END IF;
 PERFORM accounting.crude_cost_result(input-'freightCorrection');
 IF body->>'kind'='revise_freight' THEN PERFORM accounting.crude_freight_adjustment_result(input);END IF;
 PERFORM security.require_crude_cost_source_commit(catalog,true,deadline);
 RETURN input;
END$$;

CREATE OR REPLACE FUNCTION security.record_crude_cost(catalog uuid,operation uuid,body jsonb,computed jsonb,at_time timestamptz,context uuid) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE deadline timestamptz;bound security.request_contexts;request_value jsonb;fact_value jsonb;prior accounting.crude_cost_commands;
 prepared jsonb;input jsonb;expected jsonb;expected_adjustment jsonb;outcome jsonb;
 e trading.crude_parcel_cost_enrollments;d accounting.crude_cost_determinations;
 previous accounting.crude_cost_determinations;a accounting.crude_acquisition_evidence;
 prev_rev accounting.crude_freight_revisions;claim jsonb;
 publication integer;known_at timestamptz;acquisition uuid;freight uuid;kind text;
BEGIN
 deadline=security.crude_cost_source_authority(catalog,true);body=accounting.crude_cost_command(body);kind=body->>'kind';
 IF operation IS NULL OR operation='00000000-0000-0000-0000-000000000000' THEN RAISE EXCEPTION 'crude_cost_input';END IF;
 PERFORM accounting.bind_crude_cost_write(catalog,at_time,context);bound=trading.crude_parcel_bound(catalog);
 request_value=jsonb_build_object('command',body,'effectiveAt',to_char(at_time AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"'));
 SELECT * INTO prior FROM accounting.crude_cost_commands x WHERE(x.catalog_id,x.operation_id)=(catalog,operation);
 IF FOUND THEN
  PERFORM accounting.require_crude_cost_determination(catalog,prior.determination_id,true);
  IF prior.actor_id<>bound.actor_id OR prior.delegation_id IS DISTINCT FROM bound.delegation_id OR prior.request<>request_value
  THEN RAISE EXCEPTION 'crude_cost_conflict';END IF;
  PERFORM security.require_crude_cost_source_commit(catalog,true,deadline);RETURN prior.outcome;
 END IF;
 fact_value=accounting.crude_cost_fact(body,at_time);
 SELECT * INTO prior FROM accounting.crude_cost_commands x WHERE x.catalog_id=catalog AND md5(x.fact::text)=md5(fact_value::text) AND x.fact=fact_value
  ORDER BY x.publication_order,x.operation_id LIMIT 1;
 IF FOUND THEN
  PERFORM accounting.require_crude_cost_determination(catalog,prior.determination_id,true);
  INSERT INTO accounting.crude_cost_commands VALUES(catalog,operation,prior.enrollment_id,prior.determination_id,bound.actor_id,bound.delegation_id,
   request_value,fact_value,prior.outcome,deadline,at_time,prior.publication_order);
  PERFORM security.require_crude_cost_source_commit(catalog,true,deadline);RETURN prior.outcome;
 END IF;
 IF kind='retain_statement' THEN
  d=accounting.prepare_crude_cost_statement(catalog,(body->>'parcelId')::uuid,(body->>'determinationId')::uuid);
  SELECT * INTO STRICT e FROM trading.crude_parcel_cost_enrollments x WHERE(x.catalog_id,x.id)=(catalog,d.enrollment_id);
  input=d.input;expected=d.result;
 ELSE
  prepared=accounting.prepare_crude_cost(catalog,operation,body,at_time);
  input=prepared-'freightCorrection';
  expected=accounting.crude_cost_result(input);
  IF kind='revise_freight' THEN expected_adjustment=accounting.crude_freight_adjustment_result(prepared);END IF;
  SELECT * INTO STRICT e FROM trading.crude_parcel_cost_enrollments x WHERE(x.catalog_id,x.id)=(catalog,(input->>'enrollmentId')::uuid);
  SELECT * INTO previous FROM accounting.crude_cost_determinations x WHERE(x.catalog_id,x.enrollment_id)=(catalog,e.id) ORDER BY x.revision DESC LIMIT 1;
  IF coalesce(previous.revision,0)>=20000 THEN RAISE EXCEPTION 'crude_cost_budget';END IF;
 END IF;
 IF kind='revise_freight' THEN
  IF computed IS NULL OR jsonb_typeof(computed) IS DISTINCT FROM 'object'
   OR (SELECT array_agg(k ORDER BY k COLLATE "C") FROM jsonb_object_keys(computed) k) IS DISTINCT FROM ARRAY['assessment','freightAdjustment']
   OR computed->'assessment'<>expected OR computed->'freightAdjustment'<>expected_adjustment
  THEN RAISE EXCEPTION 'crude_cost_result';END IF;
 ELSE
  IF computed IS NULL OR computed<>expected THEN RAISE EXCEPTION 'crude_cost_result';END IF;
 END IF;
 SELECT coalesce(max(publication_order),0)+1 INTO publication FROM trading.publications WHERE catalog_id=catalog;
 INSERT INTO trading.publications VALUES(catalog,publication,pg_current_xact_id());
 IF kind='adopt_acquisition' THEN
  SELECT * INTO a FROM accounting.crude_acquisition_evidence x WHERE(x.catalog_id,x.enrollment_id)=(catalog,e.id) ORDER BY x.revision DESC LIMIT 1;
  INSERT INTO accounting.crude_acquisition_evidence VALUES(catalog,operation,e.id,coalesce(a.revision,0)+1,a.id,e.receipt_id,
   (body->>'invoiceId')::uuid,(input->'voidIds'->>-1)::uuid,body->>'sourceKind',body->>'goodsCoverage',
   (input->'components'->0->>'amount')::numeric,body->>'evidence',at_time,publication);
 ELSIF kind='adopt_freight' THEN
  INSERT INTO accounting.crude_freight_coverage VALUES(catalog,operation,e.id,body->>'coverage',jsonb_array_length(body->'claims'),body->>'evidence',at_time,publication);
  FOR claim IN SELECT v FROM jsonb_array_elements(body->'claims') x(v) LOOP
   INSERT INTO accounting.crude_freight_claims VALUES(catalog,(claim->>'claimId')::uuid,e.id,operation,
    (claim->>'supplierId')::uuid,(claim->>'supplierRevision')::integer,claim->>'supplierRole',claim->>'claimKey',claim->>'serviceKey',
    (claim->>'serviceFrom')::timestamptz,(claim->>'serviceTo')::timestamptz,claim->>'scope',claim->>'liabilityEvidence');
   INSERT INTO accounting.crude_freight_revisions(
    catalog_id,id,claim_id,enrollment_id,revision,previous_id,state,amount,
    supplier_id,document_key,document_revision,line_key,evidence,effective_at,publication_order)
   VALUES(catalog,(claim->>'claimId')::uuid,(claim->>'claimId')::uuid,e.id,1,NULL,
    claim->>'state',(claim->>'amount')::numeric,(claim->>'supplierId')::uuid,claim->>'documentKey',claim->>'documentRevision',claim->>'lineKey',
    claim->>'evidence',at_time,publication);
  END LOOP;
 ELSIF kind='revise_freight' THEN
  SELECT * INTO STRICT prev_rev FROM accounting.crude_freight_revisions r
   WHERE(r.catalog_id,r.claim_id,r.id)=(catalog,(body->>'claimId')::uuid,(body->>'previousRevisionId')::uuid);
  INSERT INTO accounting.crude_freight_revisions(
   catalog_id,id,claim_id,enrollment_id,revision,previous_id,state,amount,
   supplier_id,document_key,document_revision,line_key,evidence,effective_at,publication_order,
   cause,reason,document_date)
  VALUES(catalog,operation,prev_rev.claim_id,e.id,prev_rev.revision+1,prev_rev.id,
   body->>'state',(body->>'amount')::numeric,prev_rev.supplier_id,body->>'documentKey',body->>'documentRevision',body->>'lineKey',
   body->>'evidence',at_time,publication,body->>'cause',body->>'reason',(body->>'documentDate')::date);
 END IF;
 IF kind='retain_statement' THEN
  INSERT INTO accounting.crude_cost_statements VALUES(catalog,operation,d.id,body->>'evidence',at_time,publication);
  outcome=jsonb_build_object('kind',kind,'statementId',operation,'determinationId',d.id,'assessment',d.result);
 ELSE
  acquisition=(input->>'acquisitionEvidenceId')::uuid;freight=(input->>'freightCoverageId')::uuid;
  SELECT k.known_at INTO STRICT known_at FROM security.operation_knowledge k WHERE(k.catalog_id,k.id)=(catalog,context);
  INSERT INTO accounting.crude_cost_determinations VALUES(catalog,operation,e.id,coalesce(previous.revision,0)+1,previous.id,
   (input->>'planId')::uuid,acquisition,freight,input->>'sourceVersion',input,expected,context,known_at,at_time,publication);
  INSERT INTO accounting.crude_cost_native_sources
   SELECT catalog,operation,(v->>'id')::uuid FROM jsonb_array_elements(input->'nativeEvents') x(v);
  INSERT INTO accounting.crude_cost_dispatches
   SELECT catalog,operation,(v->>'dispatchId')::uuid,(v->>'ordinal')::integer,(v->>'quantity')::numeric
   FROM jsonb_array_elements(input->'dispatches') x(v);
  INSERT INTO accounting.crude_cost_components
   SELECT catalog,operation,n,CASE WHEN n=1 THEN acquisition END,CASE WHEN n>1 THEN(v->>'revisionId')::uuid END,
    (v->>'amount')::numeric,(v->>'remainingCost')::numeric
   FROM jsonb_array_elements(expected->'components') WITH ORDINALITY x(v,n);
  INSERT INTO accounting.crude_cost_allocations
   SELECT catalog,operation,n,NULL,(v->>'remainingCost')::numeric
   FROM jsonb_array_elements(expected->'components') WITH ORDINALITY x(v,n) WHERE v->>'amount' IS NOT NULL;
  INSERT INTO accounting.crude_cost_allocations
   SELECT catalog,operation,c.n,(moves.v->>'dispatchId')::uuid,(c.v->'dispatchCosts'->>(moves.n::integer-1))::numeric
   FROM jsonb_array_elements(expected->'components') WITH ORDINALITY c(v,n)
   CROSS JOIN jsonb_array_elements(input->'dispatches') WITH ORDINALITY moves(v,n) WHERE c.v->>'amount' IS NOT NULL;
  d.id=operation;
  IF kind='revise_freight' THEN
   INSERT INTO accounting.crude_freight_adjustments(
    catalog_id,determination_id,enrollment_id,claim_id,previous_revision_id,revision_id,
    previous_amount,replacement_amount,total_delta,
    previous_remaining_cost,replacement_remaining_cost,remaining_cost_delta,
    effective_at,publication_order)
   VALUES(catalog,operation,e.id,(body->>'claimId')::uuid,(body->>'previousRevisionId')::uuid,operation,
    (expected_adjustment->>'previousAmount')::numeric,(expected_adjustment->>'amount')::numeric,(expected_adjustment->>'total')::numeric,
    (expected_adjustment->>'previousRemainingCost')::numeric,(expected_adjustment->>'remainingCost')::numeric,(expected_adjustment->>'remainingCostDelta')::numeric,
    at_time,publication);
   INSERT INTO accounting.crude_freight_adjustment_allocations(
    catalog_id,determination_id,dispatch_id,previous_amount,replacement_amount,delta_amount)
   VALUES(catalog,operation,NULL,
    (expected_adjustment->>'previousRemainingCost')::numeric,(expected_adjustment->>'remainingCost')::numeric,(expected_adjustment->>'remainingCostDelta')::numeric);
   INSERT INTO accounting.crude_freight_adjustment_allocations(
    catalog_id,determination_id,dispatch_id,previous_amount,replacement_amount,delta_amount)
   SELECT catalog,operation,(v->>'dispatchId')::uuid,(v->>'previousCost')::numeric,(v->>'cost')::numeric,(v->>'delta')::numeric
   FROM jsonb_array_elements(expected_adjustment->'dispatches') x(v);
   outcome=jsonb_build_object('kind',kind,'determinationId',operation,'acquisitionEvidenceId',acquisition,'freightCoverageId',freight,
    'claimId',(body->>'claimId')::uuid,'previousRevisionId',(body->>'previousRevisionId')::uuid,'freightRevisionId',operation,
    'assessment',expected,'freightAdjustment',expected_adjustment);
  ELSE
   outcome=jsonb_build_object('kind',kind,'determinationId',operation,'acquisitionEvidenceId',acquisition,'freightCoverageId',freight,'assessment',expected);
  END IF;
 END IF;
 IF octet_length(outcome::text)>16777216 THEN RAISE EXCEPTION 'crude_cost_budget';END IF;
 INSERT INTO accounting.crude_cost_commands VALUES(catalog,operation,e.id,d.id,bound.actor_id,bound.delegation_id,request_value,fact_value,outcome,deadline,at_time,publication);
 PERFORM security.require_crude_cost_source_commit(catalog,true,deadline);RETURN outcome;
END$$;

CREATE OR REPLACE FUNCTION security.read_crude_cost_assessment(catalog uuid,parcel uuid) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE deadline timestamptz;bound security.request_contexts;manifest_value jsonb;claims jsonb;result jsonb;d accounting.crude_cost_determinations;BEGIN
 deadline=security.crude_cost_source_authority(catalog,false);bound=trading.crude_parcel_bound(catalog);
 manifest_value=accounting.crude_cost_manifest(catalog,parcel);
 SELECT * INTO d FROM accounting.crude_cost_determinations x WHERE(x.catalog_id,x.id)=(catalog,(manifest_value->>'headId')::uuid);
 IF d.id IS NOT NULL THEN PERFORM accounting.require_crude_cost_determination(catalog,d.id);END IF;
 SELECT coalesce(jsonb_agg(jsonb_build_object(
   'claimId',l.id,'claimKey',l.claim_key,'supplierId',l.supplier_id,'supplierRevision',l.supplier_revision,
   'serviceKey',l.service_key,
   'serviceFrom',to_char(l.service_from AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
   'serviceTo',to_char(l.service_to AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
   'revisionId',r.id,'revision',r.revision,'previousRevisionId',r.previous_id,
   'state',r.state,'amount',trim_scale(r.amount)::text,'cause',r.cause,'reason',r.reason,
   'documentKey',r.document_key,'documentRevision',r.document_revision,'lineKey',r.line_key,
   'documentDate',to_char(r.document_date,'YYYY-MM-DD'),
   'evidence',r.evidence,
   'effectiveAt',to_char(r.effective_at AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
   'knownAt',to_char(k.known_from AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"')
  ) ORDER BY l.id),'[]') INTO claims
 FROM accounting.crude_freight_claims l
 JOIN LATERAL (
  SELECT r.* FROM accounting.crude_freight_revisions r
  WHERE(r.catalog_id,r.claim_id)=(l.catalog_id,l.id)
   AND r.effective_at<=bound.trading_as_of
   AND trading.crude_parcel_known(catalog,r.publication_order,bound.market_context_id,false)
  ORDER BY r.revision DESC LIMIT 1
 ) r ON true
 LEFT JOIN trading.knowledge_receipts k ON(k.catalog_id,k.publication_order)=(r.catalog_id,r.publication_order)
 WHERE(l.catalog_id,l.enrollment_id)=(catalog,(manifest_value->>'enrollmentId')::uuid)
  AND manifest_value->>'freightCoverageId' IS NOT NULL;
 result=jsonb_build_object('input',manifest_value,'sourceVersion',manifest_value->'sourceVersion','headId',manifest_value->'headId',
  'current',coalesce(d.source_version=manifest_value->>'sourceVersion' AND(d.result->>'complete')::boolean,false),
  'freightClaims',claims,
  'accepted',CASE WHEN d.id IS NOT NULL THEN jsonb_build_object('determinationId',d.id,'assessment',d.result,
   'freightAdjustment',accounting.crude_freight_adjustment_view(catalog,d.id)) END);
 IF octet_length(result::text)>16777216 THEN RAISE EXCEPTION 'crude_cost_budget';END IF;
 PERFORM security.require_crude_cost_source_commit(catalog,false,deadline);
 RETURN result;
END$$;

CREATE OR REPLACE FUNCTION security.read_crude_cost_statement(catalog uuid,parcel uuid,statement uuid) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE deadline timestamptz;bound security.request_contexts;s accounting.crude_cost_statements;
 d accounting.crude_cost_determinations;result jsonb;BEGIN
 deadline=security.crude_cost_source_authority(catalog,false);bound=trading.crude_parcel_bound(catalog);
 SELECT * INTO s FROM accounting.crude_cost_statements x WHERE(x.catalog_id,x.id)=(catalog,statement)
  AND x.effective_at<=bound.trading_as_of AND trading.crude_parcel_known(catalog,x.publication_order,bound.market_context_id,false);
 IF s.id IS NULL THEN RAISE EXCEPTION 'crude_cost_source' USING ERRCODE='42501';END IF;
 PERFORM accounting.require_crude_cost_determination(catalog,s.determination_id);
 SELECT x.* INTO d FROM accounting.crude_cost_determinations x JOIN trading.crude_parcel_cost_enrollments e ON(e.catalog_id,e.id)=(x.catalog_id,x.enrollment_id)
  WHERE(x.catalog_id,x.id,e.parcel_id)=(catalog,s.determination_id,parcel);
 IF d.id IS NULL THEN RAISE EXCEPTION 'crude_cost_source' USING ERRCODE='42501';END IF;
 result=jsonb_build_object('statementId',s.id,'determinationId',d.id,'input',d.input,'assessment',d.result,'effectiveAt',d.effective_at,
  'sourceKnownAt',d.source_known_at,'acceptedKnownAt',(SELECT k.known_from FROM trading.knowledge_receipts k WHERE(k.catalog_id,k.publication_order)=(catalog,d.publication_order)),
  'statementKnownAt',(SELECT k.known_from FROM trading.knowledge_receipts k WHERE(k.catalog_id,k.publication_order)=(catalog,s.publication_order)),
  'freightAdjustment',accounting.crude_freight_adjustment_view(catalog,d.id),
  'freightAdjustments',accounting.crude_cost_statement_adjustments(catalog,d.enrollment_id,d.revision,d.effective_at,d.publication_order,false));
 IF octet_length(result::text)>16777216 THEN RAISE EXCEPTION 'crude_cost_budget';END IF;
 PERFORM security.require_crude_cost_source_commit(catalog,false,deadline);
 RETURN result;
END$$;

COMMIT;
