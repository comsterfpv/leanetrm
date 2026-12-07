-- D559: Durable queued risk.jobs & worker pinning for FX tables (reportingFx/fxBumps and
-- fx_convert custom curves) plus PostgreSQL custom-curve persistence for fx_convert nodes.
-- Additive over 0523; zero new xid8 columns and zero conversion of existing jobs or curves.
BEGIN;
SET LOCAL lock_timeout='5s';
SET LOCAL search_path=pg_catalog;
SELECT 1 FROM security.epoch WHERE id FOR UPDATE;
SELECT pg_advisory_xact_lock(730849102);

-- 1. Predecessor guards on all replaced custom-curve and risk-run functions/constraints.
DO $guard$
DECLARE
 spec record;
 p pg_proc;
BEGIN
 FOR spec IN SELECT * FROM (VALUES
  ('market_data.guard_panel_weight()','0110a1359982300c9db9584612c53b886d81b2feb987b30129b4fd743d465dae'),
  ('market_data.guard_panel_publication()','7b306e499a53d8b5bee5bac0fcba69a38a4c45ccd2d7052929914ccf0d59d464'),
  ('market_data.guard_lookup_publication()','d21bb62012f90189055b8e0ecebe0c6e22fa389eb5f1d3085b32d673cba6c56c'),
  ('market_data.guard_splice_publication()','6b27b0f21fc81e1fd7e8295ea494e765590471af7fae34ed83db726aa4b4851d')
 ) v(signature, expected_sha) LOOP
  IF NOT EXISTS(
   SELECT 1 FROM pg_proc pr JOIN pg_namespace n ON n.oid=pr.pronamespace
   WHERE pr.oid=to_regprocedure(spec.signature)
    AND pr.proowner=n.nspowner AND pr.proacl IS NULL
    AND pr.proconfig=ARRAY['search_path=pg_catalog']
    AND encode(sha256(convert_to(pg_get_functiondef(pr.oid),'UTF8')),'hex')=spec.expected_sha
  ) THEN
   RAISE EXCEPTION 'fx_risk_jobs_upgrade: unexpected helper %', spec.signature USING ERRCODE='55000';
  END IF;
 END LOOP;

 IF NOT EXISTS(
  SELECT 1 FROM pg_constraint
  WHERE conrelid='market_data.custom_curve_nodes'::regclass
   AND conname='custom_curve_nodes_kind_check' AND convalidated
   AND encode(sha256(convert_to(pg_get_constraintdef(oid),'UTF8')),'hex')='e3b577259873438f665219bb617b2a0f219ff6d1b121230766eb3ff3b6c16a37'
 ) THEN
  RAISE EXCEPTION 'fx_risk_jobs_upgrade: unexpected custom_curve_nodes_kind_check' USING ERRCODE='55000';
 END IF;

 SELECT * INTO STRICT p FROM pg_proc WHERE oid='risk.guard_run()'::regprocedure;
 IF encode(sha256(convert_to(pg_get_functiondef(p.oid),'UTF8')),'hex')<>'c2898608a278ab37b6e3aa16d06bfd9ffb9ddddcdde1f210c946735abd95c04c'
  OR p.proowner<>'openetrm_security_owner'::regrole
  OR NOT p.prosecdef
  OR p.provolatile<>'v'
  OR p.proacl::text IS DISTINCT FROM '{openetrm_security_owner=X/openetrm_security_owner}'
  OR p.proconfig IS DISTINCT FROM ARRAY['search_path=pg_catalog']
 THEN
  RAISE EXCEPTION 'fx_risk_jobs_upgrade: unexpected risk.guard_run()' USING ERRCODE='55000';
 END IF;

 SELECT * INTO STRICT p FROM pg_proc WHERE oid='market_data.recipe_price_units(uuid,uuid,integer,text,jsonb,text[])'::regprocedure;
 IF encode(sha256(convert_to(pg_get_functiondef(p.oid),'UTF8')),'hex')<>'3d30a1615c7b4bc085f8ae97b34c1a929461d5083439effcd1b1dd8442d5b2b3'
  OR p.proowner<>'openetrm_security_owner'::regrole
  OR NOT p.prosecdef
  OR p.proacl::text IS DISTINCT FROM '{openetrm_security_owner=X/openetrm_security_owner}'
  OR p.proconfig IS DISTINCT FROM ARRAY['search_path=pg_catalog']
 THEN
  RAISE EXCEPTION 'fx_risk_jobs_upgrade: unexpected market_data.recipe_price_units' USING ERRCODE='55000';
 END IF;
END$guard$;

-- 2. Admit fx_convert nodes in persisted custom curves and panel consumers.
ALTER TABLE market_data.custom_curve_nodes DROP CONSTRAINT custom_curve_nodes_kind_check;
ALTER TABLE market_data.custom_curve_nodes ADD CONSTRAINT custom_curve_nodes_kind_check
 CHECK(kind IN('source','published_source','select','weighted_contracts','weighted_panels','dates','sample','mean','lookup','splice','power_intervals','contract_observations','fx_convert','output'));

DO $patch_panels$
DECLARE
 signature text;
 body text;
 old_panel_7 constant text:='''sample'',''mean'',''published_source'',''weighted_panels'',''lookup'',''splice'',''contract_observations''';
 new_panel_7 constant text:='''sample'',''mean'',''published_source'',''weighted_panels'',''lookup'',''splice'',''contract_observations'',''fx_convert''';
 old_panel_6 constant text:='''sample'',''mean'',''published_source'',''weighted_panels'',''lookup'',''splice''';
 new_panel_6 constant text:='''sample'',''mean'',''published_source'',''weighted_panels'',''lookup'',''splice'',''fx_convert''';
BEGIN
 FOREACH signature IN ARRAY ARRAY['market_data.guard_panel_weight()','market_data.guard_panel_publication()'] LOOP
  body:=pg_get_functiondef(signature::regprocedure);
  IF (length(body)-length(replace(body,old_panel_7,'')))/length(old_panel_7)<>1 THEN
   RAISE EXCEPTION 'fx_risk_jobs_upgrade: panel type check mismatch in %', signature;
  END IF;
  EXECUTE replace(body,old_panel_7,new_panel_7);
 END LOOP;
 FOREACH signature IN ARRAY ARRAY['market_data.guard_lookup_publication()','market_data.guard_splice_publication()'] LOOP
  body:=pg_get_functiondef(signature::regprocedure);
  IF (length(body)-length(replace(body,old_panel_6,'')))/length(old_panel_6)<>1 THEN
   RAISE EXCEPTION 'fx_risk_jobs_upgrade: panel type check mismatch in %', signature;
  END IF;
  EXECUTE replace(body,old_panel_6,new_panel_6);
 END LOOP;
END$patch_panels$;

CREATE FUNCTION market_data.guard_fx_convert_publication() RETURNS trigger
LANGUAGE plpgsql SET search_path=pg_catalog AS $$
DECLARE
 node market_data.custom_curve_nodes;
 required constant text[]:=ARRAY['targetCurrency','targetQuantity','targetMultiplier','fxDateBasis','conversionPolicy'];
 allowed constant text[]:=ARRAY['targetCurrency','targetQuantity','targetMultiplier','fxSource','fxDateBasis','conversionPolicy'];
 mult numeric;
 src text;
BEGIN
 IF NEW.state<>'published' OR OLD.state<>'draft' THEN RETURN NEW; END IF;
 FOR node IN SELECT * FROM market_data.custom_curve_nodes n
  WHERE (n.catalog_id,n.curve_id,n.version,n.kind)=(NEW.catalog_id,NEW.curve_id,NEW.version,'fx_convert') LOOP
  IF NOT node.parameters ?& required OR node.parameters-allowed<>'{}'::jsonb
   OR EXISTS(SELECT 1 FROM jsonb_each(node.parameters) p WHERE jsonb_typeof(p.value)<>'string')
   OR node.parameters->>'conversionPolicy'<>'fx_and_unit_exact_conversion_v1'
   OR node.parameters->>'fxDateBasis' NOT IN('delivery_start','delivery_end','spot')
   OR node.parameters->>'targetCurrency' !~ '^[a-z0-9][a-z0-9._-]{0,63}$'
   OR node.parameters->>'targetQuantity' !~ '^[a-z0-9][a-z0-9._-]{0,63}$'
  THEN RAISE EXCEPTION 'recipe_fx_convert_policy' USING ERRCODE='P0001'; END IF;
  src:=coalesce(node.parameters->>'fxSource','');
  IF src<>'' AND src !~ '^[a-z0-9][a-z0-9._-]{0,63}(@[1-9][0-9]{0,8})?$'
  THEN RAISE EXCEPTION 'recipe_fx_convert_policy' USING ERRCODE='P0001'; END IF;
  BEGIN
   mult:=(node.parameters->>'targetMultiplier')::numeric;
  EXCEPTION WHEN invalid_text_representation OR numeric_value_out_of_range THEN
   RAISE EXCEPTION 'recipe_fx_convert_policy' USING ERRCODE='P0001';
  END;
  IF mult IS NULL OR mult IN('NaN'::numeric,'Infinity'::numeric,'-Infinity'::numeric)
   OR mult<=0 OR mult>=1e24 OR scale(mult)>18
  THEN RAISE EXCEPTION 'recipe_fx_convert_policy' USING ERRCODE='P0001'; END IF;
  IF (SELECT count(*) FROM market_data.custom_curve_edges e
       WHERE (e.catalog_id,e.curve_id,e.version,e.node_id)=(node.catalog_id,node.curve_id,node.version,node.node_id))<>1
   OR (SELECT count(*) FROM market_data.custom_curve_edges e
       JOIN market_data.custom_curve_nodes s
         ON (s.catalog_id,s.curve_id,s.version,s.node_id)=(e.catalog_id,e.curve_id,e.version,e.source_node)
       WHERE (e.catalog_id,e.curve_id,e.version,e.node_id)=(node.catalog_id,node.curve_id,node.version,node.node_id)
        AND e.port='values'
        AND s.kind IN('sample','mean','published_source','weighted_panels','lookup','splice','contract_observations','fx_convert'))<>1
  THEN RAISE EXCEPTION 'recipe_fx_convert_inputs' USING ERRCODE='P0001'; END IF;
 END LOOP;
 RETURN NEW;
END$$;
CREATE TRIGGER fx_convert_publication BEFORE UPDATE OF state ON market_data.custom_curve_versions
 FOR EACH ROW EXECUTE FUNCTION market_data.guard_fx_convert_publication();

CREATE OR REPLACE FUNCTION market_data.recipe_price_units(catalog uuid,curve uuid,selected_version integer,selected_node text,
 units jsonb DEFAULT '{}'::jsonb,active text[] DEFAULT '{}'::text[]) RETURNS jsonb
 LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE node market_data.custom_curve_nodes;source market_data.custom_curve_node_sources;
 imported market_data.custom_curve_node_published_sources;edge record;unit jsonb;child jsonb;key text;
 inputs jsonb='{}'::jsonb;stack text[];address text[];ready boolean;cells jsonb;entry record;part jsonb;first_unit jsonb;selected_unit jsonb;position integer=0;
BEGIN
 stack=ARRAY[catalog::text||':'||curve::text||':'||selected_version::text||':'||selected_node];
 WHILE cardinality(stack)>0 LOOP
 key=stack[cardinality(stack)];stack=stack[1:cardinality(stack)-1];
 ready=left(key,1)='~';IF ready THEN key=substring(key FROM 2);END IF;
 IF units ? key THEN CONTINUE;END IF;
 address=string_to_array(key,':');catalog=address[1]::uuid;curve=address[2]::uuid;selected_version=address[3]::integer;selected_node=address[4];
 SELECT * INTO STRICT node FROM market_data.custom_curve_nodes n
  WHERE(n.catalog_id,n.curve_id,n.version,n.node_id)=(catalog,curve,selected_version,selected_node);
 IF NOT ready THEN
  IF key=ANY(active) OR cardinality(active)>=2048 OR (SELECT count(*) FROM jsonb_object_keys(units))>=16384 THEN RAISE EXCEPTION 'recipe_units';END IF;
  active=array_append(active,key);stack=array_append(stack,'~'||key);
  IF node.kind='published_source' THEN
   SELECT * INTO STRICT imported FROM market_data.custom_curve_node_published_sources s
    WHERE(s.catalog_id,s.curve_id,s.version,s.node_id)=(catalog,curve,selected_version,selected_node);
   stack=array_append(stack,imported.source_catalog_id::text||':'||imported.source_curve_id::text||':'||imported.source_version::text||':'||imported.source_output_node);
  ELSE
   FOR edge IN SELECT source_node FROM market_data.custom_curve_edges e WHERE(e.catalog_id,e.curve_id,e.version,e.node_id)=(catalog,curve,selected_version,selected_node) ORDER BY port LOOP
    stack=array_append(stack,catalog::text||':'||curve::text||':'||selected_version::text||':'||edge.source_node);
   END LOOP;
  END IF;
  CONTINUE;
 END IF;
 IF active[cardinality(active)] IS DISTINCT FROM key THEN RAISE EXCEPTION 'recipe_units';END IF;
 active=active[1:cardinality(active)-1];unit=NULL;inputs='{}'::jsonb;position=0;
 IF node.kind='source' THEN
  SELECT * INTO STRICT source FROM market_data.custom_curve_node_sources s
   WHERE(s.catalog_id,s.curve_id,s.version,s.node_id)=(catalog,curve,selected_version,selected_node);
  IF NOT security.custom_curve_source_visible(source.source_catalog_id,source.source_revision_id) THEN RAISE EXCEPTION 'No current exact source access' USING ERRCODE='42501';END IF;
  SELECT jsonb_build_array(q.catalog_id,q.revision_id,q.currency_code,q.quantity_code,q.multiplier) INTO STRICT unit
   FROM market_data.curves c JOIN ref_data.quote_specifications q
    ON(q.catalog_id,q.revision_id,q.code)=(c.reference_catalog_id,c.reference_revision_id,c.quote_code)
   WHERE(c.catalog_id,c.revision_id,c.code)=(source.source_catalog_id,source.source_revision_id,source.source_curve_code);
  unit=jsonb_build_object('uniform',unit);
 ELSIF node.kind='published_source' THEN
  SELECT * INTO STRICT imported FROM market_data.custom_curve_node_published_sources s
   WHERE(s.catalog_id,s.curve_id,s.version,s.node_id)=(catalog,curve,selected_version,selected_node);
  IF NOT EXISTS(SELECT 1 FROM market_data.custom_curve_versions v WHERE(v.catalog_id,v.curve_id,v.version,v.output_node,v.state)=
   (imported.source_catalog_id,imported.source_curve_id,imported.source_version,imported.source_output_node,'published')) THEN RAISE EXCEPTION 'recipe_units';END IF;
  unit=units->(imported.source_catalog_id::text||':'||imported.source_curve_id::text||':'||imported.source_version::text||':'||imported.source_output_node);
 ELSIF node.kind='dates' THEN unit='null'::jsonb;
 ELSIF node.kind IN('select','weighted_contracts','sample','mean','lookup','splice','weighted_panels','power_intervals','contract_observations','fx_convert','output') THEN
  FOR edge IN SELECT * FROM market_data.custom_curve_edges e WHERE(e.catalog_id,e.curve_id,e.version,e.node_id)=(catalog,curve,selected_version,selected_node) ORDER BY port LOOP
   child=units->(catalog::text||':'||curve::text||':'||selected_version::text||':'||edge.source_node);
   IF edge.port='dates' AND node.kind IN('sample','lookup') THEN
    IF child IS DISTINCT FROM 'null'::jsonb THEN RAISE EXCEPTION 'recipe_units';END IF;
    CONTINUE;
   END IF;
   IF child IS NULL OR child='null'::jsonb THEN RAISE EXCEPTION 'recipe_units';END IF;
   inputs=inputs||jsonb_build_object(edge.port,child);
  END LOOP;
  IF inputs='{}'::jsonb THEN RAISE EXCEPTION 'recipe_units';END IF;
  IF node.kind='weighted_contracts' THEN
   cells='[]'::jsonb;
   FOR entry IN SELECT w.output_position,min(k.delivery_from) first_day,max(k.delivery_to) last_day,
     jsonb_agg(DISTINCT (units->(catalog::text||':'||curve::text||':'||selected_version::text||':'||w.source_node))->'uniform') kinds
    FROM market_data.custom_curve_contract_weights w JOIN market_data.contracts k
     ON(k.catalog_id,k.revision_id,k.id)=(w.source_catalog_id,w.source_revision_id,w.contract_id)
    WHERE(w.catalog_id,w.curve_id,w.version,w.node_id)=(catalog,curve,selected_version,selected_node)
    GROUP BY w.output_position ORDER BY w.output_position LOOP
    IF jsonb_array_length(entry.kinds)<>1 OR entry.kinds->0='null'::jsonb THEN RAISE EXCEPTION 'recipe_units';END IF;
    cells=cells||jsonb_build_array(jsonb_build_object('position',entry.output_position,'from',entry.first_day,'to',entry.last_day,'unit',entry.kinds->0));
   END LOOP;
   IF cells='[]'::jsonb THEN RAISE EXCEPTION 'recipe_units';END IF;
   unit=jsonb_build_object('cells',cells);
  ELSIF node.kind='weighted_panels' THEN
   cells='[]'::jsonb;
   FOR entry IN SELECT DISTINCT c->>'from' first_day,c->>'to' last_day
    FROM jsonb_each(inputs) i CROSS JOIN LATERAL jsonb_array_elements(coalesce(i.value->'cells','[]'::jsonb)) c ORDER BY 1,2 LOOP
    first_unit=NULL;
    FOR part IN SELECT value FROM jsonb_each(inputs) LOOP
     IF part ? 'uniform' THEN selected_unit=part->'uniform';
     ELSE
      SELECT jsonb_agg(DISTINCT c->'unit') INTO child FROM jsonb_array_elements(part->'cells') c WHERE(c->>'from',c->>'to')=(entry.first_day,entry.last_day);
      IF child IS NULL OR jsonb_array_length(child)<>1 THEN RAISE EXCEPTION 'recipe_units';END IF;
      selected_unit=child->0;
     END IF;
     IF first_unit IS NOT NULL AND first_unit<>selected_unit THEN RAISE EXCEPTION 'recipe_units';END IF;
     first_unit=selected_unit;
    END LOOP;
    position=position+1;cells=cells||jsonb_build_array(jsonb_build_object('position',position,'from',entry.first_day,'to',entry.last_day,'unit',first_unit));
   END LOOP;
   IF cells<>'[]'::jsonb THEN unit=jsonb_build_object('cells',cells);
   ELSE
    SELECT jsonb_agg(DISTINCT value->'uniform') INTO child FROM jsonb_each(inputs);
    IF jsonb_array_length(child)<>1 THEN RAISE EXCEPTION 'recipe_units';END IF;
    unit=jsonb_build_object('uniform',child->0);
   END IF;
  ELSIF node.kind IN('lookup','splice','power_intervals') OR node.kind='mean' AND node.parameters->>'axis'='contracts' THEN
   SELECT jsonb_agg(DISTINCT u) INTO child FROM jsonb_each(inputs) i
    CROSS JOIN LATERAL (
     SELECT i.value->'uniform' u WHERE i.value ? 'uniform'
     UNION ALL SELECT c->'unit' FROM jsonb_array_elements(coalesce(i.value->'cells','[]'::jsonb)) c
      WHERE node.kind<>'splice' OR (c->>'from')::date<(CASE i.key WHEN 'before' THEN node.parameters->>'cutover' ELSE node.parameters->>'to' END)::date
       AND (c->>'to')::date>(CASE i.key WHEN 'before' THEN node.parameters->>'from' ELSE node.parameters->>'cutover' END)::date
    ) kinds;
   IF child IS NULL OR jsonb_array_length(child)<>1 THEN RAISE EXCEPTION 'recipe_units';END IF;
   unit=jsonb_build_object('uniform',child->0);
  ELSIF node.kind='fx_convert' THEN
   IF NOT (inputs ? 'values') OR (SELECT count(*) FROM jsonb_each(inputs))<>1 THEN RAISE EXCEPTION 'recipe_units';END IF;
   SELECT jsonb_agg(DISTINCT u) INTO child FROM (
    SELECT inputs->'values'->'uniform' u WHERE inputs->'values' ? 'uniform'
    UNION ALL SELECT c->'unit' FROM jsonb_array_elements(coalesce(inputs->'values'->'cells','[]'::jsonb)) c
   ) kinds;
   IF child IS NULL OR jsonb_array_length(child)<>1 THEN RAISE EXCEPTION 'recipe_units';END IF;
   first_unit:=child->0;
   IF NOT EXISTS(SELECT 1 FROM ref_data.currencies c WHERE(c.catalog_id,c.revision_id,c.code)=((first_unit->>0)::uuid,(first_unit->>1)::uuid,node.parameters->>'targetCurrency'))
    OR NOT EXISTS(SELECT 1 FROM ref_data.quantity_specifications q WHERE(q.catalog_id,q.revision_id,q.code)=((first_unit->>0)::uuid,(first_unit->>1)::uuid,node.parameters->>'targetQuantity'))
    OR ((first_unit->>2)<>(node.parameters->>'targetCurrency') AND coalesce(node.parameters->>'fxSource','')='')
    OR ((first_unit->>2)=(node.parameters->>'targetCurrency') AND coalesce(node.parameters->>'fxSource','')<>'')
   THEN RAISE EXCEPTION 'recipe_units';END IF;
   unit=jsonb_build_object('uniform',jsonb_build_array(
    first_unit->0,first_unit->1,node.parameters->>'targetCurrency',node.parameters->>'targetQuantity',
    trim_scale((node.parameters->>'targetMultiplier')::numeric)));
  ELSE
   IF(SELECT count(*) FROM jsonb_each(inputs))<>1 THEN RAISE EXCEPTION 'recipe_units';END IF;
   SELECT value INTO unit FROM jsonb_each(inputs);
  END IF;
 ELSE RAISE EXCEPTION 'recipe_units';END IF;
 units=units||jsonb_build_object(key,unit);
 END LOOP;
 RETURN units;
EXCEPTION WHEN no_data_found OR too_many_rows THEN RAISE EXCEPTION 'recipe_units';
END$$;
ALTER FUNCTION market_data.recipe_price_units(uuid,uuid,integer,text,jsonb,text[]) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION market_data.recipe_price_units(uuid,uuid,integer,text,jsonb,text[]) FROM PUBLIC;

-- 3. Immutable FX table pins per queued risk job (reporting_fx_v1 & custom_curve_fx_v1).
CREATE TABLE risk.job_fx_tables(
 catalog_id uuid NOT NULL,
 job_id uuid NOT NULL,
 ordinal integer NOT NULL CHECK(ordinal>0),
 purpose text NOT NULL CHECK(purpose IN('reporting_fx_v1','custom_curve_fx_v1')),
 table_id uuid NOT NULL,
 table_revision_id uuid NOT NULL,
 revision integer NOT NULL CHECK(revision>0),
 code ref_data.code NOT NULL,
 reference_catalog_id uuid NOT NULL,
 reference_revision_id uuid NOT NULL,
 PRIMARY KEY(catalog_id,job_id,ordinal),
 UNIQUE(catalog_id,job_id,purpose,table_id,revision),
 FOREIGN KEY(catalog_id,job_id) REFERENCES risk.jobs(catalog_id,id),
 FOREIGN KEY(catalog_id,table_revision_id,reference_catalog_id,reference_revision_id)
  REFERENCES market_data.fx_tables(catalog_id,id,reference_catalog_id,reference_revision_id),
 FOREIGN KEY(catalog_id,table_id,revision)
  REFERENCES market_data.fx_tables(catalog_id,table_id,revision)
);
ALTER TABLE risk.job_fx_tables OWNER TO openetrm_security_owner;
ALTER TABLE risk.job_fx_tables ENABLE ROW LEVEL SECURITY;
ALTER TABLE risk.job_fx_tables FORCE ROW LEVEL SECURITY;
REVOKE ALL ON TABLE risk.job_fx_tables FROM PUBLIC,openetrm_runtime,openetrm_risk_worker;
GRANT SELECT,INSERT ON TABLE risk.job_fx_tables TO openetrm_security_owner;
CREATE POLICY internal_content ON risk.job_fx_tables FOR ALL TO openetrm_security_owner USING(true) WITH CHECK(true);
CREATE TRIGGER immutable_job_input BEFORE UPDATE OR DELETE ON risk.job_fx_tables
 FOR EACH ROW EXECUTE FUNCTION market_data.guard_knowledge_receipt();

-- 4. Deferred constraint trigger validating reportingFx/fxBumps and pinning exact FX tables.
CREATE FUNCTION risk.retain_fx_tables() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE
 reporting_fx jsonb:=NULLIF(NEW.request->'reportingFx','null'::jsonb);
 fx_bumps jsonb:=NULLIF(NEW.request->'fxBumps','null'::jsonb);
 pins jsonb:=NULLIF(NEW.frame->'fxTablePins','null'::jsonb);
 has_fx_bumps boolean:=false;
 cut security.operation_read_coordinates;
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
 reporting_pin_count integer:=0;
 custom_pin_count integer:=0;
 req_src record;
 src_code text;
 src_rev integer;
 matched_count integer;
 pin_keys constant text[]:=ARRAY['code','purpose','referenceCatalogId','referenceRevisionId','revision','tableId','tableRevisionId'];
BEGIN
 IF NEW.request->>'convention' IS DISTINCT FROM 'portfolio_instrument_repricing_v1' THEN
  IF reporting_fx IS NOT NULL OR fx_bumps IS NOT NULL OR pins IS NOT NULL THEN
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

 IF reporting_fx IS NOT NULL OR has_fx_bumps THEN
  IF NULLIF(NEW.request->'joint','null'::jsonb) IS NOT NULL
   OR NULLIF(NEW.request->'parametric','null'::jsonb) IS NOT NULL
   OR NULLIF(NEW.request->'historical','null'::jsonb) IS NOT NULL
   OR NULLIF(NEW.request->'monteCarlo','null'::jsonb) IS NOT NULL
   OR NULLIF(NEW.request->'economic','null'::jsonb) IS NOT NULL
  THEN RAISE EXCEPTION 'fx_risk_mode_unsupported'; END IF;
 END IF;

 IF has_fx_bumps AND reporting_fx IS NULL THEN
  RAISE EXCEPTION 'fx_risk_input';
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
    OR pin->>'purpose' NOT IN('reporting_fx_v1','custom_curve_fx_v1')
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
   ELSE
    custom_pin_count:=custom_pin_count+1;
   END IF;
  END LOOP;
 END IF;

 -- Exact reporting FX pin check.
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
 ELSIF reporting_pin_count<>0 THEN
  RAISE EXCEPTION 'risk_job_input';
 END IF;

 -- Exact custom-curve fx_convert table pin coverage (transitive published_source closure).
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
CREATE CONSTRAINT TRIGGER retained_fx_tables AFTER INSERT ON risk.jobs
 DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION risk.retain_fx_tables();

-- 5. Attempt-fenced worker reader returning exact pinned FX tables + entries.
CREATE FUNCTION risk.read_job_fx_tables(job_id uuid, token uuid) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET TimeZone='UTC' AS $$
DECLARE
 job risk.jobs;
 cut security.operation_read_coordinates;
 rec record;
 tbl market_data.fx_tables;
 known timestamptz;
 rr_state text;
 reporting_fx jsonb;
 reporting_count integer:=0;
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
 IF (reporting_fx IS NOT NULL AND reporting_count<>1) OR (reporting_fx IS NULL AND reporting_count<>0) THEN
  RAISE EXCEPTION 'risk_job_input';
 END IF;
 RETURN result;
END$$;
ALTER FUNCTION risk.read_job_fx_tables(uuid,uuid) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION risk.read_job_fx_tables(uuid,uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION risk.read_job_fx_tables(uuid,uuid) TO openetrm_risk_worker;

-- 6. Extend risk.guard_run() to enforce consistent reportingFx, fxBumps and fxTablePins across multipart runs.
CREATE OR REPLACE FUNCTION risk.guard_run()
 RETURNS trigger
 LANGUAGE plpgsql
 SECURITY DEFINER
 SET search_path TO 'pg_catalog'
AS $function$
DECLARE run jsonb=NEW.frame->'run';
BEGIN
 IF NULLIF(NEW.request->'economic','null'::jsonb) IS NOT NULL THEN
  PERFORM risk.economic_commands(NEW.request);
  IF NEW.frame ? 'run' THEN RAISE EXCEPTION 'risk_job_run';END IF;
 ELSIF NEW.frame ? 'economicLifecycle' THEN RAISE EXCEPTION 'risk_economic_input';END IF;
 IF (jsonb_typeof(NEW.request->'joint')='object' OR jsonb_typeof(NEW.request->'historical')='object' OR jsonb_typeof(NEW.request->'monteCarlo')='object') AND NEW.frame ? 'run' THEN RAISE EXCEPTION 'risk_job_run';END IF;
 IF NOT NEW.frame ? 'run' THEN RETURN NEW;END IF;
 IF jsonb_typeof(run) IS DISTINCT FROM 'object'
  OR(SELECT array_agg(key ORDER BY key) FROM jsonb_object_keys(run) key) IS DISTINCT FROM ARRAY['id','part','parts']
  OR jsonb_typeof(run->'id') IS DISTINCT FROM 'string' OR run->>'id'!~'^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
  OR jsonb_typeof(run->'part') IS DISTINCT FROM 'number' OR jsonb_typeof(run->'parts') IS DISTINCT FROM 'number'
  OR run->>'part'!~'^[1-9][0-9]{0,2}$' OR run->>'parts'!~'^[1-9][0-9]{0,2}$'
  OR(run->>'part')::integer>(run->>'parts')::integer OR(run->>'parts')::integer>256
 THEN RAISE EXCEPTION 'risk_job_run';END IF;
 -- The parts of one run are admitted one at a time, so that two sent at once are checked against each other.
 PERFORM pg_advisory_xact_lock(hashtextextended(NEW.tenant_id::text||NEW.workspace_id::text||NEW.actor_id::text||(run->>'id'),730849137));
 IF EXISTS(SELECT 1 FROM risk.jobs j WHERE(j.tenant_id,j.workspace_id,j.actor_id)=(NEW.tenant_id,NEW.workspace_id,NEW.actor_id)
  AND j.frame ? 'run' AND j.frame#>>'{run,id}'=run->>'id'
  AND(j.catalog_id<>NEW.catalog_id OR j.context_id<>NEW.context_id OR j.frame->>'id' IS DISTINCT FROM NEW.frame->>'id'
   OR j.frame->'scope' IS DISTINCT FROM NEW.frame->'scope'
   OR j.frame->'priceSettingsAdmission' IS DISTINCT FROM NEW.frame->'priceSettingsAdmission'
   OR NULLIF(j.request->'reportingFx','null'::jsonb) IS DISTINCT FROM NULLIF(NEW.request->'reportingFx','null'::jsonb)
   OR NULLIF(j.request->'fxBumps','null'::jsonb) IS DISTINCT FROM NULLIF(NEW.request->'fxBumps','null'::jsonb)
   OR NULLIF(j.frame->'fxTablePins','null'::jsonb) IS DISTINCT FROM NULLIF(NEW.frame->'fxTablePins','null'::jsonb)
   OR j.frame#>'{run,parts}'<>run->'parts' OR j.frame#>'{run,part}'=run->'part'))
 THEN RAISE EXCEPTION 'risk_job_run';END IF;
 RETURN NEW;
END$function$;
ALTER FUNCTION risk.guard_run() OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION risk.guard_run() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION risk.guard_run() TO openetrm_security_owner;

COMMIT;
