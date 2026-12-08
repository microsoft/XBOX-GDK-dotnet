using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace GDK.Net.Tests;

public sealed class BackportTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "GdkBackportTests-" + Guid.NewGuid().ToString("N"));
    private string Repo => Path.Combine(_directory, "repo");
    private string Remote => Path.Combine(_directory, "remote.git");
    private string State => Path.Combine(_directory, "state.json");
    private string Log => Path.Combine(_directory, "commands.log");
    private string _merge = "";
    private string _head = "";
    private string[] _commits = [];

    [Theory]
    [InlineData("merge", 1)]
    [InlineData("squash", 1)]
    [InlineData("rebase", 2)]
    [InlineData("single", 1)]
    public async Task BackportsAllMergeMethodsAndRerunDoesNotDuplicatePrs(string method, int expectedCommits)
    {
        await CreateFixture(method);
        File.WriteAllText(Path.Combine(Repo, "dirty.txt"), "keep staged");
        await Git("add", "dirty.txt");
        File.AppendAllText(Path.Combine(Repo, "file.txt"), "keep unstaged\n");
        File.WriteAllText(Path.Combine(Repo, "untracked.txt"), "keep untracked");
        string before = await Git("status", "--porcelain=v1");
        string branch = await Git("symbolic-ref", "HEAD");
        var first = await RunScript();
        Assert.True(first.ExitCode == 0, first.Output);
        foreach (string family in new[] { "2604", "2510" })
        {
            string backport = "backport/pr-42-to-release-" + family;
            string count = await Git("--git-dir=" + Remote, "rev-list", "--count", $"release/{family}..{backport}");
            Assert.Equal(expectedCommits.ToString(), count.Trim());
            string message = await Git("--git-dir=" + Remote, "log", "--format=%B", $"release/{family}..{backport}");
            Assert.Contains("(cherry picked from commit ", message);
            Assert.Contains(method == "rebase" ? (await Git("rev-parse", $"{_merge}~1")).Trim() : _merge, message);
            Assert.Equal("fix one", (await Git("--git-dir=" + Remote, "show", $"{backport}:file.txt")).Trim());
            Assert.DoesNotContain("main.txt", await Git("--git-dir=" + Remote, "ls-tree", "--name-only", backport));
        }
        Assert.Equal(before, await Git("status", "--porcelain=v1"));
        Assert.Equal(branch, await Git("symbolic-ref", "HEAD"));
        var second = await RunScript();
        Assert.True(second.ExitCode == 0, second.Output);
        Assert.Contains("Backport already exists", second.Output);
        Assert.Equal(2, File.ReadAllLines(Log).Count(line => line == "create"));
        Assert.Single((await Git("worktree", "list", "--porcelain")).Split('\n'), line => line.StartsWith("worktree ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EmptyBranchListDoesNotCallGitOrGh()
    {
        await CreateFixture("squash");
        File.WriteAllText(Path.Combine(Repo, ".github", "release-branches.json"), "[]");
        var result = await RunScript();
        Assert.True(result.ExitCode == 0, result.Output);
        Assert.Contains("No live release branches exist", result.Output);
        Assert.False(File.Exists(Log));
    }

    [Theory]
    [InlineData("unmerged", "must belong")]
    [InlineData("wrong-repo", "must belong")]
    [InlineData("wrong-base", "must belong")]
    [InlineData("bad-sha", "Invalid commit SHA")]
    [InlineData("bad-branch", "Invalid live release branch")]
    [InlineData("gh-failure", "failed (exit code 9)")]
    public async Task RejectsInvalidSourceOrBranchBeforeCreatingWorktree(string defect, string expected)
    {
        await CreateFixture("squash", defect);
        if (defect == "bad-branch")
            File.WriteAllText(Path.Combine(Repo, ".github", "release-branches.json"), "[\"release/2604;bad\"]");
        var result = await RunScript();
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(expected, result.Output);
        Assert.DoesNotContain("create", File.Exists(Log) ? File.ReadAllText(Log) : "");
        Assert.Single((await Git("worktree", "list", "--porcelain")).Split('\n'), line => line.StartsWith("worktree ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConflictStopsBeforeNextBranchAndKeepsRecoveryState()
    {
        await CreateFixture("merge", "conflict");
        string before = await Git("status", "--porcelain=v1");
        var result = await RunScript();
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Recovery worktree:", result.Output);
        string worktree = RecoveryPath(result.Output);
        Assert.True(Directory.Exists(worktree));
        Assert.NotEmpty(await RunGit(worktree, "rev-parse", "--verify", "CHERRY_PICK_HEAD"));
        Assert.Equal(before, await Git("status", "--porcelain=v1"));
        Assert.DoesNotContain("create", File.ReadAllText(Log));
        Assert.Empty((await Git("--git-dir=" + Remote, "for-each-ref", "--format=%(refname)", "refs/heads/backport/")).Trim());
    }

    [Fact]
    public async Task FailedPrCreationCanReusePushedBranchWithoutAnotherPush()
    {
        await CreateFixture("squash", "create-failure");
        var first = await RunScript();
        Assert.NotEqual(0, first.ExitCode);
        Assert.Contains("Recovery worktree:", first.Output);
        using (JsonDocument state = JsonDocument.Parse(File.ReadAllText(State)))
        {
            File.WriteAllText(State, state.RootElement.GetRawText().Replace("\"create-failure\"", "\"none\"", StringComparison.Ordinal));
        }
        var second = await RunScript();
        Assert.True(second.ExitCode == 0, second.Output);
        Assert.Contains("Using existing remote branch", second.Output);
        Assert.Equal(2, File.ReadAllLines(Log).Count(line => line.Contains(" push ", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("closed", "closed without merging", false)]
    [InlineData("merged", "Backport already exists", true)]
    [InlineData("unrelated", "unrelated PR", false)]
    public async Task RerunChecksPriorPrStateAndIdentity(string stateChange, string expected, bool success)
    {
        await CreateFixture("merge");
        var first = await RunScript();
        Assert.True(first.ExitCode == 0, first.Output);
        JsonNode state = JsonNode.Parse(File.ReadAllText(State))!;
        JsonNode prior = state["prs"]![0]!;
        if (stateChange == "unrelated") prior["body"] = "Not this backport";
        else
        {
            prior["state"] = "closed";
            if (stateChange == "merged") prior["merged_at"] = "2026-12-07T00:00:00Z";
        }
        File.WriteAllText(State, state.ToJsonString());
        var second = await RunScript();
        Assert.True(success == (second.ExitCode == 0), second.Output);
        Assert.Contains(expected, second.Output);
        Assert.Equal(2, File.ReadAllLines(Log).Count(line => line == "create"));
    }

    [Fact]
    public async Task UnrelatedRemoteBranchIsNotOverwritten()
    {
        await CreateFixture("merge");
        await Git("push", "origin", "main~1:refs/heads/backport/pr-42-to-release-2604");
        var result = await RunScript();
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Missing source provenance", result.Output);
        Assert.DoesNotContain("create", File.ReadAllText(Log));
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("42;bad")]
    [InlineData("9999999999")]
    public async Task InvalidPrNumberIsRejectedBeforeCommands(string number)
    {
        await CreateFixture("merge");
        var result = await RunScript(number);
        Assert.NotEqual(0, result.ExitCode);
        Assert.False(File.Exists(Log));
    }

    private async Task CreateFixture(string method, string defect = "none")
    {
        Directory.CreateDirectory(Path.Combine(Repo, "eng"));
        Directory.CreateDirectory(Path.Combine(Repo, ".github"));
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "GDK.Net.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        File.Copy(Path.Combine(root.FullName, "eng", "backport.ps1"), Path.Combine(Repo, "eng", "backport.ps1"));
        File.WriteAllText(Path.Combine(Repo, ".github", "release-branches.json"), "[\"release/2604\",\"release/2510\"]");
        await Git("init", "--initial-branch=main");
        await Git("config", "user.name", "Backport Tests");
        await Git("config", "user.email", "backport-tests@example.invalid");
        await Git("config", "commit.gpgsign", "false");
        await Git("config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(Repo, "file.txt"), "original\n");
        await Git("add", ".");
        await Git("commit", "-m", "Initial");
        await Git("branch", "release/2604");
        await Git("branch", "release/2510");
        if (defect == "conflict")
        {
            await Git("checkout", "release/2604");
            File.WriteAllText(Path.Combine(Repo, "file.txt"), "release change\n");
            await Git("commit", "-am", "Conflicting release change");
            await Git("checkout", "main");
        }
        await Git("checkout", "-b", "feature");
        File.WriteAllText(Path.Combine(Repo, "file.txt"), "fix one\n");
        await Git("commit", "-am", "First fix");
        string first = (await Git("rev-parse", "HEAD")).Trim();
        if (method != "single")
        {
            File.WriteAllText(Path.Combine(Repo, "second.txt"), "fix two\n");
            await Git("add", ".");
            await Git("commit", "-m", "Second fix");
        }
        _head = (await Git("rev-parse", "HEAD")).Trim();
        _commits = method == "single" ? [first] : [first, _head];
        await Git("checkout", "main");
        // Change the parent so a rebase must produce new commit IDs.
        File.WriteAllText(Path.Combine(Repo, "main.txt"), "unrelated main change\n");
        await Git("add", ".");
        await Git("commit", "-m", "Main advance");
        if (method == "merge") await Git("merge", "--no-ff", "feature", "-m", "Merge PR");
        else if (method is "squash" or "single")
        {
            await Git("merge", "--squash", "feature");
            await Git("commit", "-m", "Squash PR");
        }
        else await Git("cherry-pick", first, _head);
        _merge = (await Git("rev-parse", "HEAD")).Trim();
        await Git("init", "--bare", Remote);
        await Git("remote", "add", "origin", Remote);
        await Git("push", "origin", "main", "release/2604", "release/2510", $"{_head}:refs/pull/42/head");
        File.WriteAllText(State, JsonSerializer.Serialize(new
        {
            defect,
            pr = new
            {
                number = 42, merged = defect != "unmerged", commits = _commits.Length,
                merge_commit_sha = defect == "bad-sha" ? "--bad" : _merge,
                @base = new { @ref = defect == "wrong-base" ? "other" : "main",
                    repo = new { full_name = defect == "wrong-repo" ? "other/repo" : "microsoft/XBOX-GDK-dotnet" } },
                head = new { sha = _head }
            },
            commits = _commits.Select(sha => new { sha }).ToArray(),
            prs = Array.Empty<object>()
        }));
        File.WriteAllText(Path.Combine(_directory, "run.ps1"), Wrapper);
    }

    private async Task<(int ExitCode, string Output)> RunScript(string number = "42") =>
        await Run("pwsh", _directory, "-NoProfile", "-File", Path.Combine(_directory, "run.ps1"), Repo, State, Log, number);

    private async Task<string> Git(params string[] args) => await RunGit(Repo, args);

    private static async Task<string> RunGit(string directory, params string[] args)
    {
        var result = await Run("git", directory, args);
        Assert.True(result.ExitCode == 0, result.Output);
        return result.Output;
    }

    private static async Task<(int ExitCode, string Output)> Run(string command, string directory, params string[] args)
    {
        var start = new ProcessStartInfo(command) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        using Process process = Process.Start(start)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout + await stderr);
    }

    private static string RecoveryPath(string output) =>
        output.Split('\n').First(line => line.Contains("Recovery worktree:", StringComparison.Ordinal))
            .Split("Recovery worktree:", StringSplitOptions.None)[1].Trim();

    public void Dispose()
    {
        if (!Directory.Exists(Repo)) return;
        // Remove only the worktrees created by this disposable fixture.
        var result = Run("git", Repo, "worktree", "list", "--porcelain").GetAwaiter().GetResult();
        foreach (string line in result.Output.Split('\n').Where(line => line.StartsWith("worktree ", StringComparison.Ordinal)))
        {
            string path = line["worktree ".Length..].Trim();
            if (!string.Equals(Path.GetFullPath(path), Path.GetFullPath(Repo), StringComparison.OrdinalIgnoreCase))
                Run("git", Repo, "worktree", "remove", "--force", path).GetAwaiter().GetResult();
        }
        foreach (string file in Directory.EnumerateFiles(_directory, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_directory, recursive: true);
    }

    private const string Wrapper = """
        param($Repo, $StatePath, $LogPath, $Number)
        $ErrorActionPreference = 'Stop'
        $PSStyle.OutputRendering = 'PlainText'
        $realGit = (Get-Command git -CommandType Application | Select-Object -First 1).Source
        function global:git {
            Add-Content -LiteralPath $LogPath -Value ("git " + ($args -join ' '))
            if ($args -contains 'get-url') {
                $global:LASTEXITCODE = 0
                return 'https://github.com/microsoft/XBOX-GDK-dotnet.git'
            }
            if ($args -contains 'patch-id') { $input | & $realGit @args }
            else { & $realGit @args }
            $global:LASTEXITCODE = $LASTEXITCODE
        }
        function global:gh {
            $state = Get-Content -LiteralPath $StatePath -Raw | ConvertFrom-Json
            $global:LASTEXITCODE = 0
            if ($state.defect -eq 'gh-failure') { $global:LASTEXITCODE = 9; return }
            if ($args[0] -eq 'api') {
                if ($args[[Array]::IndexOf($args, '--hostname') + 1] -cne 'github.com') { throw 'Wrong API host' }
                $endpoint = $args[-1]
                if ($endpoint -match '/commits\?') {
                    return ConvertTo-Json -InputObject @(,$state.commits) -Depth 10 -Compress
                }
                if ($endpoint -match '/pulls\?') {
                    $family = if ($endpoint -match 'release-2604') { '2604' } else { '2510' }
                    $matches = @($state.prs | Where-Object { $_.base.ref -eq "release/$family" })
                    return ConvertTo-Json -InputObject @(,$matches) -Depth 10 -Compress
                }
                return $state.pr | ConvertTo-Json -Depth 10 -Compress
            }
            if ($args[0] -ne 'pr' -or $args[1] -ne 'create') { throw 'Unexpected gh command' }
            if ($args[[Array]::IndexOf($args, '--repo') + 1] -cne 'https://github.com/microsoft/XBOX-GDK-dotnet') { throw 'Wrong PR repository' }
            if ($state.defect -eq 'create-failure') { $global:LASTEXITCODE = 8; return }
            Add-Content -LiteralPath $LogPath -Value 'create'
            $head = $args[[Array]::IndexOf($args, '--head') + 1]
            $base = $args[[Array]::IndexOf($args, '--base') + 1]
            $body = $args[[Array]::IndexOf($args, '--body') + 1]
            $url = 'https://github.com/microsoft/XBOX-GDK-dotnet/pull/100'
            $state.prs += [pscustomobject]@{
                head = @{ ref = $head; repo = @{ full_name = 'microsoft/XBOX-GDK-dotnet' } }
                base = @{ ref = $base; repo = @{ full_name = 'microsoft/XBOX-GDK-dotnet' } }
                state = 'open'; merged_at = $null; body = $body; html_url = $url
            }
            $state | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $StatePath
            return $url
        }
        & (Join-Path $Repo 'eng\backport.ps1') -PullRequest $Number
        """;
}
