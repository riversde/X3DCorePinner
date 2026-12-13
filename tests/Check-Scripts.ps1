<#
.SYNOPSIS
    Static and functional checks for the repository's PowerShell scripts (runs in CI, pwsh 7).

.DESCRIPTION
    1. Every *.ps1 in the repo parses without errors.
    2. Publish-ToGitHub.ps1 (#31):
       - no '--push' anywhere (gh repo create must not push before the target is checked);
       - every 'git push' is immediately preceded by Assert-PushTarget;
       - Assert-PushTarget accepts github.com/<owner>/<repo> push URLs and rejects any other,
         and the rejection message never contains a credential embedded in the URL.
    The publish script itself is never run: its functions are extracted from the parsed AST and
    exercised against a throw-away local git repository with fake remotes (nothing is pushed).
    Exit code 0 = all checks passed, 1 = at least one failed.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$failed = 0
function Check {
    param([bool]$Ok, [string]$Name)
    if ($Ok) { Write-Host "PASS  $Name" } else { Write-Host "FAIL  $Name" -ForegroundColor Red; $script:failed++ }
}

# ------------------------------------------------------------------ 1. parse every script
$scripts = Get-ChildItem -Path $root -Filter *.ps1 -Recurse -File |
    Where-Object { $_.FullName -notmatch '[\\/](bin|obj|dist)[\\/]' }
foreach ($s in $scripts) {
    $tokens = $null; $errors = $null
    [System.Management.Automation.Language.Parser]::ParseFile($s.FullName, [ref]$tokens, [ref]$errors) | Out-Null
    Check ($errors.Count -eq 0) "parses: $($s.Name)$(if ($errors.Count) { ' - ' + $errors[0].Message })"
}

# ------------------------------------------------------------------ 2. Publish-ToGitHub.ps1
$pubPath = Join-Path $root 'Publish-ToGitHub.ps1'
$pubText = Get-Content -Raw -Path $pubPath
Check (-not ($pubText -match "'--push'")) '#31: no --push in Publish-ToGitHub.ps1 (gh repo create does not push)'

$lines = Get-Content -Path $pubPath
$pushLines = @(for ($i = 0; $i -lt $lines.Count; $i++) { if ($lines[$i] -match "Invoke-Native git @\('push'") { $i } })
Check ($pushLines.Count -ge 2) "#31: found the branch and tag pushes ($($pushLines.Count))"
foreach ($i in $pushLines) {
    $j = $i - 1
    while ($j -ge 0 -and $lines[$j].Trim() -eq '') { $j-- }
    Check ($j -ge 0 -and $lines[$j].Trim() -like 'Assert-PushTarget *') "#31: push on line $($i + 1) is guarded by Assert-PushTarget"
}

# Load only the two functions from the AST (the script body is not executed).
$ast = [System.Management.Automation.Language.Parser]::ParseFile($pubPath, [ref]$null, [ref]$null)
foreach ($fn in @('Format-RedactedUrl', 'Assert-PushTarget')) {
    $def = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $fn }, $true)
    Check ($null -ne $def) "function $fn exists"
    if ($def) { . ([scriptblock]::Create($def.Extent.Text)) }
}

$secret = 'ghp_FAKE0TOKEN0FOR0TEST'
Check ((Format-RedactedUrl "https://user:$secret@github.com/o/r.git") -eq 'https://***@github.com/o/r.git') 'Format-RedactedUrl removes user:token'
Check ((Format-RedactedUrl 'https://github.com/o/r.git') -eq 'https://github.com/o/r.git') 'Format-RedactedUrl leaves a plain URL alone'
Check ((Format-RedactedUrl 'git@github.com:o/r.git') -eq 'git@github.com:o/r.git') 'Format-RedactedUrl leaves an scp-style ssh URL alone'
# Review v1.4 F1: no credential marker may survive in any form.
foreach ($leaky in @("https://$secret@github.com/o/r.git", "https://u:$secret@github.com/o/r.git",
                     "https://github.com/o/r.git?access_token=$secret", "https://github.com/o/r.git#$secret",
                     "https://user@$secret@evil.example/o/r.git", "https://u%3A$secret@github.com/o/r.git",
                     "ssh://git:$secret@github.com/o/r.git", "not a url $secret")) {
    $shown = Format-RedactedUrl $leaky
    Check (-not $shown.Contains($secret)) "F1: no credential in the shown URL: $shown"
}

# Isolate every git call below from the caller's environment and config (review v1.4 B2): an
# inherited GIT_DIR / GIT_WORK_TREE / GIT_CONFIG_* would point "git remote ..." at another
# repository, and a global url.insteadOf would rewrite the URLs under test. Clear every GIT_*
# variable for this process, ignore system/global config, and verify the repository git actually
# resolved is the new temporary one before any remote is changed.
# The caller's GIT_* settings are saved here and put back exactly in the outer finally, so running
# this script with & in a developer's shell leaves that shell's git environment unchanged.
$savedGitEnv = @{}
foreach ($v in @(Get-ChildItem Env: | Where-Object { $_.Name -like 'GIT_*' })) { $savedGitEnv[$v.Name] = $v.Value }
$emptyConfig = $null
$tmp = $null
$pushed = $false
# Everything that changes the environment or creates files happens inside try, so the finally
# restores the caller's state on every path - including an early setup error (review v1.4 R2-F3).
try {
    foreach ($k in @($savedGitEnv.Keys)) { Remove-Item -Path ("Env:" + $k) }
    $env:GIT_CONFIG_NOSYSTEM = '1'
    $emptyConfig = [IO.Path]::GetTempFileName()
    $env:GIT_CONFIG_GLOBAL = $emptyConfig
    $env:GIT_CEILING_DIRECTORIES = [IO.Path]::GetTempPath()

    $tmp = Join-Path ([IO.Path]::GetTempPath()) ("x3d-scriptcheck-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tmp | Out-Null
    Push-Location $tmp
    $pushed = $true
    & git init -q -b main 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "git init failed in $tmp ($LASTEXITCODE)" }
    $resolved = (& git rev-parse --absolute-git-dir 2>$null)
    $expected = (Resolve-Path (Join-Path $tmp '.git')).Path
    if ($LASTEXITCODE -ne 0 -or -not $resolved -or
        [IO.Path]::GetFullPath($resolved.Trim()).TrimEnd('\', '/') -ne [IO.Path]::GetFullPath($expected).TrimEnd('\', '/')) {
        throw "git resolved '$resolved', not the temporary repository '$expected'. Refusing to change any remote."
    }
    Check $true "git calls are isolated to the temporary repository ($expected)"
    function Test-Target {
        param([string]$Url, [string]$PushUrl)
        & git remote remove origin 2>$null | Out-Null
        & git remote add origin $Url | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "git remote add failed ($LASTEXITCODE)" }
        if ($PushUrl) {
            & git remote set-url --push origin $PushUrl | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "git remote set-url --push failed ($LASTEXITCODE)" }
        }
        try { Assert-PushTarget -Owner 'riversde' -Repo 'X3DCorePinner'; return 'ok' }
        catch { return $_.Exception.Message }
    }
    Check ((Test-Target 'https://github.com/riversde/X3DCorePinner.git') -eq 'ok') 'Assert-PushTarget accepts https github.com/<owner>/<repo>.git'
    Check ((Test-Target 'git@github.com:riversde/X3DCorePinner.git') -eq 'ok') 'Assert-PushTarget accepts ssh git@github.com:<owner>/<repo>.git'
    $r = Test-Target 'https://github.com/riversde/X3DCorePinner.git' "https://user:$secret@evil.example/riversde/X3DCorePinner.git"
    Check ($r -ne 'ok') 'Assert-PushTarget rejects a pushurl to another host'
    Check (-not $r.Contains($secret) -and $r.Contains('***@evil.example')) "#31: rejection message redacts the credential: $r"
    Check ((Test-Target 'https://github.com/someoneelse/X3DCorePinner.git') -ne 'ok') 'Assert-PushTarget rejects another owner'
    Check ((Test-Target 'https://github.com/riversde/X3DCorePinner-fork.git') -ne 'ok') 'Assert-PushTarget rejects a different repo name'
}
finally {
    if ($pushed) { Pop-Location }
    if ($tmp) { Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue }
    if ($emptyConfig) { Remove-Item -Force $emptyConfig -ErrorAction SilentlyContinue }
    # Restore the caller's git environment exactly (review v1.4 verify follow-up).
    foreach ($v in @(Get-ChildItem Env: | Where-Object { $_.Name -like 'GIT_*' })) { Remove-Item -Path ("Env:" + $v.Name) }
    foreach ($k in $savedGitEnv.Keys) { Set-Item -Path ("Env:" + $k) -Value $savedGitEnv[$k] }
}

if ($failed -gt 0) { Write-Host "SCRIPT CHECKS FAILED ($failed)" -ForegroundColor Red; exit 1 }
Write-Host 'SCRIPT CHECKS PASSED' -ForegroundColor Green
exit 0
