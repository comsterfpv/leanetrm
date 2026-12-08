"""Issue report policy, local database storage, automatic mode and uncertain delivery in an owned synthetic database."""

import json
import time
from collections.abc import Callable
from pathlib import Path
from uuid import uuid4

from assistant_context import migration_body
from check_reference_editing import main

REPOSITORY = "synthetic-owner/synthetic-tracker"


def link(number: int, repository: str = REPOSITORY) -> str:
    """Build the canonical GitHub issue URL for a synthetic issue number."""
    return f"https://github.com/{repository}/issues/{number}"


def check_upgrade(query: Callable[[str], str], migration: Path) -> None:
    """Verify D541 upgrade conversion for migration 0534.

    Pre-0534 policy revisions convert representation cleanly, command receipts remain
    unmodified evidence, and retained issue reports keep all fields and identity.
    """
    if migration.name != "0534_assistant_issue_reports.sql":
        return
    body = migration_body(migration.read_text())
    tenant, workspace, admin_id, user_id = (
        str(uuid4()),
        str(uuid4()),
        str(uuid4()),
        str(uuid4()),
    )
    cmd1, cmd2, req1, req2, rep1, rep2, marker1, marker2 = (
        str(uuid4()) for _ in range(8)
    )
    setup = (
        f"INSERT INTO security.tenants VALUES('{tenant}','synthetic_issue_upgrade');"
        f"INSERT INTO security.workspaces VALUES('{tenant}','{workspace}','synthetic_issue_upgrade');"
        f"INSERT INTO security.principals VALUES('{admin_id}','human',true),('{user_id}','human',true);"
        f"INSERT INTO security.workspace_memberships VALUES('{tenant}','{workspace}','{admin_id}','upgrade_admin','Upgrade Admin',true,1),"
        f"('{tenant}','{workspace}','{user_id}','upgrade_user','Upgrade User',true,1);"
        f"INSERT INTO assistant.issue_report_policy_versions VALUES"
        f"('{tenant}','{workspace}',1,'review_required',7,'{admin_id}','2026-11-28T10:00:00Z'),"
        f"('{tenant}','{workspace}',2,'disabled',NULL,'{admin_id}','2026-11-28T11:00:00Z'),"
        f"('{tenant}','{workspace}',3,'review_required',12,'{admin_id}','2026-11-28T12:00:00Z');"
        f"INSERT INTO assistant.issue_report_policy_commands VALUES"
        f"('{tenant}','{workspace}','{admin_id}','{cmd1}',0,'review_required',7,1),"
        f"('{tenant}','{workspace}','{admin_id}','{cmd2}',1,'disabled',NULL,2);"
        f"INSERT INTO assistant.issue_reports VALUES"
        f"('{rep1}','{tenant}','{workspace}','{user_id}','{req1}','bug','Pre-0534 submitted','Submitted before 0534.','{REPOSITORY}',1,'{marker1}',"
        f"'submitted',1,'2026-11-28T10:05:00Z',42,'{link(42)}',NULL,'2026-11-28T10:04:00Z','2026-11-28T10:05:05Z',NULL),"
        f"('{rep2}','{tenant}','{workspace}','{user_id}','{req2}','request','Pre-0534 uncertain','Uncertain before 0534.','{REPOSITORY}',3,'{marker2}',"
        f"'uncertain',1,'2026-11-28T12:05:00Z',NULL,NULL,'outcome_unknown','2026-11-28T12:04:00Z',NULL,NULL);"
    )
    verify = (
        "SELECT jsonb_build_object("
        f"'versions',(SELECT jsonb_agg(jsonb_build_object('v',version,'m',mode,'d',destination,'l',daily_limit) ORDER BY version) "
        f"FROM assistant.issue_report_policy_versions WHERE workspace_id='{workspace}'),"
        f"'cmd_destinations',(SELECT count(*) FROM assistant.issue_report_policy_commands WHERE workspace_id='{workspace}' AND destination IS NOT NULL),"
        f"'reports',(SELECT jsonb_agg(jsonb_build_object('id',id,'dest',destination,'by',submitted_by,'state',state,'num',issue_number,'repo',repository) ORDER BY requested_at) "
        f"FROM assistant.issue_reports WHERE workspace_id='{workspace}')"
        ")::text;"
    )
    out = json.loads(query(f"BEGIN;{setup}{body}{verify}ROLLBACK;").splitlines()[-1])
    assert out["versions"] == [
        {"v": 1, "m": "review_required", "d": "public_repository", "l": 7},
        {"v": 2, "m": "disabled", "d": None, "l": None},
        {"v": 3, "m": "review_required", "d": "public_repository", "l": 12},
    ], out["versions"]
    assert out["cmd_destinations"] == 0, (
        "Pre-0534 D238 command receipts must stay unmodified"
    )
    assert out["reports"] == [
        {
            "id": rep1,
            "dest": "public_repository",
            "by": "human",
            "state": "submitted",
            "num": 42,
            "repo": REPOSITORY,
        },
        {
            "id": rep2,
            "dest": "public_repository",
            "by": "human",
            "state": "uncertain",
            "num": None,
            "repo": REPOSITORY,
        },
    ], out["reports"]
    print('PASS migration 0534 D541 upgrade: policy revisions converted without new revision, command receipts preserved unmodified, retained reports intact', flush=True)


def run_checks(query, manifest):
    tenant, workspace = manifest['tenantId'], manifest['workspaceId']

    def call(profile, sql, kind='human_interactive'):
        token = query(f"SET SESSION AUTHORIZATION preview_authenticator;SELECT security.issue_context('https://preview.invalid','{profile}','{kind}','{tenant}','{workspace}',NULL,'preview_runtime',60);")
        return query(f"\\set VERBOSITY verbose\nSET SESSION AUTHORIZATION preview_runtime;BEGIN;SELECT security.use_context('{token}');{sql};COMMIT;")

    def read(profile, sql):
        return json.loads(call(profile, sql))

    def optional(profile, sql):
        value = call(profile, sql)
        return json.loads(value) if value else None

    def refused(work, code):
        try:
            work()
        except RuntimeError as error:
            assert code in str(error), str(error)
        else:
            raise AssertionError('Expected ' + code)

    def text(value):
        return "'" + value.replace("'", "''") + "'"

    def nullable(value: int | str | None) -> str:
        if value is None:
            return 'NULL'
        return str(value) if isinstance(value, int) else text(value)

    def principal(login, permissions, seconds=3600, kind='human', binding='human_interactive'):
        identity, role = str(uuid4()), str(uuid4())
        grants = ''.join(f"INSERT INTO security.role_permissions VALUES('{role}','{p}');" for p in permissions)
        query(f"INSERT INTO security.roles(id,code,name) VALUES('{role}','{login}_role','Synthetic {login} role');{grants}"
              f"INSERT INTO security.principals VALUES('{identity}','{kind}',true);INSERT INTO security.identity_bindings VALUES('https://preview.invalid','{login}','{identity}','{binding}');"
              f"INSERT INTO security.workspace_memberships VALUES('{tenant}','{workspace}','{identity}','{login}','Synthetic {login}',true,1);"
              f"INSERT INTO security.role_grants VALUES('{uuid4()}','{identity}','{role}','{tenant}','{workspace}',clock_timestamp()-interval '1 hour',clock_timestamp()+interval '{seconds} seconds',false);")

    # The six human role templates plus agent_reader (for opt-in delegated tool use) hold SubmitIssueReports;
    # only the access administrator holds ManageIssueReporting.
    holders = lambda permission: set(query(f"SELECT string_agg(r.code,',' ORDER BY r.code) FROM security.role_permissions p JOIN security.roles r ON r.id=p.role_id WHERE p.permission='{permission}';").split(','))
    assert holders('SubmitIssueReports') == {'viewer', 'trader', 'risk_analyst', 'market_data_editor', 'market_data_approver', 'access_administrator', 'agent_reader'}
    assert holders('ManageIssueReporting') == {'access_administrator'}

    def policy(profile='admin'):
        return read(profile, "SELECT assistant.issue_report_policy_directory()::text")

    def save(
        mode: str,
        limit: int | None,
        expected: int,
        destination: str | None = None,
        op: str | None = None,
        profile: str = 'admin',
    ) -> dict[str, object]:
        return read(profile, f"SELECT assistant.save_issue_report_policy('{op or uuid4()}',{expected},{text(mode)},{nullable(limit)},{nullable(destination)})::text")

    def request(profile='viewer', op=None, kind='bug', title='Synthetic totals differ after an amendment', body='Steps: open a synthetic trade, amend it, compare the totals.', repository=REPOSITORY, binding='human_interactive'):
        return json.loads(call(profile, f"SELECT assistant.request_issue_report('{op or uuid4()}',{text(kind)},{text(title)},{text(body)},{nullable(repository)},NULL,NULL)::text", binding))

    def admit(report, profile='viewer'):
        return optional(profile, f"SELECT assistant.admit_issue_report_dispatch('{report}')::text")

    def resend(report, attempt, profile='viewer'):
        return optional(profile, f"SELECT assistant.admit_issue_report_resend('{report}',{attempt})::text")

    def lookup(report, profile='viewer'):
        return optional(profile, f"SELECT assistant.admit_issue_report_lookup('{report}')::text")

    def complete(
        report: str,
        attempt: int,
        outcome: str,
        number: int | None = None,
        url: str | None = None,
        error: str | None = None,
        profile: str = 'viewer',
    ) -> dict[str, object]:
        return read(profile, f"SELECT assistant.complete_issue_report('{report}',{attempt},{text(outcome)},{nullable(number)},{nullable(url)},{nullable(error)})::text")

    def status(report, profile='viewer'):
        return read(profile, f"SELECT assistant.issue_report_status('{report}')::text")

    def abandon(report, attempt, profile='viewer'):
        return read(profile, f"SELECT assistant.abandon_issue_report('{report}',{attempt})::text")

    def workspace_reports(limit: int = 50, offset: int = 0, profile: str = 'admin') -> dict[str, list[dict[str, object]] | int]:
        return read(profile, f"SELECT assistant.workspace_issue_reports({limit},{offset})::text")

    def admit_publish(report: str, attempt: int, repository: str | None = REPOSITORY, profile: str = 'admin') -> dict[str, object] | None:
        return optional(profile, f"SELECT assistant.admit_issue_report_publish('{report}',{attempt},{nullable(repository)})::text")

    def complete_workspace(
        report: str,
        attempt: int,
        outcome: str,
        number: int | None = None,
        url: str | None = None,
        error: str | None = None,
        profile: str = 'admin',
    ) -> dict[str, object]:
        return read(profile, f"SELECT assistant.complete_workspace_issue_report('{report}',{attempt},{text(outcome)},{nullable(number)},{nullable(url)},{nullable(error)})::text")

    def workspace_lookup(report: str, profile: str = 'admin') -> dict[str, object] | None:
        return optional(profile, f"SELECT assistant.admit_workspace_issue_report_lookup('{report}')::text")

    def workspace_resend(report: str, attempt: int, profile: str = 'admin') -> dict[str, object] | None:
        return optional(profile, f"SELECT assistant.admit_workspace_issue_report_resend('{report}',{attempt})::text")

    def workspace_abandon(report: str, attempt: int, profile: str = 'admin') -> dict[str, object]:
        return read(profile, f"SELECT assistant.abandon_workspace_issue_report('{report}',{attempt})::text")

    def age(report, minutes):
        query(f"UPDATE assistant.issue_reports SET dispatch_admitted_at=dispatch_admitted_at-interval '{minutes} minutes',"
              f"lookup_admitted_at=lookup_admitted_at-interval '{minutes} minutes' WHERE id='{report}';")

    rows = lambda: int(query(f"SELECT count(*) FROM assistant.issue_reports WHERE tenant_id='{tenant}' AND workspace_id='{workspace}';"))

    # An absent policy enables nothing, and nothing is retained for a refused request.
    assert policy() == {'current': None, 'history': []}
    refused(lambda: request(), 'issue_reporting_disabled')
    assert read('viewer', "SELECT assistant.my_issue_reports()::text") == {'mode': None, 'destination': None, 'submissions': []}
    assert rows() == 0

    # The policy is a complete explicit revision: off with no destination/limit, or review_required/automatic
    # with an explicit destination (local_database or public_repository) and daily bound.
    refused(lambda: save('review_required', None, 0, 'public_repository'), 'issue_report_policy_input')
    refused(lambda: save('review_required', 5, 0, None), 'issue_report_policy_input')
    refused(lambda: save('automatic', 5, 0, None), 'issue_report_policy_input')
    refused(lambda: save('automatic', 5, 0, 'elsewhere'), 'issue_report_policy_input')
    refused(lambda: save('disabled', 5, 0, None), 'issue_report_policy_input')
    refused(lambda: save('disabled', None, 0, 'local_database'), 'issue_report_policy_input')
    refused(lambda: save('review_required', 0, 0, 'public_repository'), 'issue_report_policy_input')
    refused(lambda: save('review_required', 51, 0, 'public_repository'), 'issue_report_policy_input')
    refused(lambda: save('review_required', 5, 0, 'public_repository', profile='viewer'), '42501')
    refused(lambda: policy('viewer'), '42501')
    operation = str(uuid4())
    first = save('review_required', 4, 0, 'public_repository', op=operation)
    assert first == {'version': 1, 'mode': 'review_required', 'destination': 'public_repository', 'dailyLimit': 4}
    assert save('review_required', 4, 0, 'public_repository', op=operation) == first
    refused(lambda: save('disabled', None, 0, None, op=operation), 'issue_report_policy_conflict')
    refused(lambda: save('disabled', None, 0, None), 'issue_report_policy_version_conflict')
    assert save('review_required', 4, 1, 'public_repository') == first, 'Identical facts must not create another revision'
    assert policy()['current'] == first and len(policy()['history']) == 1
    print('PASS report policy: absent means off, complete explicit revisions with destination and automatic mode, administrator only, replay, conflict and no-op facts', flush=True)

    # A request is retained once per identity; its first outcome answers every identical retry.
    for invalid in (dict(kind='praise'), dict(title=''), dict(title='   '), dict(title='x'*121), dict(title='line\nbreak'), dict(title='reversed \u202e text'), dict(title='two\u2028lines'), dict(title='\u200b\u00a0'),
                    dict(body=''), dict(body=' \n\t'), dict(body='\u3000\ufeff'), dict(body='x'*4001), dict(body='bell \x07'),
                    dict(repository='not a repository'), dict(repository='owner/name/extra'), dict(repository='owner/..'), dict(repository='owner/name\n')):
        refused(lambda invalid=invalid: request(**invalid), 'issue_report_input')
    refused(lambda: request(repository=None), 'issue_tracker_unconfigured')
    assert query("SELECT assistant.is_issue_report_content('bug','Synthetic title',E'first line\\r\\n\\tsecond line','" + REPOSITORY + "');") == 't', 'A body may hold tabs and either kind of line break'
    assert query("SELECT assistant.is_issue_report_content('bug','Synthetic title','Local body',NULL);") == 't', 'Local reports allow a null repository'
    principal('synthetic_report_outsider', ['ReadMarketData'])
    refused(lambda: request(profile='synthetic_report_outsider'), '42501')
    # Only a person acting for themselves submits through request_issue_report: a service identity is refused.
    principal('synthetic_report_service', ['SubmitIssueReports'], kind='service', binding='service_credential')
    refused(lambda: request(profile='synthetic_report_service', binding='service_credential'), '42501')
    assert rows() == 0
    operation = str(uuid4())
    report = request(op=operation)
    assert report['state'] == 'pending' and report['attempt'] == 0 and report['issueNumber'] is None and report['destination'] == 'public_repository' and report['repository'] == REPOSITORY and report['submittedBy'] == 'human' and report['decisions'] == ['abandon']
    assert request(op=operation) == report and rows() == 1
    refused(lambda: request(op=operation, title='A different synthetic title'), 'issue_report_conflict')
    assert request(op=operation, repository='synthetic-owner/another-tracker') == report, 'A retry after the installation changed its repository still answers with the retained report'
    # Another person cannot read, dispatch, look up or settle it through personal RPCs.
    for work in (lambda: status(report['id'], 'admin'), lambda: admit(report['id'], 'admin'), lambda: complete(report['id'], 1, 'submitted', 7, link(7), profile='admin'),
                 lambda: abandon(report['id'], 0, 'admin'), lambda: resend(report['id'], 1, 'admin'), lambda: lookup(report['id'], 'admin')):
        refused(work, 'issue_report_not_found')
    assert request(profile='admin', op=operation)['id'] != report['id'], 'A request identity is scoped to its submitting person'

    # Dispatch is admitted once, in its own commit, immediately before the external call.
    refused(lambda: complete(report['id'], 1, 'submitted', 7, link(7)), 'issue_report_fence')
    claim = admit(report['id'])
    assert claim['attempt'] == 1 and claim['repository'] == REPOSITORY and claim['kind'] == 'bug' and claim['title'] == 'Synthetic totals differ after an amendment' and claim['requestedAt']
    assert len(claim['marker']) == 36 and claim['marker'] != report['id'], 'The correlation marker is opaque and separate from every other identity'
    assert admit(report['id']) is None, 'A second dispatch must not be admitted while the first may be in flight'
    assert status(report['id'])['state'] == 'dispatching' and request(op=operation)['state'] == 'dispatching'
    refused(lambda: complete(report['id'], 2, 'submitted', 7, link(7)), 'issue_report_fence')
    refused(lambda: complete(report['id'], 1, 'submitted', None, None), 'issue_report_input')
    refused(lambda: complete(report['id'], 1, 'failed', None, None, None), 'issue_report_input')
    refused(lambda: complete(report['id'], 1, 'failed', 7, link(7), 'tracker_refused'), 'issue_report_input')
    refused(lambda: complete(report['id'], 1, 'finished', 7, link(7)), 'issue_report_input')
    # A confirmed issue is this repository's own page for that number, nothing else.
    for elsewhere in (link(8), link(7, 'synthetic-owner/another-tracker'), 'https://elsewhere.invalid/issues/7', link(7) + '?next=/issues/7'):
        refused(lambda elsewhere=elsewhere: complete(report['id'], 1, 'submitted', 7, elsewhere), 'issue_report_input')
    done = complete(report['id'], 1, 'submitted', 7, link(7))
    assert done['state'] == 'submitted' and done['issueNumber'] == 7 and done['issueUrl'] == link(7) and done['settledAt'] and done['decisions'] == []
    assert complete(report['id'], 1, 'submitted', 7, link(7)) == done, 'Recording the same fact again returns it'
    refused(lambda: complete(report['id'], 1, 'submitted', 8, link(8)), 'issue_report_fence')
    refused(lambda: complete(report['id'], 1, 'failed', None, None, 'tracker_refused'), 'issue_report_fence')
    assert request(op=operation) == done and admit(report['id']) is None
    refused(lambda: resend(report['id'], 1), 'issue_report_transition')
    print('PASS report requests: bounded input, a person only, one retained request per identity, single dispatch admission and a settled first outcome', flush=True)

    # A request the tracker did not create is a settled outcome with a recognized code; it is never sent again.
    refusal = request()
    refused(lambda: complete(refusal['id'], admit(refusal['id'])['attempt'], 'failed', None, None, 'Not A Code'), 'issue_report_input')
    assert complete(refusal['id'], 1, 'failed', None, None, 'tracker_refused')['errorCode'] == 'tracker_refused'
    assert admit(refusal['id']) is None
    refused(lambda: resend(refusal['id'], 1), 'issue_report_transition')

    # A lost response is uncertain. Nothing is sent again until the person decides, and not while the first
    # exchange could still be completing.
    lost = request()
    assert admit(lost['id'])['attempt'] == 1
    uncertain = complete(lost['id'], 1, 'uncertain', None, None, 'outcome_unknown')
    assert uncertain['state'] == 'uncertain' and uncertain['settledAt'] is None and uncertain['decisions'] == ['look', 'resend', 'abandon']
    assert admit(lost['id']) is None
    refused(lambda: resend(lost['id'], 1), 'issue_report_wait')
    refused(lambda: resend(lost['id'], 3), 'issue_report_fence')
    refused(lambda: resend(lost['id'], 0), 'issue_report_input')
    sought = lookup(lost['id'])
    assert sought['attempt'] == 1 and len(sought['marker']) == 36 and sought['repository'] == REPOSITORY and sought['requestedAt']
    refused(lambda: lookup(lost['id']), 'issue_report_wait')
    assert lookup(report['id']) is None, 'Only an unconfirmed report is looked up'
    found = complete(lost['id'], 1, 'submitted', 9, link(9))
    assert found['state'] == 'submitted' and found['issueNumber'] == 9
    stopped = request()
    earlier = admit(stopped['id'])
    assert earlier['attempt'] == 1 and status(stopped['id'])['state'] == 'dispatching'
    age(stopped['id'], 3)
    assert status(stopped['id'])['state'] == 'uncertain' and admit(stopped['id']) is None
    refused(lambda: request(), 'issue_report_limit')
    assert request(profile='admin')['state'] == 'pending', "One person's bound does not consume another's"
    second = resend(stopped['id'], 1)
    assert second['attempt'] == 2 and second['marker'] == earlier['marker']
    assert resend(stopped['id'], 1) is None and status(stopped['id'])['state'] == 'dispatching' and status(stopped['id'])['attempt'] == 2
    refused(lambda: complete(stopped['id'], 1, 'submitted', 10, link(10)), 'issue_report_fence')
    assert complete(stopped['id'], 2, 'uncertain', None, None, 'outcome_unknown')['state'] == 'uncertain'
    refused(lambda: abandon(stopped['id'], 1), 'issue_report_fence')
    abandoned = abandon(stopped['id'], 2)
    assert abandoned['state'] == 'abandoned' and abandoned['settledAt'] and abandon(stopped['id'], 2) == abandoned
    assert admit(stopped['id']) is None and lookup(stopped['id']) is None
    refused(lambda: resend(stopped['id'], 2), 'issue_report_transition')
    mine = read('viewer', "SELECT assistant.my_issue_reports()::text")
    assert mine['mode'] == 'review_required' and mine['destination'] == 'public_repository'
    assert [t['state'] for t in mine['submissions']] == ['abandoned', 'submitted', 'failed', 'submitted']
    assert all('body' not in t and 'marker' not in t for t in mine['submissions'])
    print('PASS uncertain delivery: no second dispatch while one may have succeeded, a quiet period before a resend, bounded lookups, stale dispatch becomes uncertain, explicit resend and abandon', flush=True)

    # Policy and authority are checked again at dispatch; switching to local_database also stops unsent public dispatches.
    principal('synthetic_report_expiring', ['SubmitIssueReports'], seconds=2)
    expiring = request(profile='synthetic_report_expiring')
    time.sleep(2.5)
    refused(lambda: admit(expiring['id'], 'synthetic_report_expiring'), '42501')
    assert query(f"SELECT state,attempt FROM assistant.issue_reports WHERE id='{expiring['id']}';") == 'pending|0'
    refused(lambda: lookup(expiring['id'], 'synthetic_report_expiring'), '42501')
    principal('synthetic_report_steady', ['SubmitIssueReports'])
    waiting = request(profile='synthetic_report_steady')
    unconfirmed = request(profile='synthetic_report_steady')
    admit(unconfirmed['id'], 'synthetic_report_steady')
    complete(unconfirmed['id'], 1, 'uncertain', None, None, 'outcome_unknown', profile='synthetic_report_steady')
    age(unconfirmed['id'], 3)
    off = save('disabled', None, 1, None)
    assert off == {'version': 2, 'mode': 'disabled', 'destination': None, 'dailyLimit': None}
    refused(lambda: admit(waiting['id'], 'synthetic_report_steady'), 'issue_reporting_disabled')
    refused(lambda: request(profile='synthetic_report_steady'), 'issue_reporting_disabled')
    assert status(waiting['id'], 'synthetic_report_steady')['state'] == 'pending'
    assert abandon(waiting['id'], 0, 'synthetic_report_steady')['state'] == 'abandoned'
    refused(lambda: resend(unconfirmed['id'], 1, 'synthetic_report_steady'), 'issue_reporting_disabled')
    assert status(unconfirmed['id'], 'synthetic_report_steady')['state'] == 'uncertain'
    assert lookup(unconfirmed['id'], 'synthetic_report_steady')['attempt'] == 1
    held = read('admin', "SELECT assistant.my_issue_reports()::text")
    assert held['mode'] == 'disabled' and held['destination'] is None and [t['state'] for t in held['submissions']] == ['pending', 'pending']
    save('review_required', 2, 2, 'public_repository')
    refused(lambda: request(profile='admin'), 'issue_report_limit')
    abandon(held['submissions'][1]['id'], 0, 'admin')
    later = request(profile='admin')
    late = admit(held['submissions'][0]['id'], 'admin')
    save('disabled', None, 3, None)
    assert complete(held['submissions'][0]['id'], late['attempt'], 'submitted', 11, link(11), profile='admin')['state'] == 'submitted'
    assert query(f"SELECT policy_version FROM assistant.issue_reports WHERE id='{later['id']}';") == '3'
    assert query(f"SELECT policy_version FROM assistant.issue_reports WHERE id='{report['id']}';") == '1'
    assert query("SELECT count(*) FROM assistant.issue_report_policy_versions;") == '4'
    refused(lambda: query("UPDATE assistant.issue_report_policy_versions SET mode='review_required' WHERE version=2;"), 'immutable')

    # Local database storage works without a configured tracker, and administrators can review and publish local reports.
    local_policy = save('automatic', 10, 4, 'local_database')
    assert local_policy == {'version': 5, 'mode': 'automatic', 'destination': 'local_database', 'dailyLimit': 10}
    refused(lambda: admit(later['id'], 'admin'), 'issue_reporting_disabled')
    local_report = request(profile='viewer', repository=None, title='Synthetic local database bug', body='Stored only in the local database.')
    assert local_report['state'] == 'stored_locally' and local_report['destination'] == 'local_database' and local_report['repository'] is None
    assert local_report['attempt'] == 0 and local_report['decisions'] == []
    assert admit(local_report['id']) is None and lookup(local_report['id']) is None
    refused(lambda: abandon(local_report['id'], 0), 'issue_report_transition')
    refused(lambda: workspace_reports(profile='viewer'), '42501')
    refused(lambda: admit_publish(local_report['id'], 0, profile='viewer'), '42501')
    listing = workspace_reports(limit=50, offset=0)
    listed_reports = listing['reports']
    assert isinstance(listed_reports, list)
    assert listing['totalCount'] == rows() and listing['storedLocallyCount'] == 1
    found_local = next(item for item in listed_reports if item['id'] == local_report['id'])
    assert found_local['body'] == 'Stored only in the local database.' and found_local['adminDecisions'] == ['publish']
    assert 'marker' not in found_local and found_local['actorName']
    # Administrator publishes local report: first attempt fails, second attempt becomes uncertain, then reconciles as submitted.
    pub1 = admit_publish(local_report['id'], 0)
    assert pub1 is not None and pub1['attempt'] == 1 and pub1['repository'] == REPOSITORY and pub1['checkEarlier'] is False
    assert admit_publish(local_report['id'], 0) is None
    # Non-admin owner cannot tamper with an admin's local-database publication via personal complete_issue_report (M1).
    refused(lambda: complete(local_report['id'], 1, 'submitted', 99, link(99), profile='viewer'), 'issue_report_transition')
    failed_pub = complete_workspace(local_report['id'], 1, 'failed', error='tracker_unavailable')
    assert failed_pub['state'] == 'failed' and failed_pub['adminDecisions'] == ['publish']
    pub2 = admit_publish(local_report['id'], 1)
    assert pub2 is not None and pub2['attempt'] == 2 and pub2['marker'] == pub1['marker'] and pub2['checkEarlier'] is False
    uncertain_pub = complete_workspace(local_report['id'], 2, 'uncertain', error='outcome_unknown')
    assert uncertain_pub['state'] == 'uncertain' and uncertain_pub['adminDecisions'] == ['look', 'resend', 'abandon']
    ws_found = workspace_lookup(local_report['id'])
    assert ws_found is not None and ws_found['marker'] == pub1['marker']
    age(local_report['id'], 3)
    pub3 = workspace_resend(local_report['id'], 2)
    assert pub3 is not None and pub3['attempt'] == 3 and pub3['marker'] == pub1['marker'] and pub3['checkEarlier'] is True
    published = complete_workspace(local_report['id'], 3, 'submitted', 25, link(25))
    assert published['state'] == 'submitted' and published['issueNumber'] == 25 and published['publishedByName'] and published['adminDecisions'] == []
    assert status(local_report['id'])['issueNumber'] == 25
    # Non-admin calling complete_workspace_issue_report is refused with 42501 for both real and unknown IDs without leaking existence.
    refused(lambda: complete_workspace(local_report['id'], 3, 'failed', error='tracker_refused', profile='viewer'), '42501')
    refused(lambda: complete_workspace(str(uuid4()), 1, 'failed', error='tracker_refused', profile='viewer'), '42501')
    # Mid-flight revoked administrator can finish recording their single in-flight publish, then is refused afterwards (H4).
    principal('synthetic_revoking_manager', ['ManageIssueReporting'], seconds=2)
    local_revoking = request(profile='viewer', repository=None, title='Synthetic revoking publish', body='Manager loses permission mid-flight.')
    revoking_pub = admit_publish(local_revoking['id'], 0, profile='synthetic_revoking_manager')
    assert revoking_pub is not None and revoking_pub['attempt'] == 1
    time.sleep(2.5)
    assert complete_workspace(local_revoking['id'], 1, 'uncertain', error='outcome_unknown', profile='synthetic_revoking_manager')['state'] == 'uncertain'
    refused(lambda: complete_workspace(local_revoking['id'], 1, 'submitted', 26, link(26), profile='synthetic_revoking_manager'), '42501')
    assert workspace_abandon(local_revoking['id'], 1)['state'] == 'abandoned'
    # Abandoning an uncertain admin publish is also supported, and disabled policy stops new external publications (L1).
    local_second = request(profile='viewer', repository=None, title='Synthetic second local bug', body='Will be abandoned after uncertain publish.')
    admit_publish(local_second['id'], 0)
    complete_workspace(local_second['id'], 1, 'uncertain', error='outcome_unknown')
    abandoned_pub = workspace_abandon(local_second['id'], 1)
    assert abandoned_pub['state'] == 'abandoned' and abandoned_pub['adminDecisions'] == []
    local_blocked = request(profile='viewer', repository=None, title='Blocked publish when disabled', body='Policy disabled before publish.')
    save('disabled', None, 5, None)
    refused(lambda: admit_publish(local_blocked['id'], 0), 'issue_reporting_disabled')
    print('PASS local database storage and workspace administrator review/publish lifecycle', flush=True)

    # The runtime login reaches the tables and internal helpers only through the SECURITY DEFINER operations.
    for direct in ("SELECT count(*) FROM assistant.issue_reports", "DELETE FROM assistant.issue_report_policy_versions", "SELECT assistant.issue_report_actor(NULL)",
                   f"SELECT assistant.issue_report_policy('{tenant}','{workspace}')", "SELECT assistant.is_issue_report_policy('disabled',NULL,NULL)",
                   f"SELECT assistant.is_issue_report_repository('{REPOSITORY}')"):
        refused(lambda direct=direct: call('admin', direct), '42501')
    refused(lambda: query("\\set VERBOSITY verbose\nSET SESSION AUTHORIZATION preview_runtime;SELECT assistant.my_issue_reports();"), '42501')
    print('PASS dispatch authority: expired permission and policy changes stop unsent work, revisions are immutable, no direct access', flush=True)


if __name__ == '__main__':
    main(run_checks, before_migration=check_upgrade)
