# Governance

This document describes how decisions are made in the LeanETRM project. It
covers technical governance only. Commercial services that any company offers
around LeanETRM are separate from the project and give no extra say in it.

## Principles

- **Open participation.** Anyone may use, report issues against, discuss and
  contribute to LeanETRM, whether or not they or their employer have any
  commercial relationship with a maintainer.
- **Merit and contribution.** Influence over technical direction is earned by
  sustained, high-quality contribution and review.
- **Transparency.** Technical decisions are made and recorded in public: in
  issues, pull requests and the [decision record](docs/decisions.md).
- **Do-ocracy.** Those who do the work shape it, within the architecture and
  decisions recorded in the repository.

## Roles

### Contributors

Anyone who submits a pull request, files an issue, reviews code or improves
documentation. Contributions follow [CONTRIBUTING.md](CONTRIBUTING.md) and the
[Code of Conduct](CODE_OF_CONDUCT.md).

### Maintainers

Maintainers are listed in [MAINTAINERS.md](MAINTAINERS.md). They:

- review and merge pull requests;
- triage issues and set priorities in the [delivery plan](docs/plan.md);
- keep the [architecture](docs/architecture.md) and decision record current;
- cut releases;
- respond to reports under the [security policy](SECURITY.md).

### Technical Steering Committee (TSC)

The maintainers together form the Technical Steering Committee. The TSC is
responsible for the project's overall technical direction, its roadmap, its
release process, adding and removing maintainers, and changes to this document.

### Lead maintainer and TSC chair

The project founder, Joe Isaac ([@zerodrift](https://github.com/zerodrift)),
is the lead maintainer and chairs the TSC. The chair sets meeting agendas, casts
the deciding vote on a tie and represents the project externally. Once the TSC
has three or more members, the TSC may elect a different chair by a two-thirds
vote.

## Decision making

1. **Lazy consensus.** Most decisions are made in pull requests and issues. A
   change that has a maintainer's approval and no unresolved objection from
   another maintainer may be merged.
2. **Objections.** A maintainer who objects explains the technical reason and,
   where possible, proposes an alternative. Maintainers try to resolve
   objections in discussion first.
3. **Voting.** If consensus cannot be reached, any maintainer may call a TSC
   vote. Each TSC member has one vote. A simple majority of those voting
   decides, except where this document requires more.
4. **Recording.** Architectural decisions are recorded in
   [docs/decisions.md](docs/decisions.md) with their rationale.

These decisions require a two-thirds vote of the TSC:

- changes to this document;
- removing a maintainer;
- changing the project's license.

## Becoming a maintainer

A contributor may be nominated by any existing maintainer after a record of
sustained, high-quality contributions or reviews and demonstrated understanding
of the architecture. The nomination is made in a public issue. The TSC approves
it by majority vote. The new maintainer is added to
[MAINTAINERS.md](MAINTAINERS.md) and [CODEOWNERS](.github/CODEOWNERS).

## Stepping down and removal

Maintainers may step down at any time and are listed as emeritus in
[MAINTAINERS.md](MAINTAINERS.md). A maintainer who has been inactive for
twelve months, or who breaches the Code of Conduct, may be removed by a
two-thirds TSC vote.

## Meetings

While the TSC has a single member, decisions are recorded in pull requests,
issues and the decision record. Once it has more members, the TSC will hold
regular public technical meetings and publish their minutes in the repository.

## Code of Conduct

All participants follow the [Code of Conduct](CODE_OF_CONDUCT.md). Reports go to
the contacts listed there.

## Changes to this document

Changes are proposed by pull request and require a two-thirds TSC vote. While
the TSC has fewer than three members, the lead maintainer approves changes.
