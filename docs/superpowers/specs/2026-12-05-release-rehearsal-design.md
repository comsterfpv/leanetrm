# Taking a release by rehearsal

Status: draft proposal. Direction not yet approved by the owner. Not implemented.

## Intent

Every installation runs the same version, so every release reaches every
installation, including those that do not use what changed. What a release
costs an installation is the work of taking it. A release that changes only the
application image installs itself. A release that carries a migration stops
until a person has qualified it on a restored backup, stopped the application,
taken a backup, applied the migration and recorded the new baseline. Most
releases carry a migration.

Before an installation takes a release, it rehearses the release on a private
copy of its own database. The rehearsal applies the release to the copy and
compares the installation's stored rows and its own figures before and after.
When nothing of the installation's changed, the installed updater takes the
release without a person. When something changed, a person sees exactly what,
the assistant can explain it, and the person approves or declines. An
installation can tell the project what its rehearsal found without disclosing
what it holds.

The proof is the comparison, and it gives the same answer with or without an
assistant. The assistant explains. It does not judge, approve or install.

This design replaces a person's routine work in a schema window. It does not
change how a release is built, attested or admitted, and a release still cannot
replace the installed updater.

## What exists

Verified at commit `32580dea`.

| Subject | Today |
| --- | --- |
| A release | One attested bundle for each published `master` commit: the image, `compose.yaml`, `bootstrap.sql`, the license and every migration, each with its hash (`tools/package_release.py`, `tools/release_bundle.py`) |
| Admission | The installed updater polls every five minutes, admits only the branch head with successful CI, and verifies the attestation's repository, workflow, source ref, commit and run attempt (D135, `tools/deploy_release.py`) |
| A release without a migration | A candidate is checked, the image is switched and readiness is verified, with no person |
| A release with a migration | Refused: "migration review required; automatic schema upgrades are disabled". An operator qualifies it on an isolated restored backup, stops the application and background writers, retains a final backup, applies the migration, and promotes the migration inventory and schema fingerprint together ([hosted-pilot.md](../../hosted-pilot.md)) |
| Applying migrations | The updater applies none; an operator applies them by hand. Previews and checks read the files in order. The applied set is a list in the operator's private baseline, and the schema is pinned by its fingerprint (D463) |
| The installed updater | Never replaced by a release, and never runs a downloaded script |
| Recovery | No automatic rollback once financial writes could have occurred. Operational backup and restore still require operator qualification |
| Historical reads | Bound to the database's physical identity: its system identifier, its timeline and its native commit timestamps ([postgresql-upgrade.md](../../postgresql-upgrade.md)). A logical dump restored elsewhere does not carry them |
| Upgrade checks | About fifty upgrade checks run migrations against populated synthetic data. The LNG one, for example, proves that earlier rows and an earlier reader are unchanged |
| Programmatic API | `/api/v1` gives a service principal read-only, token-scoped reads under an explicit context, with exact decimal strings and a published schema (D531, [programmatic-api.md](../../programmatic-api.md)). It reads books, booking facts, the Blotter with its valuation, curves, closes and portfolio risk. It has no read yet for settlement statements, P&L or lifecycle projection |
| Issue reports | A person sends a report to the installation's tracker, and the assistant can draft one for the person to read and authorize. The policy is `disabled` or `review_required`. Automatic submission "waits for a decision that states which content it may send" (D467, [issue-reports.md](../../issue-reports.md)) |
| Agents | Unattended agent execution is unsupported, and agent control of infrastructure is rejected ([security.md](../../security.md)) |
| Settings | Administrators save installation settings in the application. Hosted configuration belongs to the operator ([operational-limits.md](../../operational-limits.md)) |
| Notices | There is no general way to tell a person that something waits for them |

Measured over the repository's working history, 2026-10-16 to 2026-12-05, the
same history as the
[module design](2026-12-05-core-and-product-modules-design.md). Each class is
read from a migration's statements and object names. It is approximate, and it
says nothing about figures.

| Observation | Figure |
| --- | --- |
| Changes landed on `master` that changed the backend, the web client or the schema | 355, about seven a day |
| Of those, changes that added a migration | 217, or 61% |
| Migrations added | 488, lately about fifty a week |
| Migrations that touch only shared tables and functions | 62% |
| Migrations that touch only one product's objects | 10% to 22% |
| Migrations that update or delete earlier rows, or retype or drop a column or table | 4% |
| Migrations that write an access row, or change a row security policy, a role or a grant on an earlier object | 15% |
| Migrations that do neither | 83% |
| Migrations that replace an earlier database function | 43%; 24% replace one in the `security` schema, which holds the authorized operations and the access checks |
| Migrations that add a trigger or a constraint to an earlier table | 35% |
| Changes landed that neither rewrite rows nor change access | 83% |
| Days whose changes together do neither | 35%, or 18 of 51 |
| Weeks whose changes together do neither | none of 8 |
| Files in a release bundle, against the envelope's limit | 493 of 512 |

Six findings follow.

1. **Releases reach everyone.** Three schema changes in five touch only shared
   objects. Releasing by product would spare an installation about one schema
   change in five at most.
2. **Most changes leave stored rows and access alone.** By their statements,
   five changes in six neither rewrite an earlier row nor change access. The
   updater stops for a migration because it has no proof about this
   installation's data, not because the migration is known to be unsafe.
3. **Taking changes together loses that.** An installation that stops once a
   night takes a day of changes at once. Two days in three, the day's changes
   together rewrote rows or changed access, and every week's did. The usual
   cause is access: a feature arrives with new permissions and grants them to
   standing roles.
4. **A migration is also code.** Four in ten replace an earlier database
   function, and a third add a trigger or a constraint to an earlier table.
   Like the image, these change how new activity behaves without changing a
   stored row.
5. **The parts exist.** The project already checks migrations against
   populated synthetic rows, already has a read-only programmatic interface
   with an explicit context, and already has a reviewed path to the tracker.
   What is missing is a program that applies a release to a copy, the
   comparison, and a policy.
6. **The bundle is close to its limit.** Every migration is one file in every
   bundle, and nineteen more reach the limit of 512. At the recent pace that
   is two or three days. Raising it means installing a newer reader by hand on
   every installation. That is a separate change, and it is due before this
   design.

## Terms

- **Installed updater.** The operator-owned program on the installation's host
  that admits and installs releases.
- **Rehearsal.** One run that applies a release to a copy and compares.
- **Copy.** A private physical copy of the installation's database, made for
  one rehearsal and removed when it ends.
- **Reader.** The service principal, with its `/api/v1` token, as which a
  rehearsal reads figures.
- **Plan.** The installation's list of the reads a rehearsal compares.
- **Figure.** Any value in a planned read's response, apart from the members
  the plan lists as diagnostic.
- **Evidence.** The retained record of one rehearsal.
- **Outcome.** `failed`, `changed` or `unchanged`, with the classes of change
  that were found. `unchanged` means that the stored rows, the access and the
  compared figures are the same. It says nothing about how new activity will
  behave.
- **Release policy.** The operator's statement of what installs without a
  person, and when.
- **Window.** A period in which the policy allows the application to stop.
- **Cutover.** Applying a rehearsed release to production inside a window.

## Goals

1. A release that changes none of an installation's stored rows, access or
   compared figures installs with no person involved, when the installation's
   policy says so.
2. When a release changes something, a person sees what changed, in the
   installation's own terms, before anything is installed.
3. The outcome comes from a mechanical comparison. An assistant adds
   explanation and nothing else.
4. A rehearsal changes no production data and sends nothing out of the
   installation.
5. A release cannot change what is compared, what is ignored or what the
   policy allows.
6. Every rehearsal, approval, hold and install leaves retained evidence.
7. An installation can report an outcome to the project without disclosing what
   it holds.

## Non-goals

- Releases by module, or skipping a release. One version and one chain of
  migrations remain, as the module design keeps them.
- Applying a migration while the application serves. The window is automated;
  it is not removed.
- Rolling back after business writes have resumed.
- Changing infrastructure without an operator: the Compose file, the database's
  major version and the installed updater itself.
- Exercising new activity. A rehearsal reads. It does not book, amend, settle
  or run scheduled work.
- Comparing who may do what where code decides it. Access is compared as it is
  stored: rows, row security policies, roles and privileges.
- Replacing the project's own verification before a release is published.
- Defending against a hostile release. Attestation and the public source are
  that defence. A rehearsal finds the unintended effects of a genuine release.
- A hosted service or an operator's offer (D385).
- Mail, or any new notification system.
- Installations spread over several hosts. The first cutover covers one host
  running the Compose baseline.

## Anti-goals

- "Unchanged" is reported for something that was not compared.
- An assistant's reading of a release stands in for the comparison, or an
  assistant approves or installs.
- Text that arrives with a release, such as notes, commit messages or comments
  in a migration, steers the check or the assistant.
- A tolerance hides a small difference in a figure.
- The comparison computes figures by a path the application's own reads do not
  use.
- The copy is reachable from outside the rehearsal, outlives it, or is treated
  as a backup.
- A value absent from the policy or the plan is read as permission.
- A public report carries a figure, an identifier or anything that says what
  the installation holds.

## Constraints

- D135 holds except where a stage below amends it: attested bundles, a pinned
  local updater and Compose file, quarantine of deterministic failures and no
  inferred rollback of financial state.
- The copy keeps the source's system identifier, timeline and commit
  timestamps. Without them the historical reads a rehearsal needs refuse.
- A rehearsal reads figures through `/api/v1` under the reader's token, with
  the authorization, context rules (D375) and exact decimals of any other
  client. Nothing reads a figure by SQL.
- No silent defaults. The plan, the policy, the windows, the business date
  rule and each numerical policy are stated. An absent value refuses.
- The agent rules of [security.md](../../security.md) hold. The updater is a
  program with a fixed procedure. It is not an agent, and no agent directs it.
- Writes are idempotent (D238). Evidence, approvals and reports are retained
  once, and a repeated request returns its first outcome.
- Screens follow the interface rules of `AGENTS.md`: filterable tables, plain
  domain language, the person's own time zone, and technical identifiers under
  a disclosure.
- A setting, table or permission is added at the stage whose consumer needs it.
  The first consumer of every stage is the hosted pilot.
- Each stage needs independent adversarial review before publication. This is
  a release boundary with authorization and temporal behavior.

## Approaches

**A. Keep the operator's schema window.** Nothing new to trust. Every
installation still needs a person for six releases in ten.

**B. Rehearse on the installation's own data and let its policy decide
(recommended).** The updater proves what a release changes for this
installation, installs what changes nothing, and shows a person the rest.

**C. Apply migrations on the strength of the project's checks.** Those checks
use synthetic data. They cannot say what a release changes for one
installation, which is what its people need to know.

**D. Let an agent with host access read the release and carry out the
upgrade.** Its judgment cannot be repeated or checked, text in a release
becomes instructions, and the security contract rejects agent control of
infrastructure.

**E. Release by module, so that fewer releases apply.** Rejected in the module
design. It would spare an installation about one schema change in five at
most.

Approach A is what exists. Approach B is built in stages, and its first stage
adds evidence and changes no behavior. Approaches C, D and E are rejected.

## Design

### The sequence

1. The updater admits a release as it does now.
2. It makes the copy.
3. It starts the installed version on the copy, reads the planned figures and
   stops it.
4. It applies the release's new migrations to the copy, measuring the stored
   rows and the access before and after.
5. It starts the new version on the migrated copy, reads the same figures and
   stops it.
6. It compares, writes the evidence and removes the copy.
7. The policy decides: install in a window, wait for a person, or hold.
8. In a window, the cutover applies the release to production and verifies that
   production ends as the rehearsal did.

A release without a migration follows the same sequence without step 4. Its
cutover is the image switch that exists.

### The copy

- It is a physical copy, made with stock PostgreSQL tools and started from the
  pinned database image with commit tracking on and UTC. It answers the
  identity checks the updater already makes of production, and a historical
  read succeeds on it. A copy that does not is refused.
- It runs on a network with no route out and no published port, with
  archiving and replication off whatever production's configuration says.
  Only the API is started against it. Workers, schedulers and collectors are
  not.
- The versions under rehearsal use copies of the private configuration and of
  the application state. Nothing of production is mounted writable.
- It holds everything production holds, so it has production's protection: the
  same host and an operator-private directory.
- It is removed when the rehearsal ends, whatever the outcome. A rehearsal
  refuses to start while an earlier copy exists, or without measured free
  space for one.
- After a rehearsal the updater's baseline checks of production must still
  pass, unchanged.

### Stored rows

The copy is measured four times: as copied, after the installed version has
read and stopped, after the migrations, and after the new version has read and
stopped. Nothing runs between the second and third measures, so that
difference is the migrations' own. The outer pairs show what each version
writes while it starts and reads.

- For every table present both times: rows added, rows removed and rows whose
  earlier columns changed; and columns added, dropped or retyped.
- Tables added or dropped.
- Access: rows in the earlier tables of the `security` schema, row security
  policies on earlier tables, database roles with their attributes and
  memberships, and privileges on objects that existed before.
- Code: earlier database functions replaced or dropped, and triggers and
  constraints added to or removed from earlier tables.
- The schema fingerprint afterwards, which production must reach at cutover.

Code is listed as information. Like the image, it changes how new activity
behaves, which a rehearsal does not exercise. Its effect on what is read shows
in the figures.

A table in which the new version changes or removes earlier rows while it
runs, and the installed version did not, is reported with the migrations'
rewrites.

A migration that refuses on populated data until a person has done something
first is reported as a failed step with its refusal. A rehearsal does not
perform such steps.

### Figures

- **The reader.** An administrator creates a service principal and issues its
  token through the operations that exist. The token carries the read scopes
  the plan needs and cannot write. Its secret is in the operator's private
  configuration. One reader serves one workspace. An expired token refuses
  the rehearsal, and the evidence states how long the token has left.
- **The plan.** A file the operator installs. Each entry is a `/api/v1` read
  that answers in its response, with its request. Durable risk jobs need a
  worker and are not planned. Each entry states:
  - the scope, as a rule such as every book the reader can see;
  - the business date and close, as the latest recorded close in force or an
    explicit date;
  - the view and numerical policy for the Blotter, and the shocks and pricing
    policy for risk;
  - the member that identifies a row, so that a difference names a trade;
  - the members that are diagnostic, such as work counts and the engine
    version.
- **Two comparisons.** The installed version resolves its context once on the
  copy and reads. The new version reads twice on the migrated copy: at those
  same coordinates, which shows whether the past still reads the same, and at
  current knowledge, which shows what people will see afterwards, including
  facts a migration wrote.
- **Fresh requests.** A read that takes a request identifier is given a new
  one on each side, so neither version returns a result the other retained.
- **Exactness.** Values are compared as written. A decimal that differs in its
  last place is a difference. A read that refuses on one side only is a
  difference.
- **The contract.** The two versions' `/api/v1` schemas are compared. A route
  or member that was removed or retyped is reported, because the
  installation's own programs may depend on it.
- **Coverage.** The evidence states which books and how many trades the plan
  reached, out of those in the copy, and which reads refused on both sides.
- **Durations** of each read on each version are recorded as information. They
  are not part of the outcome.

A figure set is a `/api/v1` read. Settlement statements, P&L and lifecycle
projection are not compared until `/api/v1` has those reads, and the evidence
says so. The plan and its list of diagnostic members are the installation's
own, so a release cannot widen what is ignored.

### Outcomes

| Class | Found when | Outcome |
| --- | --- | --- |
| Failed step | the copy, a migration, a start or the comparison itself fails | `failed` |
| Rows rewritten | an earlier row changed or was removed, or an earlier column was dropped or retyped, by a migration or by the new version as it runs | `changed` |
| Access changed | any difference in access rows, row security policies, roles or privileges | `changed` |
| Figures changed | a compared value differs, or a read refuses on one side only | `changed` |
| Contract changed | a `/api/v1` route or member was removed or retyped | `changed` |
| Additions | new tables, columns and rows outside access; new routes and response members | `unchanged` |
| Code replaced | earlier database functions replaced or dropped; triggers and constraints on earlier tables | listed in the evidence; not part of the outcome |
| Coverage gap | books or trades the plan did not reach; reads that refused on both sides | stated in the evidence; the policy says whether it prevents an unattended install |

Each class is recorded with where it was found: the table, the kind of access,
the function, or the read and member.

### Release policy

The policy is hosted configuration: private, local and the operator's. Without
it the updater behaves as it does today. Once present, every value is required.

| Value | Meaning |
| --- | --- |
| Rehearsal times | when the newest admitted release is rehearsed for people to read |
| Windows | weekday and time ranges, in a named time zone, in which the application may stop |
| Longest stop | how long the application may be stopped; a release whose rehearsed migrations take longer waits for a person |
| Unattended install | whether an `unchanged` release installs without a person |
| Coverage | whether a coverage gap prevents an unattended install |
| Approval | who approves a `changed` release: the operator by command, or a person holding the application permission of stage 4 |

Two rules are not settings. A `failed` release never installs. A `changed`
release never installs without a person.

With a policy present, every install happens in a window, including a release
that changes only the image. Such a release is rehearsed like any other. If it
changes a compared figure it waits for a person, where today it installs.

### Cutover

A cutover always rests on a rehearsal made in the same window, so the copy is
minutes old. What is written in those minutes is not rehearsed, and the
evidence records both times. For an unattended install that rehearsal must
again be `unchanged`. For a release a person approved, every class it finds
must be one the approval covers; a new class holds the release for that
person.

1. Recheck the production baseline, the window and the longest stop. Defer
   while collection is active, a risk job is queued or running, or a scheduled
   occurrence is in progress, since admitted work is drained before its engine
   is replaced.
2. Stop the application and every background writer, recording which were
   enabled.
3. Take and verify the final backup.
4. Apply the same migrations, in the same bytes and order as the rehearsal.
5. Require the schema fingerprint the rehearsal reached.
6. Start the new version everywhere the earlier one ran, and make the
   readiness checks that exist.
7. Promote the migration inventory and the schema fingerprint together, with a
   receipt that names the evidence.
8. Restore the writers that were enabled and reopen.

An unattended install takes the newest admitted release at its window. A
release a person approved is installed as approved, even when a newer one has
been published: the updater keeps its verified bundle, installs it, and then
rehearses the newer release against what is installed. This amends D135's rule
that only the current head is admitted. Before either install the updater
confirms that the release is still published. The project withdraws a release
by unpublishing it.

### Failure and recovery

- **Before the first migration commits.** The earlier version is restarted and
  the release is held.
- **After that and before reopening.** No business write has happened since the
  final backup. Either the updater stops with writes still closed and waits
  for the operator, or it restores the final backup and restarts the earlier
  version. This is a decision for the owner.
- **After reopening.** Nothing is automatic, as now.
- An interrupted cutover blocks further installs until the operator
  reconciles it, as now.

### Evidence

One immutable record for each rehearsal: the release and the installed version,
when the copy was made, the plan's digest, the reader, each step with its
duration, the migrations applied, the stored-row measure by table, the access
differences, each differing figure with its read, row, member and both values,
the contract differences, the coverage, the outcome with its classes, and a
digest of the whole.

Evidence holds the installation's figures. It stays on the host, private to the
operator, until stage 4 publishes it into the application. It never enters a
release, a report or the repository.

### Review in the application

- The updater publishes evidence into the application's database through an
  operator-only function with a receipt, as reference captures are imported.
- A Releases page lists each release with its outcome and state: waiting for
  approval, waiting for its window, installed or held. Selecting one opens the
  differing figures by trade, the stored rows by table in plain names, the
  access and contract differences, and the coverage. Commit identifiers,
  digests and migration names sit under the technical disclosure.
- A differing figure is visible to a person who can read its book, and counted
  for a person who cannot.
- Approval is an authorized operation under a new permission. It names the
  release and the evidence digest, and it records the classes it covers. A
  person can approve only when they can read every book that has a difference.
  An approval can be withdrawn until the cutover begins.
- The updater reads approvals through an operator-only read. It accepts one
  only when it names the release and the digest of evidence the updater itself
  produced. The operator's policy says whether approvals made in the
  application count at all.
- People who can approve see a count of releases waiting. It is checked when
  a page opens, without polling, as the Newer close available badge is.
  Nothing is mailed.

### The assistant

- It reads release evidence through one entry in its closed catalog, with the
  visibility of the person it acts for, and explains a difference to that
  person.
- It can draft an issue report from the evidence, for the person to read and
  authorize, as it does today.
- It cannot approve, change the policy or the plan, start a rehearsal or
  install. None of these enters its catalog.
- Text from a release is shown to it as quoted material, never as guidance.
- To explain a change from its source, the assistant needs the list of changes
  between two releases. The bundle does not carry one. Adding it changes the
  envelope and is listed with the later items.

### Reporting to the project

- **A person's report.** The path that exists. The draft starts from the
  outcome, its classes and counts, and the name of a failed step. The person
  decides what else to say.
- **An outcome report.** The application builds it from a closed template: the
  release, the installed version, the outcome, its classes, the name and
  refusal code of a failed step, and the `/api/v1` routes whose figures
  differed. It contains no free text, nothing a model wrote, no figure, no
  count, no identifier of a trade, book or party, and no name of a table with
  changed rows, since that would say what the installation holds.
- An outcome report may be sent without a person when the workspace's
  issue-report policy has an explicit mode for it. This is the content class
  that [issue-reports.md](../../issue-reports.md) leaves undecided. The
  application sends it under the installation's connection, once for a release
  and outcome and within the policy's daily limit. No model composes it or
  decides to send it. Text a model writes stays under review.
- A report still shows that an identifiable installation runs a given version,
  and the name of a failed migration can suggest what it holds. The screen
  that enables the mode says so.
- The tracker connection names one repository and is the installation's private
  configuration. Today it is an app installed on that repository, which an
  installation outside the project cannot be for the project's repository. A
  public repository accepts an issue from any signed-in account, so such an
  installation could report under an account of its own. Which credential it
  uses, and how the project groups reports of one failure from many
  installations, is designed at stage 5.

### A slower line and early rehearsal

- The updater's configuration names the line it follows: every release, as
  now, or a slower line that the project advances on a schedule. The slower
  line is a pointer to a release already built and attested from `master`.
  Nothing is built twice.
- An installation on the slower line may rehearse newer releases for evidence
  only. Its outcome reports reach the project before the slower line advances,
  which is the early coordination this design can offer.
- The record shows the trade. Taken one at a time, five changes in six
  neither rewrite rows nor change access. Taken a night at a time, one night
  in three. Taken a week at a time, none of eight weeks. A slower line has
  fewer stops, and at the present pace of change every one of them needs a
  person.

## Delivery order

Each stage is usable by itself and changes no financial behavior.

1. **Evidence only.** The copy, the migrations on the copy, stored rows,
   figures through `/api/v1` and the evidence, on the operator's command.
   Nothing is installed and the timer is unchanged. On the hosted pilot it runs
   beside the operator's own qualification of each schema release.
2. **Cutover.** The automated window on one host, on the operator's command,
   for a rehearsed release.
3. **Policy.** Rehearsals and windows on the timer. An `unchanged` release
   installs without a person.
4. **Review in the application.** Published evidence, the Releases page, the
   approval permission and the assistant's read.
5. **Reports.** Drafts from evidence, then the outcome report.
6. **A slower line and early rehearsal.**

Stages 1 to 3 change the installed updater, which an operator installs by hand
as now.

Later, each when someone needs it: `/api/v1` reads for settlement statements
and P&L; an `/api/v1` read of each person's effective access, so that access
decided in code is compared; a list of changes in the bundle; workers on other
hosts; automatic restore after a failed cutover.

## Verification

- Failing behavior checks first, per `AGENTS.md`.
- One disposable end-to-end check in the manner of
  `tools/check_release_docker.py`: a synthetic installation with populated
  books, and synthetic releases that add a table, update an earlier row, grant
  a permission, change a row security policy, replace a function, rewrite a
  row as the new version starts, change a valuation, remove an `/api/v1`
  member and fail in a migration. Each must produce its class, name the trade,
  table or function, and leave production's rows and fingerprint as they were.
- A read that takes a request identifier never compares a retained result with
  itself.
- The copy: a historical read succeeds on it; nothing outside its network
  reaches it; the versions under rehearsal reach nothing outside; it is gone
  after success, after failure and after an interruption.
- Refusals: an absent plan, an absent policy value, an expired token, an
  earlier copy still present, too little free space.
- A release that tries to change what is ignored changes nothing, because the
  plan is local.
- Cutover: an interruption at each step ends in a held or reconciled state; the
  restored final backup reproduces the measure taken before the window; no step
  runs after writes reopen.
- Approval: a wrong release, a wrong digest, a withdrawn approval and an
  approver who cannot read a differing book each refuse. A repeated approval
  returns its first outcome.
- Reports: an outcome report validates against the closed template and carries
  no figure or identifier; a disabled policy sends nothing.
- Qualification on the hosted pilot: stage 1 runs beside the manual window, and
  its evidence is compared with what the operator found, before stage 2 is
  used.

## Documentation and plan

On approval:

- `docs/decisions.md`: the next decision id, amending D135 by stage, and at
  stage 5 the content an automatic issue report may send.
- `docs/hosted-pilot.md`: the rehearsal, the policy, the window and recovery.
- `docs/programmatic-api.md`: the reader, and each read added for coverage.
- `docs/issue-reports.md`, `docs/security.md`, `docs/ai-assistant.md` and
  `docs/operational-limits.md`: at the stages that touch them.
- `docs/plan.md`: the delivery order and its status.
- `README.md`: when an installation can take a release this way.

## Risks

- The copy has production's identity. A mistake in its isolation would create a
  second live database of the same lineage.
- The copy needs as much storage as the database, and a rehearsal values every
  planned book twice.
- A rehearsal proves reads of existing data on the compared dates. It does not
  prove booking, settlement runs or scheduled work, nor any figure that
  `/api/v1` does not read. An installation may trust "unchanged" further than
  it reaches.
- Code is not compared. A release can change who may do what, or how a booking
  behaves, in the image or in a database function, and still be `unchanged`.
  That rests on the project's verification, as a release without a migration
  does today.
- Applying a migration runs SQL that arrived in a release, as the database
  owner. Today a person can read it first. An unattended install runs it
  unread, on the copy and then in production.
- A release that behaved differently under rehearsal than in production would
  not be caught. Attestation is the control for that.
- At the present pace of change about two nights in three would still need a
  person, mostly for access.
- The reader's token is a standing read credential on the host, and it expires
  within a year.
- People who approve a batched release every week may stop reading what they
  approve.
- Admitted work may never drain on a busy installation, so a window may pass
  without a cutover.
- The installed updater grows, and it runs as the operator.
- Many installations reporting one failure would crowd a public tracker.

## From the owner

- An installation should not have to work to take a change to a product it
  does not use.
- The assistant at each installation should help its people take releases.
- Where an administrator enables it, reports may go to the public tracker so
  that problems are coordinated early.

## Decisions for the owner

1. **The direction.** Approach B, delivered first as evidence only on the
   hosted pilot.
2. **What installs without a person.** Only `unchanged`. By the record that is
   about one night in three. Letting a policy also accept rows added to access
   tables, shown to people afterwards, makes it about one night in two, and
   lets a role gain a permission that nobody at the installation approved.
   Holding every release that replaces an access check or an authorized
   operation in the database would leave about one night in four.
3. **Recovery before reopening.** First stop with writes closed and wait for
   the operator. Automatic restore follows once the restore has been exercised
   in rehearsals.
4. **Who approves.** Both the operator and a person holding an application
   permission, as the operator's policy chooses.
5. **Automatic outcome reports.** Yes, for the closed template only. Text a
   model writes is never sent without a person.
6. **A slower line.** Offer one when a second installation exists, and decide
   then how often it advances and how long a release must age first. Until
   then the hosted pilot follows every release.

## Choices made on the owner's behalf

The words rehearsal, evidence, outcome and window; a physical copy; figures
read through `/api/v1` as a service principal, by reads that answer in their
response; exact comparison with no tolerance; replaced database code listed
and left out of the outcome; a plan and a policy that are local to the
installation; every install in a window; an approved release staying eligible
after a newer one, and withdrawal by unpublishing; no new notification system;
one host first.

## Left to the builder

How the copy is made and removed; how rows are measured; the form of the plan,
the policy and the evidence; the names of the commands, the permission and the
page; how writers are stopped and restored; the publishing function and its
receipt; the plain names shown for tables.
