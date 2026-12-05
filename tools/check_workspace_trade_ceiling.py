"""Qualify the workspace ceiling upgrade without altering booking authority or other behavior."""
import json
from check_reference_editing import main
from check_fact_anchor_upgrade import run_checks as check_upgrade_guard

OLD = '(SELECT count(*) FROM trading.trades WHERE catalog_id=catalog)>=256'
NEW = '(SELECT count(*) FROM trading.trades WHERE catalog_id=catalog)>=100000'
baseline = {}


def inventory(query, predicate):
    return json.loads(query("""SELECT coalesce(jsonb_object_agg(p.oid::regprocedure::text,
      jsonb_build_object('definition',pg_get_functiondef(p.oid),'owner',p.proowner::regrole::text,
        'acl',p.proacl::text,'security',p.prosecdef,'config',p.proconfig,
        'digest',encode(sha256(convert_to(pg_get_functiondef(p.oid)||p.proowner::regrole::text||coalesce(p.proacl::text,''),'UTF8')),'hex'))),'{}')
      FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
      WHERE n.nspname='security' AND p.prokind='f' AND """ + predicate))


def before(query, migration):
    if migration.name != '0486_workspace_trade_ceiling.sql':
        return
    baseline.update(inventory(query, "strpos(p.prosrc,'" + OLD + "')>0"))
    assert baseline
    check_upgrade_guard(query, migration, number='0486', guard='workspace_trade_ceiling_upgrade',
                        signatures=tuple(sorted(baseline)), preserve_identity=True)


def checks(query, manifest):
    actual = inventory(query, "strpos(p.prosrc,'" + NEW + "')>0")
    assert set(actual) == set(baseline), 'Ceiling upgrade changed the target function inventory'
    for signature, prior in baseline.items():
        assert prior['definition'].count(OLD) == 1
        expected = {**prior, 'definition': prior['definition'].replace(OLD, NEW)}
        expected.pop('digest')
        observed = {k:v for k,v in actual[signature].items() if k != 'digest'}
        assert observed == expected, signature
    assert inventory(query, "strpos(p.prosrc,'" + OLD + "')>0") == {}
    print('PASS workspace ceiling changes only the stated bound in every installed booking function, preserving authority and metadata', flush=True)


if __name__ == '__main__':
    main(checks=checks, before_migration=before)
