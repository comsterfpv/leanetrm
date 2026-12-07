-- Proposal P48A: persisted DeterministicBinary64Receipt and explicit opt-in
-- numericalPolicy ('deterministic_binary64_v1') for durable portfolio risk jobs.
-- Existing populated risk.jobs rows receive 'exact_rational_portfolio_repricing_v1'
-- and NULL binary64_receipt without rewriting any retained result (D541).
BEGIN;
SET LOCAL search_path = pg_catalog;
SET LOCAL lock_timeout = '5s';

-- Canonical fence order (8ed4acb / 0519): security epoch before advisory lock.
SELECT 1 FROM security.epoch WHERE id = true FOR UPDATE;
SELECT pg_advisory_xact_lock(730849102);

-- ============================================================================
-- 0. D541 Predecessor Helper Upgrade Guards
-- ============================================================================
DO $guard$
DECLARE
  p pg_proc;
  actual_acl text[];
  spec record;
BEGIN
  FOR spec IN SELECT * FROM (VALUES
    ('risk.guard_inputs()',
     '8a7ed5a2ebf3321f15a8a541cbdde50dea9a23a0e978777ab523e5e6fb1c3c07',
     false, 'plpgsql',
     ARRAY['openetrm_security_owner=X/openetrm_security_owner']::text[]),
    ('risk.submit(uuid,uuid,uuid,uuid,timestamptz,jsonb,jsonb)',
     'ee9bd42a384505f812fc36d4544c22877666d6d9c10521bd9609bf6787ae8534',
     true, 'plpgsql',
     ARRAY[
       'openetrm_runtime=X/openetrm_security_owner',
       'openetrm_security_owner=X/openetrm_security_owner'
     ]::text[]),
    ('risk.finish_inline_report(uuid,uuid,jsonb,text)',
     'a316c083259708cf0e28ef4f9b446fb7be3d8e544ff514c035979e19cf02c887',
     true, 'plpgsql',
     ARRAY['openetrm_security_owner=X/openetrm_security_owner']::text[]),
    ('risk.summary_inline_report(risk.jobs)',
     '27ad18348e06b1a8fe8d5598f4c0f0d07b53d2cf58b17c0e91461e62b07cfad6',
     false, 'sql',
     ARRAY['openetrm_security_owner=X/openetrm_security_owner']::text[]),
    ('risk.read(uuid)',
     '4186761bda44fe7d00390c130ea0657f0900f54c016addff23d12c2ac7dff528',
     true, 'plpgsql',
     ARRAY[
       'openetrm_runtime=X/openetrm_security_owner',
       'openetrm_security_owner=X/openetrm_security_owner'
     ]::text[])
  ) v(signature, expected_sha, expected_secdef, expected_lang, expected_acl) LOOP
    SELECT * INTO STRICT p FROM pg_proc WHERE oid = to_regprocedure(spec.signature);
    -- Compare byte-sorted ACL entries independently of database locale.
    SELECT array_agg(x::text ORDER BY x::text COLLATE "C") INTO actual_acl
    FROM unnest(coalesce(p.proacl, acldefault('f', p.proowner))) x;
    IF encode(sha256(convert_to(pg_get_functiondef(p.oid), 'UTF8')), 'hex') <> spec.expected_sha
       OR p.proowner <> 'openetrm_security_owner'::regrole
       OR p.prosecdef IS DISTINCT FROM spec.expected_secdef
       OR p.provolatile <> 'v' OR p.proisstrict OR p.proleakproof OR p.proparallel <> 'u'
       OR (SELECT lanname FROM pg_language WHERE oid = p.prolang) <> spec.expected_lang
       OR p.proconfig IS DISTINCT FROM ARRAY['search_path=pg_catalog']
       OR actual_acl IS DISTINCT FROM spec.expected_acl
    THEN
      RAISE EXCEPTION 'p48a_receipt_upgrade: unexpected helper %', spec.signature;
    END IF;
  END LOOP;
EXCEPTION
  WHEN no_data_found THEN
    RAISE EXCEPTION 'p48a_receipt_upgrade: missing predecessor helper';
END$guard$;

-- ============================================================================
-- 1. Additive Schema Columns & Strict Invariants on risk.jobs
-- ============================================================================
ALTER TABLE risk.jobs
  ADD COLUMN numerical_policy text NOT NULL DEFAULT 'exact_rational_portfolio_repricing_v1',
  ADD COLUMN binary64_receipt jsonb,
  ADD CONSTRAINT risk_jobs_numerical_policy_check
    CHECK (numerical_policy IN ('exact_rational_portfolio_repricing_v1', 'deterministic_binary64_v1')),
  ADD CONSTRAINT risk_jobs_binary64_receipt_policy_check
    CHECK (
      (numerical_policy = 'exact_rational_portfolio_repricing_v1' AND binary64_receipt IS NULL)
      OR numerical_policy = 'deterministic_binary64_v1'
    ),
  ADD CONSTRAINT risk_jobs_binary64_receipt_completion_check
    CHECK (
      (state <> 'completed' AND binary64_receipt IS NULL)
      OR (
        state = 'completed'
        AND (
          (numerical_policy = 'exact_rational_portfolio_repricing_v1' AND binary64_receipt IS NULL)
          OR (
            numerical_policy = 'deterministic_binary64_v1'
            AND binary64_receipt IS NOT NULL
            AND jsonb_typeof(binary64_receipt) = 'object'
            AND binary64_receipt ?& ARRAY[
              'policyId',
              'reductionPolicy',
              'transcendentalPolicy',
              'cancellationWarningDigitsThreshold',
              'maxDegreeOfParallelism',
              'cancellationWarningCount'
            ]
            AND (binary64_receipt - ARRAY[
              'policyId',
              'reductionPolicy',
              'transcendentalPolicy',
              'cancellationWarningDigitsThreshold',
              'maxDegreeOfParallelism',
              'cancellationWarningCount'
            ]) = '{}'::jsonb
            AND binary64_receipt->>'policyId' = 'deterministic_binary64_v1'
            AND binary64_receipt->>'reductionPolicy' = 'canonical_pairwise_tree_v1'
            AND binary64_receipt->>'transcendentalPolicy' = 'ieee754_pure_chebyshev_laplace_v1'
            AND CASE
                  WHEN jsonb_typeof(binary64_receipt->'cancellationWarningDigitsThreshold') = 'number'
                  THEN (binary64_receipt->>'cancellationWarningDigitsThreshold')::numeric > 0
                   AND (binary64_receipt->>'cancellationWarningDigitsThreshold')::numeric <= 16
                  ELSE false
                END
            AND CASE
                  WHEN jsonb_typeof(binary64_receipt->'maxDegreeOfParallelism') = 'number'
                  THEN (binary64_receipt->>'maxDegreeOfParallelism')::numeric BETWEEN 1 AND 2147483647
                   AND (binary64_receipt->>'maxDegreeOfParallelism')::numeric = trunc((binary64_receipt->>'maxDegreeOfParallelism')::numeric)
                  ELSE false
                END
            AND CASE
                  WHEN jsonb_typeof(binary64_receipt->'cancellationWarningCount') = 'number'
                  THEN (binary64_receipt->>'cancellationWarningCount')::numeric BETWEEN 0 AND 2147483647
                   AND (binary64_receipt->>'cancellationWarningCount')::numeric = trunc((binary64_receipt->>'cancellationWarningCount')::numeric)
                  ELSE false
                END
          )
        )
      )
    );

-- ============================================================================
-- 2. Immutability Guard: numerical_policy immutable; binary64_receipt write-once
-- ============================================================================
CREATE OR REPLACE FUNCTION risk.guard_inputs() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog AS $$
BEGIN
 IF TG_OP = 'DELETE'
  OR OLD.http_submission IS NOT NULL AND NEW.http_submission IS DISTINCT FROM OLD.http_submission
  OR OLD.binary64_receipt IS NOT NULL AND NEW.binary64_receipt IS DISTINCT FROM OLD.binary64_receipt
  OR (to_jsonb(NEW) - ARRAY['state','attempt','worker_login','lease_token','lease_expires_at','attempt_security_generation','started_at','finished_at','result','error_code','http_submission','binary64_receipt'])
   IS DISTINCT FROM (to_jsonb(OLD) - ARRAY['state','attempt','worker_login','lease_token','lease_expires_at','attempt_security_generation','started_at','finished_at','result','error_code','http_submission','binary64_receipt'])
 THEN RAISE EXCEPTION 'risk_job_immutable' USING ERRCODE = '55000'; END IF;
 RETURN NEW;
END$$;
ALTER FUNCTION risk.guard_inputs() OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION risk.guard_inputs() FROM PUBLIC;

-- ============================================================================
-- 3. risk.submit: admit explicit exact_rational_portfolio_repricing_v1 or
--    deterministic_binary64_v1 (books-only static curve-bump sensitivity)
-- ============================================================================
CREATE OR REPLACE FUNCTION risk.submit(
  catalog uuid,
  operation uuid,
  context uuid,
  revision uuid,
  valuation_at timestamptz,
  request jsonb,
  frame jsonb
) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE
 c security.request_contexts;
 job risk.jobs;
 pin uuid;
 entry record;
 new_id uuid = gen_random_uuid();
 selected_policy text;
BEGIN
 PERFORM security.require_frame_inputs(catalog,revision,frame);
 PERFORM 1 FROM security.epoch FOR SHARE;
 SELECT * INTO c FROM security.request_contexts WHERE backend_pid=pg_backend_pid() AND transaction_id=pg_current_xact_id_if_assigned()
  AND runtime_login=session_user AND expires_at>clock_timestamp();
 IF c.id IS NULL OR NOT security.has_permission('RunScenario') OR NOT security.trading_access(catalog,'ReadTrades')
  OR(c.market_catalog_id,c.market_context_id,c.trading_as_of) IS DISTINCT FROM(catalog,context,valuation_at)
 THEN RAISE EXCEPTION 'risk_job_denied' USING ERRCODE='42501';END IF;
 IF operation IS NULL OR operation='00000000-0000-0000-0000-000000000000'::uuid OR context IS NULL OR revision IS NULL OR valuation_at IS NULL
  OR jsonb_typeof(request) IS DISTINCT FROM 'object' OR jsonb_typeof(frame) IS DISTINCT FROM 'object'
  OR pg_column_size(request)>1000000 OR pg_column_size(frame)>8000000
  OR coalesce(length(request->>'engineVersion'),0) NOT BETWEEN 1 AND 256
  OR jsonb_typeof(request->'bookIds') IS DISTINCT FROM 'array' OR jsonb_array_length(request->'bookIds') NOT BETWEEN 1 AND 4096
  OR request->'portfolioIds' IS DISTINCT FROM '[]'::jsonb OR jsonb_typeof(request->'stress') IS DISTINCT FROM 'array'
  OR request#>>'{context,knowledgeMode}' IS DISTINCT FROM 'retained'
  OR(request#>>'{context,contextId}')::uuid IS DISTINCT FROM context OR(frame->>'contextId')::uuid IS DISTINCT FROM context
  OR(request#>>'{context,snapshotId}')::uuid IS DISTINCT FROM(frame->>'id')::uuid OR(frame->>'id')::uuid IS NULL
  OR(frame->>'at')::timestamptz IS DISTINCT FROM valuation_at OR jsonb_typeof(frame->'observationIds') IS DISTINCT FROM 'array'
  OR jsonb_array_length(frame->'observationIds') NOT BETWEEN (CASE WHEN request#>>'{economic,policy,implementation}'='economic_lifecycle_no_variable_factors_v1' THEN 0 ELSE 1 END) AND 100000 OR jsonb_typeof(frame->'curveContracts') IS DISTINCT FROM 'object'
  OR jsonb_typeof(frame->'frozenObservationIds') IS DISTINCT FROM 'array'
  OR jsonb_array_length(frame->'frozenObservationIds')>jsonb_array_length(frame->'observationIds')
 THEN RAISE EXCEPTION 'risk_job_input';END IF;
 IF EXISTS(SELECT 1 FROM jsonb_array_elements_text(frame->'frozenObservationIds') frozen(value)
  WHERE NOT(frame->'observationIds' @> jsonb_build_array(frozen.value)))
  OR(SELECT count(*)<>count(DISTINCT value) FROM jsonb_array_elements_text(frame->'frozenObservationIds'))
 THEN RAISE EXCEPTION 'risk_job_input';END IF;
 selected_policy := request->>'numericalPolicy';
 IF request->>'convention' IS DISTINCT FROM 'portfolio_instrument_repricing_v1'
  OR selected_policy IS NULL
  OR selected_policy NOT IN ('exact_rational_portfolio_repricing_v1', 'deterministic_binary64_v1')
  OR jsonb_typeof(request->'pricingPolicy') IS DISTINCT FROM 'object'
  OR NOT(request->'pricingPolicy' ?& ARRAY['curveNumericalPolicy','riskNumericalPolicy','futuresConvention','swapConvention',
   'rateNumericalPolicy','discountInterpolationPolicy','bumpConvention','bumpBasis','bumpTicks'])
  OR jsonb_typeof(frame->'supplementalMarkets') IS DISTINCT FROM 'object'
  OR jsonb_typeof(frame->'swapMarketSelections') IS DISTINCT FROM 'object'
 THEN RAISE EXCEPTION 'risk_job_input';END IF;
 IF selected_policy = 'deterministic_binary64_v1' THEN
  IF request->>'detail' IS DISTINCT FROM 'books'
   OR coalesce(request->'joint', 'null'::jsonb) <> 'null'::jsonb
   OR coalesce(request->'parametric', 'null'::jsonb) <> 'null'::jsonb
   OR coalesce(request->'historical', 'null'::jsonb) <> 'null'::jsonb
   OR coalesce(request->'monteCarlo', 'null'::jsonb) <> 'null'::jsonb
   OR coalesce(request->'economic', 'null'::jsonb) <> 'null'::jsonb
   OR coalesce(request->'volatilityBumps', 'null'::jsonb) NOT IN ('null'::jsonb, '[]'::jsonb)
   OR coalesce(request->'volatilityStress', 'null'::jsonb) NOT IN ('null'::jsonb, '[]'::jsonb)
   OR coalesce(request->'volatilityDynamics', 'null'::jsonb) <> 'null'::jsonb
   OR coalesce(request->'reportingFx', 'null'::jsonb) <> 'null'::jsonb
   OR coalesce(request->'fxBumps', 'null'::jsonb) NOT IN ('null'::jsonb, '[]'::jsonb)
  THEN RAISE EXCEPTION 'risk_job_input';END IF;
 END IF;
 IF(SELECT count(*) FROM jsonb_each(frame->'supplementalMarkets'))>64
  OR frame->'swapMarketSelections' IS DISTINCT FROM
   (SELECT coalesce(jsonb_object_agg(key,value->'observationIds'),'{}'::jsonb) FROM jsonb_each(frame->'supplementalMarkets'))
 THEN RAISE EXCEPTION 'risk_job_input';END IF;
 -- The operation key is serialized before checking an earlier identical request.
 PERFORM pg_advisory_xact_lock(hashtextextended(c.tenant_id::text||c.workspace_id::text||c.actor_id::text||operation::text,730849136));
 SELECT * INTO job FROM risk.jobs WHERE(tenant_id,workspace_id,actor_id,request_id)=(c.tenant_id,c.workspace_id,c.actor_id,operation);
 IF FOUND THEN
  IF(job.catalog_id,job.context_id,job.revision_id,job.valuation_at,job.request,job.frame,job.delegation_id,job.api_token_id,job.numerical_policy)
   IS DISTINCT FROM(catalog,context,revision,valuation_at,request,frame,c.delegation_id,c.api_token_id,selected_policy) THEN RAISE EXCEPTION 'risk_job_conflict';END IF;
  RETURN risk.summary(risk.owner(job.id));
 END IF;
 IF NOT security.market_fact_visible(catalog,revision,NULL) OR NOT EXISTS(SELECT 1 FROM market_data.revisions r
  WHERE(r.catalog_id,r.id)=(catalog,revision) AND r.state='sealed' AND security.reference_access(r.reference_catalog_id,'ReadMarketData'))
  OR frame->>'originCloseId' IS NOT NULL AND NOT security.market_close_visible(catalog,(frame->>'originCloseId')::uuid)
 THEN RAISE EXCEPTION 'risk_job_denied' USING ERRCODE='42501';END IF;
 INSERT INTO risk.jobs(id,catalog_id,request_id,actor_id,tenant_id,workspace_id,delegation_id,api_token_id,context_id,revision_id,origin_close_id,valuation_at,request,frame,numerical_policy,security_generation,created_at,state,attempt)
 VALUES(new_id,catalog,operation,c.actor_id,c.tenant_id,c.workspace_id,c.delegation_id,c.api_token_id,context,revision,(frame->>'originCloseId')::uuid,valuation_at,request,frame,selected_policy,(SELECT generation FROM security.epoch),clock_timestamp(),'queued',0);
 FOR pin IN SELECT value::uuid FROM jsonb_array_elements_text(request->'bookIds') LOOP
  IF NOT EXISTS(SELECT 1 FROM trading.books b WHERE(b.catalog_id,b.id)=(catalog,pin) AND security.trading_visible(b.catalog_id,b.publication_order,b.effective_at)) THEN RAISE EXCEPTION 'risk_job_denied' USING ERRCODE='42501';END IF;
  INSERT INTO risk.job_books VALUES(catalog,new_id,pin);
 END LOOP;
 FOR pin IN SELECT value::uuid FROM jsonb_array_elements_text(frame->'observationIds') LOOP
  IF NOT EXISTS(SELECT 1 FROM market_data.observations o WHERE(o.catalog_id,o.id,o.definition_revision_id)=(catalog,pin,revision)
   AND o.observed_at<=valuation_at AND security.market_fact_visible(catalog,revision,pin)) THEN RAISE EXCEPTION 'risk_job_denied' USING ERRCODE='42501';END IF;
  INSERT INTO risk.job_observations VALUES(catalog,new_id,pin);
 END LOOP;
 FOR entry IN SELECT key,value FROM jsonb_each(frame->'curveContracts') LOOP
  IF jsonb_typeof(entry.value)<>'array' OR jsonb_array_length(entry.value)>100000 THEN RAISE EXCEPTION 'risk_job_input';END IF;
  FOR pin IN SELECT value::uuid FROM jsonb_array_elements_text(entry.value) LOOP
   INSERT INTO risk.job_contracts VALUES(catalog,new_id,revision,entry.key,pin);
  END LOOP;
 END LOOP;
 SELECT * INTO job FROM risk.jobs WHERE id=new_id;
 FOR entry IN SELECT key,value FROM jsonb_each(frame->'supplementalMarkets') LOOP
  PERFORM risk.retain_market(job,entry.key::uuid,entry.value);
 END LOOP;
 PERFORM risk.retain_connected(job,frame->'connectedMarkets');
 PERFORM risk.retain_axes(job,frame->'scenarioAxes');
 PERFORM risk.retain_parametric(job);
 job=risk.owner(new_id);
 RETURN risk.summary(job);
END$$;
ALTER FUNCTION risk.submit(uuid,uuid,uuid,uuid,timestamptz,jsonb,jsonb) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION risk.submit(uuid,uuid,uuid,uuid,timestamptz,jsonb,jsonb) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION risk.submit(uuid,uuid,uuid,uuid,timestamptz,jsonb,jsonb) TO openetrm_runtime;

-- ============================================================================
-- 4. risk.finish_inline_report: validate and persist binary64_receipt atomically
-- ============================================================================
CREATE OR REPLACE FUNCTION risk.finish_inline_report(
  job_id uuid,
  token uuid,
  payload jsonb,
  failure text
) RETURNS text
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE
 job risk.jobs;
 terminal text;
 source_report jsonb;
 receipt_json jsonb;
BEGIN
 job=risk.owned_attempt(job_id,token,true,true);
 IF job.state='cancellation_requested' THEN RETURN job.state;END IF;
 IF(failure IS NULL)=(payload IS NULL) OR failure IS NOT NULL AND failure!~'^[a-z_]{1,64}$'
  OR payload IS NOT NULL AND jsonb_typeof(payload)<>'object' THEN RAISE EXCEPTION 'risk_job_input';END IF;
 IF pg_column_size(payload)>32000000 THEN RAISE EXCEPTION 'risk_result_limit';END IF;
 terminal=CASE WHEN failure IS NULL THEN 'completed' ELSE 'failed' END;
 receipt_json := NULL;
 IF failure IS NULL THEN
  source_report := CASE WHEN payload ? 'reportStorage' THEN payload->'summary' ELSE payload END;
  IF source_report IS NULL OR jsonb_typeof(source_report) <> 'object' THEN
   RAISE EXCEPTION 'risk_job_input';
  END IF;
  IF job.numerical_policy = 'deterministic_binary64_v1' THEN
   receipt_json := source_report->'binary64Receipt';
   IF source_report->>'numericalPolicy' IS DISTINCT FROM 'deterministic_binary64_v1'
    OR receipt_json IS NULL OR jsonb_typeof(receipt_json) <> 'object'
    OR NOT (receipt_json ?& ARRAY[
      'policyId','reductionPolicy','transcendentalPolicy',
      'cancellationWarningDigitsThreshold','maxDegreeOfParallelism','cancellationWarningCount'
    ])
    OR (receipt_json - ARRAY[
      'policyId','reductionPolicy','transcendentalPolicy',
      'cancellationWarningDigitsThreshold','maxDegreeOfParallelism','cancellationWarningCount'
    ]) <> '{}'::jsonb
    OR receipt_json->>'policyId' IS DISTINCT FROM 'deterministic_binary64_v1'
    OR receipt_json->>'reductionPolicy' IS DISTINCT FROM 'canonical_pairwise_tree_v1'
    OR receipt_json->>'transcendentalPolicy' IS DISTINCT FROM 'ieee754_pure_chebyshev_laplace_v1'
    OR jsonb_typeof(receipt_json->'cancellationWarningDigitsThreshold') <> 'number'
    OR jsonb_typeof(receipt_json->'maxDegreeOfParallelism') <> 'number'
    OR jsonb_typeof(receipt_json->'cancellationWarningCount') <> 'number'
   THEN RAISE EXCEPTION 'risk_job_input';END IF;
   IF (receipt_json->>'cancellationWarningDigitsThreshold')::numeric <= 0
    OR (receipt_json->>'cancellationWarningDigitsThreshold')::numeric > 16
    OR (receipt_json->>'maxDegreeOfParallelism')::numeric NOT BETWEEN 1 AND 2147483647
    OR (receipt_json->>'maxDegreeOfParallelism')::numeric <> trunc((receipt_json->>'maxDegreeOfParallelism')::numeric)
    OR (receipt_json->>'cancellationWarningCount')::numeric NOT BETWEEN 0 AND 2147483647
    OR (receipt_json->>'cancellationWarningCount')::numeric <> trunc((receipt_json->>'cancellationWarningCount')::numeric)
   THEN RAISE EXCEPTION 'risk_job_input';END IF;
  ELSE
   IF (source_report ? 'binary64Receipt' AND source_report->'binary64Receipt' IS DISTINCT FROM 'null'::jsonb)
    OR source_report->>'numericalPolicy' = 'deterministic_binary64_v1'
   THEN RAISE EXCEPTION 'risk_job_input';END IF;
  END IF;
 END IF;
 UPDATE risk.jobs
  SET state=terminal,result=payload,binary64_receipt=receipt_json,error_code=failure,finished_at=clock_timestamp(),
      worker_login=NULL,lease_token=NULL,lease_expires_at=NULL
  WHERE id=job.id;
 -- Expiring grants and leases are clock boundaries even without an epoch write.
 PERFORM risk.worker();
 IF NOT risk.authorized(job) THEN RAISE EXCEPTION 'risk_job_authority_changed' USING ERRCODE='42501';END IF;
 IF job.lease_expires_at<=clock_timestamp() THEN RAISE EXCEPTION 'risk_job_fence' USING ERRCODE='42501';END IF;
 RETURN terminal;
END$$;
ALTER FUNCTION risk.finish_inline_report(uuid,uuid,jsonb,text) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION risk.finish_inline_report(uuid,uuid,jsonb,text) FROM PUBLIC,openetrm_runtime,openetrm_risk_worker;

-- ============================================================================
-- 5. risk.summary_inline_report: expose numericalPolicy and binary64Receipt
--    on risk.summary / risk.read / risk.list / risk.claim
-- ============================================================================
CREATE OR REPLACE FUNCTION risk.summary_inline_report(job risk.jobs)
 RETURNS jsonb
 LANGUAGE sql
 SET search_path TO 'pg_catalog'
AS $function$
 SELECT risk.summary_pre_economic_lifecycle(job)
 ||CASE WHEN job.request->>'convention'='portfolio_instrument_repricing_v1'
  THEN jsonb_build_object('numericalPolicy',job.numerical_policy,'binary64Receipt',job.binary64_receipt)
  ELSE '{}'::jsonb END
 ||CASE WHEN jsonb_typeof(job.request->'volatilityBumps')='array' AND jsonb_array_length(job.request->'volatilityBumps')>0
  THEN jsonb_build_object('shocks',jsonb_array_length(job.request->'bumps')+jsonb_array_length(job.request->'volatilityBumps'))
  ELSE '{}'::jsonb END
 ||CASE WHEN jsonb_typeof(job.request->'volatilityDynamics')='string'
  THEN jsonb_build_object('volatilityDynamics',job.request->'volatilityDynamics')
  ELSE '{}'::jsonb END
 ||CASE WHEN jsonb_typeof(job.request->'economic')='object'
 THEN jsonb_build_object('kind','economic_lifecycle','historyId',job.frame#>'{factorHistory,expectedManifestId}',
  'confidence',job.request#>'{economic,policy,confidence}','economicMethod',job.request#>'{economic,policy,implementation}',
  'scenarioCount',job.request#>'{economic,simulation,paths}') ELSE '{}'::jsonb END;
$function$;
ALTER FUNCTION risk.summary_inline_report(risk.jobs) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION risk.summary_inline_report(risk.jobs) FROM PUBLIC;

COMMIT;
