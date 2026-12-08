-- D562: Panel-scoped assistant prompt governance and canonical composite page_report cutover (turns_v24).
-- Retires string-patched assistant.is_prompt_page(text) and single-row assistant.turn_prompt_pins in favor of the
-- relational catalog table assistant.prompt_panel_scopes(panel_kind, module_code) and unified multi-scope
-- assistant.turn_instruction_pins(turn_id, scope). Adopts the canonical composite page_report shape
-- ({"panels":[...],"focusedPanelId":"..."}, 1..6 mounted panels, <= 12,288 bytes) with an explicit 18,000-character
-- combined panel-prompt budget enforced at admission. Collapses superseded start_turn wrapper layers into one
-- assistant.start_turn(uuid, bytea) returning panelPrompts keyed by panelKind. Refuses upgrade while any earlier-runtime
-- turn is unfinished (D541); finished turns of earlier runtime sets remain as recorded.
BEGIN;
SET LOCAL lock_timeout='5s';
SET LOCAL statement_timeout='15s';
SET LOCAL search_path=pg_catalog;
SELECT 1 FROM security.epoch WHERE id=true FOR UPDATE;
SELECT pg_advisory_xact_lock(730849102);

DO $guard$DECLARE expected jsonb;helper pg_proc;actual_acl jsonb;expected_acl jsonb;BEGIN
 FOR expected IN SELECT value FROM jsonb_array_elements($assistant_helpers$
[
 {"signature":"assistant.is_prompt_page(text)","definition":"d04a84942afe7304e1611dddf60154249e2ff119d109f2d1211db9650a1d58a3","owner":"openetrm_security_owner","config":["search_path=pg_catalog"],"strict":false,"definer":false,"parallel":"u","leakproof":false,"volatility":"i","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.is_prompt_scope(text)","definition":"aeac0242020cfa4114cb7f26b350d732310efff2c28635fc2f06393765b37b55","owner":"openetrm_security_owner","config":["search_path=pg_catalog"],"strict":false,"definer":false,"parallel":"u","leakproof":false,"volatility":"s","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.is_setting_scope(text)","definition":"85dae311a8fe698a87749ef4beb3161b9fbc163a8c03788dd4ff1b5e4dd5377a","owner":"openetrm_security_owner","config":["search_path=pg_catalog"],"strict":false,"definer":false,"parallel":"u","leakproof":false,"volatility":"s","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.pin_page_prompt()","definition":"7403aabcf9732e36ce0b7fa21212311f0d110fda5f8269a9eebdcf38d4bebc0e","owner":"openetrm_security_owner","config":["search_path=pg_catalog"],"strict":false,"definer":true,"parallel":"u","leakproof":false,"volatility":"v","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.pin_installation_instructions()","definition":"30a5819a04ca48ad89d9fb1a59697362f190a8e55f1e16cbf4bcc560d609b8bf","owner":"openetrm_security_owner","config":["search_path=pg_catalog"],"strict":false,"definer":true,"parallel":"u","leakproof":false,"volatility":"v","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.start_turn_without_page_prompt(uuid,bytea)","definition":"4c95a7ed8583c115e8495c0c080d267cbac57af49886a268dd53bbbcdc41eac6","owner":"openetrm_security_owner","config":["search_path=pg_catalog","TimeZone=UTC"],"strict":false,"definer":true,"parallel":"u","leakproof":false,"volatility":"v","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.start_turn_with_page_prompt(uuid,bytea)","definition":"202be1e57dd67162cad6e1c1306c074e6c324dedd96e1e75991cf51907872715","owner":"openetrm_security_owner","config":["search_path=pg_catalog"],"strict":false,"definer":true,"parallel":"u","leakproof":false,"volatility":"v","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.start_turn_without_page_settings(uuid,bytea)","definition":"764a261d67507f61f523848655ce095286b83d797c322be548107169c766af24","owner":"openetrm_security_owner","config":["search_path=pg_catalog"],"strict":false,"definer":true,"parallel":"u","leakproof":false,"volatility":"v","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.start_turn(uuid,bytea)","definition":"bda2ab71ae0dc401f9cc63584b5f41c5fa536a1a011845526036ec0743cdf233","owner":"openetrm_security_owner","config":["search_path=pg_catalog"],"strict":false,"definer":true,"parallel":"u","leakproof":false,"volatility":"v","acl":["openetrm_runtime=X/openetrm_security_owner","openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.ask_turn_core(uuid,text,uuid,uuid,integer,text,jsonb,uuid,text,uuid,uuid,text,text,timestamp with time zone,text,bigint,text,integer,integer,integer)","definition":"887b1afb68185a7ed6e11279455578265e94b25e8303db5bd9526554e97ebabf","owner":"openetrm_security_owner","config":["search_path=pg_catalog","TimeZone=UTC"],"strict":false,"definer":true,"parallel":"u","leakproof":false,"volatility":"v","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.pin_market_turn(uuid,bytea,date,jsonb)","definition":"de50ea21e53ab3901cdf2db4b14cc994c708317136690448007cef26788a4520","owner":"openetrm_security_owner","config":["search_path=pg_catalog","TimeZone=UTC"],"strict":false,"definer":true,"parallel":"u","leakproof":false,"volatility":"v","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.pin_turn(uuid,bytea,date,jsonb)","definition":"82ea6371dcbd377cb588ae1860d2830a54596fc2b90b3ed2c0701def79b68d3a","owner":"openetrm_security_owner","config":["search_path=pg_catalog"],"strict":false,"definer":true,"parallel":"u","leakproof":false,"volatility":"v","acl":["openetrm_runtime=X/openetrm_security_owner","openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.resolve_turn_context(uuid,bytea,date,jsonb)","definition":"d50e7fc0760251f4e420536d3c3d6477ed23711d9579df88c48e227c77a5d2ee","owner":"openetrm_security_owner","config":["search_path=pg_catalog","TimeZone=UTC"],"strict":false,"definer":true,"parallel":"u","leakproof":false,"volatility":"v","acl":["openetrm_runtime=X/openetrm_security_owner","openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.record_tool_step(uuid,bytea,text,text,jsonb,text,timestamp with time zone,jsonb,jsonb,jsonb)","definition":"3fd18ad0154a5b509653f998ac0d57951cf97396b69e9ee966cc8ca777c4c7e6","owner":"openetrm_security_owner","config":["search_path=pg_catalog"],"strict":false,"definer":true,"parallel":"u","leakproof":false,"volatility":"v","acl":["openetrm_runtime=X/openetrm_security_owner","openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.is_navigation_target(assistant.turns,jsonb)","definition":"bdf4a0cf659112e68a99d6a9aa33ed811785ad9c43251007861a03bb685ca51e","owner":"openetrm_security_owner","config":["search_path=pg_catalog"],"strict":false,"definer":false,"parallel":"u","leakproof":false,"volatility":"s","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.is_walkthrough(assistant.turns,jsonb)","definition":"34ed9b0868141397928d39f3ac8fe491b8366cbfee0cd1192babb05098837c82","owner":"openetrm_security_owner","config":["search_path=pg_catalog"],"strict":false,"definer":false,"parallel":"u","leakproof":false,"volatility":"s","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.agent_tools()","definition":"fb8ab5390896be17b4493d4832fa3d8e6b9ef3a8bd8de03359dfd046e1f710c2","owner":"openetrm_security_owner","config":["search_path=pg_catalog"],"strict":false,"definer":false,"parallel":"u","leakproof":false,"volatility":"i","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.turn_operating_limits(uuid)","definition":"50ccccdc32d687bdc033fb2e230aa4524253bf14af76e0edffa76f361f33a9a4","owner":"openetrm_security_owner","config":["search_path=pg_catalog"],"strict":false,"definer":true,"parallel":"u","leakproof":false,"volatility":"v","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.fenced_turn(uuid,bytea)","definition":"11646406f0f2eedc699b5bdf3cfa6f4fcb7dbe04b35c9a6ef17f320094b0f968","owner":"openetrm_security_owner","config":["search_path=pg_catalog"],"strict":false,"definer":false,"parallel":"u","leakproof":false,"volatility":"v","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.grant_actor(boolean)","definition":"4aaf7c789d860df03d222e891b74008dafb6aae71d01a77b17219c35621a7503","owner":"openetrm_security_owner","config":["search_path=pg_catalog"],"strict":false,"definer":false,"parallel":"u","leakproof":false,"volatility":"v","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.turn_state(assistant.turns)","definition":"35489d0d710de0be527a56da41494b1023a827dcbb305207cc4cc0ed56fb8aa9","owner":"openetrm_security_owner","config":["search_path=pg_catalog","TimeZone=UTC"],"strict":false,"definer":false,"parallel":"u","leakproof":false,"volatility":"s","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.end_turn_as(assistant.turns,text,text)","definition":"d83ac178978b9ead8b7f34d801534279104608489a7d5193a170a040d61ce3d5","owner":"openetrm_security_owner","config":["search_path=pg_catalog"],"strict":false,"definer":false,"parallel":"u","leakproof":false,"volatility":"v","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"assistant.pin_page_settings()","definition":"33151597d21e2c07aa7f0442d3d56144cbff246700e4fd634572758b6e1d809f","owner":"openetrm_security_owner","config":["search_path=pg_catalog"],"strict":false,"definer":true,"parallel":"u","leakproof":false,"volatility":"v","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"security.knowledge_from_inputs(uuid,date,timestamp with time zone,text,integer)","definition":"6d5c61e5024b3760353313cfa38cfe3b6d3b18bb3b014d8179166fa8626fd8c2","owner":"openetrm_security_owner","config":["search_path=pg_catalog"],"strict":false,"definer":true,"parallel":"u","leakproof":false,"volatility":"v","acl":["openetrm_security_owner=X/openetrm_security_owner"]},
 {"signature":"market_data.guard_knowledge_receipt()","definition":"a376e86bfb72c2f4fd49e1659c29ae0df0503c2f98c7b096a92fb11cbac5122d","owner":"@migration_owner","config":["search_path=pg_catalog"],"strict":false,"definer":false,"parallel":"u","leakproof":false,"volatility":"v","acl":["@migration_owner=X/@migration_owner"]}
]
$assistant_helpers$::jsonb) LOOP
  SELECT * INTO helper FROM pg_proc WHERE oid=to_regprocedure(expected->>'signature');
  SELECT jsonb_agg(x::text ORDER BY x::text) INTO actual_acl FROM unnest(coalesce(helper.proacl,acldefault('f',helper.proowner))) x;
  SELECT jsonb_agg(value ORDER BY value) INTO expected_acl FROM(
   SELECT replace(value,'@migration_owner',quote_ident(current_user))::aclitem::text value FROM jsonb_array_elements_text(expected->'acl')) a;
  IF helper.oid IS NULL OR encode(sha256(convert_to(pg_get_functiondef(helper.oid),'UTF8')),'hex') IS DISTINCT FROM expected->>'definition' OR
   pg_get_userbyid(helper.proowner) IS DISTINCT FROM(CASE expected->>'owner' WHEN '@migration_owner' THEN current_user ELSE expected->>'owner' END) OR
   helper.prosecdef IS DISTINCT FROM(expected->>'definer')::boolean OR helper.provolatile IS DISTINCT FROM(expected->>'volatility')::"char" OR
   helper.proisstrict IS DISTINCT FROM(expected->>'strict')::boolean OR helper.proleakproof IS DISTINCT FROM(expected->>'leakproof')::boolean OR
   helper.proparallel IS DISTINCT FROM(expected->>'parallel')::"char" OR coalesce(to_jsonb(helper.proconfig),'null'::jsonb) IS DISTINCT FROM expected->'config' OR
   actual_acl IS DISTINCT FROM expected_acl THEN RAISE EXCEPTION 'assistant_panel_scopes_upgrade: unexpected helper %',expected->>'signature';END IF;
 END LOOP;
END$guard$;

-- No turn may be admitted or change state while the upgrade decides.
LOCK TABLE assistant.turns IN SHARE MODE;
DO $turns$BEGIN
 IF EXISTS(SELECT 1 FROM assistant.turns WHERE runtime_set<>'turns_v24' AND state IN('queued','running','cancel_requested'))
 THEN RAISE EXCEPTION 'assistant_panel_scopes_upgrade: unfinished earlier-runtime turns' USING ERRCODE='55000',
  HINT='Start the installed release once and stop it: its assistant worker ends the unfinished turns of earlier worker '||
   'generations as interrupted. Then apply the migration again.';END IF;
END$turns$;

-- Relational catalog of registered panel kinds for prompt and setting scopes. Future modules insert their own rows
-- rather than string-patching a shared SQL function body.
CREATE TABLE assistant.prompt_panel_scopes(
 panel_kind text PRIMARY KEY CHECK(panel_kind ~ '^[a-z][a-z0-9_]{0,63}$' AND panel_kind<>'application'),
 module_code text NOT NULL CHECK(module_code ~ '^[a-z][a-z0-9_]{0,31}$')
);
INSERT INTO assistant.prompt_panel_scopes(panel_kind,module_code) VALUES
 ('blotter','core'),('blotter_new_future','core'),('blotter_new_option','core'),('blotter_new_swap','core'),
 ('blotter_new_trade','core'),('blotter_risk','core'),('blotter_risk_lens','core'),
 ('contract_definitions','core'),('curve_definitions','core'),('curves','core'),('custom_curves','core'),
 ('dashboard','core'),('interval_curves','core'),('interval_series','core'),('jobs','core'),
 ('lifecycle','core'),('options','core'),('parties','core'),('reference_data','core'),('risk_jobs','core'),
 ('schedules','core'),('settings_ai','core'),('users_access','core'),('vol_surface_definitions','core'),
 ('vol_surfaces','core'),
 ('blotter_iso_ftr','power'),('blotter_new_ftr','power'),('blotter_new_heat_rate_call','power'),
 ('blotter_new_ppa','power'),('blotter_new_rec','power'),
 ('blotter_operating_right','power'),('blotter_rec_forward','power'),('delivery_prices','power'),
 ('iso_auctions','power'),('iso_markets','power'),('physical_power','power'),('power_tous','power'),
 ('ppa','power'),('rec_inventory','power'),
 ('blotter_new_gas','gas'),('blotter_new_gas_storage','gas'),('blotter_new_park_loan','gas'),
 ('blotter_new_transport','gas'),('delivery_workbench_gas','gas'),('facility_activity','gas'),
 ('facility_definitions','gas'),('facility_outlook','gas'),('facility_quantities','gas'),
 ('facility_trades','gas'),('gas_setup','gas'),('physical_gas','gas'),('transport_capacity','gas'),
 ('transport_route_plans','gas'),
 ('blotter_new_crude','crude'),('crude_parcels','crude'),('crude_setup','crude'),
 ('delivery_workbench_crude','crude'),('physical_crude','crude'),
 ('blotter_new_lng','lng'),
 ('physical_operations','physical');
DO $catalog_parity$BEGIN
 IF (SELECT count(*) FROM assistant.prompt_panel_scopes)<>60
  OR EXISTS(SELECT 1 FROM assistant.prompt_panel_scopes WHERE NOT assistant.is_prompt_page(panel_kind)) THEN
  RAISE EXCEPTION 'assistant_panel_scopes_upgrade: panel catalog mismatch';
 END IF;
END$catalog_parity$;
ALTER TABLE assistant.prompt_panel_scopes OWNER TO openetrm_security_owner;
REVOKE ALL ON TABLE assistant.prompt_panel_scopes FROM PUBLIC;
ALTER TABLE assistant.prompt_panel_scopes ENABLE ROW LEVEL SECURITY;
ALTER TABLE assistant.prompt_panel_scopes FORCE ROW LEVEL SECURITY;
CREATE POLICY owner_access ON assistant.prompt_panel_scopes TO openetrm_security_owner USING(true) WITH CHECK(true);
CREATE TRIGGER immutable BEFORE UPDATE OR DELETE ON assistant.prompt_panel_scopes FOR EACH ROW EXECUTE FUNCTION market_data.guard_knowledge_receipt();

CREATE OR REPLACE FUNCTION assistant.is_prompt_scope(scope text) RETURNS boolean LANGUAGE sql STABLE SET search_path=pg_catalog AS $$
 SELECT scope='tool:search_chat_history'
  OR EXISTS(SELECT 1 FROM assistant.prompt_panel_scopes p WHERE p.panel_kind=scope)
  OR scope IN('application','provider_test:instructions','provider_test:question')
  OR scope IN(SELECT 'tool:'||code FROM assistant.agent_tools());
$$;
CREATE OR REPLACE FUNCTION assistant.is_setting_scope(scope text) RETURNS boolean LANGUAGE sql STABLE SET search_path=pg_catalog AS $$
 SELECT scope='application' OR EXISTS(SELECT 1 FROM assistant.prompt_panel_scopes p WHERE p.panel_kind=scope);
$$;

-- Replace table-scanning CHECK constraints with SECURITY DEFINER BEFORE INSERT triggers so pg_dump / pg_restore
-- loads prompt_panel_scopes data before post-data triggers activate and RLS on prompt_panel_scopes stays enforced.
ALTER TABLE assistant.page_prompt_versions DROP CONSTRAINT page_prompt_versions_scope_check;
ALTER TABLE assistant.page_setting_versions DROP CONSTRAINT page_setting_versions_scope_check;
CREATE FUNCTION assistant.guard_scope_version() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
BEGIN
 IF TG_TABLE_NAME='page_prompt_versions' AND assistant.is_prompt_scope(to_jsonb(NEW)->>'page') IS NOT TRUE THEN
  RAISE EXCEPTION 'page_prompt_versions_scope_check' USING ERRCODE='23514';
 ELSIF TG_TABLE_NAME='page_setting_versions' AND assistant.is_setting_scope(to_jsonb(NEW)->>'scope') IS NOT TRUE THEN
  RAISE EXCEPTION 'page_setting_versions_scope_check' USING ERRCODE='23514';
 END IF;
 RETURN NEW;
END$$;
ALTER FUNCTION assistant.guard_scope_version() OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION assistant.guard_scope_version() FROM PUBLIC;
CREATE TRIGGER scope_check BEFORE INSERT ON assistant.page_prompt_versions FOR EACH ROW EXECUTE FUNCTION assistant.guard_scope_version();
CREATE TRIGGER scope_check BEFORE INSERT ON assistant.page_setting_versions FOR EACH ROW EXECUTE FUNCTION assistant.guard_scope_version();

-- Pure composite page_report helpers (guarded against non-array/non-object JSONB and invalid calendar dates).
CREATE FUNCTION assistant.is_iso_date(value text) RETURNS boolean LANGUAGE plpgsql IMMUTABLE SET search_path=pg_catalog AS $$
BEGIN
 RETURN value IS NOT NULL AND value ~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$' AND to_char(value::date,'YYYY-MM-DD')=value;
EXCEPTION WHEN invalid_datetime_format OR datetime_field_overflow THEN
 RETURN false;
END$$;
CREATE FUNCTION assistant.focused_panel(report jsonb) RETURNS jsonb LANGUAGE sql IMMUTABLE SET search_path=pg_catalog AS $$
 SELECT elem FROM jsonb_array_elements(CASE WHEN jsonb_typeof(report->'panels')='array' THEN report->'panels' ELSE '[]'::jsonb END) elem
 WHERE jsonb_typeof(elem)='object' AND jsonb_typeof(report->'focusedPanelId')='string'
  AND elem->>'panelId'=report->>'focusedPanelId'
 LIMIT 1;
$$;
CREATE FUNCTION assistant.is_operational_report(report jsonb) RETURNS boolean LANGUAGE sql IMMUTABLE SET search_path=pg_catalog AS $$
 SELECT jsonb_typeof(report)='object'
  AND jsonb_typeof(report->'panels')='array'
  AND jsonb_array_length(CASE WHEN jsonb_typeof(report->'panels')='array' THEN report->'panels' ELSE '[]'::jsonb END) BETWEEN 1 AND 6
  AND NOT EXISTS(
   SELECT 1 FROM jsonb_array_elements(CASE WHEN jsonb_typeof(report->'panels')='array' THEN report->'panels' ELSE '[]'::jsonb END) p
   WHERE jsonb_typeof(p) IS DISTINCT FROM 'object'
    OR coalesce(p->>'kind','') NOT IN('users_access','settings_ai','jobs','risk_jobs','delivery_prices','interval_series')
  );
$$;
CREATE FUNCTION assistant.composite_page_report_valid(report jsonb) RETURNS boolean LANGUAGE sql STABLE SET search_path=pg_catalog AS $$
 SELECT jsonb_typeof(report)='object'
  AND octet_length(report::text)<=12288
  AND (SELECT array_agg(k ORDER BY k COLLATE "C") FROM jsonb_object_keys(CASE WHEN jsonb_typeof(report)='object' THEN report ELSE '{}'::jsonb END) k)=ARRAY['focusedPanelId','panels']
  AND jsonb_typeof(report->'panels')='array'
  AND jsonb_array_length(CASE WHEN jsonb_typeof(report->'panels')='array' THEN report->'panels' ELSE '[]'::jsonb END) BETWEEN 1 AND 6
  AND jsonb_typeof(report->'focusedPanelId')='string'
  AND report->>'focusedPanelId' ~ '^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$'
  AND NOT EXISTS(
   SELECT 1 FROM jsonb_array_elements(CASE WHEN jsonb_typeof(report->'panels')='array' THEN report->'panels' ELSE '[]'::jsonb END) p
   WHERE jsonb_typeof(p) IS DISTINCT FROM 'object'
    OR NOT(p ?& ARRAY['panelId','kind','selection'])
    OR EXISTS(SELECT 1 FROM jsonb_object_keys(CASE WHEN jsonb_typeof(p)='object' THEN p ELSE '{}'::jsonb END) k WHERE k NOT IN('panelId','kind','selection','layout','view','focus','businessDate'))
    OR jsonb_typeof(p->'panelId') IS DISTINCT FROM 'string'
    OR p->>'panelId' !~ '^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$'
    OR jsonb_typeof(p->'kind') IS DISTINCT FROM 'string'
    OR NOT EXISTS(SELECT 1 FROM assistant.prompt_panel_scopes s WHERE s.panel_kind=p->>'kind')
    OR jsonb_typeof(p->'selection') IS DISTINCT FROM 'object'
    OR (p ? 'businessDate' AND (
      p->>'kind' NOT IN('facility_quantities','physical_operations')
      OR jsonb_typeof(p->'businessDate') IS DISTINCT FROM 'string'
      OR NOT assistant.is_iso_date(p->>'businessDate')))
  )
  AND (SELECT count(*)=count(DISTINCT p->>'panelId') FROM jsonb_array_elements(CASE WHEN jsonb_typeof(report->'panels')='array' THEN report->'panels' ELSE '[]'::jsonb END) p)
  AND EXISTS(SELECT 1 FROM jsonb_array_elements(CASE WHEN jsonb_typeof(report->'panels')='array' THEN report->'panels' ELSE '[]'::jsonb END) p WHERE p->>'panelId'=report->>'focusedPanelId')
  AND (SELECT count(DISTINCT p->>'businessDate') FROM jsonb_array_elements(CASE WHEN jsonb_typeof(report->'panels')='array' THEN report->'panels' ELSE '[]'::jsonb END) p WHERE p ? 'businessDate')<=1;
$$;
DO $$DECLARE f text;BEGIN
 FOREACH f IN ARRAY ARRAY['assistant.is_iso_date(text)','assistant.focused_panel(jsonb)','assistant.is_operational_report(jsonb)','assistant.composite_page_report_valid(jsonb)'] LOOP
  EXECUTE format('ALTER FUNCTION %s OWNER TO openetrm_security_owner',f);
  EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC',f);
 END LOOP;
END$$;

-- Backfill single-page prompt pins into unified turn_instruction_pins, collapse start_turn wrapper layers, and drop
-- superseded single-page prompt storage and string-patched page allowlist (D541).
INSERT INTO assistant.turn_instruction_pins(turn_id,tenant_id,workspace_id,scope,version)
SELECT turn_id,tenant_id,workspace_id,page,version FROM assistant.turn_prompt_pins
ON CONFLICT (turn_id,scope) DO NOTHING;

CREATE OR REPLACE FUNCTION assistant.start_turn(turn uuid,token bytea) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE result jsonb:=assistant.start_turn_without_page_prompt(turn,token);
 application text;tools jsonb;panels jsonb;settings jsonb;
BEGIN
 IF result ? 'started' THEN
  SELECT v.instructions INTO application FROM assistant.turn_instruction_pins p LEFT JOIN assistant.page_prompt_versions v
   ON(v.tenant_id,v.workspace_id,v.page,v.version)=(p.tenant_id,p.workspace_id,p.scope,p.version)
   WHERE p.turn_id=turn AND p.scope='application';
  SELECT coalesce(jsonb_object_agg(substring(p.scope from 6),coalesce(v.instructions,'')),'{}'::jsonb) INTO tools
   FROM assistant.turn_instruction_pins p LEFT JOIN assistant.page_prompt_versions v
   ON(v.tenant_id,v.workspace_id,v.page,v.version)=(p.tenant_id,p.workspace_id,p.scope,p.version)
   WHERE p.turn_id=turn AND p.scope LIKE 'tool:%';
  SELECT coalesce(jsonb_object_agg(p.scope,coalesce(v.instructions,'')),'{}'::jsonb) INTO panels
   FROM assistant.turn_instruction_pins p JOIN assistant.prompt_panel_scopes s ON s.panel_kind=p.scope
   LEFT JOIN assistant.page_prompt_versions v
   ON(v.tenant_id,v.workspace_id,v.page,v.version)=(p.tenant_id,p.workspace_id,p.scope,p.version)
   WHERE p.turn_id=turn;
  SELECT coalesce(jsonb_object_agg(p.scope,v.settings),'{}'::jsonb) INTO settings
   FROM assistant.turn_page_setting_pins p JOIN assistant.page_setting_versions v
   ON(v.tenant_id,v.workspace_id,v.scope,v.version)=(p.tenant_id,p.workspace_id,p.scope,p.version)
   WHERE p.turn_id=turn;
  result:=jsonb_set(result,'{started}',(result->'started')||jsonb_build_object(
   'operatingLimits',assistant.turn_operating_limits(turn),
   'applicationPrompt',coalesce(application,''),
   'toolPrompts',tools,
   'panelPrompts',panels,
   'pageSettings',settings));
  result:=jsonb_set(result,'{started,tools}',(result->'started'->'tools')-'search_chat_history');
  IF coalesce((SELECT o.enabled FROM assistant.turn_history_options o WHERE o.turn_id=turn),false) THEN
   result:=jsonb_set(result,'{started,tools}',(result->'started'->'tools')||'["search_chat_history"]'::jsonb);
  END IF;
 END IF;
 RETURN result;
END$$;

DROP FUNCTION assistant.start_turn_without_page_settings(uuid,bytea);
DROP FUNCTION assistant.start_turn_with_page_prompt(uuid,bytea);
DROP TRIGGER page_prompt ON assistant.turns;
DROP FUNCTION assistant.pin_page_prompt();
DROP TABLE assistant.turn_prompt_pins;
DROP FUNCTION assistant.is_prompt_page(text);

-- Validate composite page_report, reject frame_id combined with operating-date/facility panels, pin application,
-- agent tools, and distinct open mounted panels (reading exact pinned PageSettings after trigger page_settings runs),
-- and enforce the explicit 18,000-character combined panel-prompt budget at admission (never silent truncation).
CREATE OR REPLACE FUNCTION assistant.pin_installation_instructions() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE panel_chars integer;
BEGIN
 IF assistant.composite_page_report_valid(NEW.page_report) IS NOT TRUE THEN RAISE EXCEPTION 'page_report_invalid';END IF;
 IF NEW.frame_id IS NOT NULL AND EXISTS(
  SELECT 1 FROM jsonb_array_elements(NEW.page_report->'panels') p
  WHERE p ? 'businessDate' OR p->>'kind'='facility_quantities'
 ) THEN RAISE EXCEPTION 'turn_input';END IF;
 INSERT INTO assistant.turn_instruction_pins
 SELECT NEW.id,NEW.tenant_id,NEW.workspace_id,s.scope,
  (SELECT max(v.version) FROM assistant.page_prompt_versions v WHERE(v.tenant_id,v.workspace_id,v.page)=(NEW.tenant_id,NEW.workspace_id,s.scope))
 FROM(
  SELECT 'application' scope
  UNION
  SELECT 'tool:'||unnest(v.tools) FROM assistant.agent_versions v WHERE(v.agent_id,v.version)=(NEW.agent_id,NEW.agent_version)
  UNION
  SELECT DISTINCT p->>'kind'
  FROM jsonb_array_elements(NEW.page_report->'panels') p
  LEFT JOIN assistant.turn_page_setting_pins tp ON tp.turn_id=NEW.id AND tp.scope=p->>'kind'
  LEFT JOIN assistant.page_setting_versions pv ON(pv.tenant_id,pv.workspace_id,pv.scope,pv.version)=(tp.tenant_id,tp.workspace_id,tp.scope,tp.version)
  LEFT JOIN assistant.turn_page_setting_pins ta ON ta.turn_id=NEW.id AND ta.scope='application'
  LEFT JOIN assistant.page_setting_versions av ON(av.tenant_id,av.workspace_id,av.scope,av.version)=(ta.tenant_id,ta.workspace_id,ta.scope,ta.version)
  WHERE coalesce(pv.settings->>'page',av.settings->>'page','allow')<>'deny'
 ) s;
 SELECT coalesce(sum(length(v.instructions)),0) INTO panel_chars
 FROM assistant.turn_instruction_pins p
 JOIN assistant.prompt_panel_scopes s ON s.panel_kind=p.scope
 JOIN assistant.page_prompt_versions v ON(v.tenant_id,v.workspace_id,v.page,v.version)=(p.tenant_id,p.workspace_id,p.scope,p.version)
 WHERE p.turn_id=NEW.id;
 IF panel_chars>18000 THEN RAISE EXCEPTION 'panel_prompt_budget_exceeded';END IF;
 RETURN NEW;
END$$;
DROP TRIGGER installation_instructions ON assistant.turns;
CREATE TRIGGER pin_turn_instructions AFTER INSERT ON assistant.turns FOR EACH ROW EXECUTE FUNCTION assistant.pin_installation_instructions();

-- Retain finished earlier-runtime turns while accepting turns_v24 and composite page_report (<= 12,288 bytes).
ALTER TABLE assistant.turns DROP CONSTRAINT turns_check3;
ALTER TABLE assistant.turns ADD CONSTRAINT turns_check3 CHECK(
 state<>ALL(ARRAY['running'::text,'completed'::text])
 OR (context_id IS NOT NULL OR runtime_set=ANY(ARRAY['turns_v22'::text,'turns_v23'::text,'turns_v24'::text]) OR knowledge_mode='operational'::text)
  AND started_at IS NOT NULL);
ALTER TABLE assistant.turns DROP CONSTRAINT turns_page_report_check;
ALTER TABLE assistant.turns ADD CONSTRAINT turns_page_report_check CHECK(jsonb_typeof(page_report)='object' AND octet_length(page_report::text)<=12288);
ALTER TABLE assistant.turns DROP CONSTRAINT turns_operational_context;
ALTER TABLE assistant.turns ADD CONSTRAINT turns_operational_context CHECK(
 knowledge_mode<>'operational' OR (frame_id IS NULL AND requested_context IS NULL AND context_id IS NULL AND pins IS NULL
  AND (runtime_set='turns_v24' AND assistant.is_operational_report(page_report)
   OR runtime_set<>'turns_v24' AND (page_report->>'page')=ANY(ARRAY['users_access'::text,'settings_ai'::text,'jobs'::text,'risk_jobs'::text,'delivery_prices'::text,'interval_series'::text]))));
ALTER TABLE assistant.turn_events DROP CONSTRAINT turn_events_payload_check;
ALTER TABLE assistant.turn_events ADD CONSTRAINT turn_events_payload_check CHECK(jsonb_typeof(payload)='object' AND octet_length(payload::text)<=32768);

-- Advance runtime set to turns_v24, composite page_report size limit, and close-pin operating-date guard across guarded helpers.
DO $runtime$DECLARE change record;definition text;BEGIN
 FOR change IN SELECT * FROM(VALUES
  ('assistant.ask_turn_core(uuid,text,uuid,uuid,integer,text,jsonb,uuid,text,uuid,uuid,text,text,timestamp with time zone,text,bigint,text,integer,integer,integer)',
   'octet_length(page_report::text)>8192','octet_length(page_report::text)>12288'),
  ('assistant.ask_turn_core(uuid,text,uuid,uuid,integer,text,jsonb,uuid,text,uuid,uuid,text,text,timestamp with time zone,text,bigint,text,integer,integer,integer)',
   'runtime_set<>''turns_v23''','runtime_set<>''turns_v24'''),
  ('assistant.pin_market_turn(uuid,bytea,date,jsonb)','runtime_set=''turns_v23''','runtime_set=''turns_v24'''),
  ('assistant.record_tool_step(uuid,bytea,text,text,jsonb,text,timestamp with time zone,jsonb,jsonb,jsonb)',
   'runtime_set<>''turns_v23''','runtime_set<>''turns_v24'''),
  ('assistant.resolve_turn_context(uuid,bytea,date,jsonb)',
   'runtime_set<>''turns_v23''','runtime_set<>''turns_v24'''),
  ('assistant.resolve_turn_context(uuid,bytea,date,jsonb)',
   'IF pins ? ''closeId'' THEN',
   'IF pins ? ''closeId'' THEN IF EXISTS(SELECT 1 FROM jsonb_array_elements(CASE WHEN jsonb_typeof(t.page_report->''panels'')=''array'' THEN t.page_report->''panels'' ELSE ''[]''::jsonb END) p WHERE p ? ''businessDate'' OR p->>''kind''=''facility_quantities'') THEN RAISE EXCEPTION ''turn_input'';END IF;'),
  ('assistant.start_turn_without_page_prompt(uuid,bytea)',
   'runtime_set<>''turns_v23''','runtime_set<>''turns_v24''')
 )v(signature,before,after) LOOP
  definition:=pg_get_functiondef(change.signature::regprocedure);
  IF (length(definition)-length(replace(definition,change.before,'')))/length(change.before)<>1 THEN
   RAISE EXCEPTION 'assistant_panel_scopes_upgrade: unexpected replacement in %',change.signature;
  END IF;
  EXECUTE replace(definition,change.before,change.after);
 END LOOP;
END$runtime$;

CREATE OR REPLACE FUNCTION assistant.pin_turn(turn uuid,token bytea,effective_date date,pins jsonb) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE t assistant.turns:=assistant.fenced_turn(turn,token);c security.request_contexts:=assistant.grant_actor(true);
 report_date_text text;report_date date;date_count integer;has_date boolean;has_undated_facility boolean;bad_date_panel boolean;
BEGIN
 IF jsonb_typeof(t.page_report->'panels')<>'array' THEN RAISE EXCEPTION 'turn_input';END IF;
 SELECT EXISTS(SELECT 1 FROM jsonb_array_elements(t.page_report->'panels') p WHERE p ? 'businessDate'),
  EXISTS(SELECT 1 FROM jsonb_array_elements(t.page_report->'panels') p WHERE p->>'kind'='facility_quantities' AND NOT(p ? 'businessDate')),
  EXISTS(SELECT 1 FROM jsonb_array_elements(t.page_report->'panels') p WHERE p ? 'businessDate'
   AND (coalesce(p->>'kind','') NOT IN('facility_quantities','physical_operations')
    OR jsonb_typeof(p->'businessDate')<>'string'
    OR p->>'businessDate'!~'^[0-9]{4}-[0-9]{2}-[0-9]{2}$')),
  count(DISTINCT p->>'businessDate') FILTER(WHERE p ? 'businessDate'),
  min(p->>'businessDate') FILTER(WHERE p ? 'businessDate')
 INTO has_date,has_undated_facility,bad_date_panel,date_count,report_date_text
 FROM jsonb_array_elements(t.page_report->'panels') p;
 IF has_date THEN
  IF(t.owner_id,t.tenant_id,t.workspace_id) IS DISTINCT FROM(c.actor_id,c.tenant_id,c.workspace_id) THEN RAISE EXCEPTION 'agent_runtime_unavailable';END IF;
  IF bad_date_panel OR date_count<>1 OR has_undated_facility OR t.frame_id IS NOT NULL OR pins IS NOT NULL THEN RAISE EXCEPTION 'turn_input';END IF;
  BEGIN
   report_date:=report_date_text::date;
  EXCEPTION WHEN invalid_datetime_format OR datetime_field_overflow THEN RAISE EXCEPTION 'turn_input';
  END;
  IF to_char(report_date,'YYYY-MM-DD')<>report_date_text
   OR t.knowledge_mode='current' AND effective_date IS DISTINCT FROM report_date
   OR t.knowledge_mode='retained' AND NOT EXISTS(SELECT 1 FROM LATERAL security.knowledge_from_inputs(t.catalog_id,t.requested_business_on,t.requested_known_at,t.requested_system_id,t.requested_timeline) x
     WHERE x.id=t.requested_context AND x.catalog_id=t.catalog_id AND x.effective_on=report_date)
   THEN RAISE EXCEPTION 'turn_input';END IF;
 ELSIF has_undated_facility THEN
  RAISE EXCEPTION 'turn_input';
 END IF;
 IF t.knowledge_mode<>'operational' THEN RETURN assistant.pin_market_turn(turn,token,effective_date,pins);END IF;
 IF(t.owner_id,t.tenant_id,t.workspace_id)<>(c.actor_id,c.tenant_id,c.workspace_id) THEN RAISE EXCEPTION 'No turn ownership' USING ERRCODE='42501';END IF;
 IF t.recorded_at IS NOT NULL OR t.state NOT IN('queued','cancel_requested') OR pins IS NOT NULL OR effective_date IS NOT NULL THEN RAISE EXCEPTION 'turn_state_conflict';END IF;
 IF t.state='cancel_requested' THEN RETURN jsonb_build_object('turn',assistant.turn_state(assistant.end_turn_as(t,'cancelled',t.cancel_code)));END IF;
 UPDATE assistant.turns x SET cutoff=t.asked_at,recorded_at=clock_timestamp() WHERE x.id=t.id RETURNING x.* INTO t;
 RETURN jsonb_build_object('turn',assistant.turn_state(t));
END$$;

DO $nav_walk$DECLARE definition text;before text;BEGIN
 definition:=pg_get_functiondef('assistant.is_navigation_target(assistant.turns,jsonb)'::regprocedure);
 before:='NOT(t.page_report ? ''businessDate'')';
 IF (length(definition)-length(replace(definition,before,'')))/length(before)<>1 THEN
  RAISE EXCEPTION 'assistant_panel_scopes_upgrade: unexpected navigation target helper';
 END IF;
 EXECUTE replace(definition,before,
  'NOT EXISTS(SELECT 1 FROM jsonb_array_elements(CASE WHEN jsonb_typeof(t.page_report->''panels'')=''array'' THEN t.page_report->''panels'' ELSE ''[]''::jsonb END) p WHERE p ? ''businessDate'')');

 definition:=pg_get_functiondef('assistant.is_walkthrough(assistant.turns,jsonb)'::regprocedure);
 before:='page text:=t.page_report->>''page'';';
 IF (length(definition)-length(replace(definition,before,'')))/length(before)<>1 THEN
  RAISE EXCEPTION 'assistant_panel_scopes_upgrade: unexpected walkthrough helper';
 END IF;
 EXECUTE replace(definition,before,'page text:=assistant.focused_panel(t.page_report)->>''kind'';');
END$nav_walk$;
COMMIT;
