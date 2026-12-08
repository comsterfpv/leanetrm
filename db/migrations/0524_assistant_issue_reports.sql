-- Assistant bug reporting and local database storage (D559).
-- Extends D467 issue reporting with:
--  - explicit policy destination (local_database or public_repository) and automatic mode;
--  - an opt-in submit_issue_report agent tool gated by agent version, user grant and workspace automatic policy;
--  - local-only assistant provenance (never sent to a public repository);
--  - a workspace-wide administrator view with reviewed publication of local reports to the public repository.
BEGIN;
SET LOCAL lock_timeout='5s';
SET LOCAL statement_timeout='15s';
SET LOCAL search_path=pg_catalog;
SELECT 1 FROM security.epoch WHERE id FOR UPDATE;

-- Grant SubmitIssueReports to the agent reader role so an agent version that explicitly enables
-- submit_issue_report can receive a user's explicit delegation of SubmitIssueReports.
-- ManageIssueReporting stays administrator-only; human-only issue report RPCs still refuse delegated agents.
DO $$
BEGIN
 IF NOT EXISTS(SELECT 1 FROM security.roles WHERE id='a0000000-0000-0000-0000-000000000007' AND code='agent_reader') THEN
  RAISE EXCEPTION 'issue_report_roles' USING DETAIL='Missing agent_reader role';
 END IF;
 INSERT INTO security.role_permissions VALUES('a0000000-0000-0000-0000-000000000007','SubmitIssueReports') ON CONFLICT DO NOTHING;
END$$;

-- Register the opt-in submit_issue_report agent tool, require explicit grant coverage for it,
-- and add a dedicated issue_report_access source class so agents without workspace-read tools
-- can still use submit_issue_report under full revocation/replay enforcement.
DO $agent_tool_upgrade$
DECLARE signature text;definition text;before text;after text;
BEGIN
 signature:='assistant.agent_tools()';definition:=pg_get_functiondef(signature::regprocedure);
 before:='(''present_walkthrough'',ARRAY[''UseAssistantWorkspace''])';
 after:='(''submit_issue_report'',ARRAY[''SubmitIssueReports'']),'||before;
 IF (length(definition)-length(replace(definition,before,'')))/length(before)<>1 THEN
  RAISE EXCEPTION 'assistant_issue_reports: unexpected tool catalog';
 END IF;
 EXECUTE replace(definition,before,after);

 signature:='assistant.covering_grant(security.request_contexts,uuid,integer)';definition:=pg_get_functiondef(signature::regprocedure);
 before:='tool IN(''read_page_digest'',''present_walkthrough'')';
 after:='tool IN(''read_page_digest'',''present_walkthrough'',''submit_issue_report'')';
 IF (length(definition)-length(replace(definition,before,'')))/length(before)<>1 THEN
  RAISE EXCEPTION 'assistant_issue_reports: unexpected grant coverage';
 END IF;
 EXECUTE replace(definition,before,after);

 signature:='assistant.agent_access(assistant.turns,text,text,uuid,uuid)';definition:=pg_get_functiondef(signature::regprocedure);
 before:='WHEN ''job_access'' THEN permission=''ReadJobs'' AND market_catalog IS NULL AND reference_catalog IS NULL AND assistant.agent_permission(t,permission)';
 after:=before||E'\n  WHEN ''issue_report_access'' THEN permission=''SubmitIssueReports'' AND market_catalog IS NULL AND reference_catalog IS NULL AND assistant.agent_permission(t,permission)';
 IF (length(definition)-length(replace(definition,before,'')))/length(before)<>1 THEN
  RAISE EXCEPTION 'assistant_issue_reports: unexpected agent access';
 END IF;
 EXECUTE replace(definition,before,after);

 signature:='assistant.is_read_access(jsonb)';definition:=pg_get_functiondef(signature::regprocedure);
 before:='WHEN a->>''access''=''job_access'' THEN a->>''permission''=''ReadJobs'' AND jsonb_typeof(a->''catalogId'')=''null''';
 after:=before||E'\n  WHEN a->>''access''=''issue_report_access'' THEN a->>''permission''=''SubmitIssueReports'' AND jsonb_typeof(a->''catalogId'')=''null''';
 IF (length(definition)-length(replace(definition,before,'')))/length(before)<>1 THEN
  RAISE EXCEPTION 'assistant_issue_reports: unexpected source format';
 END IF;
 EXECUTE replace(definition,before,after);

 signature:='assistant.sources_readable(uuid)';definition:=pg_get_functiondef(signature::regprocedure);
 before:='WHEN ''job_access'' THEN security.has_permission(s.permission)';
 after:=before||E'\n  WHEN ''issue_report_access'' THEN security.has_permission(s.permission)';
 IF (length(definition)-length(replace(definition,before,'')))/length(before)<>1 THEN
  RAISE EXCEPTION 'assistant_issue_reports: unexpected source replay';
 END IF;
 EXECUTE replace(definition,before,after);
END$agent_tool_upgrade$;

ALTER TABLE assistant.tool_read_access DROP CONSTRAINT tool_read_access_check, ADD CONSTRAINT tool_read_access_check CHECK(CASE access
 WHEN 'market_access' THEN permission='ReadMarketData' AND market_catalog_id IS NOT NULL AND reference_catalog_id IS NULL
 WHEN 'reference_access' THEN permission='ReadMarketData' AND market_catalog_id IS NULL AND reference_catalog_id IS NOT NULL
 WHEN 'workspace_market_access' THEN permission='ReadMarketData' AND market_catalog_id IS NOT NULL AND reference_catalog_id IS NULL
 WHEN 'workspace_reference_access' THEN permission='ReadMarketData' AND market_catalog_id IS NULL AND reference_catalog_id IS NOT NULL
 WHEN 'trading_access' THEN permission IN('ReadTrades','ReadTradeParties') AND market_catalog_id IS NOT NULL AND reference_catalog_id IS NULL
 WHEN 'job_access' THEN permission='ReadJobs' AND market_catalog_id IS NULL AND reference_catalog_id IS NULL
 WHEN 'issue_report_access' THEN permission='SubmitIssueReports' AND market_catalog_id IS NULL AND reference_catalog_id IS NULL
 WHEN 'workspace_access' THEN market_catalog_id IS NULL AND reference_catalog_id IS NULL
 WHEN 'workspace_installation_jobs' THEN permission='UseAssistantWorkspace' AND market_catalog_id IS NULL AND reference_catalog_id IS NULL
 WHEN 'workspace_installation_infrastructure' THEN permission='UseAssistantWorkspace' AND market_catalog_id IS NULL AND reference_catalog_id IS NULL
 ELSE false END);

-- Extend issue reporting policy with explicit destination and automatic mode (D541 one-time representation conversion).
-- Pre-0524 command receipts in issue_report_policy_commands are retained unmodified as received evidence.
ALTER TABLE assistant.issue_report_policy_versions ADD COLUMN destination text;
ALTER TABLE assistant.issue_report_policy_commands ADD COLUMN destination text;

ALTER TABLE assistant.issue_report_policy_versions DISABLE TRIGGER immutable;
UPDATE assistant.issue_report_policy_versions SET destination='public_repository' WHERE mode='review_required';
ALTER TABLE assistant.issue_report_policy_versions ENABLE TRIGGER immutable;

DO $$
DECLARE c record;
BEGIN
 FOR c IN SELECT conname FROM pg_constraint
  WHERE conrelid='assistant.issue_report_policy_versions'::regclass AND contype='c'
   AND position('is_issue_report_policy' in pg_get_constraintdef(oid))>0 LOOP
  EXECUTE format('ALTER TABLE assistant.issue_report_policy_versions DROP CONSTRAINT %I',c.conname);
 END LOOP;
END$$;

DROP FUNCTION assistant.save_issue_report_policy(uuid,integer,text,integer);
DROP FUNCTION assistant.is_issue_report_policy(text,integer);

CREATE FUNCTION assistant.is_issue_report_policy(mode text,daily_limit integer,destination text) RETURNS boolean
LANGUAGE sql IMMUTABLE SET search_path=pg_catalog AS $$
 SELECT coalesce(
  mode='disabled' AND daily_limit IS NULL AND destination IS NULL
  OR mode IN('review_required','automatic') AND daily_limit BETWEEN 1 AND 50 AND destination IN('local_database','public_repository'),
  false);
$$;

ALTER TABLE assistant.issue_report_policy_versions
 ADD CONSTRAINT issue_report_policy_valid CHECK(assistant.is_issue_report_policy(mode,daily_limit,destination));

-- Extend issue_reports with local database storage, assistant provenance and admin publication.
CREATE FUNCTION assistant.is_issue_report_repository(repository text) RETURNS boolean
LANGUAGE sql IMMUTABLE SET search_path=pg_catalog AS $$
 SELECT coalesce(repository~'^[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9._-]{1,100}$' AND repository!~'/[.]{1,2}$',false);
$$;

CREATE OR REPLACE FUNCTION assistant.is_issue_report_content(kind text,title text,body text,repository text) RETURNS boolean
LANGUAGE sql IMMUTABLE SET search_path=pg_catalog AS $$
 SELECT coalesce(kind IN('bug','request','question')
  AND length(title) BETWEEN 1 AND 120 AND title!~'[\u0001-\u001F\u007F-\u009F\u061C\u200E\u200F\u2028-\u202E\u2066-\u2069]'
  AND length(body) BETWEEN 1 AND 4000 AND body!~'[\u0001-\u0008\u000B\u000C\u000E-\u001F\u007F-\u009F\u061C\u200E\u200F\u2028-\u202E\u2066-\u2069]'
  AND title~'[^\u0009-\u000D\u0020\u00A0\u1680\u2000-\u200D\u202F\u205F\u2060\u3000\uFEFF]'
  AND body~'[^\u0009-\u000D\u0020\u00A0\u1680\u2000-\u200D\u202F\u205F\u2060\u3000\uFEFF]'
  AND (repository IS NULL OR assistant.is_issue_report_repository(repository)),false);
$$;

ALTER TABLE assistant.issue_reports
 ALTER COLUMN repository DROP NOT NULL,
 ADD COLUMN destination text NOT NULL DEFAULT 'public_repository',
 ADD COLUMN submitted_by text NOT NULL DEFAULT 'human',
 ADD COLUMN agent_id uuid REFERENCES assistant.agents(id),
 ADD COLUMN agent_version integer,
 ADD COLUMN turn_id uuid REFERENCES assistant.turns(id),
 ADD COLUMN turn_step integer,
 ADD COLUMN source_page text,
 ADD COLUMN published_by_id uuid REFERENCES security.principals(id),
 ADD COLUMN dispatched_by_id uuid REFERENCES security.principals(id),
 ADD COLUMN first_dispatched_at timestamptz;

ALTER TABLE assistant.issue_reports
 ALTER COLUMN destination DROP DEFAULT,
 ALTER COLUMN submitted_by DROP DEFAULT,
 ADD FOREIGN KEY(agent_id,agent_version) REFERENCES assistant.agent_versions(agent_id,version);

DO $$
DECLARE c record;
BEGIN
 FOR c IN SELECT conname,pg_get_constraintdef(oid) def FROM pg_constraint
  WHERE conrelid='assistant.issue_reports'::regclass AND contype='c' LOOP
  IF position('state' in c.def)>0 OR position('attempt' in c.def)>0 OR position('issue_number' in c.def)>0
   OR position('settled_at' in c.def)>0 OR position('is_issue_report_content' in c.def)>0 THEN
   EXECUTE format('ALTER TABLE assistant.issue_reports DROP CONSTRAINT %I',c.conname);
  END IF;
 END LOOP;
END$$;

ALTER TABLE assistant.issue_reports
 ADD CONSTRAINT issue_reports_destination_check CHECK(destination IN('local_database','public_repository')),
 ADD CONSTRAINT issue_reports_submitted_by_check CHECK(submitted_by IN('human','assistant_reviewed','assistant_automatic')),
 ADD CONSTRAINT issue_reports_content_check CHECK(assistant.is_issue_report_content(kind,title,body,repository)),
 ADD CONSTRAINT issue_reports_state_check CHECK(state IN('stored_locally','pending','dispatching','submitted','failed','uncertain','abandoned')),
 ADD CONSTRAINT issue_reports_attempt_check CHECK(attempt>=0),
 ADD CONSTRAINT issue_reports_repository_check CHECK((destination='local_database' AND state='stored_locally')=(repository IS NULL)),
 ADD CONSTRAINT issue_reports_link_check CHECK(issue_number IS NULL AND issue_url IS NULL OR repository IS NOT NULL AND assistant.is_issue_report_link(repository,issue_number,issue_url)),
 ADD CONSTRAINT issue_reports_submitted_check CHECK((state='submitted')=(issue_number IS NOT NULL)),
 ADD CONSTRAINT issue_reports_settled_check CHECK((state IN('submitted','failed','abandoned'))=(settled_at IS NOT NULL)),
 ADD CONSTRAINT issue_reports_dispatch_check CHECK((attempt>0)=(dispatch_admitted_at IS NOT NULL)
  AND (attempt=0)=(state IN('stored_locally','pending') OR state='abandoned' AND dispatch_admitted_at IS NULL)
  AND (first_dispatched_at IS NULL OR attempt>0)),
 ADD CONSTRAINT issue_reports_provenance_check CHECK(
  (submitted_by='human')=(turn_id IS NULL)
  AND num_nulls(turn_id,agent_id,agent_version,turn_step,source_page) IN(0,5)
  AND (turn_step IS NULL OR turn_step>0)
  AND (source_page IS NULL OR source_page~'^[a-z][a-z0-9_]{0,63}$')),
 ADD CONSTRAINT issue_reports_published_by_check CHECK(published_by_id IS NULL OR destination='local_database');

CREATE INDEX issue_reports_by_workspace ON assistant.issue_reports(tenant_id,workspace_id,requested_at DESC,id);
CREATE UNIQUE INDEX issue_reports_by_turn_step ON assistant.issue_reports(turn_id,turn_step) WHERE turn_id IS NOT NULL;

-- Policy and report views.
CREATE OR REPLACE FUNCTION assistant.issue_report_policy_view(v assistant.issue_report_policy_versions) RETURNS jsonb
LANGUAGE sql IMMUTABLE SET search_path=pg_catalog AS $$
 SELECT jsonb_build_object('version',v.version,'mode',v.mode,'destination',v.destination,'dailyLimit',v.daily_limit);
$$;

CREATE OR REPLACE FUNCTION assistant.issue_report_view(x assistant.issue_reports) RETURNS jsonb
LANGUAGE sql STABLE SET search_path=pg_catalog AS $$
 SELECT jsonb_build_object(
  'id',x.id,'requestId',x.request_id,'kind',x.kind,'title',x.title,
  'destination',x.destination,'repository',x.repository,'submittedBy',x.submitted_by,
  'agentName',(SELECT a.name FROM assistant.agents a WHERE a.id=x.agent_id),
  'agentVersion',x.agent_version,'sourcePage',x.source_page,
  'state',x.state,'attempt',x.attempt,'issueNumber',x.issue_number,'issueUrl',x.issue_url,
  'errorCode',x.error_code,'requestedAt',x.requested_at,'settledAt',x.settled_at,
  'decisions',CASE
   WHEN x.destination='public_repository' AND x.state='uncertain' THEN '["look","resend","abandon"]'::jsonb
   WHEN x.destination='public_repository' AND x.state='pending' THEN '["abandon"]'::jsonb
   ELSE '[]'::jsonb END);
$$;

CREATE FUNCTION assistant.workspace_issue_report_view(x assistant.issue_reports) RETURNS jsonb
LANGUAGE sql STABLE SET search_path=pg_catalog AS $$
 SELECT assistant.issue_report_view(x)||jsonb_build_object(
  'body',x.body,
  'policyVersion',x.policy_version,
  'actorName',coalesce((SELECT m.display_name FROM security.workspace_memberships m
   WHERE(m.tenant_id,m.workspace_id,m.principal_id)=(x.tenant_id,x.workspace_id,x.actor_id)),'Unknown member'),
  'publishedByName',CASE WHEN x.published_by_id IS NOT NULL THEN coalesce((SELECT m.display_name FROM security.workspace_memberships m
   WHERE(m.tenant_id,m.workspace_id,m.principal_id)=(x.tenant_id,x.workspace_id,x.published_by_id)),'Unknown administrator') END,
  'turnId',x.turn_id,'turnStep',x.turn_step,
  'adminDecisions',CASE
   WHEN x.destination='local_database' AND x.state IN('stored_locally','failed') THEN '["publish"]'::jsonb
   WHEN x.state='uncertain' THEN '["look","resend","abandon"]'::jsonb
   WHEN x.state='pending' THEN '["abandon"]'::jsonb
   ELSE '[]'::jsonb END);
$$;

CREATE FUNCTION assistant.workspace_issue_report(c security.request_contexts,report uuid) RETURNS assistant.issue_reports
LANGUAGE plpgsql VOLATILE SET search_path=pg_catalog AS $$
DECLARE x assistant.issue_reports;
BEGIN
 SELECT * INTO x FROM assistant.issue_reports s
  WHERE s.id=report AND(s.tenant_id,s.workspace_id)=(c.tenant_id,c.workspace_id) FOR UPDATE;
 IF NOT FOUND THEN RAISE EXCEPTION 'issue_report_not_found';END IF;
 IF x.state='dispatching' AND x.dispatch_admitted_at<=clock_timestamp()-interval '2 minutes' THEN
  UPDATE assistant.issue_reports SET state='uncertain',error_code='outcome_unknown',dispatched_by_id=NULL WHERE id=x.id RETURNING * INTO x;
 END IF;
 RETURN x;
END$$;

-- Policy administration.
CREATE FUNCTION assistant.save_issue_report_policy(request uuid,expected integer,setting text,bound integer,target text) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE c security.request_contexts:=assistant.issue_report_actor('ManageIssueReporting');previous assistant.issue_report_policy_commands;head assistant.issue_report_policy_versions;
BEGIN
 IF request IS NULL OR request='00000000-0000-0000-0000-000000000000' OR expected IS NULL OR expected<0
  OR NOT assistant.is_issue_report_policy(setting,bound,target) THEN
  RAISE EXCEPTION 'issue_report_policy_input';
 END IF;
 PERFORM pg_advisory_xact_lock(hashtextextended(c.workspace_id::text||':issue_report_policy',0));
 c:=assistant.issue_report_actor('ManageIssueReporting');
 SELECT * INTO previous FROM assistant.issue_report_policy_commands x
  WHERE(x.tenant_id,x.workspace_id,x.actor_id,x.request_id)=(c.tenant_id,c.workspace_id,c.actor_id,request);
 IF FOUND THEN
  IF(previous.expected_version,previous.mode,previous.daily_limit,previous.destination) IS DISTINCT FROM(expected,setting,bound,target) THEN
   RAISE EXCEPTION 'issue_report_policy_conflict';
  END IF;
  RETURN(SELECT assistant.issue_report_policy_view(v) FROM assistant.issue_report_policy_versions v
   WHERE(v.tenant_id,v.workspace_id,v.version)=(c.tenant_id,c.workspace_id,previous.version));
 END IF;
 head:=assistant.issue_report_policy(c.tenant_id,c.workspace_id);
 IF coalesce(head.version,0)<>expected THEN RAISE EXCEPTION 'issue_report_policy_version_conflict';END IF;
 IF head.version IS NULL OR(head.mode,head.daily_limit,head.destination) IS DISTINCT FROM(setting,bound,target) THEN
  INSERT INTO assistant.issue_report_policy_versions(tenant_id,workspace_id,version,mode,daily_limit,actor_id,recorded_at,destination)
   VALUES(c.tenant_id,c.workspace_id,expected+1,setting,bound,c.actor_id,clock_timestamp(),target) RETURNING * INTO head;
 END IF;
 INSERT INTO assistant.issue_report_policy_commands(tenant_id,workspace_id,actor_id,request_id,expected_version,mode,daily_limit,version,destination)
  VALUES(c.tenant_id,c.workspace_id,c.actor_id,request,expected,setting,bound,head.version,target);
 c:=assistant.issue_report_actor('ManageIssueReporting');
 RETURN assistant.issue_report_policy_view(head);
END$$;

-- Personal issue reports.
CREATE OR REPLACE FUNCTION assistant.my_issue_reports() RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE c security.request_contexts:=assistant.issue_report_actor('SubmitIssueReports');head assistant.issue_report_policy_versions;
BEGIN
 PERFORM assistant.own_issue_report(c,s.id) FROM assistant.issue_reports s
  WHERE(s.tenant_id,s.workspace_id,s.actor_id)=(c.tenant_id,c.workspace_id,c.actor_id) AND s.state='dispatching';
 head:=assistant.issue_report_policy(c.tenant_id,c.workspace_id);
 RETURN jsonb_build_object('mode',head.mode,'destination',head.destination,
  'submissions',coalesce((SELECT jsonb_agg(assistant.issue_report_view(s) ORDER BY s.requested_at DESC,s.id)
   FROM(SELECT * FROM assistant.issue_reports WHERE(tenant_id,workspace_id,actor_id)=(c.tenant_id,c.workspace_id,c.actor_id)
    ORDER BY requested_at DESC,id LIMIT 25)s),'[]'::jsonb));
END$$;

DROP FUNCTION assistant.request_issue_report(uuid,text,text,text,text);

CREATE FUNCTION assistant.request_issue_report(request uuid,category text,subject text,description text,tracker text,review_turn uuid,review_step integer) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE c security.request_contexts:=assistant.issue_report_actor('SubmitIssueReports');previous assistant.issue_reports;head assistant.issue_report_policy_versions;
 t assistant.turns;origin text:='human';page text:=NULL;step_input jsonb;proposal_body jsonb;
BEGIN
 IF request IS NULL OR request='00000000-0000-0000-0000-000000000000'
  OR NOT assistant.is_issue_report_content(category,subject,description,tracker)
  OR (review_turn IS NULL)<>(review_step IS NULL) OR review_step IS NOT NULL AND review_step<1 THEN
  RAISE EXCEPTION 'issue_report_input';
 END IF;
 IF review_turn IS NOT NULL THEN
  SELECT s.input INTO step_input FROM assistant.turns x
   JOIN assistant.action_authorizations a ON(a.turn_id,a.step)=(x.id,review_step)
   JOIN assistant.tool_steps s ON(s.turn_id,s.ordinal)=(x.id,review_step)
   WHERE(x.id,x.tenant_id,x.workspace_id,x.owner_id,a.actor_id)=(review_turn,c.tenant_id,c.workspace_id,c.actor_id,c.actor_id)
    AND s.tool='propose_page_action' AND s.operation='workspace.propose_v1' AND s.code IS NULL
    AND s.input->>'operation'='issue-reports_command_v1';
  IF NOT FOUND THEN RAISE EXCEPTION 'issue_report_input';END IF;
  SELECT * INTO t FROM assistant.turns WHERE id=review_turn;
  IF jsonb_typeof(step_input->'inputJson')<>'string' THEN RAISE EXCEPTION 'issue_report_input';END IF;
  proposal_body:=(step_input->>'inputJson')::jsonb->'body';
  IF proposal_body IS NULL OR jsonb_typeof(proposal_body)<>'object'
   OR(proposal_body->>'kind',proposal_body->>'title',proposal_body->>'body') IS DISTINCT FROM(category,subject,description) THEN
   RAISE EXCEPTION 'issue_report_input';
  END IF;
  page:=nullif(assistant.focused_panel(t.page_report)->>'kind','');
  IF page IS NULL OR page!~'^[a-z][a-z0-9_]{0,63}$' THEN RAISE EXCEPTION 'issue_report_input';END IF;
  origin:='assistant_reviewed';
 END IF;
 PERFORM pg_advisory_xact_lock(hashtextextended(c.workspace_id::text||':issue_report_request:'||c.actor_id::text,0));
 c:=assistant.issue_report_actor('SubmitIssueReports');
 SELECT * INTO previous FROM assistant.issue_reports s
  WHERE(s.tenant_id,s.workspace_id,s.actor_id,s.request_id)=(c.tenant_id,c.workspace_id,c.actor_id,request);
 IF FOUND THEN
  IF(previous.kind,previous.title,previous.body) IS DISTINCT FROM(category,subject,description) THEN RAISE EXCEPTION 'issue_report_conflict';END IF;
  RETURN assistant.issue_report_view(assistant.own_issue_report(c,previous.id));
 END IF;
 head:=assistant.issue_report_policy(c.tenant_id,c.workspace_id);
 IF head.version IS NULL OR head.mode='disabled' THEN RAISE EXCEPTION 'issue_reporting_disabled';END IF;
 IF head.destination='public_repository' AND tracker IS NULL THEN RAISE EXCEPTION 'issue_tracker_unconfigured';END IF;
 IF(SELECT count(*) FROM assistant.issue_reports s WHERE(s.tenant_id,s.workspace_id,s.actor_id)=(c.tenant_id,c.workspace_id,c.actor_id)
   AND s.requested_at>clock_timestamp()-interval '24 hours' AND NOT(s.state='abandoned' AND s.attempt=0))>=head.daily_limit THEN
  RAISE EXCEPTION 'issue_report_limit';
 END IF;
 INSERT INTO assistant.issue_reports(id,tenant_id,workspace_id,actor_id,request_id,kind,title,body,repository,policy_version,marker,
   state,attempt,requested_at,destination,submitted_by,agent_id,agent_version,turn_id,turn_step,source_page)
  VALUES(gen_random_uuid(),c.tenant_id,c.workspace_id,c.actor_id,request,category,subject,description,
   CASE WHEN head.destination='public_repository' THEN tracker END,head.version,gen_random_uuid(),
   CASE WHEN head.destination='local_database' THEN 'stored_locally' ELSE 'pending' END,0,clock_timestamp(),
   head.destination,origin,t.agent_id,t.agent_version,t.id,review_step,page)
  RETURNING * INTO previous;
 RETURN assistant.issue_report_view(previous);
END$$;

CREATE OR REPLACE FUNCTION assistant.dispatch_issue_report(c security.request_contexts,x assistant.issue_reports) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SET search_path=pg_catalog AS $$
DECLARE head assistant.issue_report_policy_versions:=assistant.issue_report_policy(c.tenant_id,c.workspace_id);
BEGIN
 IF head.version IS NULL OR head.mode='disabled' OR head.destination<>'public_repository' THEN RAISE EXCEPTION 'issue_reporting_disabled';END IF;
 IF x.destination<>'public_repository' OR x.repository IS NULL THEN RAISE EXCEPTION 'issue_report_transition';END IF;
 UPDATE assistant.issue_reports SET state='dispatching',attempt=attempt+1,dispatch_admitted_at=clock_timestamp(),
  first_dispatched_at=coalesce(first_dispatched_at,clock_timestamp()),error_code=NULL WHERE id=x.id RETURNING * INTO x;
 RETURN jsonb_build_object('id',x.id,'attempt',x.attempt,'marker',x.marker,'repository',x.repository,'kind',x.kind,'title',x.title,'body',x.body,
  'requestedAt',coalesce(x.first_dispatched_at,x.requested_at),'checkEarlier',x.attempt>1);
END$$;

CREATE OR REPLACE FUNCTION assistant.complete_issue_report(report uuid,expected integer,outcome text,number bigint,url text,code text) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE c security.request_contexts:=assistant.issue_report_actor(NULL);x assistant.issue_reports;
BEGIN
 IF expected IS NULL OR expected<1 OR NOT coalesce(
   outcome='submitted' AND number IS NOT NULL AND url IS NOT NULL AND code IS NULL
   OR outcome IN('failed','uncertain') AND number IS NULL AND url IS NULL AND code~'^[a-z][a-z0-9_]{0,63}$',false) THEN
  RAISE EXCEPTION 'issue_report_input';
 END IF;
 x:=assistant.own_issue_report(c,report);
 IF x.destination<>'public_repository' THEN RAISE EXCEPTION 'issue_report_transition';END IF;
 IF outcome='submitted' AND(x.repository IS NULL OR NOT assistant.is_issue_report_link(x.repository,number,url)) THEN RAISE EXCEPTION 'issue_report_input';END IF;
 IF(x.attempt,x.state,x.issue_number,x.issue_url) IS NOT DISTINCT FROM(expected,outcome,number,url) AND(outcome='submitted' OR x.error_code=code) THEN
  RETURN assistant.issue_report_view(x);
 END IF;
 IF x.attempt<>expected OR x.state NOT IN('dispatching','uncertain') THEN RAISE EXCEPTION 'issue_report_fence';END IF;
 UPDATE assistant.issue_reports SET state=outcome,issue_number=number,issue_url=url,error_code=code,dispatched_by_id=NULL,
  settled_at=CASE WHEN outcome<>'uncertain' THEN clock_timestamp() END WHERE id=x.id RETURNING * INTO x;
 RETURN assistant.issue_report_view(x);
END$$;

CREATE OR REPLACE FUNCTION assistant.admit_issue_report_resend(report uuid,expected integer) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE c security.request_contexts:=assistant.issue_report_actor(NULL);x assistant.issue_reports;
BEGIN
 IF expected IS NULL OR expected<1 THEN RAISE EXCEPTION 'issue_report_input';END IF;
 x:=assistant.own_issue_report(c,report);
 IF x.destination<>'public_repository' THEN RAISE EXCEPTION 'issue_report_transition';END IF;
 IF x.attempt=expected+1 THEN RETURN NULL;END IF;
 IF x.attempt<>expected THEN RAISE EXCEPTION 'issue_report_fence';END IF;
 IF x.state<>'uncertain' THEN RAISE EXCEPTION 'issue_report_transition';END IF;
 c:=assistant.issue_report_actor('SubmitIssueReports');
 IF x.dispatch_admitted_at>clock_timestamp()-interval '2 minutes' THEN RAISE EXCEPTION 'issue_report_wait';END IF;
 RETURN assistant.dispatch_issue_report(c,x);
END$$;

CREATE OR REPLACE FUNCTION assistant.admit_issue_report_lookup(report uuid) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE c security.request_contexts:=assistant.issue_report_actor(NULL);x assistant.issue_reports;
BEGIN
 x:=assistant.own_issue_report(c,report);
 c:=assistant.issue_report_actor('SubmitIssueReports');
 IF x.destination<>'public_repository' OR x.state<>'uncertain' THEN RETURN NULL;END IF;
 IF x.lookup_admitted_at>clock_timestamp()-interval '1 minute' THEN RAISE EXCEPTION 'issue_report_wait';END IF;
 UPDATE assistant.issue_reports SET lookup_admitted_at=clock_timestamp() WHERE id=x.id;
 RETURN jsonb_build_object('id',x.id,'attempt',x.attempt,'marker',x.marker,'repository',x.repository,'requestedAt',coalesce(x.first_dispatched_at,x.requested_at));
END$$;

CREATE OR REPLACE FUNCTION assistant.abandon_issue_report(report uuid,expected integer) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE c security.request_contexts:=assistant.issue_report_actor(NULL);x assistant.issue_reports;
BEGIN
 IF expected IS NULL OR expected<0 THEN RAISE EXCEPTION 'issue_report_input';END IF;
 x:=assistant.own_issue_report(c,report);
 IF x.destination<>'public_repository' THEN RAISE EXCEPTION 'issue_report_transition';END IF;
 IF x.attempt<>expected THEN RAISE EXCEPTION 'issue_report_fence';END IF;
 IF x.state='abandoned' THEN RETURN assistant.issue_report_view(x);END IF;
 IF x.state NOT IN('pending','uncertain') THEN RAISE EXCEPTION 'issue_report_transition';END IF;
 UPDATE assistant.issue_reports SET state='abandoned',settled_at=clock_timestamp(),dispatched_by_id=NULL WHERE id=x.id RETURNING * INTO x;
 RETURN assistant.issue_report_view(x);
END$$;

-- Automatic assistant submission: requires live delegated agent context with SubmitIssueReports,
-- running fenced turn whose agent version enables submit_issue_report, live session/sources,
-- D549 page settings permitting the tool, and workspace automatic mode.
CREATE FUNCTION assistant.request_agent_issue_report(turn uuid,token bytea,step integer,request uuid,category text,subject text,description text,tracker text) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE c security.request_contexts;t assistant.turns;a assistant.agents;v assistant.agent_versions;
 previous assistant.issue_reports;head assistant.issue_report_policy_versions;page text;now_ts timestamptz;
BEGIN
 SELECT * INTO c FROM security.request_contexts WHERE backend_pid=pg_backend_pid()
  AND transaction_id=pg_current_xact_id_if_assigned() AND runtime_login=session_user AND expires_at>clock_timestamp();
 IF c.id IS NULL OR c.delegation_id IS NULL OR NOT security.has_permission('SubmitIssueReports') THEN
  RAISE EXCEPTION 'No current agent issue report permission' USING ERRCODE='42501';
 END IF;
 t:=assistant.fenced_turn(turn,token);
 SELECT x.* INTO a FROM assistant.agents x WHERE x.id=t.agent_id;
 SELECT x.* INTO v FROM assistant.agent_versions x WHERE(x.agent_id,x.version)=(t.agent_id,t.agent_version);
 IF (t.tenant_id,t.workspace_id,t.delegation_id,a.principal_id) IS DISTINCT FROM(c.tenant_id,c.workspace_id,c.delegation_id,c.actor_id)
  OR t.state<>'running' OR t.publication_refused_at IS NOT NULL OR t.session_ends_at<=clock_timestamp()
  OR NOT assistant.turn_authorized(t) OR NOT assistant.sources_accessible(t)
  OR NOT 'submit_issue_report'=ANY(v.tools) THEN
  RAISE EXCEPTION 'No current agent issue report permission' USING ERRCODE='42501';
 END IF;
 page:=nullif(assistant.focused_panel(t.page_report)->>'kind','');
 IF step IS NULL OR step<1 OR request IS NULL OR request='00000000-0000-0000-0000-000000000000'
  OR page IS NULL OR page!~'^[a-z][a-z0-9_]{0,63}$'
  OR NOT assistant.is_issue_report_content(category,subject,description,tracker) THEN
  RAISE EXCEPTION 'issue_report_input';
 END IF;
 IF coalesce(
  (SELECT pv.settings->'tools'->>'submit_issue_report' FROM assistant.turn_page_setting_pins p
   JOIN assistant.page_setting_versions pv ON(pv.tenant_id,pv.workspace_id,pv.scope,pv.version)=(p.tenant_id,p.workspace_id,p.scope,p.version)
   WHERE p.turn_id=t.id AND p.scope=page),
  (SELECT pv.settings->'tools'->>'submit_issue_report' FROM assistant.turn_page_setting_pins p
   JOIN assistant.page_setting_versions pv ON(pv.tenant_id,pv.workspace_id,pv.scope,pv.version)=(p.tenant_id,p.workspace_id,p.scope,p.version)
   WHERE p.turn_id=t.id AND p.scope='application')
 )='deny' THEN
  RAISE EXCEPTION 'page_setting_denied';
 END IF;
 PERFORM pg_advisory_xact_lock(hashtextextended(t.workspace_id::text||':issue_report_request:'||t.owner_id::text,0));
 IF NOT security.has_permission('SubmitIssueReports') OR NOT assistant.turn_authorized(t)
  OR NOT assistant.sources_accessible(t) OR t.session_ends_at<=clock_timestamp() THEN
  RAISE EXCEPTION 'No current agent issue report permission' USING ERRCODE='42501';
 END IF;
 SELECT * INTO previous FROM assistant.issue_reports s
  WHERE(s.tenant_id,s.workspace_id,s.actor_id,s.request_id)=(t.tenant_id,t.workspace_id,t.owner_id,request) FOR UPDATE;
 IF FOUND THEN
  IF(previous.kind,previous.title,previous.body) IS DISTINCT FROM(category,subject,description) THEN RAISE EXCEPTION 'issue_report_conflict';END IF;
  IF previous.state='dispatching' AND previous.dispatch_admitted_at<=clock_timestamp()-interval '2 minutes' THEN
   UPDATE assistant.issue_reports SET state='uncertain',error_code='outcome_unknown',dispatched_by_id=NULL WHERE id=previous.id RETURNING * INTO previous;
  END IF;
  RETURN jsonb_build_object('report',assistant.issue_report_view(previous),'claim',NULL);
 END IF;
 head:=assistant.issue_report_policy(t.tenant_id,t.workspace_id);
 IF head.version IS NULL OR head.mode='disabled' THEN RAISE EXCEPTION 'issue_reporting_disabled';END IF;
 IF head.mode='review_required' THEN RAISE EXCEPTION 'issue_reporting_review_required';END IF;
 IF head.mode<>'automatic' THEN RAISE EXCEPTION 'issue_reporting_disabled';END IF;
 IF head.destination='public_repository' AND tracker IS NULL THEN RAISE EXCEPTION 'issue_tracker_unconfigured';END IF;
 IF(SELECT count(*) FROM assistant.issue_reports s WHERE(s.tenant_id,s.workspace_id,s.actor_id)=(t.tenant_id,t.workspace_id,t.owner_id)
   AND s.requested_at>clock_timestamp()-interval '24 hours' AND NOT(s.state='abandoned' AND s.attempt=0))>=head.daily_limit THEN
  RAISE EXCEPTION 'issue_report_limit';
 END IF;
 now_ts:=clock_timestamp();
 IF head.destination='local_database' THEN
  INSERT INTO assistant.issue_reports(id,tenant_id,workspace_id,actor_id,request_id,kind,title,body,repository,policy_version,marker,
    state,attempt,requested_at,destination,submitted_by,agent_id,agent_version,turn_id,turn_step,source_page)
   VALUES(gen_random_uuid(),t.tenant_id,t.workspace_id,t.owner_id,request,category,subject,description,NULL,head.version,gen_random_uuid(),
    'stored_locally',0,now_ts,'local_database','assistant_automatic',t.agent_id,t.agent_version,t.id,step,page)
   RETURNING * INTO previous;
  RETURN jsonb_build_object('report',assistant.issue_report_view(previous),'claim',NULL);
 END IF;
 INSERT INTO assistant.issue_reports(id,tenant_id,workspace_id,actor_id,request_id,kind,title,body,repository,policy_version,marker,
   state,attempt,dispatch_admitted_at,first_dispatched_at,requested_at,destination,submitted_by,agent_id,agent_version,turn_id,turn_step,source_page)
  VALUES(gen_random_uuid(),t.tenant_id,t.workspace_id,t.owner_id,request,category,subject,description,tracker,head.version,gen_random_uuid(),
   'dispatching',1,now_ts,now_ts,now_ts,'public_repository','assistant_automatic',t.agent_id,t.agent_version,t.id,step,page)
  RETURNING * INTO previous;
 RETURN jsonb_build_object('report',assistant.issue_report_view(previous),
  'claim',jsonb_build_object('id',previous.id,'attempt',previous.attempt,'marker',previous.marker,'repository',previous.repository,
   'kind',previous.kind,'title',previous.title,'body',previous.body,'requestedAt',coalesce(previous.first_dispatched_at,previous.requested_at),
   'checkEarlier',false));
END$$;

-- Records the tracker answer for an automatic assistant dispatch under the turn worker's fencing token.
CREATE FUNCTION assistant.complete_agent_issue_report(turn uuid,token bytea,report uuid,expected integer,outcome text,number bigint,url text,code text) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE t assistant.turns:=assistant.fenced_turn(turn,token);x assistant.issue_reports;
BEGIN
 IF expected IS NULL OR expected<1 OR NOT coalesce(
   outcome='submitted' AND number IS NOT NULL AND url IS NOT NULL AND code IS NULL
   OR outcome IN('failed','uncertain') AND number IS NULL AND url IS NULL AND code~'^[a-z][a-z0-9_]{0,63}$',false) THEN
  RAISE EXCEPTION 'issue_report_input';
 END IF;
 SELECT * INTO x FROM assistant.issue_reports s
  WHERE s.id=report AND(s.tenant_id,s.workspace_id,s.turn_id)=(t.tenant_id,t.workspace_id,t.id) FOR UPDATE;
 IF NOT FOUND THEN RAISE EXCEPTION 'issue_report_not_found';END IF;
 IF x.state='dispatching' AND x.dispatch_admitted_at<=clock_timestamp()-interval '2 minutes' THEN
  UPDATE assistant.issue_reports SET state='uncertain',error_code='outcome_unknown',dispatched_by_id=NULL WHERE id=x.id RETURNING * INTO x;
 END IF;
 IF outcome='submitted' AND(x.repository IS NULL OR NOT assistant.is_issue_report_link(x.repository,number,url)) THEN
  RAISE EXCEPTION 'issue_report_input';
 END IF;
 IF(x.attempt,x.state,x.issue_number,x.issue_url) IS NOT DISTINCT FROM(expected,outcome,number,url) AND(outcome='submitted' OR x.error_code=code) THEN
  RETURN assistant.issue_report_view(x);
 END IF;
 IF x.attempt<>expected OR x.state NOT IN('dispatching','uncertain') THEN RAISE EXCEPTION 'issue_report_fence';END IF;
 UPDATE assistant.issue_reports SET state=outcome,issue_number=number,issue_url=url,error_code=code,dispatched_by_id=NULL,
  settled_at=CASE WHEN outcome<>'uncertain' THEN clock_timestamp() END WHERE id=x.id RETURNING * INTO x;
 RETURN assistant.issue_report_view(x);
END$$;

-- Workspace-wide administrator view and local-to-public publication operations.
CREATE FUNCTION assistant.workspace_issue_reports(page_limit integer,page_offset integer) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE c security.request_contexts:=assistant.issue_report_actor('ManageIssueReporting');summary jsonb;items jsonb;
BEGIN
 IF page_limit IS NULL OR page_limit NOT BETWEEN 1 AND 100 OR page_offset IS NULL OR page_offset<0 THEN
  RAISE EXCEPTION 'issue_report_input';
 END IF;
 UPDATE assistant.issue_reports s SET state='uncertain',error_code='outcome_unknown',dispatched_by_id=NULL
  WHERE(s.tenant_id,s.workspace_id)=(c.tenant_id,c.workspace_id)
   AND s.state='dispatching' AND s.dispatch_admitted_at<=clock_timestamp()-interval '2 minutes';
 SELECT jsonb_build_object(
  'totalCount',count(*),
  'storedLocallyCount',count(*) FILTER(WHERE state='stored_locally'),
  'submittedCount',count(*) FILTER(WHERE state='submitted'),
  'uncertainCount',count(*) FILTER(WHERE state='uncertain'),
  'failedCount',count(*) FILTER(WHERE state='failed'),
  'pendingCount',count(*) FILTER(WHERE state='pending'),
  'dispatchingCount',count(*) FILTER(WHERE state='dispatching'),
  'abandonedCount',count(*) FILTER(WHERE state='abandoned')
 ) INTO summary FROM assistant.issue_reports WHERE(tenant_id,workspace_id)=(c.tenant_id,c.workspace_id);
 SELECT coalesce(jsonb_agg(assistant.workspace_issue_report_view(s) ORDER BY s.requested_at DESC,s.id),'[]'::jsonb) INTO items
  FROM(SELECT * FROM assistant.issue_reports WHERE(tenant_id,workspace_id)=(c.tenant_id,c.workspace_id)
   ORDER BY requested_at DESC,id LIMIT page_limit OFFSET page_offset)s;
 RETURN summary||jsonb_build_object('limit',page_limit,'offset',page_offset,'reports',items);
END$$;

CREATE FUNCTION assistant.admit_issue_report_publish(report uuid,expected integer,tracker text) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE c security.request_contexts:=assistant.issue_report_actor('ManageIssueReporting');x assistant.issue_reports;
 head assistant.issue_report_policy_versions;now_ts timestamptz;
BEGIN
 IF expected IS NULL OR expected<0 OR tracker IS NULL OR NOT assistant.is_issue_report_repository(tracker) THEN
  RAISE EXCEPTION 'issue_report_input';
 END IF;
 x:=assistant.workspace_issue_report(c,report);
 IF x.destination<>'local_database' THEN RAISE EXCEPTION 'issue_report_transition';END IF;
 IF x.attempt=expected+1 THEN RETURN NULL;END IF;
 IF x.attempt<>expected THEN RAISE EXCEPTION 'issue_report_fence';END IF;
 IF x.state NOT IN('stored_locally','failed') THEN RAISE EXCEPTION 'issue_report_transition';END IF;
 head:=assistant.issue_report_policy(c.tenant_id,c.workspace_id);
 IF head.version IS NULL OR head.mode='disabled' THEN RAISE EXCEPTION 'issue_reporting_disabled';END IF;
 c:=assistant.issue_report_actor('ManageIssueReporting');
 now_ts:=clock_timestamp();
 -- Publishing from stored_locally or provably failed starts a fresh external dispatch window (checkEarlier=false).
 UPDATE assistant.issue_reports SET repository=tracker,published_by_id=c.actor_id,dispatched_by_id=c.actor_id,state='dispatching',attempt=attempt+1,
  dispatch_admitted_at=now_ts,first_dispatched_at=now_ts,settled_at=NULL,error_code=NULL
  WHERE id=x.id RETURNING * INTO x;
 RETURN jsonb_build_object('id',x.id,'attempt',x.attempt,'marker',x.marker,'repository',x.repository,'kind',x.kind,
  'title',x.title,'body',x.body,'requestedAt',x.first_dispatched_at,'checkEarlier',false);
END$$;

CREATE FUNCTION assistant.complete_workspace_issue_report(report uuid,expected integer,outcome text,number bigint,url text,code text) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE c security.request_contexts:=assistant.issue_report_actor(NULL);x assistant.issue_reports;is_manager boolean:=security.has_permission('ManageIssueReporting');
BEGIN
 IF expected IS NULL OR expected<1 OR NOT coalesce(
   outcome='submitted' AND number IS NOT NULL AND url IS NOT NULL AND code IS NULL
   OR outcome IN('failed','uncertain') AND number IS NULL AND url IS NULL AND code~'^[a-z][a-z0-9_]{0,63}$',false) THEN
  RAISE EXCEPTION 'issue_report_input';
 END IF;
 -- A manager may record any workspace outcome; a revoked administrator who admitted the current in-flight
 -- dispatch or lookup may finish recording that one factual exchange, and dispatched_by_id is cleared immediately.
 SELECT * INTO x FROM assistant.issue_reports s
  WHERE s.id=report AND(s.tenant_id,s.workspace_id)=(c.tenant_id,c.workspace_id)
   AND(is_manager OR s.dispatched_by_id=c.actor_id AND(
    s.state='dispatching'
    OR s.state='uncertain' AND outcome='submitted' AND s.lookup_admitted_at>clock_timestamp()-interval '2 minutes')) FOR UPDATE;
 IF NOT FOUND THEN
  IF NOT is_manager THEN RAISE EXCEPTION 'No current issue report permission' USING ERRCODE='42501';END IF;
  RAISE EXCEPTION 'issue_report_not_found';
 END IF;
 IF x.state='dispatching' AND x.dispatch_admitted_at<=clock_timestamp()-interval '2 minutes' THEN
  UPDATE assistant.issue_reports SET state='uncertain',error_code='outcome_unknown',dispatched_by_id=NULL WHERE id=x.id RETURNING * INTO x;
 END IF;
 IF outcome='submitted' AND(x.repository IS NULL OR NOT assistant.is_issue_report_link(x.repository,number,url)) THEN
  RAISE EXCEPTION 'issue_report_input';
 END IF;
 IF(x.attempt,x.state,x.issue_number,x.issue_url) IS NOT DISTINCT FROM(expected,outcome,number,url) AND(outcome='submitted' OR x.error_code=code) THEN
  RETURN assistant.workspace_issue_report_view(x);
 END IF;
 IF x.attempt<>expected OR x.state NOT IN('dispatching','uncertain') THEN RAISE EXCEPTION 'issue_report_fence';END IF;
 UPDATE assistant.issue_reports SET state=outcome,issue_number=number,issue_url=url,error_code=code,dispatched_by_id=NULL,
  settled_at=CASE WHEN outcome<>'uncertain' THEN clock_timestamp() END WHERE id=x.id RETURNING * INTO x;
 RETURN assistant.workspace_issue_report_view(x);
END$$;

CREATE FUNCTION assistant.workspace_issue_report_status(report uuid) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE c security.request_contexts:=assistant.issue_report_actor('ManageIssueReporting');
BEGIN
 RETURN assistant.workspace_issue_report_view(assistant.workspace_issue_report(c,report));
END$$;

CREATE FUNCTION assistant.admit_workspace_issue_report_lookup(report uuid) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE c security.request_contexts:=assistant.issue_report_actor('ManageIssueReporting');x assistant.issue_reports;
BEGIN
 x:=assistant.workspace_issue_report(c,report);
 IF x.state<>'uncertain' OR x.repository IS NULL THEN RETURN NULL;END IF;
 IF x.lookup_admitted_at>clock_timestamp()-interval '1 minute' THEN RAISE EXCEPTION 'issue_report_wait';END IF;
 UPDATE assistant.issue_reports SET lookup_admitted_at=clock_timestamp(),dispatched_by_id=c.actor_id WHERE id=x.id;
 RETURN jsonb_build_object('id',x.id,'attempt',x.attempt,'marker',x.marker,'repository',x.repository,'requestedAt',coalesce(x.first_dispatched_at,x.requested_at));
END$$;

CREATE FUNCTION assistant.admit_workspace_issue_report_resend(report uuid,expected integer) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE c security.request_contexts:=assistant.issue_report_actor('ManageIssueReporting');x assistant.issue_reports;
 head assistant.issue_report_policy_versions;
BEGIN
 IF expected IS NULL OR expected<1 THEN RAISE EXCEPTION 'issue_report_input';END IF;
 x:=assistant.workspace_issue_report(c,report);
 IF x.attempt=expected+1 THEN RETURN NULL;END IF;
 IF x.attempt<>expected THEN RAISE EXCEPTION 'issue_report_fence';END IF;
 IF x.state<>'uncertain' OR x.repository IS NULL THEN RAISE EXCEPTION 'issue_report_transition';END IF;
 head:=assistant.issue_report_policy(c.tenant_id,c.workspace_id);
 IF head.version IS NULL OR head.mode='disabled' THEN RAISE EXCEPTION 'issue_reporting_disabled';END IF;
 IF x.dispatch_admitted_at>clock_timestamp()-interval '2 minutes' THEN RAISE EXCEPTION 'issue_report_wait';END IF;
 UPDATE assistant.issue_reports SET state='dispatching',attempt=attempt+1,dispatch_admitted_at=clock_timestamp(),
  first_dispatched_at=coalesce(first_dispatched_at,clock_timestamp()),error_code=NULL,
  dispatched_by_id=c.actor_id,
  published_by_id=CASE WHEN x.destination='local_database' THEN c.actor_id ELSE x.published_by_id END
  WHERE id=x.id RETURNING * INTO x;
 RETURN jsonb_build_object('id',x.id,'attempt',x.attempt,'marker',x.marker,'repository',x.repository,'kind',x.kind,
  'title',x.title,'body',x.body,'requestedAt',coalesce(x.first_dispatched_at,x.requested_at),'checkEarlier',true);
END$$;

CREATE FUNCTION assistant.abandon_workspace_issue_report(report uuid,expected integer) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE c security.request_contexts:=assistant.issue_report_actor('ManageIssueReporting');x assistant.issue_reports;
BEGIN
 IF expected IS NULL OR expected<0 THEN RAISE EXCEPTION 'issue_report_input';END IF;
 x:=assistant.workspace_issue_report(c,report);
 IF x.attempt<>expected THEN RAISE EXCEPTION 'issue_report_fence';END IF;
 IF x.state='abandoned' THEN RETURN assistant.workspace_issue_report_view(x);END IF;
 IF x.state NOT IN('pending','uncertain') THEN RAISE EXCEPTION 'issue_report_transition';END IF;
 UPDATE assistant.issue_reports SET state='abandoned',settled_at=clock_timestamp(),dispatched_by_id=NULL WHERE id=x.id RETURNING * INTO x;
 RETURN assistant.workspace_issue_report_view(x);
END$$;

DO $$DECLARE f text;BEGIN
 FOREACH f IN ARRAY ARRAY[
  'assistant.is_issue_report_policy(text,integer,text)',
  'assistant.is_issue_report_repository(text)',
  'assistant.is_issue_report_content(text,text,text,text)',
  'assistant.issue_report_policy_view(assistant.issue_report_policy_versions)',
  'assistant.issue_report_view(assistant.issue_reports)',
  'assistant.workspace_issue_report_view(assistant.issue_reports)',
  'assistant.workspace_issue_report(security.request_contexts,uuid)',
  'assistant.dispatch_issue_report(security.request_contexts,assistant.issue_reports)',
  'assistant.save_issue_report_policy(uuid,integer,text,integer,text)',
  'assistant.my_issue_reports()',
  'assistant.request_issue_report(uuid,text,text,text,text,uuid,integer)',
  'assistant.complete_issue_report(uuid,integer,text,bigint,text,text)',
  'assistant.admit_issue_report_resend(uuid,integer)',
  'assistant.admit_issue_report_lookup(uuid)',
  'assistant.abandon_issue_report(uuid,integer)',
  'assistant.request_agent_issue_report(uuid,bytea,integer,uuid,text,text,text,text)',
  'assistant.complete_agent_issue_report(uuid,bytea,uuid,integer,text,bigint,text,text)',
  'assistant.workspace_issue_reports(integer,integer)',
  'assistant.admit_issue_report_publish(uuid,integer,text)',
  'assistant.complete_workspace_issue_report(uuid,integer,text,bigint,text,text)',
  'assistant.workspace_issue_report_status(uuid)',
  'assistant.admit_workspace_issue_report_lookup(uuid)',
  'assistant.admit_workspace_issue_report_resend(uuid,integer)',
  'assistant.abandon_workspace_issue_report(uuid,integer)'
 ] LOOP
  EXECUTE format('ALTER FUNCTION %s OWNER TO openetrm_security_owner',f);
  EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC',f);
 END LOOP;
END$$;

GRANT EXECUTE ON FUNCTION
 assistant.save_issue_report_policy(uuid,integer,text,integer,text),
 assistant.my_issue_reports(),
 assistant.request_issue_report(uuid,text,text,text,text,uuid,integer),
 assistant.complete_issue_report(uuid,integer,text,bigint,text,text),
 assistant.admit_issue_report_resend(uuid,integer),
 assistant.admit_issue_report_lookup(uuid),
 assistant.abandon_issue_report(uuid,integer),
 assistant.request_agent_issue_report(uuid,bytea,integer,uuid,text,text,text,text),
 assistant.complete_agent_issue_report(uuid,bytea,uuid,integer,text,bigint,text,text),
 assistant.workspace_issue_reports(integer,integer),
 assistant.admit_issue_report_publish(uuid,integer,text),
 assistant.complete_workspace_issue_report(uuid,integer,text,bigint,text,text),
 assistant.workspace_issue_report_status(uuid),
 assistant.admit_workspace_issue_report_lookup(uuid),
 assistant.admit_workspace_issue_report_resend(uuid,integer),
 assistant.abandon_workspace_issue_report(uuid,integer)
TO openetrm_runtime;

COMMIT;
