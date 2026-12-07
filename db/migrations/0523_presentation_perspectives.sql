-- Account-owned desk perspectives: structural sidebar curation and landing views only (D79, D238).
-- Strictly inside one security.workspace; never stores dates, market closes, cutoffs, figures, or authority.
BEGIN;
SET LOCAL lock_timeout='5s';
SET LOCAL statement_timeout='15s';
SET LOCAL search_path=pg_catalog;

CREATE TABLE presentation.perspectives (
 tenant_id uuid NOT NULL,
 workspace_id uuid NOT NULL,
 principal_id uuid NOT NULL REFERENCES security.principals(id),
 id uuid NOT NULL CHECK (id <> '00000000-0000-0000-0000-000000000000'::uuid),
 name text NOT NULL CHECK (length(name) BETWEEN 1 AND 60 AND btrim(name) = name AND name !~ '[[:cntrl:]]'),
 version uuid NOT NULL CHECK (version <> '00000000-0000-0000-0000-000000000000'::uuid),
 definition jsonb NOT NULL CHECK (
  jsonb_typeof(definition) = 'object'
  AND octet_length(definition::text) <= 24000
  AND definition -> 'version' = '1'::jsonb
  AND definition ->> 'name' = name
 ),
 PRIMARY KEY (tenant_id, workspace_id, principal_id, id),
 FOREIGN KEY (tenant_id, workspace_id) REFERENCES security.workspaces(tenant_id, id),
 FOREIGN KEY (tenant_id, workspace_id, principal_id) REFERENCES security.workspace_memberships(tenant_id, workspace_id, principal_id)
);
CREATE UNIQUE INDEX perspectives_unique_name
 ON presentation.perspectives (tenant_id, workspace_id, principal_id, lower(name));

CREATE TABLE presentation.perspective_selection (
 tenant_id uuid NOT NULL,
 workspace_id uuid NOT NULL,
 principal_id uuid NOT NULL REFERENCES security.principals(id),
 selected_kind text NOT NULL CHECK (selected_kind IN ('preset', 'personal')),
 preset_code text CHECK (preset_code IS NULL OR preset_code IN ('all', 'power', 'gas', 'crude', 'lng', 'risk_settlements')),
 perspective_id uuid,
 version uuid NOT NULL CHECK (version <> '00000000-0000-0000-0000-000000000000'::uuid),
 PRIMARY KEY (tenant_id, workspace_id, principal_id),
 CHECK (
  (selected_kind = 'preset' AND preset_code IS NOT NULL AND perspective_id IS NULL)
  OR (selected_kind = 'personal' AND preset_code IS NULL AND perspective_id IS NOT NULL)
 ),
 FOREIGN KEY (tenant_id, workspace_id) REFERENCES security.workspaces(tenant_id, id),
 FOREIGN KEY (tenant_id, workspace_id, principal_id) REFERENCES security.workspace_memberships(tenant_id, workspace_id, principal_id),
 FOREIGN KEY (tenant_id, workspace_id, principal_id, perspective_id) REFERENCES presentation.perspectives(tenant_id, workspace_id, principal_id, id)
);

CREATE TABLE presentation.perspective_requests (
 tenant_id uuid NOT NULL,
 workspace_id uuid NOT NULL,
 principal_id uuid NOT NULL REFERENCES security.principals(id),
 request_id uuid NOT NULL CHECK (request_id <> '00000000-0000-0000-0000-000000000000'::uuid),
 operation text NOT NULL CHECK (operation IN ('save', 'delete', 'select')),
 body_hash bytea NOT NULL CHECK (octet_length(body_hash) = 32),
 response jsonb NOT NULL,
 PRIMARY KEY (tenant_id, workspace_id, principal_id, request_id),
 FOREIGN KEY (tenant_id, workspace_id) REFERENCES security.workspaces(tenant_id, id),
 FOREIGN KEY (tenant_id, workspace_id, principal_id) REFERENCES security.workspace_memberships(tenant_id, workspace_id, principal_id)
);
CREATE TRIGGER immutable_perspective_requests
 BEFORE UPDATE OR DELETE ON presentation.perspective_requests
 FOR EACH ROW EXECUTE FUNCTION market_data.guard_knowledge_receipt();

-- Strictly an active, unexpired interactive human workspace member with at least one current permission.
-- Excludes agent delegations, programmatic API tokens, and automation pilot contexts.
CREATE FUNCTION security.perspective_identity() RETURNS TABLE(tenant_id uuid, workspace_id uuid, principal_id uuid)
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
 WITH now_ts AS (SELECT clock_timestamp() AS t)
 SELECT c.tenant_id, c.workspace_id, c.actor_id
 FROM security.request_contexts c
 CROSS JOIN now_ts
 JOIN security.principals p ON p.id = c.actor_id AND p.enabled AND p.kind = 'human'
 JOIN security.workspace_memberships m
  ON (m.tenant_id, m.workspace_id, m.principal_id) = (c.tenant_id, c.workspace_id, c.actor_id)
  AND m.enabled
 WHERE c.backend_pid = pg_backend_pid()
  AND c.transaction_id = pg_current_xact_id_if_assigned()
  AND c.runtime_login = session_user
  AND c.expires_at > now_ts.t
  AND c.delegation_id IS NULL
  AND c.api_token_id IS NULL
  AND NOT EXISTS (SELECT 1 FROM automation.pilot_run_contexts b WHERE b.context_id = c.id)
  AND (
   (
    c.hosted_session_digest IS NULL
    AND NOT EXISTS (SELECT 1 FROM security.hosted_accounts ha WHERE ha.principal_id = c.actor_id)
   )
   OR EXISTS (
    SELECT 1 FROM security.hosted_session_info(c.hosted_session_digest) a
    WHERE (a.principal_id, a.issuer, a.subject, a.tenant_id, a.workspace_id)
        = (c.actor_id, c.identity_issuer, c.identity_subject, c.tenant_id, c.workspace_id)
   )
  )
  AND EXISTS (
   SELECT 1 FROM security.role_grants g
   JOIN security.role_permissions rp ON rp.role_id = g.role_id
   WHERE (g.principal_id, g.tenant_id, g.workspace_id) = (c.actor_id, c.tenant_id, c.workspace_id)
    AND NOT g.revoked
    AND g.granted_from <= now_ts.t
    AND now_ts.t < g.granted_to
  );
$$;
ALTER FUNCTION security.perspective_identity() OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION security.perspective_identity() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION security.perspective_identity() TO openetrm_runtime;

DO $$ DECLARE t text; BEGIN
 FOREACH t IN ARRAY ARRAY['perspectives', 'perspective_selection', 'perspective_requests'] LOOP
  EXECUTE format('REVOKE ALL ON TABLE presentation.%I FROM PUBLIC', t);
  EXECUTE format('ALTER TABLE presentation.%I ENABLE ROW LEVEL SECURITY', t);
  EXECUTE format('ALTER TABLE presentation.%I FORCE ROW LEVEL SECURITY', t);
  EXECUTE format('CREATE POLICY own_perspective ON presentation.%1$I TO openetrm_runtime
   USING (EXISTS (SELECT 1 FROM security.perspective_identity() i WHERE (i.tenant_id, i.workspace_id, i.principal_id) = (%1$I.tenant_id, %1$I.workspace_id, %1$I.principal_id)))
   WITH CHECK (EXISTS (SELECT 1 FROM security.perspective_identity() i WHERE (i.tenant_id, i.workspace_id, i.principal_id) = (%1$I.tenant_id, %1$I.workspace_id, %1$I.principal_id)))', t);
 END LOOP;
END $$;

GRANT SELECT, INSERT, UPDATE, DELETE ON presentation.perspectives TO openetrm_runtime;
GRANT SELECT, INSERT, UPDATE ON presentation.perspective_selection TO openetrm_runtime;
GRANT SELECT, INSERT ON presentation.perspective_requests TO openetrm_runtime;
COMMIT;
