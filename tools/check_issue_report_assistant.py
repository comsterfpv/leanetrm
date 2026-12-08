"""Assistant issue reporting: drafted proposals (review_required) and opt-in automatic submission (local_database & public_repository)."""

import json
from collections.abc import Callable
from uuid import uuid4

from assistant_fixture import Fixture
from fake_issue_tracker import FakeIssueTracker
from preview_client import PreviewClient

TITLE = "Synthetic totals differ after an amendment"
BODY = "Steps: open a synthetic trade, amend it, compare the totals."
READ, SUBMIT = "issue-reports_v1", "issue-reports_command_v1"


def run_checks(
    ask: Callable,
    check: Callable,
    admin: PreviewClient,
    owner: PreviewClient,
    trader: PreviewClient,
    tracker: FakeIssueTracker,
    fixture: Fixture,
    model: str,
    query: Callable[[str], str],
) -> None:
    """Verify reviewed proposals and opt-in automatic assistant issue reporting."""

    def proposal(title: str = TITLE) -> dict[str, str]:
        return {
            "operation": SUBMIT,
            "inputJson": json.dumps(
                {
                    "body": {
                        "operationId": str(uuid4()),
                        "kind": "bug",
                        "title": title,
                        "body": BODY,
                    },
                    "parameters": {},
                }
            ),
        }

    def policy(
        expected: int, mode: str, destination: str | None, limit: int | None
    ) -> dict[str, object]:
        return admin.call(
            "settings/issue-reports",
            {
                "operationId": str(uuid4()),
                "expectedVersion": expected,
                "mode": mode,
                "destination": destination,
                "dailyLimit": limit,
            },
        )

    # 1. Existing reviewed proposal workflow for public_repository.
    policy(0, 'review_required', 'public_repository', 15)
    _, results, _ = ask([("discover_page_operations", {"page": "issue_reports", "panelId": None, "operation": None})], operational=True)
    found = {operation['id']: operation for operation in results[0]['operations']}
    check('issue reports are discoverable from any page as one read and one command that needs the person\'s approval',
          list(found) == [READ, SUBMIT] and found[READ]['effect'] == 'read_or_preview' and found[SUBMIT]['effect'] == 'requires_user_approval')
    _, results, _ = ask([("discover_page_operations", {"page": "issue_reports", "panelId": None, "operation": SUBMIT})], operational=True)
    contract = results[0]['operations'][0]['input']['body']
    check('the command\'s contract is the ordinary request: a kind, a title and a body, and no repository',
          contract['contract'] == 'SubmitIssueReportRequest' and sorted(contract['properties']) == ['body', 'kind', 'operationId', 'title'] and contract['additionalProperties'] is False)
    _, results, _ = ask([('read_page_operation', proposal())], operational=True)
    check('the assistant cannot submit an issue report through read_page_operation', results[0]['code'] == 'approval_required' and tracker.requests == [])
    for closed in ('issue-reports.resolve_v1', 'issue-reports.reconcile_v1', 'settings.issue-reports_v1', 'settings.issue-reports_command_v1'):
        _, results, _ = ask([('propose_page_action', {'operation': closed, 'inputJson': '{"body":null,"parameters":{}}'})], operational=True)
        check(f'{closed} stays outside the assistant catalog', results[0]['code'] == 'tool_arguments_invalid')

    proposed, results, _ = ask([('propose_page_action', proposal())], operational=True)
    check('a drafted issue report sends nothing', results[0]['status'] == 'awaiting_user_approval' and tracker.requests == [])
    reference = {'turnId': proposed['id'], 'step': 1}
    review = owner.call('assistant/actions/review', reference)
    check('Review shows the exact report and public repository destination',
          review['operation'] == SUBMIT and {k: review['body'][k] for k in ('kind', 'title', 'body')} == {'kind': 'bug', 'title': TITLE, 'body': BODY}
          and review['issueReportDestination'] == 'public_repository' and review['publishesTo'] == tracker.repository
          and owner.call('assistant/actions/review', reference) == review and tracker.requests == [])
    trader.call('assistant/actions/review', reference, expected=404)
    trader.call('assistant/actions/authorize', reference, expected=404)
    outcome = owner.call('assistant/actions/authorize', reference)
    issue = tracker.issues[0]
    check('authorizing a drafted public report creates one issue with zero local provenance in GitHub and keeps provenance locally',
          outcome['state'] == 'submitted' and outcome['submittedBy'] == 'assistant_reviewed' and outcome['issueNumber'] == 1
          and outcome['issueUrl'] == issue['html_url'] and issue['title'] == TITLE
          and issue['body'].startswith('Kind: bug\n\n' + BODY + '\n\n<!-- report ')
          and proposed['id'] not in issue['body'])
    check('authorizing the same draft again answers with the first outcome and creates nothing',
          owner.call('assistant/actions/authorize', reference) == outcome and len(tracker.issues) == 1)

    # 2. Reviewed proposal workflow for local_database.
    policy(1, 'review_required', 'local_database', 15)
    local_draft, _, _ = ask([('propose_page_action', proposal('Synthetic reviewed local bug'))], operational=True)
    local_ref = {'turnId': local_draft['id'], 'step': 1}
    local_review = owner.call('assistant/actions/review', local_ref)
    check('Review states local_database destination without claiming public publication',
          local_review['issueReportDestination'] == 'local_database' and 'publishesTo' not in local_review)
    sent_before = len(tracker.requests)
    local_outcome = owner.call('assistant/actions/authorize', local_ref)
    check('authorizing a drafted local report saves locally without calling the external tracker',
          local_outcome['state'] == 'stored_locally' and local_outcome['destination'] == 'local_database'
          and local_outcome['submittedBy'] == 'assistant_reviewed' and local_outcome['repository'] is None
          and len(tracker.requests) == sent_before)

    # 3. A draft never outlives a disabled policy.
    second, _, _ = ask([('propose_page_action', proposal('A second synthetic report'))], operational=True)
    policy(2, 'disabled', None, None)
    sent = len(tracker.requests)
    refused = owner.call('assistant/actions/authorize', {'turnId': second['id'], 'step': 1}, expected=409)
    check('a draft authorized after reporting was disabled is refused and sends nothing',
          refused['code'] == 'issue_reporting_disabled' and len(tracker.requests) == sent and len(tracker.issues) == 1)

    # 4. Opt-in submit_issue_report tool: requires explicit agent version opt-in, user grant, and automatic policy.
    auto_agent = fixture.publish(fixture.save(
        fixture.create('bug reporter'),
        model,
        tools=['submit_issue_report', 'discover_page_operations', 'read_page_operation', 'propose_page_action'],
        roles=['trader', 'access_administrator'],
        toolSteps=6,
    ))
    usable = next(a for a in owner.call('assistant/agents')['agents'] if a['id'] == auto_agent['id'])
    check('an agent version with submit_issue_report requires an explicit user grant covering SubmitIssueReports',
          usable['grant'] is None and 'SubmitIssueReports' in usable['permissions'])
    owner.call('assistant/grants/grant', {'operationId': str(uuid4()), 'agentId': auto_agent['id'], 'version': 1})

    # Policy disabled -> refused.
    _, results, _ = ask([('submit_issue_report', {'kind': 'bug', 'title': 'Blocked when disabled', 'body': 'Should not submit.'})],
                        state=auto_agent, operational=True)
    check('submit_issue_report is refused when workspace policy is disabled',
          results[0]['code'] == 'issue_reporting_disabled' and len(tracker.issues) == 1)

    # Policy review_required -> refused (must propose instead).
    policy(3, 'review_required', 'local_database', 15)
    _, results, _ = ask([('submit_issue_report', {'kind': 'bug', 'title': 'Blocked under review_required', 'body': 'Must draft instead.'})],
                        state=auto_agent, operational=True)
    check('submit_issue_report is refused under review_required policy',
          results[0]['code'] == 'issue_reporting_review_required' and len(tracker.issues) == 1)

    # Policy automatic + local_database -> submits directly to local DB with local provenance and zero tracker calls.
    policy(4, 'automatic', 'local_database', 15)
    sent = len(tracker.requests)
    auto_local_turn, results, _ = ask(
        [('submit_issue_report', {'kind': 'bug', 'title': 'Assistant local bug', 'body': 'Synthetic bug found by assistant.'})],
        state=auto_agent, page='vol_surfaces', operational=True)
    auto_local = results[0]['report']
    check('automatic mode with local_database stores the assistant bug directly without external calls',
          auto_local['state'] == 'stored_locally' and auto_local['destination'] == 'local_database'
          and auto_local['submittedBy'] == 'assistant_automatic' and auto_local['agentName'] == auto_agent['name']
          and auto_local['agentVersion'] == 1 and auto_local['sourcePage'] == 'vol_surfaces'
          and len(tracker.requests) == sent and len(tracker.issues) == 1)

    # Workspace administrator sees local provenance and can review & publish to the public repo without leaking provenance.
    workspace_list = admin.call('settings/issue-reports/reports?limit=50&offset=0')['reports']['reports']
    ws_local = next(item for item in workspace_list if item['id'] == auto_local['id'])
    check('workspace admin sees local provenance and full body for assistant-submitted local bugs',
          ws_local['body'] == 'Synthetic bug found by assistant.' and ws_local['turnId'] == auto_local_turn['id']
          and ws_local['turnStep'] == 1 and ws_local['agentName'] == auto_agent['name']
          and ws_local['sourcePage'] == 'vol_surfaces' and ws_local['adminDecisions'] == ['publish'])
    published = admin.call('settings/issue-reports/publish', {'id': auto_local['id'], 'expectedAttempt': 0})
    pub_issue = tracker.issues[-1]
    check('publishing an assistant local bug sends only kind/title/body and strips all local provenance',
          published['state'] == 'submitted' and published['issueNumber'] == 2
          and pub_issue['title'] == 'Assistant local bug'
          and pub_issue['body'].startswith('Kind: bug\n\nSynthetic bug found by assistant.\n\n<!-- report ')
          and auto_local_turn['id'] not in pub_issue['body']
          and auto_agent['name'] not in pub_issue['body'])

    # Policy automatic + public_repository -> submits directly to public repo with local provenance stored only in Postgres.
    policy(5, 'automatic', 'public_repository', 15)
    auto_public_turn, results, _ = ask(
        [('submit_issue_report', {'kind': 'bug', 'title': 'Assistant public bug', 'body': 'Synthetic bug posted directly to public repo.'})],
        state=auto_agent, page='vol_surfaces', operational=True)
    auto_public = results[0]['report']
    direct_issue = tracker.issues[-1]
    check('automatic mode with public_repository posts directly to GitHub and retains provenance locally only',
          auto_public['state'] == 'submitted' and auto_public['destination'] == 'public_repository'
          and auto_public['submittedBy'] == 'assistant_automatic' and auto_public['issueNumber'] == 3
          and auto_public['issueUrl'] == direct_issue['html_url']
          and direct_issue['title'] == 'Assistant public bug'
          and direct_issue['body'].startswith('Kind: bug\n\nSynthetic bug posted directly to public repo.\n\n<!-- report ')
          and auto_public_turn['id'] not in direct_issue['body']
          and auto_agent['name'] not in direct_issue['body'])

    # Uncertain outcome during automatic public submission stays unconfirmed and reconciles without duplicate creation.
    tracker.behaviour = 'lose'
    _, results, _ = ask(
        [('submit_issue_report', {'kind': 'bug', 'title': 'Assistant uncertain bug', 'body': 'Synthetic lost tracker answer.'})],
        state=auto_agent, page='vol_surfaces', operational=True)
    auto_uncertain = results[0]['report']
    tracker.behaviour = 'create'
    check('an uncertain automatic public submission settles as uncertain and reconciles to the created issue',
          auto_uncertain['state'] == 'uncertain' and len(tracker.issues) == 4)
    reconciled = owner.call('issue-reports/reconcile', {'id': auto_uncertain['id']})
    check('reconciling the uncertain automatic submission confirms issue #4 without creating a duplicate',
          reconciled['lookup'] == 'found' and reconciled['report']['state'] == 'submitted'
          and reconciled['report']['issueNumber'] == 4 and len(tracker.issues) == 4)

    # An agent without submit_issue_report enabled is never offered it even in automatic mode.
    _, _, calls = ask([], operational=True)
    check('an agent version without submit_issue_report is never offered the tool even in automatic mode',
          'submit_issue_report' not in [t['name'] for t in calls[0].get('tools', [])] and len(tracker.issues) == 4)

    # Upgrading an agent version to add submit_issue_report never silently widens an earlier grant.
    upgraded_auto = fixture.publish(fixture.save(
        fixture.create('bug upgrade'), model, tools=['read_workspace_page'], roles=['trader']))
    owner.call('assistant/grants/grant', {'operationId': str(uuid4()), 'agentId': upgraded_auto['id'], 'version': upgraded_auto['publishedVersion']})
    upgraded_v2 = fixture.publish(fixture.save(
        upgraded_auto, model, tools=['read_workspace_page', 'submit_issue_report'], roles=['trader']))
    denied_upgrade = owner.call('assistant/turns/ask', {
        'operationId': str(uuid4()), 'conversationId': None,
        'agentId': upgraded_v2['id'], 'version': upgraded_v2['publishedVersion'],
        'question': 'File a synthetic bug.',
        "pageReport": {"panels": [{"panelId": "main", "kind": "users_access", "selection": {}}], "focusedPanelId": "main"},
        'knowledge': {'mode': 'current', 'contextId': None, 'frameId': None},
    }, expected=403)
    check('adding submit_issue_report to a new agent version never widens an existing grant',
          denied_upgrade['code'] == 'grant_required')

    # D549 page settings can deny submit_issue_report on a specific page while leaving it offered elsewhere.
    admin.call('settings/ai/page-settings/save', {
        'operationId': str(uuid4()), 'scope': 'vol_surfaces', 'expectedVersion': 0,
        'settings': {'tools': {'submit_issue_report': 'deny'}},
    })
    _, _, denied_calls = ask([], state=auto_agent, page='vol_surfaces', operational=True)
    _, _, allowed_calls = ask([], state=auto_agent, page='users_access', operational=True)
    check('D549 page settings can deny submit_issue_report on a specific page without affecting other pages',
          'submit_issue_report' not in [t['name'] for t in denied_calls[0].get('tools', [])]
          and 'submit_issue_report' in [t['name'] for t in allowed_calls[0].get('tools', [])]
          and len(tracker.issues) == 4)

    # Daily limit stops automatic assistant submissions too.
    policy(6, 'automatic', 'local_database', 5)
    _, results, _ = ask([('submit_issue_report', {'kind': 'bug', 'title': 'Over daily limit', 'body': 'Should refuse.'})],
                        state=auto_agent, page='users_access', operational=True)
    check('daily limit bounds automatic assistant submissions alongside human submissions',
          results[0]['code'] == 'issue_report_limit')

    # Clean up page setting override and restore readable policy check.
    admin.call('settings/ai/page-settings/save', {
        'operationId': str(uuid4()), 'scope': 'vol_surfaces', 'expectedVersion': 1, 'settings': {},
    })
    _, results, _ = ask([('read_page_operation', {'operation': READ, 'inputJson': '{"body":null,"parameters":{}}'})], operational=True)
    reports = results[0]['data']['reports']
    check('the assistant reads the person\'s own reports including mode, destination and assistant submissions',
          reports['mode'] == 'automatic' and reports['destination'] == 'local_database'
          and any(r['submittedBy'] == 'assistant_automatic' for r in reports['submissions']))
