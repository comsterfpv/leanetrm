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
compares the installation's stored rows, its access and its own figures before
and after. When nothing of the installation's changed, the installed updater
takes the release without a person. When something changed, a person sees
exactly what, the assistant can explain it, and the person approves or
declines. An installation can tell the project what its rehearsal found
without sending a figure, a count or an identifier.

The proof is the comparison, and it gives the same answer with or without an
assistant. The assistant explains. It does not judge, approve or install.

This design replaces a person's routine work in a schema window. It does not
change how a release is built or attested, and a release still cannot replace
the installed updater.

## What exists

Verified at commit `32580dea`.

| Subject | Today |
| --- | --- |
| A release | One attested bundle for each published `master` commit: the image, `compose.yaml`, `bootstrap.sql`, the license and every migration, each with its hash (`tools/package_release.py`, `tools/release_bundle.py`) |
| Admission | When its timer is enabled, the installed updater polls every five minutes, admits only the branch head with successful CI, and verifies the attestation's repository, workflow, source ref, commit and run attempt (D135, `tools/deploy_release.py`). The timer was inactive at the hosted pilot's last recorded verification |
| A release without a migration | A candidate is checked on loopback, the image is switched and public readiness is verified, with no person |
| A release with a migration | Refused: "migration review required; automatic schema upgrades are disabled", and quarantined, so the updater never retries it. An operator stops the timer, qualifies the release on an isolated restored backup, fences public mutations, stops the application and background writers, retains a final backup, applies the migration, and promotes the migration inventory and schema fingerprint together ([hosted-pilot.md](../../hosted-pilot.md)) |
| Applying migrations | The updater applies none; an operator applies them by hand. Previews read the files in order, and the gas and LNG upgrade checks apply several as one transaction. The applied set is a list in the operator's private baseline, and the schema is pinned by its fingerprint (D463) |
| The installed updater | Never replaced by a release, and never runs a downloaded script. Its unit ends after ten minutes and 768 MB, and it holds an operation lock that scheduled collection waits on |
| Recovery | No automatic rollback once financial writes could have occurred. Operational backup and restore still require operator qualification |
| Historical reads | Bound to the database's physical identity: its system identifier, its timeline and its native commit timestamps ([postgresql-upgrade.md](../../postgresql-upgrade.md)). A logical dump restored elsewhere does not carry them |
| Upgrade checks | About fifty upgrade checks run migrations against populated synthetic data. The LNG one, for example, proves that earlier rows and an earlier reader are unchanged |
| Access | Enforced in the database: forced row security, and the definer functions of the `security` schema, which hold the access checks and the authorized operations ([security.md](../../security.md)) |
| Programmatic API | `/api/v1` gives a service principal token-scoped reads and risk runs under an explicit context, with exact decimal strings and a published schema (D531, [programmatic-api.md](../../programmatic-api.md)). It has no booking, amendment or administration. It reads books, booking facts, the Blotter with its valuation, curves, closes and portfolio risk. A token that may run risk may also submit and cancel durable risk jobs. There is no read yet for settlement statements, P&L or lifecycle projection, and a token cannot read gas holdings or gas operations |
| Issue reports | A person sends a report to the installation's tracker, and the assistant can draft one for the person to read and authorize. The policy is `disabled` or `review_required`, with a daily limit for each person. Automatic submission "waits for a decision that states which content it may send", and the hosted wiring of the tracker connection is not built (D467, [issue-reports.md](../../issue-reports.md)) |
| Agents | Unattended agent execution is unsupported, and agent control of infrastructure is rejected. Infrastructure control needs `ManageInfrastructure` authority and an installation operator registration ([security.md](../../security.md)) |
| Settings | Administrators save installation settings in the application. Hosted configuration, and the settings of an operator's command such as the updater, belong to the operator ([operational-limits.md](../../operational-limits.md)) |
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
| Migrations that add rows to an earlier table outside access | 7% |
| Migrations that change access: an access row, a row security policy, a role, a grant on an earlier object, or a replaced function of the `security` schema | 35%; 24% replace such a function |
| Migrations that do none of these | 57% |
| Migrations that replace a database function outside that schema, or add a trigger or a constraint to an earlier table | 46% |
| Changes landed that do none of these | 67% |
| Days whose changes together do none | 18%, or 9 of 51 |
| Weeks whose changes together do none | none of 8 |
| Files in a release bundle, against the envelope's limit | 493 of 512 |

Six findings follow.

1. **Releases reach everyone.** Three schema changes in five touch only shared
   objects. Releasing by product would spare an installation about one schema
   change in five at most.
2. **Most changes leave what an installation holds alone.** By their
   statements, two changes in three neither rewrite nor add to earlier rows,
   nor change access. The updater stops for a migration because it has no
   proof about this installation's data, not because the migration is known to
   be unsafe.
3. **Taking changes together loses that.** An installation that stops once a
   night takes a day of changes at once. Four days in five, the day's changes
   together changed stored rows or access, and every week's did. The usual
   cause is access: a feature arrives with new permissions, grants them to
   standing roles and replaces functions of the `security` schema.
4. **A migration is also code.** One migration in four replaces an access
   check or an authorized operation. Nearly half replace other functions or
   add a trigger or a constraint to an earlier table. Like the image, that
   code changes how new activity behaves without changing a stored row.
5. **The parts exist.** The project already checks migrations against
   populated synthetic rows, already has a programmatic interface that reads
   under an explicit context, and already has a reviewed way to report to a
   tracker, though its hosted connection is not wired. What is missing is a
   program that applies a release to a copy, the comparison, and a policy.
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
- **Place.** Where a difference was found: a table and its columns, an access
  difference, a function, or a read with its member and row.
- **Evidence.** The retained record of one rehearsal.
- **Outcome.** `failed`, `changed` or `unchanged`, with the classes of change
  that were found and their places. `unchanged` means that the stored rows,
  the access and the compared figures are the same. It says nothing about how
  new activity will behave.
- **Release policy.** The operator's statement, in the updater's settings, of
  what installs without a person, and when.
- **Window.** A period in which the policy allows the application to close.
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
7. An installation can report an outcome to the project without sending a
   figure, a count or an identifier.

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
- Proving that access is unchanged wherever code decides it. Stored access is
  compared, and a replaced function of the `security` schema holds a release.
  Code in the image, and helpers that those functions call, are not compared.
- Replacing the project's own verification before a release is published.
- Defending against a hostile release. Attestation and the public source are
  that defence. A rehearsal finds the unintended effects of a genuine release.
- A hosted service or an operator's offer (D385).
- Mail, or a notification system in the application. An operator who lets
  releases install unattended names an alert command of their own.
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
- A public report carries a figure, a count, an identifier or the text of an
  error message.
- A person learns from release evidence how much lies in a book they cannot
  read.

## Constraints

- D135 holds except for the four clauses listed under "Changes to the release
  contract", each changed at its stage.
- The copy keeps the source's system identifier, timeline and commit
  timestamps. Without them the historical reads a rehearsal needs refuse.
- A rehearsal reads figures through `/api/v1` under the reader's token, with
  the authorization, context rules (D375) and exact decimals of any other
  client. Nothing reads a figure by SQL.
- No silent defaults. The plan, the policy, the windows, the business date
  rule and each numerical policy are stated. An absent value refuses.
- The agent rules of [security.md](../../security.md) hold. The updater is a
  program with a fixed procedure. It is not an agent, and no agent directs it.
  Approving a release is infrastructure control.
- Current access governs what a person sees of the evidence, counts included
  ([context.md](../../context.md)).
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
adds evidence and installs nothing. Approaches C, D and E are rejected.

## Design

### The sequence

1. The updater verifies a release as it does now: the branch, the successful
   CI attempt and the attestation. Where it refuses a release for its
   migrations today, it requires instead that the installed inventory is the
   beginning of the release's: the same names and hashes in order, followed by
   the new migrations.
2. It makes the copy.
3. It starts the installed version on the copy, reads the planned figures and
   stops it.
4. It applies the release's new migrations to the copy, measuring the stored
   rows and the access before and after.
5. It starts the new version on the migrated copy, reads the same figures and
   stops it.
6. It compares, writes the evidence and removes the copy.
7. The policy decides: install in a window, wait for a person, or hold.
8. In a window, the cutover applies the release to production and commits only
   if the migrations did there what they did on the copy.

A release without a migration follows the same sequence without step 4. Its
cutover is the image switch that exists, made in a window.

### Changes to the release contract

D135 and its updater say four things that this design changes. Everything else
in D135 holds: attested bundles, a pinned local updater and Compose file,
quarantine of deterministic failures and no inferred rollback of financial
state.

| Today | Changed at | To |
| --- | --- | --- |
| The updater never executes anything downloaded | stage 1 | It runs a release's image and applies its migrations on the copy |
| A release with a migration is refused and quarantined | stage 1 | The operator's command rehearses it, quarantined or not, while the timer still refuses it. From stage 3 the timer rehearses it |
| The updater installs application images only | stage 2 | On the operator's command it applies a rehearsed release's migrations to production. From stage 3 it does so without a person when the outcome is `unchanged` |
| Only the current branch head is admitted | stage 4 | A release a person approved stays eligible after a newer one is published |

From stage 3 a `failed` release is quarantined as a deterministic failure is
now. A release that is `changed`, waiting or deferred is not quarantined.
Infrastructure failures back off as now.

The operator's schema window that exists today remains, for a release the
updater will not take.

### The copy

- It is a physical copy, made with stock PostgreSQL tools and started from the
  pinned database image with commit tracking on and UTC. It answers the
  identity checks the updater already makes of production, and a historical
  read succeeds on it. A copy that does not is refused.
- It runs on a network with no route out, with archiving and replication off
  whatever production's configuration says. Only the API is started against
  it, published on loopback alone as a release candidate is now. Workers,
  schedulers and collectors are not started.
- The versions under rehearsal use copies of the private configuration and of
  the application state. Nothing of production is mounted writable.
- It holds everything production holds, so it has production's protection: the
  same host and an operator-private directory.
- It is removed when the rehearsal ends, whatever the outcome, and a copy left
  by an interrupted rehearsal is removed before another is made. There are
  never two.
- After a rehearsal the updater's baseline checks of production must still
  pass, unchanged.

### The host

A rehearsal is longer and heavier than anything the updater does now.

- The updater's unit ends after ten minutes and 768 MB. A rehearsal runs under
  limits of its own, which the settings state.
- The copy's database and API run under the Compose limits, 2 GB and 3 GB
  today, beside production. A rehearsal does not start without measured free
  disk and memory for them.
- A rehearsal does not hold the operation lock that scheduled collection waits
  on. A cutover holds it, in its window. Collection that misses its day is not
  rerun, so windows are kept clear of collection times.
- The settings name every unit that writes to the database. The risk worker's
  unit is outside this repository, so the updater cannot discover it.

### Stored rows

The new migrations are applied as one transaction, as the gas and LNG upgrade
checks apply several, on the copy and at cutover alike. A migration file that
is not a single transaction is a failed step.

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
  memberships, privileges on objects that existed before, and earlier
  functions of the `security` schema replaced or dropped.
- Other code: earlier database functions outside that schema replaced or
  dropped, and triggers and constraints added to or removed from earlier
  tables.
- The schema fingerprint afterwards, which production must reach at cutover.

Other code is listed as information. Like the image, it changes how new
activity behaves, which a rehearsal does not exercise. Its effect on what is
read shows in the figures.

A table in which the new version changes or removes earlier rows while it
runs, and the installed version did not, is reported with the migrations'
rewrites.

A migration that refuses on populated data until a person has done something
first is reported as a failed step with its refusal. A rehearsal does not
perform such steps.

### Figures

- **The reader.** An administrator creates a service principal and issues its
  token through the operations that exist. The token carries only the scopes
  the plan needs. `/api/v1` has no booking or administration, but a plan that
  compares risk needs the scope that also submits and cancels durable risk
  jobs in production, from any address. The secret is in the operator's
  private configuration. One reader serves one workspace. An expired token
  refuses the rehearsal, and the evidence states how long the token has left.
- **The plan.** A file the operator installs. Each entry is a `/api/v1` read
  that answers in its response, with its request. Durable risk jobs need a
  worker and are not planned. Each entry states:
  - the scope, as a rule such as every book the reader can see, read one book
    at a time so that a read stays inside the request time limit;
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
  difference. A read that runs out of time is a failed step.
- **The contract.** The members of each planned response are compared, and so
  are the two versions' published schemas. A route or member that was removed
  or retyped is reported, because the installation's own programs may depend
  on it. The published schema describes most responses only as an object, so
  it cannot show a removed member by itself.
- **Coverage.** The evidence states which books the plan reached and how many
  trades both versions valued, out of those in the copy. A trade that neither
  version could value carries a reason and no figure. It is counted as not
  compared, with the reads that refused on both sides.
- **Durations** of each read on each version are recorded as information. They
  are not part of the outcome.

A figure set is a `/api/v1` read. Settlement statements, P&L and lifecycle
projection are not compared until `/api/v1` has those reads. Neither are gas
holdings and gas operations, which a token cannot read. The evidence says so.
The plan and its list of diagnostic members are the installation's own, so a
release cannot widen what is ignored.

### Outcomes

| Class | Found when | Outcome |
| --- | --- | --- |
| Failed step | the copy, a migration, a start or the comparison itself fails; a read runs out of time; the installed inventory is not the beginning of the release's | `failed` |
| Rows rewritten | an earlier row changed or was removed, or an earlier column was dropped or retyped, by a migration or by the new version as it runs | `changed` |
| Rows added | a migration added rows to an earlier table | `changed` |
| Access changed | any difference in access rows, row security policies, roles or privileges; an earlier function of the `security` schema replaced or dropped | `changed` |
| Figures changed | a compared value differs, or a read refuses on one side only | `changed` |
| Contract changed | a `/api/v1` route or response member was removed or retyped | `changed` |
| Additions | new tables and columns, with their rows; new routes and response members | `unchanged` |
| Other code replaced | earlier database functions outside the `security` schema replaced or dropped; triggers and constraints on earlier tables | listed in the evidence; not part of the outcome |
| Coverage gap | books the plan did not reach; trades not valued on both sides; reads that refused on both sides | stated in the evidence; the policy says whether it prevents an unattended install |

Each class is recorded with its place.

### Release policy

The policy is part of the updater's settings: private, local and the
operator's. The settings say whether a policy is in force. Without that
statement the updater refuses to run. With the policy off it behaves as it
does today. With a policy in force, every value is required.

| Value | Meaning |
| --- | --- |
| Rehearsal times | when the newest admitted release is rehearsed for people to read |
| Windows | weekday and time ranges, in a named time zone, in which the application may close |
| Longest stop | how long the application may be closed. A rehearsal predicts the stop from its own measured times for the copy, the measures, the migrations and the start. A longer prediction waits for a person |
| Drain wait | how long a cutover waits, with the application closed, for admitted work to finish before it reopens and defers |
| Unattended install | whether an `unchanged` release installs without a person |
| Coverage | whether a coverage gap prevents an unattended install |
| Approval | whether an approval made in the application counts, or only the operator's command |
| Alert | the operator's own command, run whenever the updater leaves the application closed or holds a release. Required for unattended installs |

Two rules are not settings. A `failed` release never installs. A `changed`
release never installs without a person.

With a policy in force, every install happens in a window, including a release
that changes only the image. Such a release is rehearsed like any other. If it
changes a compared figure it waits for a person, where today it installs.

### Cutover

A cutover always rests on a rehearsal made in the same window, so the copy is
minutes old. What is written in those minutes is not rehearsed, and the
evidence records both times. For an unattended install that rehearsal must
again be `unchanged`. For a release a person approved, every difference must
be in a place the approval covers. A figure on a row booked after the approved
rehearsal is covered when its read and member are. Any other difference holds
the release for that person.

1. Recheck the production baseline, the window and the predicted stop.
2. Close public ingress, so that nothing new is admitted.
3. Wait for admitted work to finish: collection, queued and running risk jobs
   and scheduled occurrences. Past the drain wait, open ingress and defer.
4. Stop the application and every writer the settings name.
5. Take the final backup. It is physical and made as the copy is made, so
   every rehearsal exercises it. It is verified before anything is applied.
6. Apply the new migrations as one transaction, in the bytes and order of the
   rehearsal. Before it commits, measure stored rows and access inside it.
   The migrations must have done in production what they did on the copy,
   class for class and place for place. If not, roll back.
7. Require the schema fingerprint the rehearsal reached.
8. Start the new version everywhere the earlier one ran, with ingress still
   closed, and check readiness on loopback as a release candidate is checked
   now.
9. Promote the migration inventory and the schema fingerprint together, with a
   receipt that names the evidence.
10. Restore the writers, open ingress and make the public readiness checks
    that exist.

An unattended install takes the newest admitted release at its window. A
release a person approved is installed as approved, even when a newer one has
been published: the updater keeps its verified bundle, installs it, and then
rehearses the newer release against what is installed. Before either install
the updater confirms that the release is still published. The project
withdraws a release by unpublishing it.

### Failure and recovery

- **Before the migrations commit.** They are one transaction, so a failure
  leaves the schema as it was. The earlier version and its writers are
  restarted, ingress opens and the release is held.
- **After they commit and before ingress opens.** The application is closed
  and no business write has happened since the final backup. Either the
  updater leaves it closed and waits for the operator, or it restores the
  final backup and restarts the earlier version. This is a decision for the
  owner.
- **After ingress opens.** Nothing is automatic and nothing is restored, as
  now.
- An interrupted cutover blocks further installs until the operator
  reconciles it, as now.
- Whenever the updater leaves the application closed or holds a release, it
  runs the alert command.

### Evidence

One immutable record for each rehearsal: the release and the installed version,
when the copy was made, the plan's digest, the reader, each step with its
duration, the migrations applied, the stored-row measure by table, the access
differences, the other code replaced, each differing figure with its read,
row, member and both values, the contract differences, the coverage, the
outcome with its classes and places, and a digest of the whole.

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
  digests and the names of migrations and functions sit under the technical
  disclosure.
- A person sees the differences in the books they can read. Where differences
  lie outside their access they are told only that, with no count. The
  stored-row measure by table is shown to people who may approve.
- Approval is infrastructure control. It needs current `ManageInfrastructure`
  authority and an unexpired installation operator registration, from a
  signed-in person acting for themselves. A delegated or agent context is
  refused. The person must also be able to read every book that has a
  difference.
- An approval names the release and the evidence digest, and it covers the
  classes and places that evidence records. It can be withdrawn until the
  cutover begins.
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
  release, the installed version, the outcome, its classes, the name of a
  failed migration with the SQLSTATE of its refusal, and the `/api/v1` routes
  whose figures differed. It contains no free text, nothing a model wrote, no
  figure, no count, no identifier of a trade, book or party, no name of a
  table with changed rows, and no text of an error message, which can carry
  values.
- An outcome report may be sent without a person when the workspace's
  issue-report policy has an explicit mode for it. This is the content class
  that [issue-reports.md](../../issue-reports.md) leaves undecided. The
  application sends it under the installation's connection, once for a release
  and outcome, within a daily limit of its own that the mode states. The limit
  that exists counts each person's reports. No model composes it or decides to
  send it. Text a model writes stays under review.
- Migrations are public, so a report still tells its reader something: that an
  identifiable installation runs a given version and, from a class, a route or
  a failed migration, whether it holds rows the release touches. The screen
  that enables the mode says so.
- The tracker connection names one repository and is the installation's private
  configuration. Today it is an app installed on that repository, which an
  installation outside the project cannot be for the project's repository,
  and its hosted wiring is not built. A public repository accepts an issue
  from any signed-in account, so such an installation could report under an
  account of its own. Which credential it uses, and how the project groups
  reports of one failure from many installations, is designed at stage 5.

### A slower line and early rehearsal

- The updater's settings name the line it follows: every release, as now, or
  a slower line that the project advances on a schedule. The slower line is a
  pointer to a release already built and attested from `master`. Nothing is
  built twice.
- An installation on the slower line may rehearse newer releases for evidence
  only. Its outcome reports reach the project before the slower line advances,
  which is the early coordination this design can offer.
- The record shows the trade. Taken one at a time, two changes in three leave
  stored rows and access alone. Taken a night at a time, one night in five.
  Taken a week at a time, none of eight weeks. A slower line has fewer stops,
  and at the present pace of change every one of them needs a person.

## Delivery order

Each stage is usable by itself and changes no financial behavior.

1. **Evidence only.** The copy, the migrations on the copy, stored rows,
   figures through `/api/v1` and the evidence, on the operator's command.
   Nothing is installed, and the timer still refuses a release with a
   migration. On the hosted pilot it runs beside the operator's own
   qualification of each schema release.
2. **Cutover.** The automated window on one host, on the operator's command,
   for a rehearsed release.
3. **Policy.** Rehearsals and windows on the timer, with the alert command.
   An `unchanged` release installs without a person.
4. **Review in the application.** Published evidence, the Releases page,
   approval under the infrastructure rule and the assistant's read.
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
  books, and synthetic releases that add a table, add rows to an earlier
  table, update an earlier row, grant a permission, change a row security
  policy, replace a function of the `security` schema, replace another
  function, rewrite a row as the new version starts, change a valuation,
  remove a response member and fail in a migration. Each must produce its
  class and place, and leave production's rows and fingerprint as they were.
- Figures: a read that takes a request identifier never compares a retained
  result with itself; a trade that neither version values is counted as not
  compared; a member removed from a planned response is reported though the
  published schema is the same; a read that runs out of time fails the
  rehearsal.
- The copy: a historical read succeeds on it; nothing outside its network
  reaches it; the versions under rehearsal reach nothing outside; it is gone
  after success and after failure, and one left by an interruption is removed
  before the next.
- Refusals: settings that do not say whether a policy is in force, an absent
  plan, an absent policy value, an expired token, an installed inventory that
  is not the beginning of the release's, a migration file that is not one
  transaction, too little free disk or memory.
- A release that tries to change what is ignored changes nothing, because the
  plan is local.
- Cutover: ingress stays closed from step 2 to step 10; a migration that does
  in production what it did not do on the copy rolls back; an interruption at
  each step ends in a held or reconciled state; a failure after the commit
  leaves the application closed and runs the alert command; the restored
  final backup reproduces the measure taken before the window; nothing is
  restored after ingress opens.
- Approval: a wrong release, a wrong digest, a withdrawn approval, a delegated
  or agent context, a person without infrastructure authority and an approver
  who cannot read a differing book each refuse. A difference in a place the
  approval does not cover holds the release. A repeated approval returns its
  first outcome.
- Visibility: a person who cannot read a differing book learns only that
  differences lie outside their access.
- Reports: an outcome report validates against the closed template and carries
  no figure, count, identifier or message text; a disabled policy sends
  nothing.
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
  planned book twice beside production.
- A rehearsal proves reads of existing data on the compared dates. It does not
  prove booking, settlement runs or scheduled work, nor any figure that
  `/api/v1` does not read. An installation may trust "unchanged" further than
  it reaches.
- Code is compared only where the database shows it. A release can still
  change who may do what, or how a booking behaves, in the image or in a
  helper that a `security` function calls, and be `unchanged`. That rests on
  the project's verification, as a release without a migration does today.
- Applying a migration runs SQL that arrived in a release, as the database
  owner. Today a person can read it first. An unattended install runs it
  unread, on the copy and then in production.
- A release that behaved differently under rehearsal than in production would
  not be caught. Attestation is the control for that.
- At the present pace of change about four nights in five would still need a
  person, mostly for access. The share falls as the pace of schema change
  does.
- A cutover closes the application for the backup, two measures of every
  table, the migrations and the start. On a large database the longest stop
  may never admit it.
- One transaction for several migrations is how two of the project's upgrade
  checks apply them, not how an operator applies them now. A sequence that
  needs a commit between two migrations would fail its rehearsal.
- The reader's token is a standing credential on the host. It reads everything
  the reader can see and, where the plan compares risk, can submit and cancel
  durable risk jobs in production from any address. It expires within a year.
- People who approve most nights may stop reading what they approve.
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
   about one night in five. Three looser rules are possible, and each lets
   something reach production that nobody at the installation saw first.
   Listing replaced `security` functions without holding the release makes it
   one night in four. Also accepting rows added to earlier tables makes it one
   in three. Also accepting rows added to access tables makes it one in two.
3. **Recovery before ingress opens.** First leave the application closed, run
   the alert command and wait for the operator. Automatic restore follows once
   rehearsals have exercised the backup.
4. **Who approves.** A person with infrastructure authority, in the
   application or by the operator's command, as the operator's policy chooses.
   The alternative is a separate approval permission that an ordinary
   administrator could hold.
5. **Automatic outcome reports.** Yes, for the closed template only. Text a
   model writes is never sent without a person.
6. **A slower line.** Offer one when a second installation exists, and decide
   then how often it advances and how long a release must age first. Until
   then the hosted pilot follows every release.

## Choices made on the owner's behalf

The words rehearsal, evidence, outcome, place and window; a physical copy and
a physical final backup; new migrations applied as one transaction; figures
read through `/api/v1` as a service principal, by reads that answer in their
response; exact comparison with no tolerance; a replaced `security` function
holding a release, and other replaced code listed; a plan and a policy that
are local to the installation; every install in a window; an approval that
covers places; an approved release staying eligible after a newer one, and
withdrawal by unpublishing; the operator's alert command in place of a
notification system; one host first.

## Left to the builder

How the copy is made and removed; how rows are measured; the form of the plan,
the policy and the evidence; the names of the commands and the page; how
ingress is closed and how writers are stopped and restored; the limits a
rehearsal runs under; the publishing function and its receipt; the plain names
shown for tables and functions.
