[CmdletBinding()]
param(
    [string]$Root = "",
    [switch]$Staged,
    [string]$CommitMsgFile,
    [switch]$SkipGit,
    [switch]$NoBuild,
    [string[]]$Only
)

$ErrorActionPreference = "Stop"
if (-not $Root) { $Root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path }

$ExpectedAuthor = "expDARE"
$ExpectedEmail = "5340947+ExtraPotions@users.noreply.github.com"
$ExpectedIdentity = "$ExpectedAuthor <$ExpectedEmail>"

function Strip-CsComments([string]$Text) {
    $noBlock = [regex]::Replace($Text, '/\*[\s\S]*?\*/', '')
    return [regex]::Replace($noBlock, '//[^\r\n]*', '')
}

function Test-CommitMessageText([string]$Message) {
    $errors = New-Object System.Collections.Generic.List[string]
    if ([string]::IsNullOrWhiteSpace($Message)) {
        $errors.Add("Commit message is empty.")
        return $errors
    }

    $lines = $Message -split "`r?`n"
    foreach ($line in $lines) {
        if ($line -match '^\s*#') { continue }
        if ($line -match '(?i)^\s*Co-Authored-By\s*:') {
            $errors.Add("Forbidden co-author trailer: $line")
        }
        if ($line -match '(?i)^\s*Signed-off-by\s*:\s*(.+?)\s*$') {
            $signer = $Matches[1]
            if ($signer -ne $ExpectedIdentity) {
                $errors.Add("Forbidden third-party Signed-off-by trailer: $line")
            }
        }
        if ($line -match '(?i)(Generated\s+(by|with)\b|\bAssisted\s+by\b|\bAuthored\s+by\b.*bot\b)') {
            $errors.Add("Forbidden automated attribution line: $line")
        }
        if ($line -match '(?i)\b[\w.+-]+@users\.noreply\.github\.com\b') {
            foreach ($m in [regex]::Matches($line, '(?i)\b[\w.+-]+@users\.noreply\.github\.com\b')) {
                if ($m.Value -ne $ExpectedEmail) {
                    $errors.Add("Unexpected noreply identity in commit message: $($m.Value)")
                }
            }
        }
        if ($line -match '(?i)\bnoreply@(anthropic|openai|github|google|x)\.com\b') {
            $errors.Add("Forbidden automated email in commit message: $line")
        }
    }
    return $errors
}

if ($CommitMsgFile) {
    if (-not (Test-Path -LiteralPath $CommitMsgFile)) {
        Write-Error "Commit message file not found: $CommitMsgFile"
        exit 1
    }
    $msg = Get-Content -LiteralPath $CommitMsgFile -Raw
    $msgErrors = Test-CommitMessageText $msg
    if ($msgErrors.Count -gt 0) {
        foreach ($e in $msgErrors) { Write-Host "[FAIL] commit-msg: $e" -ForegroundColor Red }
        exit 1
    }
    Write-Host "[PASS] commit-msg" -ForegroundColor Green
    exit 0
}

$Root = (Resolve-Path -LiteralPath $Root).Path
$script:Failures = New-Object System.Collections.Generic.List[string]
$script:Passed = New-Object System.Collections.Generic.List[string]

function Run-Check([string]$Name, [scriptblock]$Body) {
    if ($Only -and ($Only -notcontains $Name)) { return }
    try {
        $errs = & $Body
        $errList = @()
        if ($null -ne $errs) {
            foreach ($item in @($errs)) {
                if (-not [string]::IsNullOrWhiteSpace([string]$item)) {
                    $errList += [string]$item
                }
            }
        }
        if ($errList.Count -gt 0) {
            foreach ($e in $errList) {
                $msg = "${Name}: $e"
                $script:Failures.Add($msg)
                Write-Host "[FAIL] $msg" -ForegroundColor Red
            }
        } else {
            $script:Passed.Add($Name)
            Write-Host "[PASS] $Name" -ForegroundColor Green
        }
    } catch {
        $msg = "${Name}: $($_.Exception.Message)"
        $script:Failures.Add($msg)
        Write-Host "[FAIL] $msg" -ForegroundColor Red
    }
}

function Get-RepoTrackedFiles {
    if ($SkipGit -or -not (Test-Path -LiteralPath (Join-Path $Root ".git"))) {
        return Get-ChildItem -LiteralPath $Root -Recurse -File -Force |
            Where-Object { $_.FullName -notmatch '[\\/](\.git|bin|obj|publish)[\\/]' } |
            ForEach-Object { $_.FullName.Substring($Root.Length + 1).Replace('\', '/') }
    }
    $files = New-Object System.Collections.Generic.HashSet[string] ([System.StringComparer]::OrdinalIgnoreCase)
    $tracked = & git -C $Root ls-files 2>$null
    if ($LASTEXITCODE -eq 0) {
        foreach ($f in @($tracked)) { if ($f) { [void]$files.Add($f.Replace('\', '/')) } }
    }
    if ($Staged) {
        $stagedList = & git -C $Root diff --cached --name-only --diff-filter=ACMR 2>$null
        if ($LASTEXITCODE -eq 0) {
            foreach ($f in @($stagedList)) { if ($f) { [void]$files.Add($f.Replace('\', '/')) } }
        }
    }
    return @($files)
}

# 1. Project identity, Native AOT metadata, and MIT license
Run-Check "identity-and-metadata" {
    $errs = @()
    $csprojPath = Join-Path $Root "BarTab.csproj"
    if (-not (Test-Path -LiteralPath $csprojPath)) { return @("Missing BarTab.csproj") }
    $csproj = Get-Content -LiteralPath $csprojPath -Raw
    if ($csproj -notmatch '<Authors>\s*expDARE\s*</Authors>') { $errs += "BarTab.csproj <Authors> must be expDARE" }
    if ($csproj -notmatch '<Company>\s*ExtraPotions\s*</Company>') { $errs += "BarTab.csproj <Company> must be ExtraPotions" }
    if ($csproj -notmatch '<PublishAot>\s*true\s*</PublishAot>') { $errs += "BarTab.csproj <PublishAot> must be true" }
    if ($csproj -notmatch '<DebugType>\s*none\s*</DebugType>') { $errs += "BarTab.csproj <DebugType> must be none" }
    if ($csproj -match '<UseWindowsForms>\s*true\s*</UseWindowsForms>') { $errs += "BarTab.csproj must not enable UseWindowsForms" }
    if ($csproj -match '<UseWPF>\s*true\s*</UseWPF>') { $errs += "BarTab.csproj must not enable UseWPF" }

    $licensePath = Join-Path $Root "LICENSE"
    if (-not (Test-Path -LiteralPath $licensePath)) { $errs += "Missing LICENSE" }
    else {
        $lic = Get-Content -LiteralPath $licensePath -Raw
        if ($lic -notmatch 'MIT License') { $errs += "LICENSE must be MIT License" }
        if ($lic -notmatch 'expDARE') { $errs += "LICENSE copyright must name expDARE" }
    }
    return $errs
}

# 2. Forbidden tracked or staged files
Run-Check "forbidden-files" {
    $errs = @()
    $patterns = @(
        '(?i)(^|/)(HANDOFF|RECEIPT)\.md$',
        '(?i)(^|/)(bin|obj|publish)/',
        '(?i)(^|/)\.env(\.|$)',
        '(?i)\.(pem|key|pfx|p12|snk)$',
        '(?i)(^|/)Recovery\.txt$',
        '(?i)(^|/).*(secret|credential|password|token)\.(txt|json|yml|yaml|env|ini|cfg)$'
    )
    foreach ($rel in (Get-RepoTrackedFiles)) {
        foreach ($pat in $patterns) {
            if ($rel -match $pat) {
                $errs += "Forbidden tracked/staged file: $rel"
                break
            }
        }
    }
    return $errs
}

# 3. Local path leak and attribution hygiene across tracked text files
Run-Check "attribution-and-hygiene" {
    $errs = @()
    $textExt = @('.cs', '.csproj', '.manifest', '.md', '.yml', '.yaml', '.json', '.txt', '.ps1', '.sh', '.svg')
    $selfScripts = @('scripts/check.ps1', '.githooks/pre-commit', '.githooks/commit-msg', '.githooks/pre-push')

    foreach ($rel in (Get-RepoTrackedFiles)) {
        $full = Join-Path $Root ($rel.Replace('/', '\'))
        if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { continue }
        $ext = [System.IO.Path]::GetExtension($rel).ToLowerInvariant()
        $isHook = $rel.StartsWith(".githooks/")
        if (-not ($isHook -or $rel -eq "LICENSE" -or $rel -eq ".gitignore" -or $rel -eq ".gitattributes" -or ($textExt -contains $ext))) {
            continue
        }
        $content = Get-Content -LiteralPath $full -Raw
        if ($null -eq $content) { continue }

        if ($selfScripts -notcontains $rel) {
            if ($content -match '(?i)[a-z]:\\Users\\') {
                $errs += "Local Windows user path found in $rel"
            }
            if ($content -match '(?i)/Users/[A-Za-z0-9._-]+/') {
                $errs += "Local macOS user path found in $rel"
            }
            if ($content -match '(?im)^\s*(Co-Authored-By\s*:|Generated\s+(by|with)\b)') {
                $errs += "Forbidden attribution line found in $rel"
            }
        } else {
            if ($content -match '(?i)[a-z]:\\Users\\[A-Za-z0-9._-]+\\') {
                $errs += "Concrete local user path found in $rel"
            }
        }
    }
    return $errs
}

# 4. Manifest least-privilege and no WinForms/WPF
Run-Check "manifest-and-win32" {
    $errs = @()
    $manifestPath = Join-Path $Root "app.manifest"
    if (-not (Test-Path -LiteralPath $manifestPath)) { return @("Missing app.manifest") }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw
    if ($manifest -notmatch 'level="asInvoker"') { $errs += 'app.manifest must set level="asInvoker"' }
    if ($manifest -notmatch 'uiAccess="false"') { $errs += 'app.manifest must set uiAccess="false"' }
    if ($manifest -match 'requireAdministrator|highestAvailable') { $errs += "app.manifest must never request elevation" }

    $srcDir = Join-Path $Root "src"
    if (Test-Path -LiteralPath $srcDir) {
        foreach ($f in (Get-ChildItem -LiteralPath $srcDir -Filter "*.cs" -Recurse -File)) {
            $code = Strip-CsComments (Get-Content -LiteralPath $f.FullName -Raw)
            if ($code -match '\bSystem\.Windows\.(Forms|Presentation|Controls)\b') {
                $errs += "$($f.Name) references forbidden WinForms/WPF namespace"
            }
        }
    }
    return $errs
}

# 5. UI rules: never use menu checkboxes
Run-Check "ui-rules" {
    $errs = @()
    $srcDir = Join-Path $Root "src"
    if (Test-Path -LiteralPath $srcDir) {
        foreach ($f in (Get-ChildItem -LiteralPath $srcDir -Filter "*.cs" -Recurse -File)) {
            $code = Strip-CsComments (Get-Content -LiteralPath $f.FullName -Raw)
            if ($code -match '\b(MF_CHECKED|CheckMenuItem)\b') {
                $errs += "$($f.Name) uses menu checkbox API (use On/Off labels or CheckMenuRadioItem)"
            }
        }
    }
    return $errs
}

# 6. Read-only Cursor SQLite & privacy invariants
Run-Check "read-only-and-privacy" {
    $errs = @()
    $cursorPath = Join-Path $Root "src\Providers\CursorProvider.cs"
    if (Test-Path -LiteralPath $cursorPath) {
        $code = Strip-CsComments (Get-Content -LiteralPath $cursorPath -Raw)
        if ($code -notmatch 'SQLITE_OPEN_READONLY') { $errs += "CursorProvider.cs must open SQLite read-only" }
        if ($code -notmatch 'mode=ro') { $errs += "CursorProvider.cs must include mode=ro URI parameter" }
        if ($code -notmatch 'ZeroMemory') { $errs += "CursorProvider.cs must wipe decrypted key/plaintext buffers" }
    } else { $errs += "Missing src/Providers/CursorProvider.cs" }

    $t3Path = Join-Path $Root "src\Providers\T3CodeProvider.cs"
    if (Test-Path -LiteralPath $t3Path) {
        $code = Strip-CsComments (Get-Content -LiteralPath $t3Path -Raw)
        if ($code -match 'Program\.Log\([^)]*token') { $errs += "T3CodeProvider.cs must never log token" }
    }

    $keyStorePath = Join-Path $Root "src\KeyStore.cs"
    if (Test-Path -LiteralPath $keyStorePath) {
        $code = Strip-CsComments (Get-Content -LiteralPath $keyStorePath -Raw)
        if ($code -notmatch 'CryptProtectData' -or $code -notmatch 'ZeroMemory') {
            $errs += "KeyStore.cs must encrypt API keys with DPAPI and zero plaintext buffers"
        }
    } else { $errs += "Missing src/KeyStore.cs" }
    return $errs
}

# 7. GitHub Actions workflow hardening
Run-Check "workflow-hardening" {
    $errs = @()
    $wfPath = Join-Path $Root ".github\workflows\build.yml"
    if (-not (Test-Path -LiteralPath $wfPath)) { return @("Missing .github/workflows/build.yml") }
    $wf = Get-Content -LiteralPath $wfPath -Raw
    if ($wf -notmatch '(?m)^\s*contents:\s*read\s*$') { $errs += "build.yml must set permissions: contents: read" }
    if ($wf -notmatch '(?m)^\s*persist-credentials:\s*false\s*$') { $errs += "build.yml checkout must set persist-credentials: false" }
    foreach ($m in [regex]::Matches($wf, '(?m)^\s*(?:-\s*)?uses:\s*([^\s#]+)')) {
        $ref = $m.Groups[1].Value.Trim('"', "'")
        if ($ref -notmatch '^actions/[A-Za-z0-9_.-]+@[0-9a-f]{40}$') {
            $errs += "Workflow action must be SHA-pinned and allowlisted: $ref"
        }
    }
    return $errs
}

# 8. Threading safety: TaskbarLocator.Locate must only run inside ScanAnchors()
Run-Check "threading-safety" {
    $errs = @()
    $ctrlPath = Join-Path $Root "src\Controller.cs"
    if (-not (Test-Path -LiteralPath $ctrlPath)) { return @("Missing src/Controller.cs") }
    $code = Strip-CsComments (Get-Content -LiteralPath $ctrlPath -Raw)

    $scanIdx = $code.IndexOf("private void ScanAnchors()")
    if ($scanIdx -lt 0) {
        $errs += "Controller.cs missing background ScanAnchors() method"
    } else {
        $braceStart = $code.IndexOf('{', $scanIdx)
        $depth = 0
        $scanEnd = $code.Length
        for ($i = $braceStart; $i -lt $code.Length; $i++) {
            if ($code[$i] -eq '{') { $depth++ }
            elseif ($code[$i] -eq '}') {
                $depth--
                if ($depth -eq 0) { $scanEnd = $i + 1; break }
            }
        }
        $outside = $code.Substring(0, $scanIdx) + $code.Substring($scanEnd)
        if ($outside -match '\bTaskbarLocator\.Locate\b') {
            $errs += "Controller.cs calls TaskbarLocator.Locate outside ScanAnchors()"
        }
    }
    return $errs
}

# 9. Git config identity and HEAD commit provenance
if (-not $SkipGit) {
    Run-Check "git-identity-and-head" {
        $errs = @()
        if (-not (Test-Path -LiteralPath (Join-Path $Root ".git"))) {
            return @("Not a git repository: $Root")
        }
        # The owner's identity is required on the owner's PCs (they carry the shared hooks) and in this repo's own CI.
        # A contributor's clone keeps the contributor's identity.
        $ownerPc = Test-Path -LiteralPath (Join-Path $HOME ".agents\hooks")
        if ($ownerPc) {
            $userName = (& git -C $Root config user.name 2>$null | Out-String).Trim()
            $userEmail = (& git -C $Root config user.email 2>$null | Out-String).Trim()
            if ($userName -ne $ExpectedAuthor) { $errs += "git user.name is '$userName' (expected '$ExpectedAuthor')" }
            if ($userEmail -ne $ExpectedEmail) { $errs += "git user.email is '$userEmail' (expected '$ExpectedEmail')" }
        }

        $localHooksPath = (& git -C $Root config --local --get core.hooksPath 2>$null | Out-String).Trim()
        if ($localHooksPath) {
            $errs += "repo-local core.hooksPath is set ('$localHooksPath'); leave it unset so global hooks dispatch .githooks/ and .git/hooks/"
        }

        $prevEap = $ErrorActionPreference
        $ErrorActionPreference = "Continue"
        $null = & git -C $Root rev-parse --verify --quiet HEAD 2>$null
        $hasHead = ($LASTEXITCODE -eq 0)
        $ErrorActionPreference = $prevEap
        if ($hasHead) {
            if ($ownerPc -or $env:GITHUB_REPOSITORY -eq "ExtraPotions/Bar-Tab") {
                $authorId = (& git -C $Root show -s --format='%an <%ae>' HEAD 2>$null | Out-String).Trim()
                $committerId = (& git -C $Root show -s --format='%cn <%ce>' HEAD 2>$null | Out-String).Trim()
                if ($authorId -ne $ExpectedIdentity) { $errs += "HEAD author is '$authorId' (expected '$ExpectedIdentity')" }
                # GitHub itself commits a merge that the owner makes on the website.
                if ($committerId -notin $ExpectedIdentity, "GitHub <noreply@github.com>") { $errs += "HEAD committer is '$committerId' (expected '$ExpectedIdentity')" }
            }
            $headMsg = (& git -C $Root show -s --format='%B' HEAD 2>$null | Out-String)
            foreach ($e in (Test-CommitMessageText $headMsg)) { $errs += "HEAD message: $e" }
        }
        return $errs
    }
}

# 10. Clean Release build and unit tests
if (-not $NoBuild) {
    Run-Check "build" {
        $csprojPath = Join-Path $Root "BarTab.csproj"
        $assetsPath = Join-Path $Root "obj\project.assets.json"
        $argsList = @("build", $csprojPath, "-c", "Release", "-nologo")
        if (Test-Path -LiteralPath $assetsPath) { $argsList += "--no-restore" }
        $out = & dotnet @argsList 2>&1
        if ($LASTEXITCODE -ne 0) {
            return @("dotnet build failed:`n" + (($out | Out-String).Trim()))
        }
        return @()
    }

    $testProj = Join-Path $Root "tests\BarTab.Tests\BarTab.Tests.csproj"
    if (Test-Path -LiteralPath $testProj) {
        Run-Check "unit-tests" {
            $out = & dotnet run --project $testProj -c Release -nologo 2>&1
            if ($LASTEXITCODE -ne 0) {
                return @("unit tests failed:`n" + (($out | Out-String).Trim()))
            }
            return @()
        }
    }
}

Write-Host ""
Write-Host ("Checks complete: {0} passed, {1} failed." -f $script:Passed.Count, $script:Failures.Count)
if ($script:Failures.Count -gt 0) { exit 1 }
exit 0
