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

Make and review a fix on `main` first. Then cherry-pick it to each live release branch. Backport bug
fixes, and features that the older GDK supports. Do not backport a feature that needs a newer GDK.

Resolve cherry-pick conflicts on the release branch. Do not assume that a change applies without
edits. Generated files (the PlayFab projection and [`api/`](api/)) must be generated again on the
release branch, not copied from `main`. Run that branch's CI before you merge.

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
