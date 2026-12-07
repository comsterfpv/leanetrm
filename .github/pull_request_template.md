## Change

Describe the problem, resulting behavior and scope.

## Verification

List checks actually run and their results. State checks not run and material
limitations; do not imply deployment or production qualification from local tests.

## Feature evidence

For a new or materially changed GUI workflow, link the Feature video run of
this branch that recorded it and name the tested revision (see
docs/feature-evidence.md). Otherwise, start a line with `Not applicable:` and
give the reason. Related actions can share one clip. Video supplements the
checks above; it does not replace them. When `web/src/` changes, the Feature
evidence check reads this section and confirms a linked run with GitHub.

## Documentation

List the Markdown contracts, guides, README/plan and decision records updated.
If no documentation changes are needed, explain why this change has no impact.

- [ ] Relevant Markdown documentation is updated in this PR, or the no-impact
      explanation above has been reviewed.
- [ ] Related status, examples and limitations agree; completed work and pending
      PRs are reconciled without presenting proposed or unmerged work as deployed.

## Remaining work

State unsupported scope and follow-up work, or say none.
