# GDK branches and support

This repository supports one Microsoft GDK family on each branch. A GDK family is the `YYMM` part
of a GDK edition. For example, edition `260404` is update 4 of the `2604` (April 2026) family.

## Choose a branch

- Use `main` for the newest supported GDK family.
- Use `release/<YYMM>` for an older GDK family. For example, `release/2604` is for the April 2026
  family after `main` moves to a newer family.
- Each branch pins one update of its family. The projection is generated from, and tested against,
  that update. See [The pinned GDK edition](gdk-edition.md).
- Do not use a branch with a GDK from a different family.

Tools that use an installed GDK reject a different family. Generators also require the exact
pinned update. There is no override switch. If the error reports another family, select its
matching `release/<YYMM>` branch, or `main` for the newest supported family. See
[Edition checks](gdk-edition.md#edition-checks). Builds with no GDK installed still work.

## Live branches

| Branch | GDK family | Pinned edition | End of support |
|---|---|---|---|
| `main` | `2604` (April 2026) | `260404` | October 2027 |

There are no release branches yet. The first one is `release/2604`. It is cut when `main` moves to
a newer GDK family.

Each branch records its `family`, `edition`, and `displayName` in
[`.github/gdk-version.json`](../.github/gdk-version.json). The `main` branch owns
[`.github/release-branches.json`](../.github/release-branches.json), an array of live release
branch names. It is empty until the first release branch is cut.

## Cut a release branch

When a new GDK family is ready:

1. Create `release/<old YYMM>` from the last `main` commit before the GDK family changes.
2. On that branch, keep the old family's pinned edition and its tests. CI runs on each
   `release/**` branch and reports the same `PR gates` check as on `main`. Make sure that the
   repository rulesets apply the `main` branch rules, including the required `PR gates` check,
   to `release/**` branches.
3. Re-pin `main` to the new family. Use the procedure in [The pinned GDK edition](gdk-edition.md).
4. On `main`, add the new branch to `.github/release-branches.json` and the table in
   [Live branches](#live-branches). Remove it from the JSON list when support ends.
5. Update the version and `CHANGELOG.md` on both branches.

The 18-month support period starts when the GDK family first ships, not when the next family ships.
For example, the `2604` family first shipped in April 2026 and reaches end of support in October
2027. Keep a branch after its end of support, but do not backport changes to it.

## Backport fixes

Make and review a fix on `main` first. After merge, use PowerShell 7, Git, and an authenticated
GitHub CLI (`gh`) with push access to this repository:

```powershell
pwsh eng/backport.ps1 -PullRequest 123
```

The script reads `.github/release-branches.json` from your checkout. Use a current copy from
`main`. If the list is empty, the script reports that there are no live release branches. It
does not call Git or GitHub, or change files.

The source PR must be merged into this repository's `main` branch. The script checks the source
history for merge, squash, and rebase merges. It keeps the source commit IDs in each backport
commit (`git cherry-pick -x`). If it cannot identify the merge safely, it stops.

For each live branch, the script creates `backport/pr-<number>-to-release-<YYMM>` and opens a PR
against `release/<YYMM>`. It does not push to a release branch. It uses a separate, detached
temporary worktree. Your current branch, index, changed files, and untracked files stay intact.
On success, it removes that worktree.

On a repeat run, the script reports existing open or merged backport PRs and does not create
duplicates. A closed, unmerged PR causes an error: inspect or reopen it before you retry. If a
push succeeded but PR creation failed, a repeat run can use the remote branch after it checks
the source commit IDs and patches. If that check fails, inspect the branch and finish manually.
The script does not replace an existing remote branch.

### Recover from an error

The script stops at the first error. It does not process later release branches. If it has
created a worktree, it prints its path and keeps it for recovery. Earlier pushes and PRs stay
in place. Inspect the worktree before you run the script again:

```powershell
git -C "<printed worktree path>" status
```

For a conflict, edit the files in that worktree, stage the changes, and use
`git -C "<printed worktree path>" cherry-pick --continue`. For a rebase merge, the script prints
the source commits in order. Apply each remaining commit with `cherry-pick -x` after you finish
the current commit. Review the log to avoid applying a commit twice.

To finish manually, push `HEAD` from that worktree to the printed backport branch. Do not push
to the release branch. Use `gh pr create --repo microsoft/XBOX-GDK-dotnet --base release/<YYMM>
--head <backport branch>` to open the PR. Include the source PR link and merge commit ID in its
body, in this form, so that later runs can identify it:

```text
Backport of https://github.com/microsoft/XBOX-GDK-dotnet/pull/123
Source merge: <full source merge commit SHA>
```

To abandon an active cherry-pick, use `git -C "<printed worktree path>" cherry-pick --abort`.
Before cleanup, keep any work that you need on a named branch or push it. Then remove only
that worktree with `git worktree remove "<printed worktree path>"`. Do not use `--force` to
discard unresolved changes.

Backport bug fixes, and features that the older GDK supports. Do not backport a feature that
needs a newer GDK. Do not assume that a change applies without edits. Generate the PlayFab
projection and [`api/`](api/) again on the release branch; do not copy them from `main`.
Review each backport and run that branch's CI before merge.

## Versions and tags

Package versions use `<GDK YYMM>.<GDK update>.<project patch>`. Set the project patch to `0` when
the GDK update changes. For example: `2604.4.0`, `2604.4.1`, then `2604.5.0`.

Set `VersionPrefix` in `Directory.Build.props`. Its major number must match the JSON `family`,
and its minor number must match the last two digits of the JSON `edition` as a number.
Update the package version in the README supported-versions table in the same change.

Tag each release as `v<version>`. Keep the existing `09-28-Initial-Release` tag unchanged. Record
breaking changes in `CHANGELOG.md`.

## Report a problem

In a bug report, include the GDK.Net version, the branch, the .NET runtime, and the GDK edition. The
branch identifies the GDK family that you use.
