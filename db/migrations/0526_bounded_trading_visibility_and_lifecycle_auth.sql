-- Current consumers: FuturesLifecycleActions, LifecycleOperations, TradingReads,
-- MarketReads and OpenEtrm.Worker scheduled lifecycle sweeps.
-- Evaluate trading/reference/market catalog authority once per set-based
-- visibility call (O(1) instead of O(N_publications)), replace per-permission
-- lifecycle authorization loops with a single set-based grant check, and keep
-- every visibility, delegation, epoch and expiry invariant identical.
BEGIN;
SET LOCAL search_path=pg_catalog;
SET LOCAL lock_timeout='5s';
SET LOCAL statement_timeout='15s';

DO $guard$
DECLARE h record;
BEGIN
 PERFORM 1 FROM security.epoch WHERE id=true FOR UPDATE;
 PERFORM pg_advisory_xact_lock(730849102);
 FOR h IN SELECT * FROM(VALUES
  ('automation.authorized_pre_pilot(automation.jobs)',
   '5b57f72f60725c42f9fe4f2f1b69742d40f424966b35a72d1df74aa8eb4f08a0',
   '["openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   'v'),
  ('automation.close_sweep_candidates(automation.close_sweep_enrollments,uuid[],market_data.market_closes,uuid,text,uuid,uuid,uuid)',
   '5b3d948c51b3d38bbffc3af3c67a5420370525585d6380c0407e4c117a43e8d1',
   '["openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   's'),
  ('automation.lifecycle_authorized(automation.jobs,uuid,timestamp with time zone)',
   '090e24fc512e46fbccfe2ff6d086495761d089032306a1cde6b29c7b11fe791f',
   '["openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   'v'),
  ('automation.lifecycle_context_until(uuid,text)',
   '77893e5b8ddddcec40f8cdf72dcd1007ba5d3a5e00caef2ce8e70f53c21b3672',
   '["openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   'v'),
  ('automation.lifecycle_permissions(uuid)',
   '3d751a1d570b7cbcbd946f27bf15b1348590cedc9d43b8f3b51c696f17c4b944',
   '["openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   's'),
  ('automation.lifecycle_until(automation.jobs,uuid,timestamp with time zone)',
   'c0a7abcce8dbf900d71196bb7a31ef95757fbacfeb4171b2c55713a3fdaa76ac',
   '["openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   'v'),
  ('automation.pilot_service_eligible(automation.jobs,automation.workers)',
   'abbe8ac7aa647c3ef75194ce83e82ffc3c363e474566e6e81865e06f541be0f3',
   '["openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   'v'),
  ('automation.pilot_service_eligible_pre_vol_surface_sweeps(automation.jobs,automation.workers)',
   'c36364228d49072071d652f9b91b7ccf7b56757338aa82f39e703685b67b8f5a',
   '["openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   'v'),
  ('security.grant_until(uuid,uuid,uuid,text,timestamp with time zone)',
   '7988743088e4dddac93f949bfd952a3503398d4d76c94c6cfa76d7fb8e950f96',
   '["openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   'v'),
  ('security.market_access(uuid,text)',
   '804fc62e6057b1b2d528e3493d761aa52d613a766a9087c90fcd6313b5832383',
   '["openetrm_risk_worker=X/openetrm_security_owner","openetrm_runtime=X/openetrm_security_owner","openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   'v'),
  ('security.market_catalogs(text)',
   'b997b97395dde9669f0a865c9007a591d459b26c799f787dd288fdcafc0a3568',
   '["openetrm_risk_worker=X/openetrm_security_owner","openetrm_runtime=X/openetrm_security_owner","openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   'v'),
  ('security.ppa_visible_at(uuid,integer,timestamp with time zone,uuid,timestamp with time zone)',
   '236307025fa542d461d5ece92eaacb1ed3e522fd29754d8a86d5bf50eabefe7d',
   '["openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   'v'),
  ('security.principal_has_permission(uuid,uuid,uuid,text,timestamp with time zone)',
   '43e35b62e3ad9ea86286250b208edf56f3dd7ddce12801f4288d75b98d7506bb',
   '["openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   'v'),
  ('security.reference_catalogs(text)',
   'a6867509b21c3a479d5fb8c28ff1ef8fb1b1dbd8aee4b2aa9a813ea12176bbf5',
   '["openetrm_risk_worker=X/openetrm_security_owner","openetrm_runtime=X/openetrm_security_owner","openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   'v'),
  ('security.request_market_cut()',
   '8b53d32aa3dc70634948e547d82aa9b1e8306f2db18408fdef5e80882f415b81',
   '["openetrm_risk_worker=X/openetrm_security_owner","openetrm_runtime=X/openetrm_security_owner","openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   'v'),
  ('security.trading_access(uuid,text)',
   '212bbfc8e94790aff66fce278e884e066cc4c47892b7cb3fd4df0dbda7ae0bff',
   '["openetrm_risk_worker=X/openetrm_security_owner","openetrm_runtime=X/openetrm_security_owner","openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   'v'),
  ('security.trading_catalogs(text)',
   'ae034d70d438d99d11d91b39cd39b942fca16be6576428223127ca9a691496ba',
   '["openetrm_risk_worker=X/openetrm_security_owner","openetrm_runtime=X/openetrm_security_owner","openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   'v'),
  ('security.visible_curve_grid_slabs()',
   'ddf50327fa0d07d1018785e5cd4d21768a6474ddfa2a5d9a2b0cfca785a9354a',
   '["openetrm_risk_worker=X/openetrm_security_owner","openetrm_runtime=X/openetrm_security_owner","openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   'v'),
  ('security.visible_market_revisions()',
   '1011fa5a2fa0da438e56534cb5703ecb3aa80976bd4b4eceb73c059bc3cdb585',
   '["openetrm_risk_worker=X/openetrm_security_owner","openetrm_runtime=X/openetrm_security_owner","openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   'v'),
  ('security.visible_reference_revisions()',
   '2f302710cec0d3f72f8d54e8943c65643514f972cf8fb3fe9c4cbd08136b07d9',
   '["openetrm_risk_worker=X/openetrm_security_owner","openetrm_runtime=X/openetrm_security_owner","openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   'v'),
  ('security.visible_trading_publications()',
   '95c44a4115385efb41920011cee0ef2e8620299d6dbcdf598d32b9aaf6cd00a4',
   '["openetrm_risk_worker=X/openetrm_security_owner","openetrm_runtime=X/openetrm_security_owner","openetrm_security_owner=X/openetrm_security_owner"]'::jsonb,
   'v')
 )reviewed(signature,hash,acl,volatility) LOOP
  IF NOT EXISTS(SELECT 1 FROM pg_proc p WHERE p.oid=to_regprocedure(h.signature)
   AND encode(sha256(convert_to(pg_get_functiondef(p.oid),'UTF8')),'hex')=h.hash
   AND pg_get_userbyid(p.proowner)='openetrm_security_owner' AND p.prosecdef
   AND NOT p.proisstrict AND NOT p.proleakproof AND p.provolatile=h.volatility AND p.proparallel='u'
   AND (SELECT jsonb_agg(a::text ORDER BY a::text COLLATE "C")
        FROM unnest(coalesce(p.proacl,acldefault('f',p.proowner))) a)
       = (SELECT jsonb_agg(x ORDER BY x COLLATE "C") FROM jsonb_array_elements_text(h.acl) x)
   AND p.proconfig=ARRAY['search_path=pg_catalog'])
  THEN RAISE EXCEPTION 'trading_visibility_lifecycle_auth_upgrade: unexpected helper %',h.signature USING ERRCODE='55000';END IF;
 END LOOP;
 FOR h IN SELECT * FROM(VALUES
  ('security.operation_read_inputs',
   '8211a1adfa3e3598b88ccabeb336eb92102d9f5fdf19ac65d1e5aba70aa1a5ee',
   NULL::text[]),
  ('security.operation_knowledge',
   'd5f28a4a42b98984b27f541ca0b1eeab448a5718cf50e89fa4f00cbe4bc660a2',
   ARRAY['security_invoker=true']::text[]),
  ('security.operation_trading',
   'debea8beb9a79042b782318623d1483f84f927d3c94d06a38fb466a3356c3efd',
   ARRAY['security_invoker=true']::text[])
 )reviewed_views(name,hash,opts) LOOP
  IF NOT EXISTS(
   SELECT 1 FROM pg_class c
   WHERE c.oid=to_regclass(h.name) AND c.relkind='v' AND c.relpersistence='p' AND NOT c.relhastriggers
    AND encode(sha256(convert_to(pg_get_viewdef(c.oid),'UTF8')),'hex')=h.hash
    AND pg_get_userbyid(c.relowner)='openetrm_security_owner'
    AND c.reloptions IS NOT DISTINCT FROM h.opts
    AND (SELECT jsonb_agg(a::text ORDER BY a::text COLLATE "C")
         FROM unnest(coalesce(c.relacl,acldefault('r',c.relowner))) a)
        = '["openetrm_risk_worker=r/openetrm_security_owner","openetrm_runtime=r/openetrm_security_owner","openetrm_security_owner=arwdDxt/openetrm_security_owner"]'::jsonb
    AND NOT EXISTS(
     SELECT 1 FROM pg_attribute a
     WHERE a.attrelid=c.oid AND a.attnum>0 AND (a.attacl IS NOT NULL OR a.atthasdef)
    )
    AND (SELECT count(*) FROM pg_rewrite r WHERE r.ev_class=c.oid)=1
    AND EXISTS(
     SELECT 1 FROM pg_rewrite r
     WHERE r.ev_class=c.oid AND r.rulename='_RETURN' AND r.ev_type='1' AND r.is_instead AND r.ev_enabled='O'
    )
  ) THEN
   RAISE EXCEPTION 'trading_visibility_lifecycle_auth_upgrade: unexpected view %',h.name USING ERRCODE='55000';
  END IF;
 END LOOP;
END $guard$;

-- Resolve the single bound trading cut and ReadTrades catalog authority once
-- before scanning trading.knowledge_receipts (avoids O(N_publications) re-evaluation
-- of security.operation_read_inputs and security.trading_catalogs).
CREATE OR REPLACE FUNCTION security.visible_trading_publications()
 RETURNS TABLE(catalog uuid, ordinal integer)
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog
AS $$
DECLARE cut record;
BEGIN
 SELECT i.catalog_id, i.trading_prefix AS known_through, i.known_at INTO cut
  FROM security.request_contexts c
  JOIN security.operation_read_inputs i ON(i.catalog_id,i.id)=(c.market_catalog_id,c.market_context_id)
  WHERE c.backend_pid=pg_backend_pid() AND c.transaction_id=pg_current_xact_id_if_assigned() AND c.runtime_login=session_user;
 IF NOT FOUND OR cut.catalog_id IS NULL
  OR NOT EXISTS(SELECT 1 FROM security.trading_catalogs('ReadTrades') tc(id) WHERE tc.id=cut.catalog_id) THEN
  RETURN;
 END IF;
 RETURN QUERY SELECT k.catalog_id, k.publication_order
  FROM trading.knowledge_receipts k
  WHERE k.catalog_id=cut.catalog_id AND k.publication_order<=cut.known_through AND k.known_from<=cut.known_at;
END$$;

-- Materialize catalog-scope checks once per call rather than per revision row.
CREATE OR REPLACE FUNCTION security.visible_reference_revisions()
 RETURNS TABLE(catalog uuid, revision uuid)
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog
AS $$
DECLARE cut record;
BEGIN
 IF NOT EXISTS(
  SELECT 1 FROM security.request_contexts c WHERE c.backend_pid=pg_backend_pid()
   AND c.transaction_id=pg_current_xact_id_if_assigned() AND c.runtime_login=session_user AND c.market_context_id IS NOT NULL) THEN
  RETURN QUERY WITH refs AS MATERIALIZED(SELECT security.reference_catalogs('ReadMarketData') id)
   SELECT r.catalog_id, r.id FROM ref_data.revisions r WHERE r.catalog_id IN(SELECT id FROM refs);
  RETURN;
 END IF;
 SELECT * INTO cut FROM security.request_market_cut();
 IF cut.catalog IS NULL
  OR NOT EXISTS(SELECT 1 FROM security.market_catalogs('ReadMarketData') mc(id) WHERE mc.id=cut.catalog) THEN
  RETURN;
 END IF;
 RETURN QUERY WITH refs AS MATERIALIZED(SELECT security.reference_catalogs('ReadMarketData') id)
  SELECT DISTINCT r.reference_catalog_id, r.reference_revision_id
  FROM market_data.revisions r
  JOIN market_data.knowledge_events e ON e.catalog_id=r.catalog_id AND e.revision_id=r.id AND e.observation_id IS NULL
  JOIN market_data.market_knowledge_receipts k ON(k.catalog_id,k.event_order,k.publication_xid)=(e.catalog_id,e.event_order,e.publication_xid)
  JOIN market_data.revision_periods p ON(p.catalog_id,p.revision_id)=(e.catalog_id,e.revision_id)
  WHERE r.catalog_id=cut.catalog
   AND r.reference_catalog_id IN(SELECT id FROM refs)
   AND e.event_order<=cut.known_through AND k.known_from<=cut.known_at
   AND p.effective_from<=cut.effective_on AND cut.effective_on<p.effective_to;
END$$;

CREATE OR REPLACE FUNCTION security.visible_market_revisions()
 RETURNS TABLE(catalog uuid, revision uuid)
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog
AS $$
DECLARE cut record;
BEGIN
 IF NOT EXISTS(
  SELECT 1 FROM security.request_contexts c WHERE c.backend_pid=pg_backend_pid()
   AND c.transaction_id=pg_current_xact_id_if_assigned() AND c.runtime_login=session_user AND c.market_context_id IS NOT NULL) THEN
  RETURN QUERY WITH mkts AS MATERIALIZED(SELECT security.market_catalogs('ReadMarketData') id)
   SELECT r.catalog_id, r.id FROM market_data.revisions r WHERE r.catalog_id IN(SELECT id FROM mkts);
  RETURN;
 END IF;
 SELECT * INTO cut FROM security.request_market_cut();
 IF cut.catalog IS NULL
  OR NOT EXISTS(SELECT 1 FROM security.market_catalogs('ReadMarketData') mc(id) WHERE mc.id=cut.catalog) THEN
  RETURN;
 END IF;
 RETURN QUERY SELECT DISTINCT e.catalog_id, e.revision_id
  FROM market_data.knowledge_events e
  JOIN market_data.market_knowledge_receipts k ON(k.catalog_id,k.event_order,k.publication_xid)=(e.catalog_id,e.event_order,e.publication_xid)
  JOIN market_data.revision_periods p ON(p.catalog_id,p.revision_id)=(e.catalog_id,e.revision_id)
  WHERE e.catalog_id=cut.catalog AND e.observation_id IS NULL
   AND e.event_order<=cut.known_through AND k.known_from<=cut.known_at
   AND p.effective_from<=cut.effective_on AND cut.effective_on<p.effective_to;
END$$;

CREATE OR REPLACE FUNCTION security.visible_curve_grid_slabs()
 RETURNS TABLE(catalog uuid, business_day date, slab uuid, pub_order bigint)
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog
AS $$
DECLARE cut record;
BEGIN
 IF NOT EXISTS(
  SELECT 1 FROM security.request_contexts c WHERE c.backend_pid=pg_backend_pid()
   AND c.transaction_id=pg_current_xact_id_if_assigned() AND c.runtime_login=session_user AND c.market_context_id IS NOT NULL) THEN
  RETURN QUERY WITH mkts AS MATERIALIZED(SELECT security.market_catalogs('ReadMarketData') id),
   refs AS MATERIALIZED(SELECT security.reference_catalogs('ReadMarketData') id)
   SELECT s.catalog_id, s.business_date, s.slab_id, s.publication_order
   FROM market_data.curve_grid_slabs s
   WHERE s.catalog_id IN(SELECT id FROM mkts)
    AND s.reference_catalog_id IN(SELECT id FROM refs);
  RETURN;
 END IF;
 SELECT * INTO cut FROM security.request_market_cut();
 IF cut.catalog IS NULL
  OR NOT EXISTS(SELECT 1 FROM security.market_catalogs('ReadMarketData') mc(id) WHERE mc.id=cut.catalog) THEN
  RETURN;
 END IF;
 RETURN QUERY WITH refs AS MATERIALIZED(SELECT security.reference_catalogs('ReadMarketData') id),
  revs AS MATERIALIZED(SELECT v.catalog, v.revision FROM security.visible_market_revisions() v)
  SELECT s.catalog_id, s.business_date, s.slab_id, s.publication_order
  FROM market_data.curve_grid_slabs s
  JOIN market_data.curve_grid_slab_knowledge_receipts k
   ON(k.catalog_id,k.business_date,k.publication_order,k.publication_xid)
    =(s.catalog_id,s.business_date,s.publication_order,s.publication_xid)
  WHERE s.catalog_id=cut.catalog
   AND s.reference_catalog_id IN(SELECT id FROM refs)
   AND (s.catalog_id,s.definition_revision_id) IN(SELECT r.catalog, r.revision FROM revs r)
   AND k.known_from<=cut.known_at
   AND s.business_date<=cut.effective_on;
END$$;

-- Set-based multi-permission grant deadline: equivalent to least() over
-- security.grant_until(actor, tenant, workspace, perm, checked) for every
-- perm in permissions, failing closed to '-infinity' when any required
-- permission is absent, disabled, revoked, outside [granted_from, granted_to),
-- or when permissions is NULL, empty, multidimensional or contains NULL.
CREATE FUNCTION security.grants_until(
 actor uuid,
 tenant uuid,
 workspace uuid,
 permissions text[],
 checked timestamptz
) RETURNS timestamptz
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog
AS $$
 WITH req AS(SELECT DISTINCT perm FROM unnest(permissions) AS perm),
  held AS(
   SELECT rp.permission, max(g.granted_to) AS until_at
   FROM security.principals p
   JOIN security.workspace_memberships m ON m.principal_id=p.id
   JOIN security.role_grants g ON(g.principal_id,g.tenant_id,g.workspace_id)=(m.principal_id,m.tenant_id,m.workspace_id)
   JOIN security.role_permissions rp ON rp.role_id=g.role_id
   WHERE actor IS NOT NULL AND tenant IS NOT NULL AND workspace IS NOT NULL
    AND checked IS NOT NULL AND isfinite(checked)
    AND p.id=actor AND p.enabled AND m.enabled
    AND m.tenant_id=tenant AND m.workspace_id=workspace
    AND NOT g.revoked AND g.granted_from<=checked AND checked<g.granted_to
    AND rp.permission IN(SELECT perm FROM req)
   GROUP BY rp.permission
  )
 SELECT CASE
  WHEN actor IS NULL OR tenant IS NULL OR workspace IS NULL OR checked IS NULL OR NOT isfinite(checked)
   OR permissions IS NULL OR array_ndims(permissions) IS DISTINCT FROM 1
   OR cardinality(permissions)=0 OR EXISTS(SELECT 1 FROM req WHERE perm IS NULL)
   THEN '-infinity'::timestamptz
  WHEN (SELECT count(*) FROM held)<(SELECT count(*) FROM req) THEN '-infinity'::timestamptz
  ELSE (SELECT min(until_at) FROM held)
 END;
$$;
ALTER FUNCTION security.grants_until(uuid,uuid,uuid,text[],timestamptz) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION security.grants_until(uuid,uuid,uuid,text[],timestamptz)
 FROM PUBLIC, openetrm_runtime, openetrm_risk_worker, openetrm_scheduler, openetrm_authenticator;

-- Single-pass lifecycle principal, service and agent-delegation grant check.
-- Does not clamp to j.expires_at so lifecycle_authorized retains exact parity
-- while lifecycle_until and lifecycle_context_until clamp to j.expires_at.
CREATE FUNCTION automation.lifecycle_grants_until(
 j automation.jobs,
 service uuid,
 checked_at timestamptz,
 permissions text[]
) RETURNS timestamptz
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog
AS $$
DECLARE
 owner_kind text;
 delegation security.agent_delegations;
 until_at timestamptz:='infinity'::timestamptz;
 owner_until timestamptz;
 service_until timestamptz;
 delegator_until timestamptz;
 distinct_count integer;
BEGIN
 IF j.operation IS DISTINCT FROM 'lifecycle_action_v1' OR checked_at IS NULL OR NOT isfinite(checked_at)
  OR permissions IS NULL OR array_ndims(permissions) IS DISTINCT FROM 1 OR cardinality(permissions)<4
  OR EXISTS(SELECT 1 FROM unnest(permissions) AS u(perm) WHERE perm IS NULL)
  OR NOT('RunJobs'=ANY(permissions)) THEN
  RETURN '-infinity';
 END IF;
 owner_until:=security.grants_until(j.owner_id,j.tenant_id,j.workspace_id,permissions,checked_at);
 IF owner_until<=checked_at THEN RETURN '-infinity';END IF;
 until_at:=least(until_at,owner_until);
 IF service IS NOT NULL THEN
  service_until:=security.grants_until(service,j.tenant_id,j.workspace_id,permissions,checked_at);
  IF service_until<=checked_at THEN RETURN '-infinity';END IF;
  until_at:=least(until_at,service_until);
 END IF;
 SELECT p.kind INTO owner_kind FROM security.principals p WHERE p.id=j.owner_id;
 IF owner_kind='agent' THEN
  SELECT * INTO delegation FROM security.agent_delegations d WHERE d.id=j.delegation_id;
  IF delegation.id IS NULL OR delegation.revoked
   OR (delegation.agent_id,delegation.tenant_id,delegation.workspace_id) IS DISTINCT FROM (j.owner_id,j.tenant_id,j.workspace_id)
   OR checked_at<delegation.granted_from OR checked_at>=delegation.granted_to THEN
   RETURN '-infinity';
  END IF;
  SELECT count(DISTINCT perm) INTO distinct_count FROM unnest(permissions) AS perm;
  IF (SELECT count(DISTINCT dp.permission) FROM security.delegation_permissions dp
      WHERE dp.delegation_id=delegation.id AND dp.permission=ANY(permissions))<distinct_count THEN
   RETURN '-infinity';
  END IF;
  delegator_until:=security.grants_until(delegation.delegator_id,j.tenant_id,j.workspace_id,permissions||ARRAY['CreateDelegations'],checked_at);
  IF delegator_until<=checked_at THEN RETURN '-infinity';END IF;
  until_at:=least(until_at,delegation.granted_to,delegator_until);
 ELSIF owner_kind IS NULL OR j.delegation_id IS NOT NULL THEN
  RETURN '-infinity';
 END IF;
 RETURN until_at;
END$$;
ALTER FUNCTION automation.lifecycle_grants_until(automation.jobs,uuid,timestamptz,text[]) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION automation.lifecycle_grants_until(automation.jobs,uuid,timestamptz,text[])
 FROM PUBLIC, openetrm_runtime, openetrm_risk_worker, openetrm_scheduler, openetrm_authenticator;

CREATE OR REPLACE FUNCTION automation.lifecycle_authorized(
 j automation.jobs,
 service uuid,
 checked_at timestamptz
) RETURNS boolean
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog
AS $$
DECLARE p automation.lifecycle_profiles; permissions text[];
BEGIN
 IF j.operation IS DISTINCT FROM 'lifecycle_action_v1' OR checked_at IS NULL OR NOT isfinite(checked_at)
  OR NOT automation.authorized_pre_pilot(j) THEN
  RETURN false;
 END IF;
 SELECT * INTO p FROM automation.lifecycle_profiles WHERE(id,tenant_id,workspace_id)=(j.lifecycle_profile_id,j.tenant_id,j.workspace_id);
 IF p.id IS NULL OR NOT EXISTS(SELECT 1 FROM security.market_catalog_scopes s WHERE(s.catalog_id,s.tenant_id,s.workspace_id)=(p.catalog_id,j.tenant_id,j.workspace_id)) THEN
  RETURN false;
 END IF;
 permissions:=automation.lifecycle_permissions(p.id);
 RETURN automation.lifecycle_grants_until(j,service,checked_at,permissions)>checked_at;
END$$;

CREATE OR REPLACE FUNCTION automation.lifecycle_until(
 j automation.jobs,
 service uuid,
 checked_at timestamptz
) RETURNS timestamptz
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog
AS $$
DECLARE p automation.lifecycle_profiles; permissions text[]; grants_deadline timestamptz;
BEGIN
 IF j.operation IS DISTINCT FROM 'lifecycle_action_v1' OR checked_at IS NULL OR NOT isfinite(checked_at)
  OR j.expires_at IS NULL OR NOT automation.authorized_pre_pilot(j) THEN
  RETURN '-infinity';
 END IF;
 SELECT * INTO p FROM automation.lifecycle_profiles WHERE(id,tenant_id,workspace_id)=(j.lifecycle_profile_id,j.tenant_id,j.workspace_id);
 IF p.id IS NULL OR NOT EXISTS(SELECT 1 FROM security.market_catalog_scopes s WHERE(s.catalog_id,s.tenant_id,s.workspace_id)=(p.catalog_id,j.tenant_id,j.workspace_id)) THEN
  RETURN '-infinity';
 END IF;
 permissions:=automation.lifecycle_permissions(p.id);
 grants_deadline:=automation.lifecycle_grants_until(j,service,checked_at,permissions);
 IF grants_deadline<=checked_at THEN RETURN '-infinity';END IF;
 RETURN least(j.expires_at,grants_deadline);
END$$;

CREATE OR REPLACE FUNCTION automation.lifecycle_context_until(token uuid, permission text)
 RETURNS timestamptz
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog
AS $$
DECLARE
 q security.request_contexts;
 j automation.jobs;
 r automation.runs;
 w automation.workers;
 b automation.pilot_run_contexts;
 a automation.lifecycle_admissions;
 p automation.lifecycle_profiles;
 permissions text[];
 grants_deadline timestamptz;
 checked_at timestamptz:=clock_timestamp();
BEGIN
 SELECT * INTO q FROM security.request_contexts WHERE id=token AND runtime_login=session_user AND backend_pid=pg_backend_pid() AND transaction_id=pg_current_xact_id_if_assigned();
 IF permission IS NULL OR q.id IS NULL THEN RETURN '-infinity';END IF;
 SELECT * INTO b FROM automation.pilot_run_contexts WHERE context_id=q.id;
 SELECT * INTO a FROM automation.lifecycle_admissions WHERE context_id=q.id;
 SELECT * INTO r FROM automation.runs WHERE id=b.run_id;
 SELECT * INTO j FROM automation.jobs WHERE id=r.job_id;
 SELECT * INTO w FROM automation.workers WHERE login=b.worker_login;
 IF a.context_id IS NULL OR j.operation IS DISTINCT FROM 'lifecycle_action_v1'
  OR (q.actor_id,q.tenant_id,q.workspace_id) IS DISTINCT FROM (w.principal_id,w.tenant_id,w.workspace_id)
  OR (b.fence,b.worker_id,b.worker_login) IS DISTINCT FROM (r.fence,r.worker_id,r.worker_login)
  OR a.security_generation IS DISTINCT FROM (SELECT generation FROM security.epoch)
  OR r.state IS DISTINCT FROM 'running' OR (j.state IN('active','paused')) IS NOT TRUE
  OR w.kind IS DISTINCT FROM 'scheduler' OR (j.tenant_id,j.workspace_id) IS DISTINCT FROM (w.tenant_id,w.workspace_id)
  OR q.expires_at IS NULL OR a.authority_until IS NULL OR r.lease_until IS NULL OR r.deadline_at IS NULL OR j.expires_at IS NULL THEN
  RETURN '-infinity';
 END IF;
 SELECT * INTO p FROM automation.lifecycle_profiles WHERE(id,tenant_id,workspace_id)=(j.lifecycle_profile_id,j.tenant_id,j.workspace_id);
 IF p.id IS NULL
  OR NOT EXISTS(SELECT 1 FROM security.market_catalog_scopes s WHERE(s.catalog_id,s.tenant_id,s.workspace_id)=(p.catalog_id,j.tenant_id,j.workspace_id))
  OR NOT EXISTS(SELECT 1 FROM automation.pilot_runtime_logins l WHERE(l.worker_login,l.runtime_login,l.catalog_id)=(w.login,session_user,p.catalog_id)) THEN
  RETURN '-infinity';
 END IF;
 permissions:=automation.lifecycle_permissions(p.id);
 IF (permission=ANY(permissions)) IS NOT TRUE THEN RETURN '-infinity';END IF;
 grants_deadline:=automation.lifecycle_grants_until(j,w.principal_id,checked_at,permissions);
 IF grants_deadline<=checked_at OR grants_deadline<=clock_timestamp() THEN RETURN '-infinity';END IF;
 RETURN least(q.expires_at,a.authority_until,r.lease_until,r.deadline_at,j.expires_at,grants_deadline);
END$$;

-- Read the bound operation cut once from security.operation_read_inputs rather
-- than joining security.operation_knowledge and security.operation_trading twice.
CREATE OR REPLACE FUNCTION security.ppa_visible_at(
 catalog uuid,
 ordinal integer,
 effective timestamptz,
 context uuid,
 as_of timestamptz
) RETURNS boolean
 LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog
AS $$
 SELECT security.trading_access(catalog,'ReadTrades') AND EXISTS(
  SELECT 1 FROM security.operation_read_inputs i
  JOIN trading.knowledge_receipts k ON k.catalog_id=catalog AND k.publication_order=ordinal
  WHERE i.catalog_id=catalog AND i.id=context AND i.effective_on=(as_of AT TIME ZONE 'UTC')::date
    AND ordinal<=i.trading_prefix AND k.known_from<=i.known_at AND effective<=as_of);
$$;

-- Evaluate ReadTrades authority and the bound operation read cut once per
-- close-sweep page and resolve each trade's visible head revision once before
-- joining policy occurrences (avoids O(N_occurrences * N_revisions) calls to
-- security.ppa_visible_at).
CREATE OR REPLACE FUNCTION automation.close_sweep_candidates(
 e automation.close_sweep_enrollments,
 books uuid[],
 anchor market_data.market_closes,
 context uuid,
 after_action text,
 after_trade uuid,
 after_binding uuid,
 after_occurrence uuid
) RETURNS TABLE(action text, trade_id uuid, binding_id uuid, occurrence_id uuid, state text, definition jsonb)
 LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog
AS $$
 WITH access AS MATERIALIZED(
  SELECT security.trading_access(e.catalog_id,'ReadTrades') AS ok
 ),
 cut AS MATERIALIZED(
  SELECT i.known_at, i.trading_prefix
  FROM access
  JOIN security.operation_read_inputs i ON access.ok IS TRUE
  WHERE i.catalog_id=e.catalog_id AND i.id=context AND i.effective_on=(anchor.at AT TIME ZONE 'UTC')::date
 ),
 future_heads AS MATERIALIZED(
  SELECT DISTINCT ON(r.trade_id) r.catalog_id, r.trade_id, r.revision, r.binding_id, r.book_id
  FROM trading.trade_revisions r
  WHERE e.futures AND r.catalog_id=e.catalog_id
   AND r.effective_at<=anchor.at
   AND EXISTS(
    SELECT 1 FROM cut
    JOIN trading.knowledge_receipts k ON k.catalog_id=r.catalog_id AND k.publication_order=r.publication_order
    WHERE r.publication_order<=cut.trading_prefix AND k.known_from<=cut.known_at
   )
  ORDER BY r.trade_id, r.revision DESC
 ),
 option_heads AS MATERIALIZED(
  SELECT DISTINCT ON(x.trade_id) x.catalog_id, x.trade_id, x.option_instrument_id, x.definition_revision_id, x.contract_id, x.book_id
  FROM trading.futures_option_trade_revisions x
  WHERE e.options AND x.catalog_id=e.catalog_id
   AND x.effective_at<=anchor.at
   AND EXISTS(
    SELECT 1 FROM cut
    JOIN trading.knowledge_receipts k ON k.catalog_id=x.catalog_id AND k.publication_order=x.publication_order
    WHERE x.publication_order<=cut.trading_prefix AND k.known_from<=cut.known_at
   )
  ORDER BY x.trade_id, x.revision DESC
 ),
 swap_heads AS MATERIALIZED(
  SELECT DISTINCT ON(r.trade_id) r.catalog_id, r.trade_id, r.book_id
  FROM trading.swap_trade_revisions r
  WHERE e.swaps AND e.swap_due_policy='swap_period_ended_by_close_business_day_v1' AND r.catalog_id=e.catalog_id
   AND r.effective_at<=anchor.at
   AND EXISTS(
    SELECT 1 FROM cut
    JOIN trading.knowledge_receipts k ON k.catalog_id=r.catalog_id AND k.publication_order=r.publication_order
    WHERE r.publication_order<=cut.trading_prefix AND k.known_from<=cut.known_at
   )
  ORDER BY r.trade_id, r.revision DESC
 ),
 due AS(
  SELECT 'futures.margin'::text action,a.trade_id,a.binding_id,o.id occurrence_id,
   CASE WHEN NOT e.physical_delivery AND m.delivery_profile_id IS NOT NULL THEN 'physical_delivery_excluded' ELSE 'ready' END state,
   jsonb_build_object('target',jsonb_build_object('handler','futures','scopeId',a.trade_id,'bindingId',a.binding_id),'action','futures.margin',
    'occurrenceId',o.id,'policyId',e.futures_policy_id,'policyRevision',e.futures_policy_revision,
    'settings',jsonb_build_object('tradeRevision',head.revision,'optionProfileRevision',NULL,'swapProfileId',NULL,'swapProfileRevision',NULL,
     'marginPolicyId',a.policy_id,'marginPolicyRevision',a.policy_revision)) definition
  FROM settlement_data.futures_margin_adoptions a
  JOIN future_heads head ON(head.catalog_id,head.trade_id,head.binding_id)=(a.catalog_id,a.trade_id,a.binding_id)
  JOIN settlement_data.futures_margin_policies m ON(m.catalog_id,m.id,m.revision)=(a.catalog_id,a.policy_id,a.policy_revision)
  JOIN trading.trade_revisions origin ON(origin.catalog_id,origin.trade_id,origin.revision)=(a.catalog_id,a.trade_id,a.origin_revision)
  -- The margin journal determines only occurrences after execution, or at it when the policy includes the opening.
  JOIN settlement_data.futures_margin_policy_occurrences o ON(o.catalog_id,o.policy_id,o.policy_revision)=(a.catalog_id,a.policy_id,a.policy_revision) AND o.at<=anchor.at
   AND(o.at>origin.execution_at OR o.at=origin.execution_at AND m.opening='include_opening_instant')
  WHERE e.futures AND a.catalog_id=e.catalog_id AND head.book_id=ANY(books)
   AND NOT EXISTS(SELECT 1 FROM settlement_data.futures_margin_determinations d
    WHERE(d.catalog_id,d.trade_id,d.binding_id,d.occurrence_id)=(a.catalog_id,a.trade_id,a.binding_id,o.id))
 UNION ALL
  SELECT 'option.expiry',r.trade_id,r.option_instrument_id,r.trade_id,
   CASE WHEN profile.revision IS NULL THEN 'configuration_required'
    WHEN NOT e.physical_delivery AND EXISTS(SELECT 1 FROM settlement_data.futures_margin_policies m
     WHERE(m.catalog_id,m.id,m.revision)=(profile.catalog_id,profile.margin_policy_id,profile.margin_policy_revision) AND m.delivery_profile_id IS NOT NULL)
     THEN 'physical_delivery_excluded' ELSE 'ready' END,
   CASE WHEN profile.revision IS NOT NULL THEN jsonb_build_object('target',jsonb_build_object('handler','listed_option','scopeId',r.trade_id,'bindingId',r.option_instrument_id),
    'action','option.expiry','occurrenceId',r.trade_id,'policyId',profile.policy_id,'policyRevision',profile.policy_revision,
    'settings',jsonb_build_object('tradeRevision',profile.option_revision,'optionProfileRevision',profile.revision,'swapProfileId',NULL,'swapProfileRevision',NULL,
     'marginPolicyId',profile.margin_policy_id,'marginPolicyRevision',profile.margin_policy_revision)) END
  FROM option_heads r
  JOIN market_data.contracts c ON(c.catalog_id,c.revision_id,c.id)=(r.catalog_id,r.definition_revision_id,r.contract_id)
  LEFT JOIN LATERAL(SELECT s.* FROM lifecycle.option_profiles s WHERE(s.catalog_id,s.trade_id,s.action)=(r.catalog_id,r.trade_id,'option.expiry')
   ORDER BY s.revision DESC LIMIT 1) profile ON true
  WHERE e.options AND r.book_id=ANY(books) AND c.expiry_at<=anchor.at
   -- An expiry is recorded once; a holding whose lots are all exercised or assigned has none to expire.
   AND NOT EXISTS(SELECT 1 FROM trading.futures_option_events x WHERE(x.catalog_id,x.trade_id,x.kind)=(r.catalog_id,r.trade_id,'expiry'))
   AND(SELECT x.remaining_lots FROM trading.futures_option_events x WHERE(x.catalog_id,x.trade_id)=(r.catalog_id,r.trade_id) AND x.lots IS NOT NULL
    ORDER BY x.publication_order DESC,x.id DESC LIMIT 1) IS DISTINCT FROM 0
 UNION ALL
  SELECT 'swap.determine',s.trade_id,origin.binding_id,terms.child,
   'ready',
   jsonb_build_object('target',jsonb_build_object('handler','financial_swap','scopeId',s.trade_id,'bindingId',origin.binding_id),'action','swap.determine',
    'occurrenceId',terms.child,'policyId',s.policy_id,'policyRevision',s.policy_revision,
    'settings',jsonb_build_object('tradeRevision',s.origin_revision,'optionProfileRevision',NULL,'swapProfileId',s.id,'swapProfileRevision',s.revision,
     'marginPolicyId',NULL,'marginPolicyRevision',NULL))
  FROM lifecycle.swap_profiles s
  JOIN trading.swap_trade_revisions origin ON(origin.catalog_id,origin.trade_id,origin.revision)=(s.catalog_id,s.trade_id,s.origin_revision)
  JOIN swap_heads head ON(head.catalog_id,head.trade_id)=(s.catalog_id,s.trade_id)
  CROSS JOIN LATERAL settlement_data.swap_payment_terms(s.catalog_id,origin.instrument_id,origin.quantity,s.membership_ordinal,s.delivery_from,s.delivery_to) terms
  WHERE e.swaps AND e.swap_due_policy='swap_period_ended_by_close_business_day_v1' AND s.catalog_id=e.catalog_id AND s.action='swap.determine'
   AND s.delivery_to<=anchor.business_date AND head.book_id=ANY(books) AND terms.child IS NOT NULL
   AND s.revision=(SELECT max(latest.revision) FROM lifecycle.swap_profiles latest WHERE(latest.catalog_id,latest.id)=(s.catalog_id,s.id))
   -- A determined period's native occurrence is keyed by trade, membership and period.
   AND NOT EXISTS(SELECT 1 FROM settlement_data.swap_occurrences so JOIN settlement_data.swap_determinations d ON(d.catalog_id,d.occurrence_id,d.trade_id)=(so.catalog_id,so.id,so.trade_id)
    WHERE(so.catalog_id,so.trade_id,so.membership_ordinal,so.delivery_from,so.delivery_to)=(s.catalog_id,s.trade_id,s.membership_ordinal,s.delivery_from,s.delivery_to)))
 SELECT due.action,due.trade_id,due.binding_id,due.occurrence_id,due.state,CASE WHEN due.state='ready' THEN due.definition END FROM due
 WHERE after_action IS NULL OR(due.action,due.trade_id::text,due.binding_id::text,due.occurrence_id::text)>(after_action,after_trade::text,after_binding::text,after_occurrence::text)
 ORDER BY due.action,due.trade_id::text,due.binding_id::text,due.occurrence_id::text
$$;

COMMIT;
