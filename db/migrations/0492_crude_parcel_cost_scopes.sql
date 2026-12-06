-- Explicit F2 accounting coverage and opt-in native parcel participation.
-- No cost source, financial determination, journal or posting is created here.
BEGIN;
SET LOCAL search_path=pg_catalog;
SET LOCAL lock_timeout='5s';
SELECT 1 FROM security.epoch WHERE id=true FOR UPDATE;
SELECT pg_advisory_xact_lock(730849102);
CREATE SCHEMA accounting AUTHORIZATION openetrm_security_owner;
REVOKE ALL ON SCHEMA accounting FROM PUBLIC;
INSERT INTO security.permissions VALUES('ReadParcelCosts'),('EnrollParcelCosts'),('ProposeAccountingPolicy'),('ApproveAccountingPolicy');
-- Opt-in host-managed finance role; the in-product assistant tool/operating-role
-- registry is unchanged. Guard all three existing agent/human assignment boundaries.
DO $upgrade$
DECLARE spec record;p record;source text;changed text;expected_source text;BEGIN
 FOR spec IN SELECT * FROM(VALUES
  ('security.guard_agent_roles()','b5e7da96962e3fc4c9a7bc147ca78e81','trigger',false,NULL::text[],'{openetrm_security_owner=X/openetrm_security_owner}','NEW.role_id IN(''a0000000-0000-0000-0000-000000000007'',''a0000000-0000-0000-0000-000000000008'',''a0000000-0000-0000-0000-000000000010'')','NEW.role_id IN(''a0000000-0000-0000-0000-000000000007'',''a0000000-0000-0000-0000-000000000008'',''a0000000-0000-0000-0000-000000000010'',''a0000000-0000-0000-0000-000000000014'')'),
  ('security.administration_directory()','eebf8fba61e9b99e141cb9af88527e90','jsonb',true,NULL::text[],'{openetrm_security_owner=X/openetrm_security_owner,openetrm_runtime=X/openetrm_security_owner}','r.id NOT IN(''a0000000-0000-0000-0000-000000000007'',''a0000000-0000-0000-0000-000000000008'',''a0000000-0000-0000-0000-000000000010'')','r.id NOT IN(''a0000000-0000-0000-0000-000000000007'',''a0000000-0000-0000-0000-000000000008'',''a0000000-0000-0000-0000-000000000010'',''a0000000-0000-0000-0000-000000000014'')'),
  ('security.apply_administration(jsonb)','b74200db792016e3c37128698f4f0ee9','jsonb',true,ARRAY['request'],'{openetrm_security_owner=X/openetrm_security_owner,openetrm_runtime=X/openetrm_security_owner}','ARRAY[''agent_reader'',''swap_settlement_operator'',''gas_lifecycle_operator'']::text[]','ARRAY[''agent_reader'',''swap_settlement_operator'',''gas_lifecycle_operator'',''parcel_cost_agent'']::text[]')
 )v(signature,source_hash,result_type,definer,arg_names,acl,needle,replacement) LOOP
  SELECT f.*,l.lanname INTO p FROM pg_proc f JOIN pg_language l ON l.oid=f.prolang WHERE f.oid=to_regprocedure(spec.signature);
  IF NOT FOUND OR md5(p.prosrc) IS DISTINCT FROM spec.source_hash OR p.lanname<>'plpgsql'
   OR p.proowner<>'openetrm_security_owner'::regrole OR p.prosecdef IS DISTINCT FROM spec.definer
   OR p.prorettype<>spec.result_type::regtype OR p.prokind<>'f' OR p.proretset OR p.proisstrict OR p.proleakproof
   OR p.provolatile<>'v' OR p.proparallel<>'u' OR p.proconfig IS DISTINCT FROM ARRAY['search_path=pg_catalog']
   OR p.proargnames IS DISTINCT FROM spec.arg_names OR p.proargmodes IS NOT NULL OR p.proallargtypes IS NOT NULL OR p.provariadic<>0
   OR p.pronargs<>coalesce(cardinality(spec.arg_names),0)
   OR p.proargtypes IS DISTINCT FROM(CASE WHEN spec.arg_names IS NULL THEN ''::oidvector ELSE('jsonb'::regtype::oid::text)::oidvector END)
   OR p.pronargdefaults<>0 OR p.proargdefaults IS NOT NULL OR p.probin IS NOT NULL OR p.prosqlbody IS NOT NULL
   OR p.procost<>100 OR p.prorows<>0 OR p.prosupport<>0 OR p.protrftypes IS NOT NULL
   OR p.proacl IS DISTINCT FROM spec.acl::aclitem[]
  THEN RAISE EXCEPTION 'crude_cost_role_upgrade: unexpected helper %',spec.signature;END IF;
  source=pg_get_functiondef(p.oid);changed=replace(source,spec.needle,spec.replacement);
  IF length(source)-length(replace(source,spec.needle,''))<>length(spec.needle)
  THEN RAISE EXCEPTION 'crude_cost_role_upgrade: unexpected helper %',spec.signature;END IF;
  expected_source=replace(p.prosrc,spec.needle,spec.replacement);EXECUTE changed;
  IF(SELECT f.prosrc FROM pg_proc f WHERE f.oid=p.oid) IS DISTINCT FROM expected_source
  THEN RAISE EXCEPTION 'crude_cost_role_upgrade: unexpected helper %',spec.signature;END IF;
 END LOOP;
END$upgrade$;
INSERT INTO security.roles(id,code,name) VALUES
 ('a0000000-0000-0000-0000-000000000011','parcel_cost_operator','Parcel cost operator'),
 ('a0000000-0000-0000-0000-000000000012','accounting_policy_editor','Accounting policy editor'),
 ('a0000000-0000-0000-0000-000000000013','accounting_policy_approver','Accounting policy approver'),
 ('a0000000-0000-0000-0000-000000000014','parcel_cost_agent','Parcel cost agent');
INSERT INTO security.role_permissions
 SELECT r.id,p FROM security.roles r CROSS JOIN(VALUES('ReadMarketData'),('ReadTrades'),('ReadParcelCosts')) v(p)
 WHERE r.code IN('parcel_cost_operator','accounting_policy_editor','accounting_policy_approver','parcel_cost_agent');
-- D444/D460 human trade readers retain complete mixed-asset read access.
-- These are read prerequisites only; the agent-only role remains narrower.
INSERT INTO security.role_permissions
 SELECT r.id,p FROM security.roles r CROSS JOIN(VALUES('ReadPhysical'),('ReadRecInventory'),('ReadGasOwnedHoldings')) v(p)
 WHERE r.code IN('parcel_cost_operator','accounting_policy_editor','accounting_policy_approver');
INSERT INTO security.role_permissions
 SELECT r.id,p FROM security.roles r CROSS JOIN(VALUES('EnrollParcelCosts'),('ProposeAccountingPolicy'),('ApproveAccountingPolicy')) v(p)
 WHERE r.code='parcel_cost_agent' OR(r.code,p) IN(('parcel_cost_operator','EnrollParcelCosts'),
  ('accounting_policy_editor','ProposeAccountingPolicy'),('accounting_policy_approver','ApproveAccountingPolicy'));

-- No existing role or principal receives financial authority automatically.
CREATE TABLE accounting.books(
 catalog_id uuid NOT NULL,id uuid NOT NULL,legal_entity_id uuid NOT NULL,legal_entity_revision integer NOT NULL,
 PRIMARY KEY(catalog_id,id),FOREIGN KEY(catalog_id,legal_entity_id,legal_entity_revision) REFERENCES trading.legal_entities(catalog_id,id,revision)
);
CREATE TABLE accounting.book_coverage_revisions(
 catalog_id uuid NOT NULL,id uuid NOT NULL,book_id uuid NOT NULL,revision integer NOT NULL CHECK(revision=1),
 trading_book_id uuid NOT NULL,profile text NOT NULL CHECK(profile='crude_parcel_cost_v1'),
 currency_catalog_id uuid NOT NULL,currency_revision_id uuid NOT NULL,currency_code ref_data.code NOT NULL,
 quantity_catalog_id uuid NOT NULL,quantity_revision_id uuid NOT NULL,quantity_code ref_data.code NOT NULL,
 actor_id uuid NOT NULL REFERENCES security.principals(id),human_id uuid NOT NULL REFERENCES security.principals(id),
 delegation_id uuid REFERENCES security.agent_delegations(id),source_context_id uuid NOT NULL,
 publication_order integer NOT NULL,effective_at ref_data.instant NOT NULL,evidence text NOT NULL CHECK(length(btrim(evidence)) BETWEEN 1 AND 500),
 PRIMARY KEY(catalog_id,id),UNIQUE(catalog_id,book_id,revision),UNIQUE(catalog_id,book_id,id),
 FOREIGN KEY(catalog_id,book_id) REFERENCES accounting.books(catalog_id,id),
 FOREIGN KEY(catalog_id,trading_book_id) REFERENCES trading.books(catalog_id,id),
 FOREIGN KEY(currency_catalog_id,currency_revision_id,currency_code) REFERENCES ref_data.currencies(catalog_id,revision_id,code),
 FOREIGN KEY(quantity_catalog_id,quantity_revision_id,quantity_code) REFERENCES ref_data.quantity_specifications(catalog_id,revision_id,code),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
CREATE TABLE accounting.book_coverage_acceptances(
 catalog_id uuid NOT NULL,coverage_id uuid NOT NULL,id uuid NOT NULL,
 actor_id uuid NOT NULL REFERENCES security.principals(id),human_id uuid NOT NULL REFERENCES security.principals(id),
 delegation_id uuid REFERENCES security.agent_delegations(id),source_context_id uuid NOT NULL,
 publication_order integer NOT NULL,effective_at ref_data.instant NOT NULL,
 PRIMARY KEY(catalog_id,coverage_id),UNIQUE(catalog_id,id),
 FOREIGN KEY(catalog_id,coverage_id) REFERENCES accounting.book_coverage_revisions(catalog_id,id),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
CREATE TABLE accounting.book_coverage_withdrawals(
 catalog_id uuid NOT NULL,coverage_id uuid NOT NULL,id uuid NOT NULL,actor_id uuid NOT NULL REFERENCES security.principals(id),
 publication_order integer NOT NULL,effective_at ref_data.instant NOT NULL,
 PRIMARY KEY(catalog_id,coverage_id),UNIQUE(catalog_id,id),
 FOREIGN KEY(catalog_id,coverage_id) REFERENCES accounting.book_coverage_acceptances(catalog_id,coverage_id),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
ALTER TABLE trading_ledger.crude_trade_revisions ADD UNIQUE(catalog_id,trade_id,revision,book_id);
CREATE TABLE trading.crude_parcel_cost_enrollments(
 catalog_id uuid NOT NULL,id uuid NOT NULL,parcel_id uuid NOT NULL,
 accounting_book_id uuid NOT NULL,coverage_id uuid NOT NULL,
 plan_id uuid NOT NULL,supply_ordinal integer NOT NULL,receipt_id uuid NOT NULL,receipt_root_id uuid NOT NULL,
 purchase_trade_id uuid NOT NULL,purchase_revision integer NOT NULL,trading_book_id uuid NOT NULL,
 quantity ref_data.exact_number NOT NULL CHECK(quantity>0),actor_id uuid NOT NULL REFERENCES security.principals(id),
 source_context_id uuid NOT NULL,publication_order integer NOT NULL,effective_at ref_data.instant NOT NULL,
 official boolean NOT NULL DEFAULT true CHECK(official),
 FOREIGN KEY(catalog_id,purchase_trade_id,official) REFERENCES trading_ledger.trades(catalog_id,id,official),
 PRIMARY KEY(catalog_id,id),UNIQUE(catalog_id,parcel_id),UNIQUE(catalog_id,receipt_id),UNIQUE(catalog_id,receipt_root_id),
 FOREIGN KEY(catalog_id,parcel_id) REFERENCES trading.crude_parcels(catalog_id,id),
 FOREIGN KEY(catalog_id,accounting_book_id,coverage_id) REFERENCES accounting.book_coverage_revisions(catalog_id,book_id,id),
 FOREIGN KEY(catalog_id,coverage_id) REFERENCES accounting.book_coverage_acceptances(catalog_id,coverage_id),
 FOREIGN KEY(catalog_id,plan_id,supply_ordinal) REFERENCES trading.crude_parcel_fulfillments(catalog_id,plan_id,ordinal),
 FOREIGN KEY(catalog_id,receipt_id,purchase_trade_id) REFERENCES trading.crude_receipts(catalog_id,id,trade_id),
 FOREIGN KEY(catalog_id,receipt_root_id) REFERENCES trading.crude_receipts(catalog_id,id),
 FOREIGN KEY(catalog_id,purchase_trade_id,purchase_revision,trading_book_id) REFERENCES trading_ledger.crude_trade_revisions(catalog_id,trade_id,revision,book_id),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
CREATE TABLE trading.crude_parcel_cost_dispatches(
 catalog_id uuid NOT NULL,enrollment_id uuid NOT NULL,dispatch_id uuid NOT NULL,ordinal bigint NOT NULL CHECK(ordinal>0),
 sale_trade_id uuid NOT NULL,sale_revision integer NOT NULL,trading_book_id uuid NOT NULL,
 official boolean NOT NULL DEFAULT true CHECK(official),
 FOREIGN KEY(catalog_id,sale_trade_id,official) REFERENCES trading_ledger.trades(catalog_id,id,official),
 PRIMARY KEY(catalog_id,dispatch_id),UNIQUE(catalog_id,enrollment_id,ordinal),
 FOREIGN KEY(catalog_id,enrollment_id) REFERENCES trading.crude_parcel_cost_enrollments(catalog_id,id),
 FOREIGN KEY(catalog_id,dispatch_id,sale_trade_id,sale_revision) REFERENCES trading.crude_dispatch_sales(catalog_id,dispatch_id,sale_trade_id,sale_revision) DEFERRABLE INITIALLY DEFERRED,
 FOREIGN KEY(catalog_id,sale_trade_id,sale_revision,trading_book_id) REFERENCES trading_ledger.crude_trade_revisions(catalog_id,trade_id,revision,book_id)
);
CREATE TABLE accounting.book_source_participation(
 catalog_id uuid NOT NULL,book_id uuid NOT NULL,generation bigint NOT NULL CHECK(generation>0),
 enrollment_id uuid NOT NULL,dispatch_id uuid,
 PRIMARY KEY(catalog_id,book_id,generation),UNIQUE NULLS NOT DISTINCT(catalog_id,enrollment_id,dispatch_id),
 FOREIGN KEY(catalog_id,book_id) REFERENCES accounting.books(catalog_id,id),
 FOREIGN KEY(catalog_id,enrollment_id) REFERENCES trading.crude_parcel_cost_enrollments(catalog_id,id),
 FOREIGN KEY(catalog_id,dispatch_id) REFERENCES trading.crude_parcel_cost_dispatches(catalog_id,dispatch_id)
);
CREATE TABLE accounting.parcel_scope_commands(
 catalog_id uuid NOT NULL,operation_id uuid NOT NULL,actor_id uuid NOT NULL REFERENCES security.principals(id),
 delegation_id uuid REFERENCES security.agent_delegations(id),
 permission text NOT NULL REFERENCES security.permissions(code),coverage_id uuid NOT NULL,parcel_id uuid,
 request jsonb NOT NULL CHECK(pg_column_size(request)<=16384),outcome jsonb NOT NULL,
 authority_until ref_data.instant NOT NULL,publication_order integer NOT NULL,effective_at ref_data.instant NOT NULL,
 PRIMARY KEY(catalog_id,operation_id),FOREIGN KEY(catalog_id,coverage_id) REFERENCES accounting.book_coverage_revisions(catalog_id,id),
 FOREIGN KEY(catalog_id,parcel_id) REFERENCES trading.crude_parcels(catalog_id,id),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
DO $$DECLARE item regclass;BEGIN
 FOREACH item IN ARRAY ARRAY['accounting.books'::regclass,'accounting.book_coverage_revisions'::regclass,
 'accounting.book_coverage_acceptances'::regclass,'accounting.book_coverage_withdrawals'::regclass,
 'trading.crude_parcel_cost_enrollments'::regclass,'trading.crude_parcel_cost_dispatches'::regclass,
 'accounting.book_source_participation'::regclass,'accounting.parcel_scope_commands'::regclass] LOOP
  EXECUTE format('ALTER TABLE %s OWNER TO openetrm_security_owner',item);
  EXECUTE format('ALTER TABLE %s ENABLE ROW LEVEL SECURITY',item);
  EXECUTE format('ALTER TABLE %s FORCE ROW LEVEL SECURITY',item);
  EXECUTE format('CREATE POLICY owner_access ON %s TO openetrm_security_owner USING(true) WITH CHECK(true)',item);
  EXECUTE format('CREATE TRIGGER immutable_record BEFORE UPDATE OR DELETE ON %s FOR EACH ROW EXECUTE FUNCTION market_data.guard_knowledge_receipt()',item);
 END LOOP;
END$$;

-- Private structural check. It deliberately reads no policy approval, costs,
-- period or finance authority, and is called inside the native publication fence.
CREATE FUNCTION trading.require_crude_cost_structure(catalog uuid,parcel uuid) RETURNS void
LANGUAGE plpgsql VOLATILE SET search_path=pg_catalog AS $$
DECLARE enrolled trading.crude_parcel_cost_enrollments;g record;plan uuid;
BEGIN
 SELECT * INTO enrolled FROM trading.crude_parcel_cost_enrollments e WHERE(e.catalog_id,e.parcel_id)=(catalog,parcel);
 IF NOT FOUND THEN RETURN;END IF;
 SELECT * INTO STRICT g FROM trading.crude_parcel_governing_quantities(catalog,parcel);
 plan=g.allocation_plan_id;
 IF g.supply_qty IS DISTINCT FROM enrolled.quantity OR g.disposition_qty IS DISTINCT FROM enrolled.quantity
  OR g.split_out<>0 OR g.stage='cancelled' OR g.allocation_kind IS DISTINCT FROM 'allocate'
  OR EXISTS(SELECT 1 FROM trading.crude_parcels p WHERE(p.catalog_id,p.id)=(catalog,parcel) AND p.parent_parcel_id IS NOT NULL)
  OR EXISTS(SELECT 1 FROM trading.crude_parcel_splits s WHERE s.catalog_id=catalog AND parcel IN(s.parent_parcel_id,s.child_parcel_id))
  OR (SELECT count(*) FROM trading.crude_parcel_allocations a WHERE(a.catalog_id,a.plan_id,a.allocation_role)=(catalog,plan,'supply'))<>1
  OR NOT EXISTS(SELECT 1 FROM trading.crude_parcel_allocations a JOIN trading.crude_parcel_fulfillments f USING(catalog_id,plan_id,ordinal)
   WHERE(a.catalog_id,a.plan_id,a.allocation_role,a.trade_id,a.trade_revision,a.quantity,f.native_event_id,f.source_receipt_id)=
    (catalog,plan,'supply',enrolled.purchase_trade_id,enrolled.purchase_revision,enrolled.quantity,enrolled.receipt_id,enrolled.receipt_id))
  OR EXISTS(SELECT 1 FROM trading.crude_parcel_allocations a JOIN trading.crude_trade_revisions t ON(t.catalog_id,t.trade_id,t.revision)=(a.catalog_id,a.trade_id,a.trade_revision)
   WHERE(a.catalog_id,a.plan_id)=(catalog,plan) AND t.book_id<>enrolled.trading_book_id)
  OR EXISTS(SELECT 1 FROM trading.crude_parcel_allocations a JOIN trading.crude_instruments i ON(i.catalog_id,i.instrument_id)=(a.catalog_id,a.instrument_id)
   WHERE(a.catalog_id,a.plan_id)=(catalog,plan) AND (i.profile<>'physical_crude_standard_volume_v1' OR i.fixed_price<=0 OR i.handling_fee IS NOT NULL
    OR i.consideration_direction<>CASE a.allocation_role WHEN 'supply' THEN -1 ELSE 1 END))
  OR EXISTS(SELECT 1 FROM trading.crude_parcel_allocations line
   JOIN trading.crude_instruments sale ON(sale.catalog_id,sale.instrument_id)=(line.catalog_id,line.instrument_id)
   JOIN market_data.crude_valuation_assignments sa ON(sa.catalog_id,sa.revision_id,sa.code)=(sale.catalog_id,sale.definition_revision_id,sale.assignment_code)
   JOIN market_data.curves sc ON(sc.catalog_id,sc.revision_id,sc.code)=(sa.catalog_id,sa.revision_id,sa.curve_code)
   JOIN ref_data.quote_specifications sq ON(sq.catalog_id,sq.revision_id,sq.code)=(sa.reference_catalog_id,sa.reference_revision_id,sc.quote_code)
   JOIN trading.crude_trade_revisions purchase ON(purchase.catalog_id,purchase.trade_id,purchase.revision)=(enrolled.catalog_id,enrolled.purchase_trade_id,enrolled.purchase_revision)
   JOIN trading.crude_instruments pi ON(pi.catalog_id,pi.instrument_id)=(purchase.catalog_id,purchase.instrument_id)
   JOIN market_data.crude_valuation_assignments pa ON(pa.catalog_id,pa.revision_id,pa.code)=(pi.catalog_id,pi.definition_revision_id,pi.assignment_code)
   JOIN market_data.curves pc ON(pc.catalog_id,pc.revision_id,pc.code)=(pa.catalog_id,pa.revision_id,pa.curve_code)
   JOIN ref_data.quote_specifications pq ON(pq.catalog_id,pq.revision_id,pq.code)=(pa.reference_catalog_id,pa.reference_revision_id,pc.quote_code)
   WHERE(line.catalog_id,line.plan_id,line.allocation_role)=(catalog,plan,'sale')
    AND (sq.multiplier<>1 OR (sq.catalog_id,sq.revision_id,sq.currency_code)<>(pq.catalog_id,pq.revision_id,pq.currency_code)))
 THEN RAISE EXCEPTION 'crude_cost_structure';END IF;
 -- Every existing reservation must remain explicitly fulfilled in the current plan.
 IF EXISTS(SELECT 1 FROM trading.crude_inventory_allocations r WHERE(r.catalog_id,r.receipt_id)=(catalog,enrolled.receipt_id) AND NOT EXISTS(
  SELECT 1 FROM trading.crude_parcel_allocations a JOIN trading.crude_parcel_fulfillments f USING(catalog_id,plan_id,ordinal)
  WHERE(a.catalog_id,a.plan_id,a.allocation_role,a.trade_id,a.trade_revision,a.quantity,f.native_event_id,f.source_receipt_id)=
   (catalog,plan,'sale',r.sale_trade_id,r.sale_revision,r.quantity,r.id,enrolled.receipt_id)))
  OR EXISTS(SELECT 1 FROM trading.crude_inventory_allocations r WHERE(r.catalog_id,r.receipt_id)=(catalog,enrolled.receipt_id)
   GROUP BY r.sale_trade_id,r.sale_revision HAVING count(*)>1)
 THEN RAISE EXCEPTION 'crude_cost_reservation';END IF;
END$$;
CREATE FUNCTION trading.guard_crude_cost_parcel() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
BEGIN
 PERFORM pg_advisory_xact_lock(730849102);
 PERFORM trading.require_crude_cost_structure(NEW.catalog_id,NEW.parcel_id);
 RETURN NULL;
END$$;
-- Commands are inserted only after all plan rows/fulfillments exist, before the
-- preview returns. Deferred checks also protect owner-side relational writes.
CREATE TRIGGER crude_cost_structure AFTER INSERT ON trading.crude_parcel_commands
 FOR EACH ROW EXECUTE FUNCTION trading.guard_crude_cost_parcel();
DO $$DECLARE t text;BEGIN
 FOREACH t IN ARRAY ARRAY['crude_parcel_stages','crude_parcel_governing_selections','crude_parcel_allocation_plans','crude_parcel_allocations'] LOOP
  EXECUTE format('CREATE CONSTRAINT TRIGGER crude_cost_structure AFTER INSERT ON trading.%I DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION trading.guard_crude_cost_parcel()',t);
 END LOOP;
END$$;
CREATE FUNCTION trading.guard_crude_cost_split() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
BEGIN
 PERFORM pg_advisory_xact_lock(730849102);
 IF EXISTS(SELECT 1 FROM trading.crude_parcel_cost_enrollments e WHERE e.catalog_id=NEW.catalog_id AND e.parcel_id IN(NEW.parent_parcel_id,NEW.child_parcel_id))
 THEN RAISE EXCEPTION 'crude_cost_structure';END IF;
 RETURN NEW;
END$$;
CREATE TRIGGER crude_cost_structure BEFORE INSERT ON trading.crude_parcel_splits FOR EACH ROW EXECUTE FUNCTION trading.guard_crude_cost_split();
CREATE FUNCTION trading.guard_crude_cost_reservation() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE e trading.crude_parcel_cost_enrollments;
BEGIN
 PERFORM pg_advisory_xact_lock(730849102);
 SELECT * INTO e FROM trading.crude_parcel_cost_enrollments x WHERE(x.catalog_id,x.receipt_id)=(NEW.catalog_id,NEW.receipt_id);
 IF NOT FOUND THEN RETURN NEW;END IF;
 IF NOT EXISTS(SELECT 1 FROM trading.crude_trade_revisions t WHERE(t.catalog_id,t.trade_id,t.revision,t.book_id)=(NEW.catalog_id,NEW.sale_trade_id,NEW.sale_revision,e.trading_book_id))
  OR NOT EXISTS(SELECT 1 FROM trading.crude_parcel_fulfillments f JOIN trading.crude_parcel_allocations a USING(catalog_id,plan_id,ordinal)
   WHERE(f.catalog_id,f.native_event_id,f.source_receipt_id,a.parcel_id,a.allocation_role,a.trade_id,a.trade_revision,a.quantity)=
    (NEW.catalog_id,NEW.id,NEW.receipt_id,e.parcel_id,'sale',NEW.sale_trade_id,NEW.sale_revision,NEW.quantity))
  OR EXISTS(SELECT 1 FROM trading.crude_inventory_allocations a WHERE(a.catalog_id,a.receipt_id,a.sale_trade_id,a.sale_revision)=(NEW.catalog_id,NEW.receipt_id,NEW.sale_trade_id,NEW.sale_revision))
 THEN RAISE EXCEPTION 'crude_cost_reservation';END IF;
 RETURN NEW;
END$$;
CREATE TRIGGER crude_cost_structure BEFORE INSERT ON trading.crude_inventory_allocations FOR EACH ROW EXECUTE FUNCTION trading.guard_crude_cost_reservation();
CREATE FUNCTION trading.append_crude_cost_dispatch() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE e trading.crude_parcel_cost_enrollments;a trading.crude_inventory_allocations;n bigint;
BEGIN
 PERFORM pg_advisory_xact_lock(730849102);
 SELECT * INTO e FROM trading.crude_parcel_cost_enrollments x WHERE(x.catalog_id,x.receipt_id)=(NEW.catalog_id,NEW.receipt_id);
 IF NOT FOUND THEN RETURN NULL;END IF;
 PERFORM trading.require_crude_cost_structure(NEW.catalog_id,e.parcel_id);
 SELECT * INTO STRICT a FROM trading.crude_inventory_allocations x WHERE(x.catalog_id,x.id,x.receipt_id)=(NEW.catalog_id,NEW.allocation_id,NEW.receipt_id);
 SELECT coalesce(max(ordinal),0)+1 INTO n FROM trading.crude_parcel_cost_dispatches x WHERE(x.catalog_id,x.enrollment_id)=(NEW.catalog_id,e.id);
 INSERT INTO trading.crude_parcel_cost_dispatches VALUES(NEW.catalog_id,e.id,NEW.id,n,a.sale_trade_id,a.sale_revision,e.trading_book_id,true);
 SELECT coalesce(max(generation),0)+1 INTO n FROM accounting.book_source_participation x WHERE(x.catalog_id,x.book_id)=(NEW.catalog_id,e.accounting_book_id);
 INSERT INTO accounting.book_source_participation VALUES(NEW.catalog_id,e.accounting_book_id,n,e.id,NEW.id);
 RETURN NULL;
END$$;
CREATE TRIGGER crude_cost_participation AFTER INSERT ON trading.crude_dispatches FOR EACH ROW EXECUTE FUNCTION trading.append_crude_cost_dispatch();

CREATE FUNCTION security.crude_cost_authority(catalog uuid,permission text) RETURNS timestamptz
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE deadline timestamptz;
BEGIN
 PERFORM 1 FROM security.epoch WHERE id=true FOR SHARE;
 deadline=security.crude_parcel_authority(catalog,false);
 IF permission NOT IN('ReadParcelCosts','EnrollParcelCosts','ProposeAccountingPolicy','ApproveAccountingPolicy')
  OR security.trading_access(catalog,'ReadParcelCosts') IS NOT TRUE OR security.trading_access(catalog,permission) IS NOT TRUE
 THEN RAISE EXCEPTION 'crude_cost_denied' USING ERRCODE='42501';END IF;
 deadline=least(deadline,security.authority_until('ReadParcelCosts'),security.authority_until(permission));
 IF deadline IS NULL OR clock_timestamp()>=deadline THEN RAISE EXCEPTION 'crude_cost_denied' USING ERRCODE='42501';END IF;
 RETURN deadline;
END$$;
CREATE FUNCTION security.require_crude_cost_commit(catalog uuid,permission text,expected_until timestamptz) RETURNS void
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
BEGIN
 IF expected_until IS NULL OR clock_timestamp()>=expected_until THEN RAISE EXCEPTION 'crude_cost_denied' USING ERRCODE='42501';END IF;
 PERFORM security.crude_cost_authority(catalog,permission);
END$$;
CREATE FUNCTION accounting.require_coverage_sources(catalog uuid,coverage uuid) RETURNS void
LANGUAGE plpgsql VOLATILE SET search_path=pg_catalog AS $$
DECLARE c accounting.book_coverage_revisions;b accounting.books;bound security.request_contexts;
BEGIN
 bound=trading.crude_parcel_bound(catalog);
 SELECT * INTO c FROM accounting.book_coverage_revisions x WHERE(x.catalog_id,x.id)=(catalog,coverage);
 SELECT * INTO b FROM accounting.books x WHERE(x.catalog_id,x.id)=(catalog,c.book_id);
 IF c.id IS NULL OR c.effective_at>bound.trading_as_of
  OR NOT trading.crude_parcel_known(catalog,c.publication_order,bound.market_context_id,true)
  OR security.reference_access(c.currency_catalog_id,'ReadMarketData') IS NOT TRUE
  OR security.reference_version_visible(c.currency_catalog_id,c.currency_revision_id) IS NOT TRUE
  OR security.reference_access(c.quantity_catalog_id,'ReadMarketData') IS NOT TRUE
  OR security.reference_version_visible(c.quantity_catalog_id,c.quantity_revision_id) IS NOT TRUE
  OR NOT EXISTS(SELECT 1 FROM trading.books t WHERE(t.catalog_id,t.id)=(catalog,c.trading_book_id) AND t.effective_at<=bound.trading_as_of
    AND trading.crude_parcel_known(catalog,t.publication_order,bound.market_context_id,false))
  OR NOT EXISTS(SELECT 1 FROM trading.legal_entities t WHERE(t.catalog_id,t.id,t.revision)=(catalog,b.legal_entity_id,b.legal_entity_revision)
    AND t.effective_at<=bound.trading_as_of AND trading.crude_parcel_known(catalog,t.publication_order,bound.market_context_id,false))
 THEN RAISE EXCEPTION 'crude_cost_source' USING ERRCODE='42501';END IF;
END$$;
-- Recheck a retained participant against current authority; delegation is never
-- supplied by a client. Only an enabled accountable human can propose or approve.
CREATE FUNCTION accounting.accountable_human(actor uuid,delegation uuid,required_permission text) RETURNS uuid
LANGUAGE plpgsql VOLATILE SET search_path=pg_catalog AS $$
DECLARE c security.request_contexts;p security.principals;d security.agent_delegations;human uuid;now_at timestamptz=clock_timestamp();
BEGIN
 SELECT * INTO STRICT c FROM security.request_contexts x WHERE x.backend_pid=pg_backend_pid() AND x.transaction_id=pg_current_xact_id_if_assigned()
  AND x.runtime_login=session_user AND x.expires_at>now_at;
 SELECT * INTO p FROM security.principals x WHERE x.id=actor AND x.enabled;
 IF p.kind='human' AND delegation IS NULL THEN human=actor;
 ELSIF p.kind='agent' AND delegation IS NOT NULL THEN
  SELECT * INTO d FROM security.agent_delegations x WHERE(x.id,x.agent_id,x.tenant_id,x.workspace_id)=(delegation,actor,c.tenant_id,c.workspace_id)
   AND NOT x.revoked AND x.granted_from<=now_at AND x.granted_to>now_at;
  IF d.id IS NULL OR NOT EXISTS(SELECT 1 FROM security.delegation_permissions x WHERE(x.delegation_id,x.permission)=(delegation,required_permission))
   OR security.principal_has_permission(d.delegator_id,c.tenant_id,c.workspace_id,'CreateDelegations',now_at) IS NOT TRUE
  THEN RAISE EXCEPTION 'crude_cost_approval' USING ERRCODE='42501';END IF;
  human=d.delegator_id;
 ELSE RAISE EXCEPTION 'crude_cost_approval' USING ERRCODE='42501';END IF;
 IF NOT EXISTS(SELECT 1 FROM security.principals x WHERE x.id=human AND x.kind='human' AND x.enabled)
  OR security.principal_has_permission(actor,c.tenant_id,c.workspace_id,required_permission,now_at) IS NOT TRUE
  OR security.principal_has_permission(human,c.tenant_id,c.workspace_id,required_permission,now_at) IS NOT TRUE
 THEN RAISE EXCEPTION 'crude_cost_approval' USING ERRCODE='42501';END IF;
 RETURN human;
END$$;
CREATE FUNCTION accounting.require_parcel_finance_sources(catalog uuid,parcel uuid,selected_plan uuid DEFAULT NULL) RETURNS void
LANGUAGE plpgsql VOLATILE SET search_path=pg_catalog AS $$
DECLARE source uuid;bound security.request_contexts;p trading.crude_parcels;
BEGIN
 bound=trading.crude_parcel_bound(catalog);
 SELECT * INTO p FROM trading.crude_parcels x WHERE(x.catalog_id,x.id)=(catalog,parcel);
 IF p.id IS NULL OR security.reference_access(p.delivery_reference_catalog_id,'ReadMarketData') IS NOT TRUE
  OR security.reference_version_visible(p.delivery_reference_catalog_id,p.delivery_reference_revision_id) IS NOT TRUE
  OR NOT trading.crude_parcel_known(catalog,p.publication_order,bound.market_context_id,false) OR p.effective_at>bound.trading_as_of
 THEN RAISE EXCEPTION 'crude_cost_source' USING ERRCODE='42501';END IF;
 IF selected_plan IS NULL THEN PERFORM trading.read_crude_parcel_snapshot(catalog,parcel,true);
 ELSIF NOT EXISTS(SELECT 1 FROM trading.crude_parcel_allocation_plans x WHERE(x.catalog_id,x.parcel_id,x.id)=(catalog,parcel,selected_plan)
  AND x.effective_at<=bound.trading_as_of AND trading.crude_parcel_known(catalog,x.publication_order,bound.market_context_id,false))
 THEN RAISE EXCEPTION 'crude_cost_source' USING ERRCODE='42501';END IF;
 FOR source IN SELECT DISTINCT a.trade_id FROM trading.crude_parcel_allocations a JOIN trading.crude_parcel_allocation_plans plan ON(plan.catalog_id,plan.id)=(a.catalog_id,a.plan_id) WHERE(a.catalog_id,a.parcel_id)=(catalog,parcel) AND a.trade_id IS NOT NULL AND (selected_plan IS NULL OR a.plan_id=selected_plan) AND plan.effective_at<=bound.trading_as_of AND trading.crude_parcel_known(catalog,plan.publication_order,bound.market_context_id,true) LOOP
  PERFORM security.require_crude_lifecycle(catalog,source,false);
  IF NOT EXISTS(SELECT 1 FROM trading.crude_parcel_trade_visible(catalog,source,1,bound.market_context_id,bound.trading_as_of))
  THEN RAISE EXCEPTION 'crude_cost_source' USING ERRCODE='42501';END IF;
 END LOOP;
END$$;
CREATE FUNCTION security.record_crude_cost_scope(catalog uuid,operation uuid,body jsonb,at_time timestamptz,context uuid) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE kind text=body->>'kind';permission text;deadline timestamptz;bound security.request_contexts;human uuid;
 prior accounting.parcel_scope_commands;coverage accounting.book_coverage_revisions;book accounting.books;
 publication integer;selected_coverage uuid;parcel uuid;result jsonb;req_envelope jsonb;g record;
 p trading.crude_parcels;r trading.crude_receipts;t trading.crude_trade_revisions;i trading.crude_instruments;
 assignment market_data.crude_valuation_assignments;quote ref_data.quote_specifications;root uuid;n bigint;
 enrolled trading.crude_parcel_cost_enrollments;accepted accounting.book_coverage_acceptances;field text;value jsonb;
BEGIN
 permission=CASE kind WHEN 'propose_book' THEN 'ProposeAccountingPolicy' WHEN 'accept_book' THEN 'ApproveAccountingPolicy'
  WHEN 'withdraw_book' THEN 'ApproveAccountingPolicy' WHEN 'enroll' THEN 'EnrollParcelCosts' END;
 deadline=security.crude_cost_authority(catalog,permission);
 IF security.current_write_context() IS NOT TRUE THEN RAISE EXCEPTION 'historical_read_only';END IF;
 IF permission IS NULL OR operation IS NULL OR operation='00000000-0000-0000-0000-000000000000' OR at_time IS NULL OR NOT isfinite(at_time)
  OR body IS NULL OR pg_column_size(body)>16000 OR length(btrim(body->>'evidence')) NOT BETWEEN 1 AND 500 OR body->>'evidence' IS NULL
 THEN RAISE EXCEPTION 'crude_cost_input';END IF;
 PERFORM trading.crude_parcel_require_keys(body,CASE kind
  WHEN 'propose_book' THEN ARRAY['kind','bookId','legalEntityId','legalEntityRevision','tradingBookId','currencyCatalogId','currencyRevisionId','currencyCode','quantityCatalogId','quantityRevisionId','quantityCode','profile','evidence']
  WHEN 'enroll' THEN ARRAY['kind','coverageId','parcelId','receiptId','planId','supplyOrdinal','expectedStateVersion','evidence']
  ELSE ARRAY['kind','coverageId','evidence'] END);
 -- Canonicalize at the native boundary as well as HTTP, including UUID case.
 FOR field,value IN SELECT key,v FROM jsonb_each(body) x(key,v) LOOP
  IF field LIKE '%Id' THEN
   IF jsonb_typeof(value) IS DISTINCT FROM 'string' OR (value#>>'{}')::uuid='00000000-0000-0000-0000-000000000000'
   THEN RAISE EXCEPTION 'crude_cost_input';END IF;
   body=jsonb_set(body,ARRAY[field],to_jsonb((value#>>'{}')::uuid));
  ELSIF field IN('legalEntityRevision','supplyOrdinal','expectedStateVersion') THEN
   IF jsonb_typeof(value) IS DISTINCT FROM 'number' OR (value#>>'{}') !~ '^[1-9][0-9]*$'
   THEN RAISE EXCEPTION 'crude_cost_input';END IF;
   body=jsonb_set(body,ARRAY[field],to_jsonb((value#>>'{}')::integer));
  ELSE
   IF jsonb_typeof(value) IS DISTINCT FROM 'string' OR length(btrim(value#>>'{}')) NOT BETWEEN 1 AND (CASE WHEN field='evidence' THEN 500 ELSE 128 END)
   THEN RAISE EXCEPTION 'crude_cost_input';END IF;
   body=jsonb_set(body,ARRAY[field],to_jsonb(btrim(value#>>'{}')));
  END IF;
 END LOOP;
 PERFORM 1 FROM security.epoch WHERE id=true FOR SHARE;
 PERFORM pg_advisory_xact_lock(730849102);
 PERFORM security.crude_cost_authority(catalog,permission);
 PERFORM security.use_market_context(catalog,context);
 IF NOT EXISTS(SELECT 1 FROM security.operation_knowledge k JOIN security.operation_trading x ON(x.catalog_id,x.context_id)=(k.catalog_id,k.id)
  WHERE(k.catalog_id,k.id,k.effective_on)=(catalog,context,(at_time AT TIME ZONE 'UTC')::date)) THEN RAISE EXCEPTION 'crude_cost_context';END IF;
 PERFORM security.use_trading_context(catalog,at_time);
 bound=trading.crude_parcel_bound(catalog);
 IF kind IN('propose_book','accept_book','withdraw_book') THEN human=accounting.accountable_human(bound.actor_id,bound.delegation_id,permission);END IF;
 req_envelope=jsonb_build_object('command',body,'effectiveAt',to_char(at_time AT TIME ZONE 'UTC','YYYY-MM-DD"T"HH24:MI:SS.US"Z"'));
 SELECT * INTO prior FROM accounting.parcel_scope_commands c WHERE(c.catalog_id,c.operation_id)=(catalog,operation);
 IF FOUND THEN
  IF prior.actor_id<>bound.actor_id OR prior.delegation_id IS DISTINCT FROM bound.delegation_id OR prior.request<>req_envelope THEN RAISE EXCEPTION 'crude_cost_conflict';END IF;
  PERFORM accounting.require_coverage_sources(catalog,prior.coverage_id);
  IF prior.parcel_id IS NOT NULL THEN PERFORM accounting.require_parcel_finance_sources(catalog,prior.parcel_id,(prior.request->'command'->>'planId')::uuid);END IF;
  PERFORM security.require_crude_cost_commit(catalog,permission,deadline);
  RETURN prior.outcome;
 END IF;
 -- Same explicitly selected fact/effective time under a new request is a no-op.
 SELECT * INTO prior FROM accounting.parcel_scope_commands c WHERE c.catalog_id=catalog AND ((c.request->'command')-'expectedStateVersion',c.request->'effectiveAt')=((req_envelope->'command')-'expectedStateVersion',req_envelope->'effectiveAt') ORDER BY c.operation_id LIMIT 1;
 IF FOUND THEN
  PERFORM accounting.require_coverage_sources(catalog,prior.coverage_id);
  IF prior.parcel_id IS NOT NULL THEN PERFORM accounting.require_parcel_finance_sources(catalog,prior.parcel_id,(prior.request->'command'->>'planId')::uuid);END IF;
  INSERT INTO accounting.parcel_scope_commands VALUES(catalog,operation,bound.actor_id,bound.delegation_id,permission,prior.coverage_id,prior.parcel_id,
   req_envelope,prior.outcome,deadline,prior.publication_order,at_time);
  PERFORM security.require_crude_cost_commit(catalog,permission,deadline);
  RETURN prior.outcome;
 END IF;
 SELECT coalesce(max(publication_order),0)+1 INTO publication FROM trading.publications WHERE catalog_id=catalog;
 INSERT INTO trading.publications VALUES(catalog,publication,pg_current_xact_id());
 IF kind='propose_book' THEN
  IF security.reference_access((body->>'currencyCatalogId')::uuid,'ReadMarketData') IS NOT TRUE
   OR security.reference_version_visible((body->>'currencyCatalogId')::uuid,(body->>'currencyRevisionId')::uuid) IS NOT TRUE
   OR security.reference_access((body->>'quantityCatalogId')::uuid,'ReadMarketData') IS NOT TRUE
   OR security.reference_version_visible((body->>'quantityCatalogId')::uuid,(body->>'quantityRevisionId')::uuid) IS NOT TRUE
  THEN RAISE EXCEPTION 'crude_cost_source' USING ERRCODE='42501';END IF;
  -- The selected first profile is explicit USD minor units and exact native standard barrels.
  IF body->>'profile'<>'crude_parcel_cost_v1' OR body->>'currencyCode'<>'usd'
   OR NOT EXISTS(SELECT 1 FROM ref_data.currencies c WHERE(c.catalog_id,c.revision_id,c.code,c.display_minor_units)=
    ((body->>'currencyCatalogId')::uuid,(body->>'currencyRevisionId')::uuid,body->>'currencyCode',2))
   OR NOT EXISTS(SELECT 1 FROM ref_data.quantity_specifications q WHERE(q.catalog_id,q.revision_id,q.code,q.unit_code,q.dimension_code)=
    ((body->>'quantityCatalogId')::uuid,(body->>'quantityRevisionId')::uuid,body->>'quantityCode','petroleum_barrel','volume'))
  THEN RAISE EXCEPTION 'crude_cost_profile';END IF;
  selected_coverage=operation;
  INSERT INTO accounting.books VALUES(catalog,(body->>'bookId')::uuid,(body->>'legalEntityId')::uuid,(body->>'legalEntityRevision')::integer);
  INSERT INTO accounting.book_coverage_revisions VALUES(catalog,selected_coverage,(body->>'bookId')::uuid,1,(body->>'tradingBookId')::uuid,body->>'profile',
   (body->>'currencyCatalogId')::uuid,(body->>'currencyRevisionId')::uuid,body->>'currencyCode',
   (body->>'quantityCatalogId')::uuid,(body->>'quantityRevisionId')::uuid,body->>'quantityCode',
   bound.actor_id,human,bound.delegation_id,context,publication,at_time,body->>'evidence');
 ELSE
  selected_coverage=(body->>'coverageId')::uuid;
 END IF;
 PERFORM accounting.require_coverage_sources(catalog,selected_coverage);
 SELECT * INTO STRICT coverage FROM accounting.book_coverage_revisions c WHERE(c.catalog_id,c.id)=(catalog,selected_coverage);
 SELECT * INTO STRICT book FROM accounting.books c WHERE(c.catalog_id,c.id)=(catalog,coverage.book_id);
 IF kind='accept_book' THEN
  IF human=coverage.human_id OR bound.actor_id=coverage.actor_id
   OR accounting.accountable_human(coverage.actor_id,coverage.delegation_id,'ProposeAccountingPolicy')<>coverage.human_id
  THEN RAISE EXCEPTION 'crude_cost_approval' USING ERRCODE='42501';END IF;
  INSERT INTO accounting.book_coverage_acceptances VALUES(catalog,selected_coverage,operation,bound.actor_id,human,bound.delegation_id,context,publication,at_time);
 ELSIF kind='withdraw_book' THEN
  IF EXISTS(SELECT 1 FROM trading.crude_parcel_cost_enrollments e WHERE(e.catalog_id,e.coverage_id)=(catalog,selected_coverage) AND e.effective_at>at_time)
  THEN RAISE EXCEPTION 'crude_cost_policy';END IF;
  SELECT * INTO accepted FROM accounting.book_coverage_acceptances a WHERE(a.catalog_id,a.coverage_id)=(catalog,selected_coverage);
  IF accepted.id IS NULL OR accepted.effective_at>at_time OR NOT trading.crude_parcel_known(catalog,accepted.publication_order,context,false)
  THEN RAISE EXCEPTION 'crude_cost_policy';END IF;
  INSERT INTO accounting.book_coverage_withdrawals VALUES(catalog,selected_coverage,operation,bound.actor_id,publication,at_time);
 ELSIF kind='enroll' THEN
  parcel=(body->>'parcelId')::uuid;
  PERFORM accounting.require_parcel_finance_sources(catalog,parcel);
  SELECT * INTO accepted FROM accounting.book_coverage_acceptances a WHERE(a.catalog_id,a.coverage_id)=(catalog,selected_coverage);
  IF accepted.id IS NULL OR accepted.effective_at>at_time OR NOT trading.crude_parcel_known(catalog,accepted.publication_order,context,false)
   OR EXISTS(SELECT 1 FROM accounting.book_coverage_withdrawals w WHERE(w.catalog_id,w.coverage_id)=(catalog,selected_coverage))
  THEN RAISE EXCEPTION 'crude_cost_policy';END IF;
  SELECT * INTO STRICT p FROM trading.crude_parcels x WHERE(x.catalog_id,x.id)=(catalog,parcel);
  SELECT * INTO r FROM trading.crude_receipts x WHERE(x.catalog_id,x.id)=(catalog,(body->>'receiptId')::uuid);
  SELECT * INTO t FROM trading.crude_trade_revisions x WHERE(x.catalog_id,x.trade_id,x.revision)=(catalog,r.trade_id,1);
  SELECT * INTO i FROM trading.crude_instruments x WHERE(x.catalog_id,x.instrument_id)=(catalog,t.instrument_id);
  SELECT * INTO assignment FROM market_data.crude_valuation_assignments a WHERE(a.catalog_id,a.revision_id,a.code)=(catalog,i.definition_revision_id,i.assignment_code);
  SELECT q.* INTO quote FROM market_data.curves v JOIN ref_data.quote_specifications q ON(q.catalog_id,q.revision_id,q.code)=(assignment.reference_catalog_id,assignment.reference_revision_id,v.quote_code)
   WHERE(v.catalog_id,v.revision_id,v.code)=(catalog,i.definition_revision_id,assignment.curve_code);
  SELECT * INTO g FROM trading.crude_parcel_governing_quantities(catalog,parcel);
  IF (body->>'expectedStateVersion')::integer IS DISTINCT FROM trading.crude_parcel_state_version(catalog,parcel,NULL,NULL,true)
   OR trading.crude_parcel_state_version(catalog,parcel,context,NULL,false)<>trading.crude_parcel_state_version(catalog,parcel,NULL,NULL,true)
   OR trading.crude_parcel_latest_effective(catalog,parcel)>at_time THEN RAISE EXCEPTION 'crude_cost_stale';END IF;
  IF r.id IS NULL OR r.disposition<>'owned_inventory' OR NOT r.title_transferred OR r.quantity<>t.quantity OR t.direction<>1
   OR t.book_id<>coverage.trading_book_id OR (t.legal_entity_id,t.legal_entity_revision)<>(book.legal_entity_id,book.legal_entity_revision)
   OR i.profile<>'physical_crude_standard_volume_v1' OR i.fixed_price<=0 OR i.consideration_direction<>-1 OR i.handling_fee IS NOT NULL
   OR quote.multiplier<>1 OR (quote.catalog_id,quote.revision_id,quote.currency_code)<>(coverage.currency_catalog_id,coverage.currency_revision_id,coverage.currency_code)
   OR (p.delivery_reference_catalog_id,p.delivery_reference_revision_id,p.quantity_code)<>(coverage.quantity_catalog_id,coverage.quantity_revision_id,coverage.quantity_code)
   OR EXISTS(SELECT 1 FROM trading.crude_receipts x WHERE(x.catalog_id,x.previous_id)=(catalog,r.id))
   OR EXISTS(SELECT 1 FROM trading.crude_dispatches x WHERE(x.catalog_id,x.receipt_id)=(catalog,r.id))
   OR NOT EXISTS(SELECT 1 FROM trading.crude_parcel_fulfillments f JOIN trading.crude_parcel_allocations a USING(catalog_id,plan_id,ordinal)
    WHERE(f.catalog_id,f.plan_id,f.ordinal,f.native_event_id,f.source_receipt_id,a.parcel_id,a.allocation_role)=
     (catalog,(body->>'planId')::uuid,(body->>'supplyOrdinal')::integer,r.id,r.id,parcel,'supply') AND f.effective_at<=at_time
     AND trading.crude_parcel_known(catalog,f.publication_order,context,false))
   OR g.allocation_plan_id IS DISTINCT FROM (body->>'planId')::uuid
  THEN RAISE EXCEPTION 'crude_cost_scope';END IF;
  WITH RECURSIVE lineage AS(SELECT x.id,x.previous_id FROM trading.crude_receipts x WHERE(x.catalog_id,x.id)=(catalog,r.id)
   UNION ALL SELECT x.id,x.previous_id FROM trading.crude_receipts x JOIN lineage l ON x.id=l.previous_id WHERE x.catalog_id=catalog)
   SELECT id INTO STRICT root FROM lineage WHERE previous_id IS NULL;
  INSERT INTO trading.crude_parcel_cost_enrollments VALUES(catalog,operation,parcel,coverage.book_id,selected_coverage,(body->>'planId')::uuid,
   (body->>'supplyOrdinal')::integer,r.id,root,r.trade_id,1,t.book_id,r.quantity,bound.actor_id,context,publication,at_time,true);
  PERFORM trading.require_crude_cost_structure(catalog,parcel);
  SELECT coalesce(max(generation),0)+1 INTO n FROM accounting.book_source_participation x WHERE(x.catalog_id,x.book_id)=(catalog,coverage.book_id);
  INSERT INTO accounting.book_source_participation VALUES(catalog,coverage.book_id,n,operation,NULL);
 END IF;
 result=jsonb_build_object('kind',kind,'sourceId',operation,'coverageId',selected_coverage,'parcelId',parcel);
 INSERT INTO accounting.parcel_scope_commands VALUES(catalog,operation,bound.actor_id,bound.delegation_id,permission,selected_coverage,parcel,req_envelope,result,deadline,publication,at_time);
 PERFORM security.crude_cost_authority(catalog,permission);
 RETURN result;
END$$;

CREATE FUNCTION accounting.crude_cost_commit() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE coverage accounting.book_coverage_revisions;accepted accounting.book_coverage_acceptances;bound security.request_contexts;
BEGIN
 IF clock_timestamp()>=NEW.authority_until THEN RAISE EXCEPTION 'crude_cost_denied' USING ERRCODE='42501';END IF;
 PERFORM security.crude_cost_authority(NEW.catalog_id,NEW.permission);
 PERFORM accounting.require_coverage_sources(NEW.catalog_id,NEW.coverage_id);
 IF NEW.parcel_id IS NOT NULL THEN PERFORM accounting.require_parcel_finance_sources(NEW.catalog_id,NEW.parcel_id,(NEW.request->'command'->>'planId')::uuid);END IF;
 bound=trading.crude_parcel_bound(NEW.catalog_id);
 IF bound.actor_id<>NEW.actor_id OR bound.delegation_id IS DISTINCT FROM NEW.delegation_id THEN RAISE EXCEPTION 'crude_cost_denied' USING ERRCODE='42501';END IF;
 SELECT * INTO STRICT coverage FROM accounting.book_coverage_revisions c WHERE(c.catalog_id,c.id)=(NEW.catalog_id,NEW.coverage_id);
 IF NEW.permission IN('ProposeAccountingPolicy','ApproveAccountingPolicy') THEN
  PERFORM accounting.accountable_human(bound.actor_id,bound.delegation_id,NEW.permission);
 END IF;
 IF NEW.request->'command'->>'kind'='accept_book' THEN
  SELECT * INTO STRICT accepted FROM accounting.book_coverage_acceptances a WHERE(a.catalog_id,a.coverage_id)=(NEW.catalog_id,NEW.coverage_id);
  IF accepted.id=NEW.operation_id AND (accounting.accountable_human(coverage.actor_id,coverage.delegation_id,'ProposeAccountingPolicy')<>coverage.human_id
   OR accounting.accountable_human(accepted.actor_id,accepted.delegation_id,'ApproveAccountingPolicy')<>accepted.human_id
   OR coverage.human_id=accepted.human_id OR coverage.actor_id=accepted.actor_id) THEN RAISE EXCEPTION 'crude_cost_approval' USING ERRCODE='42501';END IF;
 END IF;
 RETURN NULL;
END$$;
CREATE CONSTRAINT TRIGGER crude_cost_commit AFTER INSERT ON accounting.parcel_scope_commands
 DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION accounting.crude_cost_commit();

CREATE FUNCTION security.crude_cost_scope_status(catalog uuid,operation uuid) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE prior accounting.parcel_scope_commands;actor uuid;delegation uuid;deadline timestamptz;
BEGIN
 deadline=security.crude_cost_authority(catalog,'ReadParcelCosts');
 SELECT c.actor_id,c.delegation_id INTO STRICT actor,delegation FROM security.request_contexts c WHERE c.backend_pid=pg_backend_pid()
  AND c.transaction_id=pg_current_xact_id_if_assigned() AND c.runtime_login=session_user AND c.expires_at>clock_timestamp();
 SELECT * INTO prior FROM accounting.parcel_scope_commands c WHERE(c.catalog_id,c.operation_id,c.actor_id)=(catalog,operation,actor) AND c.delegation_id IS NOT DISTINCT FROM delegation;
 IF NOT FOUND THEN
  PERFORM security.require_crude_cost_commit(catalog,'ReadParcelCosts',deadline);
  RETURN jsonb_build_object('found',false);
 END IF;
 PERFORM security.crude_cost_authority(catalog,prior.permission);
 PERFORM accounting.require_coverage_sources(catalog,prior.coverage_id);
 IF prior.parcel_id IS NOT NULL THEN PERFORM accounting.require_parcel_finance_sources(catalog,prior.parcel_id,(prior.request->'command'->>'planId')::uuid);END IF;
 PERFORM security.require_crude_cost_commit(catalog,prior.permission,deadline);
 RETURN jsonb_build_object('found',true,'outcome',prior.outcome);
END$$;
CREATE FUNCTION security.read_accounting_coverage(catalog uuid,coverage uuid) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE c accounting.book_coverage_revisions;b accounting.books;bound security.request_contexts;deadline timestamptz;result jsonb;
BEGIN
 deadline=security.crude_cost_authority(catalog,'ReadParcelCosts');
 bound=trading.crude_parcel_bound(catalog);
 PERFORM accounting.require_coverage_sources(catalog,coverage);
 SELECT * INTO STRICT c FROM accounting.book_coverage_revisions x WHERE(x.catalog_id,x.id)=(catalog,coverage);
 SELECT * INTO STRICT b FROM accounting.books x WHERE(x.catalog_id,x.id)=(catalog,c.book_id);
 result=jsonb_build_object('coverageId',c.id,'coverageRevision',c.revision,'accountingBookId',c.book_id,
  'legalEntityId',b.legal_entity_id,'legalEntityRevision',b.legal_entity_revision,'tradingBookId',c.trading_book_id,
  'profile',c.profile,'currencyCatalogId',c.currency_catalog_id,'currencyRevisionId',c.currency_revision_id,'currencyCode',c.currency_code,
  'quantityCatalogId',c.quantity_catalog_id,'quantityRevisionId',c.quantity_revision_id,'quantityCode',c.quantity_code,
  'proposerActorId',c.actor_id,'proposerHumanId',c.human_id,'effectiveAt',c.effective_at,'evidence',c.evidence,
  'acceptance',(SELECT jsonb_build_object('id',a.id,'actorId',a.actor_id,'humanId',a.human_id,'effectiveAt',a.effective_at)
   FROM accounting.book_coverage_acceptances a WHERE(a.catalog_id,a.coverage_id)=(catalog,coverage)
    AND a.effective_at<=bound.trading_as_of AND trading.crude_parcel_known(catalog,a.publication_order,bound.market_context_id,false)),
  'withdrawal',(SELECT jsonb_build_object('id',w.id,'effectiveAt',w.effective_at) FROM accounting.book_coverage_withdrawals w
   WHERE(w.catalog_id,w.coverage_id)=(catalog,coverage) AND w.effective_at<=bound.trading_as_of
    AND trading.crude_parcel_known(catalog,w.publication_order,bound.market_context_id,false)));
 PERFORM security.require_crude_cost_commit(catalog,'ReadParcelCosts',deadline);
 RETURN result;
END$$;
CREATE FUNCTION security.read_crude_cost_scope(catalog uuid,parcel uuid) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE e trading.crude_parcel_cost_enrollments;bound security.request_contexts;dispatches jsonb;deadline timestamptz;
BEGIN
 deadline=security.crude_cost_authority(catalog,'ReadParcelCosts');
 bound=trading.crude_parcel_bound(catalog);
 PERFORM accounting.require_parcel_finance_sources(catalog,parcel);
 SELECT * INTO e FROM trading.crude_parcel_cost_enrollments x WHERE(x.catalog_id,x.parcel_id)=(catalog,parcel)
  AND x.effective_at<=bound.trading_as_of AND trading.crude_parcel_known(catalog,x.publication_order,bound.market_context_id,false);
 IF NOT FOUND THEN
  PERFORM security.require_crude_cost_commit(catalog,'ReadParcelCosts',deadline);
  RETURN jsonb_build_object('enrolled',false);
 END IF;
 PERFORM accounting.require_coverage_sources(catalog,e.coverage_id);
 IF (SELECT count(*) FROM(SELECT 1 FROM trading.crude_parcel_cost_dispatches d
  JOIN trading.crude_operational_events v ON(v.catalog_id,v.id)=(d.catalog_id,d.dispatch_id)
  WHERE(d.catalog_id,d.enrollment_id)=(catalog,e.id) AND v.effective_at<=bound.trading_as_of
   AND trading.crude_parcel_known(catalog,v.publication_order,bound.market_context_id,false) LIMIT 10001) bounded)>10000
 THEN RAISE EXCEPTION 'crude_cost_budget';END IF;
 SELECT coalesce(jsonb_agg(jsonb_build_object('dispatchId' ,d.dispatch_id,'ordinal',d.ordinal,'saleTradeId',d.sale_trade_id,
  'saleRevision',d.sale_revision,'quantity',trim_scale(n.quantity)::text,'financialStatus','pending') ORDER BY d.ordinal),'[]') INTO dispatches
 FROM trading.crude_parcel_cost_dispatches d JOIN trading.crude_dispatches n ON(n.catalog_id,n.id)=(d.catalog_id,d.dispatch_id)
 JOIN trading.crude_operational_events v ON(v.catalog_id,v.id)=(n.catalog_id,n.id)
 WHERE(d.catalog_id,d.enrollment_id)=(catalog,e.id) AND v.effective_at<=bound.trading_as_of
  AND trading.crude_parcel_known(catalog,v.publication_order,bound.market_context_id,false);
 IF octet_length(dispatches::text)>4194304 THEN RAISE EXCEPTION 'crude_cost_budget';END IF;
 PERFORM security.require_crude_cost_commit(catalog,'ReadParcelCosts',deadline);
 RETURN jsonb_build_object('enrolled',true,'enrollmentId',e.id,'coverageId',e.coverage_id,'accountingBookId',e.accounting_book_id,
  'receiptId',e.receipt_id,'quantity',trim_scale(e.quantity)::text,'dispatches',dispatches,'financialStatus','pending');
END$$;
-- A native source-authorized structural projection. Its immutable constraint
-- revision is the enrollment identity; later finance events cannot change it.
CREATE FUNCTION security.read_crude_cost_structure(catalog uuid,parcel uuid) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE e trading.crude_parcel_cost_enrollments;bound security.request_contexts;deadline timestamptz;
BEGIN
 deadline=security.crude_parcel_authority(catalog,false);
 bound=trading.crude_parcel_bound(catalog);
 PERFORM trading.read_crude_parcel_snapshot(catalog,parcel,false);
 SELECT * INTO e FROM trading.crude_parcel_cost_enrollments x WHERE(x.catalog_id,x.parcel_id)=(catalog,parcel)
  AND trading.crude_parcel_known(catalog,x.publication_order,bound.market_context_id,false);
 IF e.id IS NOT NULL AND EXISTS(SELECT 1 FROM trading.crude_parcel_allocations a
  WHERE(a.catalog_id,a.plan_id)=(catalog,e.plan_id) AND a.trade_id IS NOT NULL
   AND NOT EXISTS(SELECT 1 FROM trading.crude_parcel_trade_visible(catalog,a.trade_id,a.trade_revision,bound.market_context_id,e.effective_at)))
 THEN RAISE EXCEPTION 'crude_parcel_denied' USING ERRCODE='42501';END IF;
 PERFORM security.require_crude_parcel_commit(catalog,false,deadline);
 IF e.id IS NULL THEN RETURN jsonb_build_object('enrolled',false,'constraintRevision',NULL);END IF;
 RETURN jsonb_build_object('enrolled',true,'constraintRevision',e.id,'effectiveAt',e.effective_at,'activeAtRead',e.effective_at<=bound.trading_as_of,'receiptId',e.receipt_id,'quantity',trim_scale(e.quantity)::text,
  'tradingBookId',e.trading_book_id,'constraints',jsonb_build_array('whole_owned_receipt','same_trading_book','linked_reservations','no_split','unchanged_governing_quantity','fixed_consideration_only'));
END$$;

DO $$DECLARE f record;BEGIN
 FOR f IN SELECT p.oid::regprocedure AS signature FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
  WHERE (n.nspname='accounting') OR (n.nspname='security' AND p.proname IN('crude_cost_authority','require_crude_cost_commit','record_crude_cost_scope','crude_cost_scope_status','read_crude_cost_scope','read_crude_cost_structure','read_accounting_coverage'))
   OR(n.nspname='trading' AND p.proname IN('require_crude_cost_structure','guard_crude_cost_parcel','guard_crude_cost_split','guard_crude_cost_reservation','append_crude_cost_dispatch'))
 LOOP
  EXECUTE format('ALTER FUNCTION %s OWNER TO openetrm_security_owner',f.signature);
  EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC,openetrm_runtime',f.signature);
 END LOOP;
END$$;
GRANT EXECUTE ON FUNCTION security.crude_cost_authority(uuid,text),security.require_crude_cost_commit(uuid,text,timestamptz),security.record_crude_cost_scope(uuid,uuid,jsonb,timestamptz,uuid),
 security.read_accounting_coverage(uuid,uuid),security.crude_cost_scope_status(uuid,uuid),security.read_crude_cost_scope(uuid,uuid),security.read_crude_cost_structure(uuid,uuid) TO openetrm_runtime;
COMMIT;
