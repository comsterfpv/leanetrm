-- D512 Increment 6 (D558): Gatheral Raw SVI volatility smile model (smile_svi_raw_v1),
-- explicit nullable arbitrage_policy ('report' | 'refuse') on volatility surface definitions
-- (zero synthetic backfill on pre-0524 quadratic definitions; explicitly required on Raw SVI),
-- refuse-policy enforcement on surface recording and pricing/worker reads, and SVI 5-parameter
-- (a, b, rho, m, sigma) shock bounds on risk admission and worker replay.
BEGIN;
SET LOCAL search_path=pg_catalog;
SET LOCAL lock_timeout='5s';
SELECT 1 FROM security.epoch WHERE id FOR UPDATE;
SELECT pg_advisory_xact_lock(730849102);

-- Guard every existing function replaced or patched by this migration.
DO $guard$ DECLARE spec record; p pg_proc; BEGIN
 FOR spec IN SELECT * FROM (VALUES
  ('market_data.vol_surface_binding_document(market_data.vol_surface_bindings,timestamp with time zone)'::regprocedure,
   '7223454bf61273b62afd2e4396b0d3b7fe14c2c8906cad8e245137142f17befc',
   false, 's', '{openetrm_security_owner=X/openetrm_security_owner}', ARRAY['search_path=pg_catalog','TimeZone=UTC']::text[]),
  ('risk.read_job_vol_surfaces(uuid,uuid)'::regprocedure,
   '6ac5e9ed2a32940b612ec6c56980fd5f90ea24d7cd8b4b3f2022d3bb561bd1f9',
   true, 'v', '{openetrm_security_owner=X/openetrm_security_owner,openetrm_risk_worker=X/openetrm_security_owner}', ARRAY['search_path=pg_catalog','TimeZone=UTC']::text[]),
  ('risk.read_vol_surface_fit_definition(uuid,uuid)'::regprocedure,
   '09186a870230d397223938f0c9f52dbba1827b9c4136665657b390931d79de15',
   true, 'v', '{openetrm_security_owner=X/openetrm_security_owner,openetrm_risk_worker=X/openetrm_security_owner}', ARRAY['search_path=pg_catalog','TimeZone=UTC']::text[]),
  ('risk.retain_vol_surfaces()'::regprocedure,
   '100de2f10ccbb75a3e4be17d929eab40e4fb51065ba51dc3bd7f43d30a96a41e',
   true, 'v', '{openetrm_security_owner=X/openetrm_security_owner}', ARRAY['search_path=pg_catalog','TimeZone=UTC']::text[]),
  ('security.read_bound_vol_surface(uuid,uuid,jsonb,date,uuid,timestamp with time zone,uuid[],uuid,integer)'::regprocedure,
   '98442c6993cee34e389ee842d2aaacc90ab652eaf4581ceab2f83e9ce34da761',
   true, 'v', '{openetrm_security_owner=X/openetrm_security_owner,openetrm_runtime=X/openetrm_security_owner}', ARRAY['search_path=pg_catalog','TimeZone=UTC']::text[]),
  ('security.read_vol_surface(uuid,uuid,jsonb,date,text,uuid,timestamp with time zone,uuid[],uuid,integer)'::regprocedure,
   '72a933555488ad11feb7160df7185dc12d0429913e473cb70b78f37b9e75efc2',
   true, 'v', '{openetrm_security_owner=X/openetrm_security_owner,openetrm_runtime=X/openetrm_security_owner}', ARRAY['search_path=pg_catalog']::text[]),
  ('security.read_vol_surface_definitions(uuid,uuid)'::regprocedure,
   'aa13303f78f32b5c7a8446de47ce4e2022a5fa58e9c4dada15aff2d415bc063f',
   true, 'v', '{openetrm_security_owner=X/openetrm_security_owner,openetrm_runtime=X/openetrm_security_owner}', ARRAY['search_path=pg_catalog','TimeZone=UTC']::text[]),
  ('security.record_vol_surface_binding(uuid,uuid,timestamp with time zone,jsonb)'::regprocedure,
   '5eea73875278dba563d66a725021a10f5eaca00932d83f28826bdf783cb1cf7d',
   true, 'v', '{openetrm_security_owner=X/openetrm_security_owner,openetrm_runtime=X/openetrm_security_owner}', ARRAY['search_path=pg_catalog','TimeZone=UTC']::text[]),
  ('security.save_vol_surface_definition(uuid,jsonb)'::regprocedure,
   'f684c16f80fb32fed9d7397d58cf5414e8214f5e18cb1442ec7f6cc74462da8f',
   true, 'v', '{openetrm_security_owner=X/openetrm_security_owner,openetrm_runtime=X/openetrm_security_owner}', ARRAY['search_path=pg_catalog','TimeZone=UTC']::text[]),
  ('security.vol_surface_library(uuid,uuid,uuid,uuid,text,text,uuid,timestamp with time zone,uuid[],integer,integer,uuid,integer)'::regprocedure,
   '387684dace956f083329bc696205aaa4d687fd3816522803ed1653311255c03b',
   true, 'v', '{openetrm_security_owner=X/openetrm_security_owner,openetrm_runtime=X/openetrm_security_owner}', ARRAY['search_path=pg_catalog']::text[]),
  ('trading.record_vol_surface_revision(uuid,uuid,uuid,jsonb,date,text,text,uuid,uuid,timestamp with time zone,uuid[],jsonb,text,uuid,integer,uuid)'::regprocedure,
   'c27fe23a68854d885eb54112f7fb828156cbec1aba00a4e41900a2afcc2b4cfe',
   true, 'v', '{openetrm_security_owner=X/openetrm_security_owner}', ARRAY['search_path=pg_catalog']::text[]),
  ('trading.vol_surface_key(jsonb,date,text)'::regprocedure,
   '9bc27ea909c94d26c5fe30b04a7c42095e661e4e029ee89d3fffad7f189f5410',
   false, 's', '{openetrm_security_owner=X/openetrm_security_owner}', ARRAY['search_path=pg_catalog']::text[])
 ) v(signature, expected_sha, expected_secdef, expected_volatile, expected_acl, expected_config) LOOP
  SELECT * INTO STRICT p FROM pg_proc WHERE oid=spec.signature;
  IF encode(sha256(convert_to(pg_get_functiondef(p.oid),'UTF8')),'hex')<>spec.expected_sha
   OR p.proowner<>'openetrm_security_owner'::regrole
   OR p.prosecdef IS DISTINCT FROM spec.expected_secdef
   OR p.provolatile::text IS DISTINCT FROM spec.expected_volatile
   OR p.proacl::text IS DISTINCT FROM spec.expected_acl
   OR p.proconfig IS DISTINCT FROM spec.expected_config
   OR p.proisstrict OR p.proleakproof OR p.proparallel<>'u'
  THEN RAISE EXCEPTION 'vol_surface_svi_arbitrage_upgrade: unexpected helper %', p.oid::regprocedure; END IF;
 END LOOP;
END$guard$;

-- 1. Admit smile_svi_raw_v1 and add nullable arbitrage_policy (zero synthetic backfill on pre-0524 quadratic rows;
--    explicitly required for Raw SVI).
ALTER TABLE market_data.vol_surface_definition_versions
 DROP CONSTRAINT vol_surface_definition_versions_model_id_check,
 ADD CONSTRAINT vol_surface_definition_versions_model_id_check
  CHECK(model_id IN('smile_quadratic_log_moneyness_v1','smile_svi_raw_v1')),
 ADD COLUMN arbitrage_policy text
  CHECK(arbitrage_policy IN('report','refuse')),
 ADD CONSTRAINT vol_surface_definition_versions_svi_arbitrage_policy_check
  CHECK(model_id<>'smile_svi_raw_v1' OR arbitrage_policy IS NOT NULL);

ALTER TABLE trading.vol_surface_revisions
 DROP CONSTRAINT vol_surface_revisions_model_id_check,
 ADD CONSTRAINT vol_surface_revisions_model_id_check
  CHECK(model_id IN('smile_quadratic_log_moneyness_v1','smile_svi_raw_v1'));

-- 2. Save optional arbitragePolicy (required on smile_svi_raw_v1) while preserving pre-0524 D238 canonical command
--    digests byte-identically when arbitragePolicy is omitted or null.
CREATE OR REPLACE FUNCTION security.save_vol_surface_definition(catalog uuid,body jsonb) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE deadline timestamptz=security.vol_surface_definition_authority(catalog,'WriteMarketDefinitions',true);
 actor uuid=security.custom_curve_actor(catalog,'WriteMarketDefinitions');
 v_operation uuid;def jsonb;prod jsonb;v_code text;v_name text;v_model text;v_solver text;v_wing_rule text;v_arbitrage_policy text;
 ref_catalog uuid;ref_revision uuid;v_product_code text;p ref_data.futures_option_products;
 target_id uuid;target_version integer;target_generation integer;expected_state text;
 canonical_def jsonb;canonical jsonb;v_digest text;prior market_data.vol_surface_definition_requests;
 existing_def market_data.vol_surface_definitions;old market_data.vol_surface_definition_versions;
 def_id uuid;new_version integer;new_generation integer;v_outcome jsonb;
BEGIN
 IF actor IS NULL OR pg_column_size(body)>16384
  OR trading.rec_keys(body,ARRAY['requestId','definition','id','version','generation','expectedState']) IS NOT TRUE
  OR jsonb_typeof(body->'requestId') IS DISTINCT FROM 'string'
  OR jsonb_typeof(body->'definition') IS DISTINCT FROM 'object'
  OR jsonb_typeof(body->'id') NOT IN('string','null')
  OR jsonb_typeof(body->'version') NOT IN('number','null')
  OR jsonb_typeof(body->'generation') NOT IN('number','null')
  OR jsonb_typeof(body->'expectedState') NOT IN('string','null')
 THEN RAISE EXCEPTION 'vol_surface_definition'; END IF;
 v_operation=(body->>'requestId')::uuid;
 IF v_operation='00000000-0000-0000-0000-000000000000'::uuid THEN RAISE EXCEPTION 'vol_surface_definition'; END IF;
 def=body->'definition';
 IF NOT(def ?& ARRAY['code','name','product','model','solverPolicy']
   AND (def - ARRAY['code','name','product','model','solverPolicy','transportWingRule','arbitragePolicy'])='{}'::jsonb)
  OR jsonb_typeof(def->'code') IS DISTINCT FROM 'string'
  OR jsonb_typeof(def->'name') IS DISTINCT FROM 'string'
  OR jsonb_typeof(def->'product') IS DISTINCT FROM 'object'
  OR jsonb_typeof(def->'model') IS DISTINCT FROM 'string'
  OR jsonb_typeof(def->'solverPolicy') IS DISTINCT FROM 'string'
  OR(def ? 'transportWingRule' AND jsonb_typeof(def->'transportWingRule') NOT IN('string','null'))
  OR(def ? 'arbitragePolicy' AND jsonb_typeof(def->'arbitragePolicy') NOT IN('string','null'))
 THEN RAISE EXCEPTION 'vol_surface_definition'; END IF;
 v_wing_rule=CASE WHEN def ? 'transportWingRule' AND jsonb_typeof(def->'transportWingRule')='string' THEN def->>'transportWingRule' ELSE NULL END;
 IF v_wing_rule IS NOT NULL AND v_wing_rule NOT IN('model_continuation_v1','refuse')
 THEN RAISE EXCEPTION 'vol_surface_definition'; END IF;
 v_arbitrage_policy=CASE WHEN def ? 'arbitragePolicy' AND jsonb_typeof(def->'arbitragePolicy')='string' THEN def->>'arbitragePolicy' ELSE NULL END;
 IF v_arbitrage_policy IS NOT NULL AND v_arbitrage_policy NOT IN('report','refuse')
 THEN RAISE EXCEPTION 'vol_surface_definition'; END IF;
 prod=def->'product';
 IF trading.rec_keys(prod,ARRAY['referenceCatalogId','referenceRevisionId','code']) IS NOT TRUE
  OR jsonb_typeof(prod->'referenceCatalogId') IS DISTINCT FROM 'string'
  OR jsonb_typeof(prod->'referenceRevisionId') IS DISTINCT FROM 'string'
  OR jsonb_typeof(prod->'code') IS DISTINCT FROM 'string'
 THEN RAISE EXCEPTION 'vol_surface_product'; END IF;
 v_code=btrim(def->>'code');v_name=btrim(def->>'name');v_model=def->>'model';v_solver=def->>'solverPolicy';
 ref_catalog=(prod->>'referenceCatalogId')::uuid;ref_revision=(prod->>'referenceRevisionId')::uuid;v_product_code=btrim(prod->>'code');
 IF v_model NOT IN('smile_quadratic_log_moneyness_v1','smile_svi_raw_v1') THEN RAISE EXCEPTION 'vol_model_unknown'; END IF;
 IF v_model='smile_svi_raw_v1' AND v_arbitrage_policy IS NULL THEN RAISE EXCEPTION 'vol_arbitrage_policy_required'; END IF;
 IF v_code !~ '^[a-z][a-z0-9_.-]{0,63}$' OR length(v_name) NOT BETWEEN 1 AND 80
  OR v_solver NOT IN('american_futures_option_crr_v1','european_futures_option_black76_v1')
 THEN RAISE EXCEPTION 'vol_surface_definition'; END IF;
 IF NOT security.reference_access(ref_catalog,'ReadMarketData')
  OR NOT security.reference_version_visible(ref_catalog,ref_revision)
 THEN RAISE EXCEPTION 'vol_surface_product'; END IF;
 SELECT * INTO p FROM ref_data.futures_option_products x
  WHERE(x.catalog_id,x.revision_id,x.code)=(ref_catalog,ref_revision,v_product_code);
 IF NOT FOUND THEN RAISE EXCEPTION 'vol_surface_product'; END IF;
 IF v_solver IS DISTINCT FROM(CASE p.exercise_style WHEN 'american' THEN 'american_futures_option_crr_v1'
                                                    WHEN 'european' THEN 'european_futures_option_black76_v1' END)
 THEN RAISE EXCEPTION 'vol_surface_definition'; END IF;
 target_id=(body->>'id')::uuid;target_version=(body->>'version')::integer;
 target_generation=(body->>'generation')::integer;expected_state=body->>'expectedState';
 canonical_def=jsonb_build_object('code',v_code,'name',v_name,
  'product',jsonb_build_object('referenceCatalogId',ref_catalog,'referenceRevisionId',ref_revision,'code',v_product_code),
  'model',v_model,'solverPolicy',v_solver)
  ||CASE WHEN v_wing_rule IS NOT NULL THEN jsonb_build_object('transportWingRule',v_wing_rule) ELSE '{}'::jsonb END
  ||CASE WHEN v_arbitrage_policy IS NOT NULL THEN jsonb_build_object('arbitragePolicy',v_arbitrage_policy) ELSE '{}'::jsonb END;
 canonical=jsonb_build_object('requestId',v_operation,'definition',canonical_def,
  'id',target_id,'version',target_version,'generation',target_generation,'expectedState',expected_state);
 v_digest=upper(encode(sha256(convert_to(canonical::text,'UTF8')),'hex'));
 PERFORM pg_advisory_xact_lock(730849102);
 PERFORM pg_advisory_xact_lock(730849154);
 SELECT * INTO prior FROM market_data.vol_surface_definition_requests r
  WHERE(r.catalog_id,r.actor_id,r.request_id)=(catalog,actor,v_operation);
 IF FOUND THEN
  IF prior.operation<>'save' OR prior.payload_sha256<>v_digest THEN RAISE EXCEPTION 'vol_surface_definition_conflict'; END IF;
  PERFORM security.vol_surface_definition_authority(catalog,'WriteMarketDefinitions',true);
  IF clock_timestamp()>=deadline THEN RAISE EXCEPTION 'vol_surface_definition_denied' USING ERRCODE='42501'; END IF;
  RETURN prior.outcome;
 END IF;
 IF target_id IS NULL THEN
  IF target_version IS NOT NULL OR target_generation IS NOT NULL OR expected_state IS NOT NULL
   OR EXISTS(SELECT 1 FROM market_data.vol_surface_definitions d WHERE(d.catalog_id,d.code)=(catalog,v_code))
  THEN RAISE EXCEPTION 'vol_surface_definition_conflict'; END IF;
  IF (SELECT count(*) FROM market_data.vol_surface_definitions d WHERE d.catalog_id=catalog)>=64
  THEN RAISE EXCEPTION 'vol_surface_definition'; END IF;
  def_id=gen_random_uuid();new_version=1;new_generation=1;
  INSERT INTO market_data.vol_surface_definitions(catalog_id,id,code) VALUES(catalog,def_id,v_code);
  INSERT INTO market_data.vol_surface_definition_versions(
   catalog_id,definition_id,version,generation,state,name,reference_catalog_id,reference_revision_id,product_code,model_id,solver_policy,transport_wing_rule,arbitrage_policy)
  VALUES(catalog,def_id,new_version,new_generation,'draft',v_name,ref_catalog,ref_revision,v_product_code,v_model,v_solver,v_wing_rule,v_arbitrage_policy);
 ELSE
  IF target_version IS NULL OR target_generation IS NULL OR expected_state NOT IN('draft','published')
  THEN RAISE EXCEPTION 'vol_surface_definition_conflict'; END IF;
  SELECT * INTO existing_def FROM market_data.vol_surface_definitions d WHERE(d.catalog_id,d.id)=(catalog,target_id);
  SELECT * INTO old FROM market_data.vol_surface_definition_versions v
   WHERE(v.catalog_id,v.definition_id,v.version)=(catalog,target_id,target_version) FOR UPDATE;
  IF NOT FOUND OR existing_def.code IS DISTINCT FROM v_code
   OR old.generation IS DISTINCT FROM target_generation OR old.state IS DISTINCT FROM expected_state
  THEN RAISE EXCEPTION 'vol_surface_definition_conflict'; END IF;
  def_id=target_id;
  IF old.state='published' THEN
   IF(old.reference_catalog_id,old.product_code) IS DISTINCT FROM(ref_catalog,v_product_code)
   THEN RAISE EXCEPTION 'vol_surface_definition'; END IF;
   IF EXISTS(SELECT 1 FROM market_data.vol_surface_definition_versions v
     WHERE(v.catalog_id,v.definition_id)=(catalog,def_id) AND v.state='draft')
   THEN RAISE EXCEPTION 'vol_surface_definition_conflict'; END IF;
   SELECT max(v.version)+1 INTO new_version FROM market_data.vol_surface_definition_versions v
    WHERE(v.catalog_id,v.definition_id)=(catalog,def_id);
   IF new_version>64 THEN RAISE EXCEPTION 'vol_surface_definition'; END IF;
   new_generation=1;
   INSERT INTO market_data.vol_surface_definition_versions(
    catalog_id,definition_id,version,generation,state,name,reference_catalog_id,reference_revision_id,product_code,model_id,solver_policy,transport_wing_rule,arbitrage_policy)
   VALUES(catalog,def_id,new_version,new_generation,'draft',v_name,ref_catalog,ref_revision,v_product_code,v_model,v_solver,v_wing_rule,v_arbitrage_policy);
  ELSE
   new_version=old.version;new_generation=old.generation+1;
   UPDATE market_data.vol_surface_definition_versions
    SET generation=new_generation,name=v_name,
        reference_catalog_id=ref_catalog,reference_revision_id=ref_revision,
        product_code=v_product_code,model_id=v_model,solver_policy=v_solver,
        transport_wing_rule=v_wing_rule,arbitrage_policy=v_arbitrage_policy
    WHERE(catalog_id,definition_id,version)=(catalog,def_id,new_version);
  END IF;
 END IF;
 v_outcome=jsonb_build_object('requestId',v_operation,'id',def_id,'version',new_version,'generation',new_generation,'state','draft');
 INSERT INTO market_data.vol_surface_definition_requests VALUES(catalog,actor,v_operation,'save',v_digest,def_id,new_version,new_generation,'draft',v_outcome);
 PERFORM security.vol_surface_definition_authority(catalog,'WriteMarketDefinitions',true);
 IF clock_timestamp()>=deadline THEN RAISE EXCEPTION 'vol_surface_definition_denied' USING ERRCODE='42501'; END IF;
 RETURN v_outcome;
EXCEPTION WHEN invalid_text_representation OR numeric_value_out_of_range THEN
 RAISE EXCEPTION 'vol_surface_definition';
END$$;

-- 3. Surgically update the remaining 11 guarded helpers to admit smile_svi_raw_v1, echo arbitragePolicy,
--    enforce refuse-policy clean receipts on write & pricing reads, and validate SVI 5-parameter shock bounds.
DO $patch$
DECLARE
  spec record;
  body text;
  hits integer;
BEGIN
  FOR spec IN SELECT * FROM (VALUES
    (
      'vol_surface_key_model',
      'trading.vol_surface_key(jsonb,date,text)'::regprocedure,
      $old$IF model IS DISTINCT FROM 'smile_quadratic_log_moneyness_v1' THEN RAISE EXCEPTION 'vol_model_unknown' USING ERRCODE='P0001';END IF;$old$,
      $new$IF model IS NULL OR model NOT IN('smile_quadratic_log_moneyness_v1','smile_svi_raw_v1') THEN RAISE EXCEPTION 'vol_model_unknown' USING ERRCODE='P0001';END IF;$new$,
      1
    ),
    (
      'read_vol_surface_definitions_policy',
      'security.read_vol_surface_definitions(uuid,uuid)'::regprocedure,
      $old$'model',v.model_id,'solverPolicy',v.solver_policy,'transportWingRule',v.transport_wing_rule,$old$,
      $new$'model',v.model_id,'solverPolicy',v.solver_policy,'transportWingRule',v.transport_wing_rule,'arbitragePolicy',v.arbitrage_policy,$new$,
      1
    ),
    (
      'vol_surface_binding_document_policy',
      'market_data.vol_surface_binding_document(market_data.vol_surface_bindings,timestamp with time zone)'::regprocedure,
      $old$'model',v.model_id,'solverPolicy',v.solver_policy,'transportWingRule',v.transport_wing_rule)$old$,
      $new$'model',v.model_id,'solverPolicy',v.solver_policy,'transportWingRule',v.transport_wing_rule,'arbitragePolicy',v.arbitrage_policy)$new$,
      1
    ),
    (
      'record_vol_surface_binding_policy',
      'security.record_vol_surface_binding(uuid,uuid,timestamp with time zone,jsonb)'::regprocedure,
      $old$def_doc=jsonb_build_object('id',v.definition_id,'version',v.version,'code',d.code,'name',v.name,'model',v.model_id,'solverPolicy',v.solver_policy,'transportWingRule',v.transport_wing_rule);$old$,
      $new$def_doc=jsonb_build_object('id',v.definition_id,'version',v.version,'code',d.code,'name',v.name,'model',v.model_id,'solverPolicy',v.solver_policy,'transportWingRule',v.transport_wing_rule,'arbitragePolicy',v.arbitrage_policy);$new$,
      1
    ),
    (
      'read_bound_vol_surface_refuse',
      'security.read_bound_vol_surface(uuid,uuid,jsonb,date,uuid,timestamp with time zone,uuid[],uuid,integer)'::regprocedure,
      $old$IF FOUND THEN
  pins_match=NOT EXISTS($old$,
      $new$IF FOUND THEN
  IF sdef.arbitrage_policy='refuse'
   AND (jsonb_typeof(head.content->'arbitrage')='object'
    AND head.content#>>'{arbitrage,policy}'='refuse'
    AND head.content#>>'{arbitrage,status}'='clean'
    AND jsonb_typeof(head.content#>'{arbitrage,violationCount}')='number'
    AND head.content#>>'{arbitrage,violationCount}'='0'
    AND jsonb_typeof(head.content#>'{arbitrage,violations}')='array'
    AND jsonb_array_length(head.content#>'{arbitrage,violations}')=0) IS NOT TRUE
  THEN RAISE EXCEPTION 'vol_surface_arbitrage_refused' USING ERRCODE='P0001'; END IF;
  pins_match=NOT EXISTS($new$,
      1
    ),
    (
      'read_bound_vol_surface_policy',
      'security.read_bound_vol_surface(uuid,uuid,jsonb,date,uuid,timestamp with time zone,uuid[],uuid,integer)'::regprocedure,
      $old$'transportWingRule',sdef.transport_wing_rule,
   'surfaceDefinition',(SELECT jsonb_build_object('id',v.definition_id,'version',v.version,'code',d.code,'name',v.name,'transportWingRule',v.transport_wing_rule)$old$,
      $new$'transportWingRule',sdef.transport_wing_rule,'arbitragePolicy',sdef.arbitrage_policy,
   'surfaceDefinition',(SELECT jsonb_build_object('id',v.definition_id,'version',v.version,'code',d.code,'name',v.name,'transportWingRule',v.transport_wing_rule,'arbitragePolicy',v.arbitrage_policy)$new$,
      1
    ),
    (
      'read_vol_surface_fit_definition_policy',
      'risk.read_vol_surface_fit_definition(uuid,uuid)'::regprocedure,
      $old$'model',v.model_id,'solverPolicy',v.solver_policy,'transportWingRule',v.transport_wing_rule,$old$,
      $new$'model',v.model_id,'solverPolicy',v.solver_policy,'transportWingRule',v.transport_wing_rule,'arbitragePolicy',v.arbitrage_policy,$new$,
      1
    ),
    (
      'record_vol_surface_revision_arbitrage',
      'trading.record_vol_surface_revision(uuid,uuid,uuid,jsonb,date,text,text,uuid,uuid,timestamp with time zone,uuid[],jsonb,text,uuid,integer,uuid)'::regprocedure,
      $old$PERFORM pg_advisory_xact_lock(730849102);$old$,
      $new$IF sdef.arbitrage_policy='refuse'
  AND (jsonb_typeof(surface->'arbitrage')='object'
   AND surface#>>'{arbitrage,policy}'='refuse'
   AND surface#>>'{arbitrage,status}'='clean'
   AND jsonb_typeof(surface#>'{arbitrage,violationCount}')='number'
   AND surface#>>'{arbitrage,violationCount}'='0'
   AND jsonb_typeof(surface#>'{arbitrage,violations}')='array'
   AND jsonb_array_length(surface#>'{arbitrage,violations}')=0) IS NOT TRUE
 THEN RAISE EXCEPTION 'vol_surface_arbitrage_refused' USING ERRCODE='P0001'; END IF;
 IF sdef.arbitrage_policy='report'
  AND (jsonb_typeof(surface->'arbitrage')='object'
   AND surface#>>'{arbitrage,policy}'='report'
   AND jsonb_typeof(surface#>'{arbitrage,violationCount}')='number'
   AND jsonb_typeof(surface#>'{arbitrage,violations}')='array'
   AND surface#>>'{arbitrage,violationCount}' ~ '^[0-9]+$'
   AND surface#>>'{arbitrage,violationCount}'=jsonb_array_length(surface#>'{arbitrage,violations}')::text
   AND ((surface#>>'{arbitrage,status}'='clean' AND jsonb_array_length(surface#>'{arbitrage,violations}')=0)
    OR (surface#>>'{arbitrage,status}'='violations_reported' AND jsonb_array_length(surface#>'{arbitrage,violations}')>0))) IS NOT TRUE
 THEN RAISE EXCEPTION 'vol_surface_input' USING ERRCODE='P0001'; END IF;
 PERFORM pg_advisory_xact_lock(730849102);$new$,
      1
    ),
    (
      'read_vol_surface_policy',
      'security.read_vol_surface(uuid,uuid,jsonb,date,text,uuid,timestamp with time zone,uuid[],uuid,integer)'::regprocedure,
      $old$(SELECT jsonb_build_object('id',v.definition_id,'version',v.version,'code',d.code,'name',v.name,'transportWingRule',v.transport_wing_rule)$old$,
      $new$(SELECT jsonb_build_object('id',v.definition_id,'version',v.version,'code',d.code,'name',v.name,'transportWingRule',v.transport_wing_rule,'arbitragePolicy',v.arbitrage_policy)$new$,
      1
    ),
    (
      'vol_surface_library_model',
      'security.vol_surface_library(uuid,uuid,uuid,uuid,text,text,uuid,timestamp with time zone,uuid[],integer,integer,uuid,integer)'::regprocedure,
      $old$IF model IS DISTINCT FROM 'smile_quadratic_log_moneyness_v1' THEN RAISE EXCEPTION 'vol_model_unknown' USING ERRCODE='P0001'; END IF;$old$,
      $new$IF model IS NULL OR model NOT IN('smile_quadratic_log_moneyness_v1','smile_svi_raw_v1') THEN RAISE EXCEPTION 'vol_model_unknown' USING ERRCODE='P0001'; END IF;$new$,
      1
    ),
    (
      'vol_surface_library_policy',
      'security.vol_surface_library(uuid,uuid,uuid,uuid,text,text,uuid,timestamp with time zone,uuid[],integer,integer,uuid,integer)'::regprocedure,
      $old$(SELECT jsonb_build_object('id',v.definition_id,'version',v.version,'code',d.code,'name',v.name,'transportWingRule',v.transport_wing_rule)$old$,
      $new$(SELECT jsonb_build_object('id',v.definition_id,'version',v.version,'code',d.code,'name',v.name,'transportWingRule',v.transport_wing_rule,'arbitragePolicy',v.arbitrage_policy)$new$,
      1
    ),
    (
      'retain_vol_surfaces_arbitrage_refuse',
      'risk.retain_vol_surfaces()'::regprocedure,
      $old$IF NOT FOUND THEN RAISE EXCEPTION 'vol_surface_missing'; END IF;$old$,
      $new$IF NOT FOUND THEN RAISE EXCEPTION 'vol_surface_missing'; END IF;
   IF sdef.arbitrage_policy='refuse'
    AND (jsonb_typeof(surf.content->'arbitrage')='object'
     AND surf.content#>>'{arbitrage,policy}'='refuse'
     AND surf.content#>>'{arbitrage,status}'='clean'
     AND jsonb_typeof(surf.content#>'{arbitrage,violationCount}')='number'
     AND surf.content#>>'{arbitrage,violationCount}'='0'
     AND jsonb_typeof(surf.content#>'{arbitrage,violations}')='array'
     AND jsonb_array_length(surf.content#>'{arbitrage,violations}')=0) IS NOT TRUE
   THEN RAISE EXCEPTION 'vol_surface_arbitrage_refused'; END IF;$new$,
      1
    ),
    (
      'retain_vol_surfaces_svi_params',
      'risk.retain_vol_surfaces()'::regprocedure,
      $old$     IF pin_def.model_id='smile_quadratic_log_moneyness_v1' THEN
      IF vparam NOT IN('a','b','c') THEN RAISE EXCEPTION 'vol_model_param'; END IF;
      IF is_bump THEN
       IF is_joint_deriv THEN
        IF vamount<=0 OR(vparam='a' AND vamount*2>=1) OR(vparam IN('b','c') AND vamount*2>=10) THEN
         RAISE EXCEPTION 'risk_joint_input';
        END IF;
       ELSE
        IF vamount<=0 OR(vparam='a' AND vamount>=1) OR(vparam IN('b','c') AND vamount>=10) THEN
         RAISE EXCEPTION 'risk_axis_input';
        END IF;
       END IF;
      END IF;
     ELSE
      RAISE EXCEPTION 'vol_model_param';
     END IF;$old$,
      $new$     IF pin_def.model_id='smile_quadratic_log_moneyness_v1' THEN
      IF vparam NOT IN('a','b','c') THEN RAISE EXCEPTION 'vol_model_param'; END IF;
      IF is_bump THEN
       IF is_joint_deriv THEN
        IF vamount<=0 OR(vparam='a' AND vamount*2>=1) OR(vparam IN('b','c') AND vamount*2>=10) THEN
         RAISE EXCEPTION 'risk_joint_input';
        END IF;
       ELSE
        IF vamount<=0 OR(vparam='a' AND vamount>=1) OR(vparam IN('b','c') AND vamount>=10) THEN
         RAISE EXCEPTION 'risk_axis_input';
        END IF;
       END IF;
      END IF;
     ELSIF pin_def.model_id='smile_svi_raw_v1' THEN
      IF vparam NOT IN('a','b','rho','m','sigma') THEN RAISE EXCEPTION 'vol_model_param'; END IF;
      IF is_bump THEN
       IF is_joint_deriv THEN
        IF vamount<=0 OR(vparam IN('a','rho') AND vamount*2>=1) OR(vparam='b' AND vamount*2>=2) OR(vparam IN('m','sigma') AND vamount*2>=5) THEN
         RAISE EXCEPTION 'risk_joint_input';
        END IF;
       ELSE
        IF vamount<=0 OR(vparam IN('a','rho') AND vamount>=1) OR(vparam='b' AND vamount>=2) OR(vparam IN('m','sigma') AND vamount>=5) THEN
         RAISE EXCEPTION 'risk_axis_input';
        END IF;
       END IF;
      END IF;
     ELSE
      RAISE EXCEPTION 'vol_model_param';
     END IF;$new$,
      1
    ),
    (
      'read_job_vol_surfaces_arbitrage_refuse',
      'risk.read_job_vol_surfaces(uuid,uuid)'::regprocedure,
      $old$  IF (policy='vol_surface_bound_v1' OR req_solver IS NOT NULL) AND req_solver IS DISTINCT FROM v.solver_policy THEN
   RAISE EXCEPTION 'vol_surface_solver_policy';
  END IF;$old$,
      $new$  IF (policy='vol_surface_bound_v1' OR req_solver IS NOT NULL) AND req_solver IS DISTINCT FROM v.solver_policy THEN
   RAISE EXCEPTION 'vol_surface_solver_policy';
  END IF;
  IF v.arbitrage_policy='refuse'
   AND (jsonb_typeof(r.content->'arbitrage')='object'
    AND r.content#>>'{arbitrage,policy}'='refuse'
    AND r.content#>>'{arbitrage,status}'='clean'
    AND jsonb_typeof(r.content#>'{arbitrage,violationCount}')='number'
    AND r.content#>>'{arbitrage,violationCount}'='0'
    AND jsonb_typeof(r.content#>'{arbitrage,violations}')='array'
    AND jsonb_array_length(r.content#>'{arbitrage,violations}')=0) IS NOT TRUE
  THEN RAISE EXCEPTION 'vol_surface_arbitrage_refused'; END IF;$new$,
      1
    ),
    (
      'read_job_vol_surfaces_policy',
      'risk.read_job_vol_surfaces(uuid,uuid)'::regprocedure,
      $old$'model',v.model_id,'solverPolicy',r.solver_policy,'transportWingRule',v.transport_wing_rule,$old$,
      $new$'model',v.model_id,'solverPolicy',r.solver_policy,'transportWingRule',v.transport_wing_rule,'arbitragePolicy',v.arbitrage_policy,$new$,
      1
    ),
    (
      'read_job_vol_surfaces_svi_params',
      'risk.read_job_vol_surfaces(uuid,uuid)'::regprocedure,
      $old$      IF pin_def.model_id='smile_quadratic_log_moneyness_v1' THEN
       IF vparam NOT IN('a','b','c') THEN RAISE EXCEPTION 'vol_model_param'; END IF;
       IF is_bump THEN
        IF is_joint_deriv THEN
         IF vamount<=0 OR(vparam='a' AND vamount*2>=1) OR(vparam IN('b','c') AND vamount*2>=10) THEN
          RAISE EXCEPTION 'risk_joint_input';
         END IF;
        ELSE
         IF vamount<=0 OR(vparam='a' AND vamount>=1) OR(vparam IN('b','c') AND vamount>=10) THEN
          RAISE EXCEPTION 'risk_axis_input';
         END IF;
        END IF;
       END IF;
      ELSE
       RAISE EXCEPTION 'vol_model_param';
      END IF;$old$,
      $new$      IF pin_def.model_id='smile_quadratic_log_moneyness_v1' THEN
       IF vparam NOT IN('a','b','c') THEN RAISE EXCEPTION 'vol_model_param'; END IF;
       IF is_bump THEN
        IF is_joint_deriv THEN
         IF vamount<=0 OR(vparam='a' AND vamount*2>=1) OR(vparam IN('b','c') AND vamount*2>=10) THEN
          RAISE EXCEPTION 'risk_joint_input';
         END IF;
        ELSE
         IF vamount<=0 OR(vparam='a' AND vamount>=1) OR(vparam IN('b','c') AND vamount>=10) THEN
          RAISE EXCEPTION 'risk_axis_input';
         END IF;
        END IF;
       END IF;
      ELSIF pin_def.model_id='smile_svi_raw_v1' THEN
       IF vparam NOT IN('a','b','rho','m','sigma') THEN RAISE EXCEPTION 'vol_model_param'; END IF;
       IF is_bump THEN
        IF is_joint_deriv THEN
         IF vamount<=0 OR(vparam IN('a','rho') AND vamount*2>=1) OR(vparam='b' AND vamount*2>=2) OR(vparam IN('m','sigma') AND vamount*2>=5) THEN
          RAISE EXCEPTION 'risk_joint_input';
         END IF;
        ELSE
         IF vamount<=0 OR(vparam IN('a','rho') AND vamount>=1) OR(vparam='b' AND vamount>=2) OR(vparam IN('m','sigma') AND vamount>=5) THEN
          RAISE EXCEPTION 'risk_axis_input';
         END IF;
        END IF;
       END IF;
      ELSE
       RAISE EXCEPTION 'vol_model_param';
      END IF;$new$,
      1
    )
  ) AS v(label, signature, old_text, new_text, expected_hits) LOOP
    body := pg_get_functiondef(spec.signature);
    hits := (length(body) - length(replace(body, spec.old_text, ''))) / length(spec.old_text);
    IF hits <> spec.expected_hits THEN
      RAISE EXCEPTION 'vol_surface_svi_arbitrage_upgrade: patch % expected % hit(s) in %, found %',
        spec.label, spec.expected_hits, spec.signature, hits;
    END IF;
    EXECUTE replace(body, spec.old_text, spec.new_text);
  END LOOP;
END$patch$;

COMMIT;
