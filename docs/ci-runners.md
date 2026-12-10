# Self-hosted CI runners

The CI verification matrix starts 20 jobs per run. With several PRs open and
the merge queue running, those jobs wait 40 to 100 minutes for GitHub-hosted
runners. The tests themselves take about 45 minutes. One dedicated host running
ephemeral VMs adds capacity without changing what the jobs verify.

## What runs where

`ci.yml` sends **only the `verification` matrix** to self-hosted runners, and
only when the repository variable `CI_SELF_HOSTED` is `true` and the event is
trusted:

| Event | Runner |
| --- | --- |
| `push` to master, `merge_group`, `workflow_dispatch` | self-hosted |
| `pull_request` from a branch of this repository | self-hosted |
| `pull_request` from a fork | GitHub-hosted, always |
| impact selection, aggregate check, publish, every other workflow | GitHub-hosted, always |

Publishing stays on GitHub-hosted runners, so release attestations still come
from GitHub's own build environment. Setting `CI_SELF_HOSTED` to anything other
than `true`, or deleting it, sends everything back to GitHub-hosted runners.

## Isolation

GitHub recommends self-hosted runners only for private repositories, because a
fork's pull request can run arbitrary code on the runner. This setup avoids
that risk in three ways:

1. **Fork PRs never reach it.** The `runs-on` expression routes them to
   GitHub-hosted runners. Only people with write access can push a branch here.
2. **One job, one VM.** Each slot mints a single-use JIT registration, boots a
   fresh Incus VM from a golden image, runs exactly one job, and deletes the VM.
   Nothing persists between jobs: no workspace, no caches, no credentials.
3. **The token stays on the host.** The fine-grained token that mints
   registrations lives in `/etc/leanetrm-ci/github-token` (mode 0600). The VM
   receives only its one-job configuration.

Remaining risks you are accepting:

- Anyone with write access, including automation that pushes branches, can run
  code on the host's VMs. A VM escape would expose the host.
- A merge-queue run includes PR code that has been reviewed but not yet merged.
- The VMs have outbound internet access, as hosted runners do. Block private
  ranges (below) so a job cannot reach the host or your other machines.

The host can be a rented server or one you already own. On a home or office
network, isolate it (below) before enabling `CI_SELF_HOSTED`.

### On a home or office network

- Put the host on its own VLAN or the router's guest network, so it cannot
  reach your other machines even if the host itself is compromised. The
  egress ACL in setup step 2 blocks the VMs from private ranges; the VLAN
  protects the network from the host.
- Allow no inbound connections from the internet. Runners only connect out to
  GitHub, and SSH stays on the isolated network.
- Keep nothing else on the host: no personal accounts, keys, browser profiles
  or other services.
- Every job downloads the .NET SDK, Node, packages and caches, roughly 1 to
  2 GB each time. Check that the connection's upload and download caps allow it.

## Sizing and cost

A hosted public-repository runner has 4 vCPUs and 16 GB, and each slot matches
that. Leave 4 threads and 8 GB for the host:

slots = the smaller of (threads − 4) ÷ 4 and (memory in GB − 8) ÷ 16, rounded down.

| Host | Slots |
| --- | --- |
| 8 threads, 32 GB | 1 |
| 16 threads, 64 GB | 3 |
| 32 threads, 128 GB | 7 |

The host needs hardware virtualization (KVM) for Incus VMs, about 40 GB of
fast disk per slot and Ubuntu 24.04. A rented 32-thread / 128 GB dedicated
server costs about €260 a month plus a one-time setup fee at European prices
in December 2026; a host you already own costs only power and bandwidth.
Each slot takes about a twentieth of one full run, on top of GitHub's hosted
concurrency, which shortens the hosted queue too. GitHub does not charge for
self-hosted runner minutes on public repositories.

## Setup (repository admin)

1. On an Ubuntu 24.04 host with KVM (`kvm-ok`), install Incus:
   `apt install incus && incus admin init --auto`.
2. Block VM access to private networks:
   ```sh
   incus network acl create ci-egress
   for net in 10.0.0.0/8 172.16.0.0/12 192.168.0.0/16 169.254.0.0/16; do
     incus network acl rule add ci-egress egress action=reject destination=$net
   done
   incus network acl rule add ci-egress egress action=allow
   incus network set incusbr0 security.acls=ci-egress
   ```
   Incus keeps DNS and DHCP to the bridge itself working. Check it after step 4:
   `incus launch leanetrm-ci-runner probe --vm --ephemeral`, then
   `incus exec probe -- getent hosts github.com` must resolve and
   `incus exec probe -- curl -m 5 http://<host LAN or public IP>` must fail.
3. Create a fine-grained token for `trustygenius/leanetrm` only, with
   **Administration: Read and write**. Nothing else. Save it as
   `/etc/leanetrm-ci/github-token`, owned by root, mode 0600.
4. Copy `tools/ci/runner/` to `/opt/leanetrm-ci/`, then build the image:
   `RUNNER_VERSION=<latest actions/runner release> /opt/leanetrm-ci/build-image.sh`.
5. Install and start the slots:
   ```sh
   cp /opt/leanetrm-ci/leanetrm-ci-runner@.service /etc/systemd/system/
   systemctl daemon-reload
   systemctl enable --now leanetrm-ci-runner@{1..N}   # N = slots
   ```
6. In repository settings, under Actions → General, set fork pull request
   workflows to **Require approval for all external contributors**.
7. Set the repository variable `CI_SELF_HOSTED` to `true`.

Rebuild the image monthly, or when Chrome or the runner needs an update, with
step 4. Running slots pick up the new image on their next job.

## Turning it off

Set `CI_SELF_HOSTED` to `false`. Jobs already queued for self-hosted labels
finish on the host. New ones go to GitHub-hosted runners. Then run
`systemctl disable --now leanetrm-ci-runner@{1..N}`.
