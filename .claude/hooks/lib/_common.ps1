$ErrorActionPreference = 'Stop'
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)

# ── 입출력·경로 ─────────────────────────────────────────────────────────

function Read-HookInput {
    $raw = [Console]::In.ReadToEnd()
    if ([string]::IsNullOrWhiteSpace($raw)) { return $null }
    try { return $raw | ConvertFrom-Json } catch { return $null }
}

function Write-HookOutput {
    param([Parameter(Mandatory)][hashtable]$Data)
    [Console]::Out.Write(($Data | ConvertTo-Json -Compress -Depth 12))
}

# 이 파일의 위치로 정한다 — CLAUDE_PROJECT_DIR 은 세션을 시작한 폴더라 하위 폴더일 수 있고 표기(/, \)도 제각각이다.
function Get-ProjectRoot { return (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path }

function Get-SessionsDir {
    $dir = Join-Path (Get-ProjectRoot) 'docs\sessions'
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    return $dir
}

function Get-StateDir {
    $dir = Join-Path (Get-ProjectRoot) '.claude\state'
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    return $dir
}

# ── 세션 기록 (docs/sessions/YYYY-MM-DD.md) ─────────────────────────────

function Get-TodaySessionFile {
    $date = Get-Date -Format 'yyyy-MM-dd'
    $path = Join-Path (Get-SessionsDir) "$date.md"
    if (-not (Test-Path $path)) {
        try {
            # CreateNew: 그 사이 다른 hook 이 먼저 만들었으면 IOException — 그 파일을 그대로 쓴다.
            $fs = [System.IO.File]::Open($path, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::Read)
            try {
                $bytes = [System.Text.UTF8Encoding]::new($false).GetBytes("# Session log — $date`n`n> 규칙은 [README.md](README.md).`n")
                $fs.Write($bytes, 0, $bytes.Length)
            } finally { $fs.Dispose() }
        } catch [System.IO.IOException] { }
    }
    return $path
}

# 가장 최근 「세션 정리」 블록의 파일·제목·「다음」 절. 없으면 $null.
function Get-LatestWrapup {
    $files = Get-ChildItem -Path (Get-SessionsDir) -Filter '*.md' -File |
        Where-Object { $_.Name -match '^\d{4}-\d{2}-\d{2}\.md$' } | Sort-Object Name -Descending
    foreach ($f in $files) {
        $content = (Get-Content -Path $f.FullName -Raw -Encoding UTF8) -replace "`r", ''
        $found = [regex]::Matches($content, '(?ms)^## \[\d{2}:\d{2}\] 세션 정리[^\n]*.*?(?=^## |\z)')
        if ($found.Count -eq 0) { continue }
        $body = $found[$found.Count - 1].Value
        $next = [regex]::Match($body, '(?ms)^### 다음[^\n]*\n(.*?)(?=^### |^---|\z)').Groups[1].Value.Trim()
        if ($next.Length -gt 2000) { $next = $next.Substring(0, 2000).TrimEnd() + '…' }
        return [pscustomobject]@{ File = $f.Name; Title = ($body -split "`n")[0].Trim().TrimStart('#', ' '); Next = $(if ($next) { "다음:`n$next" } else { '' }) }
    }
    return $null
}

# 여러 hook 이 같은 파일에 거의 동시에 덧붙여 블록이 섞이는 것을 막는다.
function Add-SessionBlock {
    param([string]$Path, [string]$Content)
    $mutex = New-Object System.Threading.Mutex($false, 'KoEnVue-session-md')
    $acquired = $false
    try {
        try { $acquired = $mutex.WaitOne(2000) } catch [System.Threading.AbandonedMutexException] { $acquired = $true }
        Add-Content -Path $Path -Value $Content -Encoding UTF8
    } finally {
        if ($acquired) { try { $mutex.ReleaseMutex() } catch { } }
        $mutex.Dispose()
    }
}

# ── git ─────────────────────────────────────────────────────────────────

# 미커밋 변경 경로(저장소 기준, '/'). 새 폴더 안의 새 파일도 펼친다. -z 라 따옴표·이름 바꾸기 표기를 해석할 필요가 없다.
function Get-DirtyPaths {
    Push-Location (Get-ProjectRoot)
    try { $raw = (git -c core.quotepath=false status --porcelain -z --untracked-files=all --no-renames 2>$null) -join "`n" }
    finally { Pop-Location }
    return ,@($raw -split "`0" | Where-Object { $_.Length -gt 3 } | ForEach-Object { $_.Substring(3) })
}

# upstream 보다 앞선 커밋 수. upstream 이 없으면 -1.
function Get-UnpushedCommitCount {
    Push-Location (Get-ProjectRoot)
    try {
        $count = git rev-list --count '@{u}..HEAD' 2>$null
        if ($LASTEXITCODE -ne 0) { return -1 }
        return [int]$count
    } finally { Pop-Location }
}

# 반환: 'pushed' · 'no-upstream' · 'behind'(GitHub 가 앞서 있어 거부) · 'failed'
function Invoke-Push {
    Push-Location (Get-ProjectRoot)
    try {
        git rev-parse --abbrev-ref --symbolic-full-name '@{u}' 2>$null | Out-Null
        if ($LASTEXITCODE -ne 0) { return 'no-upstream' }
        $out = git push 2>&1 | Out-String
        if ($LASTEXITCODE -eq 0) { return 'pushed' }
        if ($out -match 'fetch first|non-fast-forward') { return 'behind' }
        return 'failed'
    } finally { Pop-Location }
}

# 병합·리베이스 도중이거나 충돌이 남았거나 브랜치 밖이면 그 상태의 이름, 아니면 ''.
# 이때 커밋·푸시하면 충돌 표시(<<<<<<<)가 든 파일이 GitHub 에 올라가거나, 작업이 어느 브랜치에도 남지 않는다.
function Get-UnfinishedGitWork {
    Push-Location (Get-ProjectRoot)
    try {
        $gitDir = git rev-parse --absolute-git-dir 2>$null
        foreach ($m in 'MERGE_HEAD', 'rebase-merge', 'rebase-apply', 'CHERRY_PICK_HEAD', 'REVERT_HEAD') {
            if (Test-Path -LiteralPath (Join-Path $gitDir $m)) { return $m }
        }
        if (git ls-files --unmerged) { return '풀지 않은 충돌' }   # stash pop 충돌은 위 파일을 남기지 않는다
        git symbolic-ref --quiet HEAD *> $null
        if ($LASTEXITCODE -ne 0) { return 'detached HEAD' }
        return ''
    } finally { Pop-Location }
}

# worktree 세션의 hook 도 본 폴더에서 돌고, 실제 작업 폴더는 hook 입력의 cwd 로만 온다.
function Test-WorktreeSession {
    param([string]$Cwd)
    if ([string]::IsNullOrWhiteSpace($Cwd)) { return $false }
    $top, $common = git -C $Cwd rev-parse --path-format=absolute --show-toplevel --git-common-dir 2>$null
    if (-not $common) { return $false }
    $root = Get-ProjectRoot
    return [System.IO.Path]::GetFullPath($top) -ne $root -and [System.IO.Path]::GetFullPath($common) -eq (Join-Path $root '.git')
}

# wip 커밋. Paths 를 주면 그 경로만(`commit -- <paths>` — 다른 세션이 스테이징해 둔 것도 건드리지 않는다).
function Invoke-WipCommit {
    param([string]$Note = '', [string[]]$Paths = @())
    Push-Location (Get-ProjectRoot)
    try {
        $msg = "wip: session $(Get-Date -Format 'yyyy-MM-dd HH:mm')$(if ($Note) { " — $Note" })"
        if ($Paths.Count -gt 0) {
            git add -- @Paths 2>&1 | Out-Null
            git commit -m $msg -- @Paths 2>&1 | Out-Null
        } else {
            git add -A 2>&1 | Out-Null
            git commit -m $msg 2>&1 | Out-Null
        }
        return $LASTEXITCODE -eq 0
    } finally { Pop-Location }
}

# ── 다른 세션 보호 (SessionEnd 가 무엇을 커밋해도 되는지) ───────────────
#
# 같은 프로젝트의 다른 Claude 세션을 기록 파일로 가른다. 프로세스 생존은 신호로 쓸 수 없다(실행 인자에 세션 id 가 없음).
#   - `<id>.desktop-released.json` 이 있으면 끝난 세션
#   - Live: 최근 기록이 있음. 대화형은 사용자를 기다리며 쉬므로 창이 길고, 비대화형(entrypoint `sdk*`)은 짧다
#   - Idle: Live 창은 지났지만 며칠 안에 기록이 있는 대화형 세션. 창을 열어 둔 채 자리를 비운 것인지 끝난 것인지 알 수 없다
# 잘못 판단해도 커밋이 미뤄지거나 좁아질 뿐이다. 남의 미완성 작업을 푸시하는 반대쪽보다 안전하다.
# 반환: @{ Live; Idle }. transcript 경로가 없어 판단할 수 없으면 $null.
$InteractiveSessionLiveMinutes = 120
$HeadlessSessionLiveMinutes = 10
$IdleSessionMaybeLiveDays = 7
function Get-OtherSessionStates {
    param([string]$TranscriptPath, [string]$SessionId)
    if ([string]::IsNullOrWhiteSpace($TranscriptPath)) { return $null }
    $ownPath = [System.IO.Path]::GetFullPath($TranscriptPath)
    $dir = Split-Path $ownPath -Parent
    if (-not (Test-Path $dir -PathType Container)) { return $null }
    if ([string]::IsNullOrWhiteSpace($SessionId)) { $SessionId = [System.IO.Path]::GetFileNameWithoutExtension($ownPath) }
    $now = Get-Date
    $live = New-Object System.Collections.Generic.List[string]
    $idle = New-Object System.Collections.Generic.List[string]
    foreach ($f in Get-ChildItem -Path $dir -Filter '*.jsonl' -File -ErrorAction SilentlyContinue) {
        if ($f.FullName -eq $ownPath -or $f.BaseName -eq $SessionId) { continue }
        if (Test-Path (Join-Path $dir "$($f.BaseName).desktop-released.json")) { continue }
        $ageMinutes = ($now - $f.LastWriteTime).TotalMinutes
        if ($ageMinutes -gt $IdleSessionMaybeLiveDays * 24 * 60) { continue }
        $entrypoint = ''
        try {
            foreach ($line in (Get-Content -Path $f.FullName -TotalCount 40 -Encoding UTF8 -ErrorAction Stop)) {
                if ($line -match '"entrypoint"\s*:\s*"([^"]+)"') { $entrypoint = $matches[1]; break }
            }
        } catch { }
        $window = if ($entrypoint -like 'sdk*') { $HeadlessSessionLiveMinutes } else { $InteractiveSessionLiveMinutes }
        $label = "$($f.BaseName)($entrypoint)"
        if ($ageMinutes -le $window) { $live.Add($label) }
        elseif ($entrypoint -notlike 'sdk*') { $idle.Add($label) }
    }
    return [pscustomobject]@{ Live = $live.ToArray(); Idle = $idle.ToArray() }
}

# 이 세션(과 그 서브에이전트)이 편집 도구로 고친 저장소 안 파일 — 저장소 기준 상대 경로('/').
# Bash/PowerShell 로 고친 파일은 기록에서 가려낼 수 없어 빠진다(커밋되지 않고 디스크에 남는다).
$SessionEditToolNames = @('Edit', 'Write', 'NotebookEdit', 'MultiEdit')
function Get-SessionEditedFiles {
    param([string]$TranscriptPath, [string]$SessionId)
    if ([string]::IsNullOrWhiteSpace($TranscriptPath) -or -not (Test-Path $TranscriptPath -PathType Leaf)) { return @() }
    $ownPath = [System.IO.Path]::GetFullPath($TranscriptPath)
    if ([string]::IsNullOrWhiteSpace($SessionId)) { $SessionId = [System.IO.Path]::GetFileNameWithoutExtension($ownPath) }
    $files = @($ownPath)
    $subDir = Join-Path (Split-Path $ownPath -Parent) $SessionId
    if (Test-Path $subDir -PathType Container) {
        $files += @(Get-ChildItem -Path $subDir -Filter '*.jsonl' -File -Recurse -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName })
    }
    $root = [System.IO.Path]::GetFullPath((Get-ProjectRoot)).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    $namePattern = '"name"\s*:\s*"(' + ($SessionEditToolNames -join '|') + ')"'
    $result = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $files) {
        try {
            foreach ($line in [System.IO.File]::ReadLines($file)) {
                if (-not $line.Contains('"tool_use"') -or $line -notmatch $namePattern) { continue }
                try { $entry = $line | ConvertFrom-Json -Depth 64 } catch { continue }
                foreach ($block in @($entry.message.content)) {
                    if ($null -eq $block -or $block.type -ne 'tool_use' -or $SessionEditToolNames -notcontains $block.name) { continue }
                    $target = if ($block.input.file_path) { [string]$block.input.file_path } else { [string]$block.input.notebook_path }
                    if ([string]::IsNullOrWhiteSpace($target)) { continue }
                    try { $full = [System.IO.Path]::GetFullPath($target) } catch { continue }
                    if (-not $full.StartsWith($root, [System.StringComparison]::OrdinalIgnoreCase)) { continue }
                    [void]$result.Add($full.Substring($root.Length).Replace('\', '/'))
                }
            }
        } catch { }
    }
    return ,@($result)
}

# ── 문서 동기화 매핑 ────────────────────────────────────────────────────

# 바뀐 파일 → 함께 갱신할 문서(중복 제거). 위에서부터 첫 일치만 적용하므로 좁은 규칙이 먼저다.
$DocSyncRules = @(
    @{ Pattern = '^Core/Native/'; Docs = 'docs/architecture.md', 'docs/conventions.md' }
    @{ Pattern = '^Core/'; Docs = , 'docs/architecture.md' }
    @{ Pattern = '^(App/|Program[^/]*\.cs$)'; Docs = 'docs/architecture.md', 'docs/implementation-notes.md', 'CHANGELOG.md' }
    @{ Pattern = '^app\.manifest$'; Docs = 'CLAUDE.md', 'docs/conventions.md' }
    @{ Pattern = '^KoEnVue\.csproj$'; Docs = 'docs/architecture.md', 'docs/release-procedure.md' }
    @{ Pattern = '^(Directory\.Build\.targets|NuGet\.config)$'; Docs = , 'docs/conventions.md' }
    @{ Pattern = '^\.github/'; Docs = , 'CONTRIBUTING.md' }
    @{ Pattern = '^\.claude/(?!memory/)'; Docs = , 'docs/harness.md' }
)
function Get-DocSyncTargets {
    param([string[]]$Files)
    $targets = foreach ($f in @($Files | Where-Object { $_ })) {
        $rule = $DocSyncRules | Where-Object { $f -match $_.Pattern } | Select-Object -First 1
        if ($rule) { $rule.Docs }
    }
    # 이미 함께 고친 문서는 뺀다.
    return @($targets | Select-Object -Unique | Where-Object { $Files -notcontains $_ })
}

# ── 안전장치 ────────────────────────────────────────────────────────────

# 세션 기록은 GitHub 에 올라간다 — 흔한 비밀값 형식을 가린다. 개인정보·비표준 형식은 걸러지지 않는다.
function Hide-Secrets {
    param([string]$Text)
    if ([string]::IsNullOrEmpty($Text)) { return $Text }
    $Text = $Text -replace 'gh[psouru]_[A-Za-z0-9]{20,}', 'gh*_***REDACTED***'
    $Text = $Text -replace 'github_pat_[A-Za-z0-9_]{20,}', 'github_pat_***REDACTED***'
    $Text = $Text -replace 'sk-(ant-)?[A-Za-z0-9_\-]{20,}', 'sk-***REDACTED***'
    $Text = $Text -replace 'sk_(test|live)_[0-9a-zA-Z]{24,}', 'sk_$1_***REDACTED***'
    $Text = $Text -replace 'AKIA[0-9A-Z]{16}', 'AKIA***REDACTED***'
    $Text = $Text -replace '(?i)Bearer\s+[A-Za-z0-9_\-+/=.]{20,}', 'Bearer ***REDACTED***'
    $Text = $Text -replace 'eyJ[A-Za-z0-9_\-]{10,}\.eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}', 'eyJ***REDACTED.JWT***'
    $Text = $Text -replace 'xox[abprs]-[A-Za-z0-9\-]{10,}', 'xox*-***REDACTED***'
    $Text = [regex]::Replace($Text, '(?s)-----BEGIN [A-Z ]*PRIVATE KEY-----.*?(-----END [A-Z ]*PRIVATE KEY-----|\z)', '***REDACTED PRIVATE KEY***')
    $Text = $Text -replace '(?i)(api[_-]?key|password|secret|token|access[_-]?key)\s*[:=]\s*["'']?[A-Za-z0-9_+/=.\-]{16,}["'']?', '$1=***REDACTED***'
    return $Text
}

# .claude/state/hook-errors.log — SessionStart 가 최근 것을 다음 세션에 보여 준다.
function Write-HookError {
    param([string]$HookName, [string]$Message)
    if ([string]::IsNullOrWhiteSpace($HookName) -or [string]::IsNullOrWhiteSpace($Message)) { return }
    try {
        $logPath = Join-Path (Get-StateDir) 'hook-errors.log'
        Add-Content -Path $logPath -Value "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] $HookName :: $($Message -replace "`r?`n", ' ')" -Encoding UTF8
        $existing = @(Get-Content -Path $logPath -Encoding UTF8)
        if ($existing.Count -gt 100) { Set-Content -Path $logPath -Value ($existing | Select-Object -Last 50) -Encoding UTF8 }
    } catch { }
}

# hook 본문을 감싼다 — 오류가 대화를 막지 않게 하되, 침묵하지 않고 로그에 남긴다.
function Invoke-HookSafely {
    param([Parameter(Mandatory)][scriptblock]$Body)
    try { & $Body }
    catch {
        $name = try { Split-Path -Leaf $Body.Ast.Extent.File } catch { 'unknown-hook' }
        Write-HookError -HookName $name -Message "$($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))"
        exit 0
    }
}
