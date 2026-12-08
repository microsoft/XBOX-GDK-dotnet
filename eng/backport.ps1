#requires -Version 7.0
<#
.SYNOPSIS
    Opens backport pull requests for a merged main pull request.
.DESCRIPTION
    Reads .github/release-branches.json. Uses git and an authenticated gh CLI.
    All cherry-picks run in a separate worktree. A failed operation keeps that
    worktree for recovery. No release branch is pushed directly.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^[1-9][0-9]{0,9}$')]
    [string] $PullRequest
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repository = 'microsoft/XBOX-GDK-dotnet'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$number = 0
if (-not [int]::TryParse($PullRequest, [ref]$number)) { throw 'PullRequest is too large.' }

function Invoke-Git {
    param([string[]] $Arguments)
    $result = & git -C $root @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "git $($Arguments -join ' ') failed (exit code $LASTEXITCODE)."
    }
    return $result
}

function Invoke-Gh {
    param([string[]] $Arguments)
    $result = & gh @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "gh $($Arguments -join ' ') failed (exit code $LASTEXITCODE)."
    }
    return $result
}

function Assert-Sha {
    param([string] $Sha)
    if ($Sha -cnotmatch '^[0-9a-f]{40}$') {
        throw "Invalid commit SHA '$Sha'."
    }
}

function Get-Parents {
    param([string] $Sha)
    Assert-Sha $Sha
    $line = [string](Invoke-Git @('rev-list', '--parents', '-n', '1', $Sha))
    $parts = @($line.Split(' ', [StringSplitOptions]::RemoveEmptyEntries))
    foreach ($part in $parts) { Assert-Sha $part }
    if ($parts.Count -lt 2 -or $parts[0] -cne $Sha) {
        throw "Cannot read parents for '$Sha'."
    }
    return $parts[1..($parts.Count - 1)]
}

function Get-PatchId {
    param([string] $From, [string] $To)
    Assert-Sha $From
    Assert-Sha $To
    $diff = @(Invoke-Git @('diff', '--no-color', '--no-ext-diff', '--no-textconv', '--binary', $From, $To, '--'))
    $id = $diff | & git -C $root patch-id --stable
    if ($LASTEXITCODE -ne 0) { throw 'git patch-id failed.' }
    if (-not $id) { throw "Cannot identify an empty patch: $From..$To." }
    $patch = ([string]$id).Split(' ')[0]
    Assert-Sha $patch
    return $patch
}

$branches = Get-Content -LiteralPath (Join-Path $root '.github\release-branches.json') -Raw |
    ConvertFrom-Json -NoEnumerate
if ($branches -isnot [Array]) { throw 'release-branches.json must be an array.' }
$seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($branch in $branches) {
    if ($branch -isnot [string] -or $branch -cnotmatch '^release/[0-9]{2}(0[1-9]|1[0-2])$') {
        throw "Invalid live release branch '$branch'. Expected release/<YYMM>."
    }
    if (-not $seen.Add($branch)) { throw "Duplicate live release branch '$branch'." }
}
if ($branches.Count -eq 0) {
    Write-Output 'No live release branches exist. No changes were made.'
    return
}

$origin = [string](Invoke-Git @('remote', 'get-url', 'origin'))
$pushOrigin = [string](Invoke-Git @('remote', 'get-url', '--push', '--all', 'origin'))
$allowedOrigin = '^(https://github\.com/microsoft/XBOX-GDK-dotnet(?:\.git)?|git@github\.com:microsoft/XBOX-GDK-dotnet(?:\.git)?)$'
if ($origin -cnotmatch $allowedOrigin -or $pushOrigin -cnotmatch $allowedOrigin) {
    throw "origin must fetch and push $repository on github.com."
}
$pr = (Invoke-Gh @('api', '--hostname', 'github.com', "repos/$repository/pulls/$number")) -join "`n" | ConvertFrom-Json
if ($pr.number -ne $number -or $pr.base.repo.full_name -cne $repository -or
    $pr.base.ref -cne 'main' -or $pr.merged -ne $true) {
    throw "PR #$number must belong to $repository, be merged, and target main."
}
$merge = [string]$pr.merge_commit_sha
$head = [string]$pr.head.sha
Assert-Sha $merge
Assert-Sha $head
$sourceUrl = "https://github.com/$repository/pull/$number"
$marker = "Backport of $sourceUrl`nSource merge: $merge"
$namespace = 'refs/backport/' + [Guid]::NewGuid().ToString('N')
$worktree = Join-Path ([IO.Path]::GetTempPath()) ('GdkNetBackport-' + [Guid]::NewGuid().ToString('N'))
$created = $false
$currentBranch = ''
try {
    Invoke-Git @('fetch', '--no-tags', '--no-write-fetch-head', 'origin',
        "refs/heads/main:$namespace/main", "refs/pull/$number/head:$namespace/source") | Out-Null
    $fetchedHead = [string](Invoke-Git @('rev-parse', "$namespace/source"))
    if ($fetchedHead -cne $head) { throw 'The source PR head changed. Read the PR again before retrying.' }
    Invoke-Git @('merge-base', '--is-ancestor', $merge, "$namespace/main") | Out-Null
    $parents = @(Get-Parents $merge)
    $picks = @($merge)
    $mainline = @()
    if ($parents.Count -eq 2) {
        if ($parents[1] -cne $head) { throw 'The merge commit does not contain the source PR head.' }
        $mainline = @('-m', '1')
    }
    elseif ($parents.Count -eq 1) {
        $pages = (Invoke-Gh @('api', '--hostname', 'github.com', '--paginate', '--slurp',
            "repos/$repository/pulls/$number/commits?per_page=100")) -join "`n" | ConvertFrom-Json -NoEnumerate
        $commits = @($pages | ForEach-Object { foreach ($commit in $_) { [string]$commit.sha } })
        if ($commits.Count -eq 0 -or $commits[-1] -cne $head -or $commits.Count -ne $pr.commits) {
            throw 'The source PR commit list is incomplete or changed.'
        }
        foreach ($commit in $commits) { Assert-Sha $commit }
        # A rebase has one new commit per source commit; a squash has one combined patch.
        $candidates = @(Invoke-Git @('rev-list', '--first-parent', "--max-count=$($commits.Count)", $merge))
        [Array]::Reverse($candidates)
        $isRebase = $candidates.Count -eq $commits.Count
        for ($i = 0; $isRebase -and $i -lt $commits.Count; $i++) {
            $sourceParents = @(Get-Parents $commits[$i])
            $targetParents = @(Get-Parents $candidates[$i])
            $isRebase = $sourceParents.Count -eq 1 -and $targetParents.Count -eq 1
            if ($isRebase) {
                $isRebase = (Get-PatchId $sourceParents[0] $commits[$i]) -ceq
                    (Get-PatchId $targetParents[0] $candidates[$i])
            }
        }
        if ($isRebase) {
            $picks = $candidates
        }
        else {
            $base = [string](Invoke-Git @('merge-base', $parents[0], $head))
            Assert-Sha $base
            if ((Get-PatchId $base $head) -cne (Get-PatchId $parents[0] $merge)) {
                throw 'Cannot identify a squash or rebase merge safely. Backport this PR manually.'
            }
        }
    }
    else { throw 'Unsupported merge commit parent count.' }

    Write-Output "Source commits (in order): $($picks -join ', ')"
    Invoke-Git @('worktree', 'add', '--detach', $worktree, $merge) | Out-Null
    $created = $true
    foreach ($release in $branches) {
        $currentBranch = "backport/pr-$number-to-" + $release.Replace('/', '-')
        $existing = @((Invoke-Gh @('api', '--hostname', 'github.com', '--paginate', '--slurp',
            "repos/$repository/pulls?state=all&head=microsoft:$currentBranch&base=$release&per_page=100")) -join "`n" |
            ConvertFrom-Json -NoEnumerate | ForEach-Object { foreach ($item in $_) { $item } })
        if ($existing.Count -gt 1) { throw "Multiple PRs exist for '$currentBranch'. Inspect them before retrying." }
        if ($existing.Count -eq 1) {
            $prior = $existing[0]
            if ($prior.head.repo.full_name -cne $repository -or $prior.head.ref -cne $currentBranch -or
                $prior.base.ref -cne $release -or $prior.base.repo.full_name -cne $repository -or
                -not ([string]$prior.body).Replace("`r`n", "`n").Contains($marker)) {
                throw "An unrelated PR uses '$currentBranch'. Inspect it before retrying."
            }
            if ($prior.state -eq 'open' -or $null -ne $prior.merged_at) {
                Write-Output "Backport already exists: $($prior.html_url)"
                continue
            }
            throw "The backport PR for '$release' was closed without merging. Reopen or inspect it before retrying."
        }
        Invoke-Git @('fetch', '--no-tags', '--no-write-fetch-head', 'origin',
            "+refs/heads/${release}:$namespace/release") | Out-Null
        $releaseSha = [string](Invoke-Git @('rev-parse', "$namespace/release"))
        Assert-Sha $releaseSha
        $remote = @(Invoke-Git @('ls-remote', '--heads', 'origin', "refs/heads/$currentBranch"))
        if ($remote.Count -gt 1) { throw "Multiple remote refs match '$currentBranch'." }
        if ($remote.Count -eq 1) {
            $fields = $remote[0] -split '\s+'
            if ($fields.Count -ne 2 -or $fields[1] -cne "refs/heads/$currentBranch") {
                throw 'Unexpected remote branch response.'
            }
            Assert-Sha $fields[0]
            Invoke-Git @('fetch', '--no-tags', '--no-write-fetch-head', 'origin',
                "+refs/heads/${currentBranch}:$namespace/existing") | Out-Null
            $remoteSha = [string](Invoke-Git @('rev-parse', "$namespace/existing"))
            if ($remoteSha -cne $fields[0]) { throw 'The remote backport branch changed. Retry after inspection.' }
            $history = @(Invoke-Git @('rev-list', '--reverse', "$releaseSha..$remoteSha"))
            if ($history.Count -ne $picks.Count) { throw "Unexpected history on '$currentBranch'. Inspect it before retrying." }
            for ($i = 0; $i -lt $history.Count; $i++) {
                Assert-Sha $history[$i]
                $message = (Invoke-Git @('show', '-s', '--format=%B', $history[$i])) -join "`n"
                if (-not $message.Contains("(cherry picked from commit $($picks[$i]))")) {
                    throw "Missing source provenance on '$currentBranch'. Inspect it before retrying."
                }
                $backportParents = @(Get-Parents $history[$i])
                $pickParents = @(Get-Parents $picks[$i])
                if ($backportParents.Count -ne 1 -or
                    (Get-PatchId $backportParents[0] $history[$i]) -cne (Get-PatchId $pickParents[0] $picks[$i])) {
                    throw "Unexpected patch on '$currentBranch'. Inspect it before retrying."
                }
            }
            Write-Output "Using existing remote branch '$currentBranch'."
        }
        else {
            Invoke-Git @('-C', $worktree, 'checkout', '--detach', $releaseSha) | Out-Null
            foreach ($pick in $picks) {
                Invoke-Git (@('-C', $worktree, 'cherry-pick', '-x') + $mainline + @($pick)) | Out-Null
            }
            Invoke-Git @('-C', $worktree, 'push', "--force-with-lease=refs/heads/${currentBranch}:",
                'origin', "HEAD:refs/heads/$currentBranch") | Out-Null
        }
        $body = "$marker`n`nTarget: $release. Check generated files against this branch's pinned GDK before merge."
        Invoke-Gh @('pr', 'create', '--repo', "https://github.com/$repository", '--base', $release, '--head', $currentBranch,
            '--title', "Backport #$number to $release", '--body', $body)
    }
    Invoke-Git @('worktree', 'remove', $worktree) | Out-Null
    $created = $false
}
catch {
    if ($created) {
        Write-Warning "Stopped. Recovery worktree: $worktree"
        Write-Warning "Run: git -C `"$worktree`" status"
        Write-Warning "For a conflict, resolve files, stage them, then run git -C `"$worktree`" cherry-pick --continue; or use cherry-pick --abort."
        Write-Warning "Target branch: $currentBranch. No later release branches were processed."
        Write-Warning 'See docs/branching-and-gdk-support.md for recovery and cleanup. Do not rerun until you inspect this worktree.'
    }
    throw
}
finally {
    $refs = @(Invoke-Git @('for-each-ref', '--format=%(refname)', "$namespace/"))
    foreach ($ref in $refs) {
        if ($ref -cnotmatch "^$namespace/[a-z]+$") { throw "Unexpected temporary ref '$ref'." }
        Invoke-Git @('update-ref', '-d', $ref) | Out-Null
    }
}
