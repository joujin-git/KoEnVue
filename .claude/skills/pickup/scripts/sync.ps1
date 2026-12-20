# /pickup 1단계 — 로컬을 GitHub 기준 최신으로 맞춘다.
#
# 프로젝트에 묶인 값이 없다: 다른 저장소의 .claude/skills/pickup/scripts/ 에 그대로 복사해 쓸 수 있다.
# 자동으로 하는 일은 fast-forward 하나뿐이다. 로컬 커밋을 다시 쓰거나 미커밋 변경을 덮거나 치워 두지 않고,
# 판단이 필요한 상태(갈라짐·겹침·연결 실패)는 바꾸지 않고 보고만 한다.
# 항상 exit 0 — 스킬의 자동 실행 명령은 0 이 아니면 스킬 전체가 중단된다. 결과는 첫 줄 `SYNC:` 로 말한다.

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$utf8 = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = $utf8
$OutputEncoding = $utf8
# 인증 창을 띄우고 멈추는 대신 실패로 돌아오게 한다.
$env:GIT_TERMINAL_PROMPT = '0'
$env:GCM_INTERACTIVE = 'never'

$MaxCommits = 20
$MaxFiles = 30
$report = [System.Collections.Generic.List[string]]::new()

# 표준 출력(Lines/Text)과 오류·경고(Err)를 나눈다 — 섞으면 git 경고문이 파일 목록에 끼어든다.
function Invoke-Git {
    $all = @(& git -c core.quotepath=false @args 2>&1)
    $ok = $LASTEXITCODE -eq 0
    $out = @($all | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] })
    $err = @($all | Where-Object { $_ -is [System.Management.Automation.ErrorRecord] } | ForEach-Object { "$_" })
    return [pscustomobject]@{ Ok = $ok; Lines = $out; Text = ($out -join "`n").Trim(); Err = $err }
}

function Add-List([string]$Title, [string[]]$Items, [int]$Max) {
    $items = @($Items | Where-Object { $_ })
    if ($items.Count -eq 0) { return }
    $report.Add('')
    $report.Add("$Title ($($items.Count)):")
    foreach ($i in ($items | Select-Object -First $Max)) { $report.Add("- $i") }
    if ($items.Count -gt $Max) { $report.Add("- …외 $($items.Count - $Max)건") }
}

function Get-Log([string]$Range) { return (Invoke-Git log $Range --pretty=format:'%h %ad %s' --date=format:'%m-%d %H:%M').Lines }

# 미커밋 변경 경로(추적 + 미추적). -z 라 따옴표·이름 바꾸기 화살표를 해석할 필요가 없다.
function Get-DirtyPaths {
    $raw = (& git -c core.quotepath=false status --porcelain -z --untracked-files=all --no-renames 2>$null) -join "`n"
    return @($raw -split "`0" | Where-Object { $_.Length -gt 3 } | ForEach-Object { $_.Substring(3) })
}

function Sync-FromRemote {
    $top = Invoke-Git rev-parse --show-toplevel
    if (-not $top.Ok) { return 'NO_REPO — git 저장소가 아닙니다.' }
    Set-Location -LiteralPath $top.Text

    $gitDir = (Invoke-Git rev-parse --absolute-git-dir).Text
    foreach ($m in 'MERGE_HEAD', 'rebase-merge', 'rebase-apply', 'CHERRY_PICK_HEAD', 'REVERT_HEAD') {
        if (Test-Path -LiteralPath (Join-Path $gitDir $m)) { return "BLOCKED — 끝나지 않은 git 작업이 있습니다($m). 먼저 마무리하거나 취소해야 합니다." }
    }

    $branch = (Invoke-Git symbolic-ref --quiet --short HEAD).Text
    if (-not $branch) { return 'BLOCKED — 브랜치가 아닌 특정 커밋에 있습니다(detached HEAD).' }

    # 비교 대상: 이 브랜치의 upstream, 없으면 원격의 기본 브랜치.
    $remote = (Invoke-Git config --get "branch.$branch.remote").Text
    if (-not $remote -or $remote -eq '.') {
        $remotes = (Invoke-Git remote).Lines
        $remote = if ($remotes -contains 'origin') { 'origin' } else { $remotes | Select-Object -First 1 }
    }
    if (-not $remote) { return 'NO_REMOTE — 연결된 GitHub 저장소가 없습니다.' }

    $fetch = Invoke-Git -c http.lowSpeedLimit=1000 -c http.lowSpeedTime=20 fetch --quiet $remote
    if (-not $fetch.Ok) {
        Add-List 'git 메시지' $fetch.Err 5
        return "FETCH_FAILED — GitHub 에 연결하지 못해 최신인지 확인하지 못했습니다($remote). 로컬은 바꾸지 않았습니다."
    }

    $upstream = Invoke-Git rev-parse --abbrev-ref --symbolic-full-name '@{u}'   # fetch 뒤에 봐야 방금 생긴 원격 브랜치도 잡힌다
    if ($upstream.Ok) { $target = $upstream.Text }
    else {
        $head = Invoke-Git rev-parse --abbrev-ref "$remote/HEAD"
        $target = @($(if ($head.Ok) { $head.Text }), "$remote/main", "$remote/master") |
            Where-Object { $_ -and (Invoke-Git rev-parse --verify --quiet "$_^{commit}").Ok } | Select-Object -First 1
        if (-not $target) { return "NO_UPSTREAM — '$branch' 와 비교할 원격 브랜치를 찾지 못했습니다." }
    }
    $report.Add("비교: $branch ↔ $target$(if (-not $upstream.Ok) { ' (이 브랜치는 원격에 없음 — 기본 브랜치와 비교)' })")

    $counts = Invoke-Git rev-list --left-right --count "HEAD...$target"
    if (-not $counts.Ok) { Add-List 'git 메시지' $counts.Err 5; return "ERROR — $target 과 비교하지 못했습니다." }
    $ahead, $behind = $counts.Text -split '\s+' | ForEach-Object { [int]$_ }

    if ($behind -eq 0) {
        if ($ahead -eq 0) { return 'UP_TO_DATE — 로컬이 GitHub 와 같습니다.' }
        Add-List '로컬에만 있는 커밋' (Get-Log "$target..HEAD") $MaxCommits
        return "AHEAD — GitHub 의 내용은 모두 있고, 로컬에만 있는 커밋이 $ahead 개 있습니다."
    }

    if ($ahead -gt 0) {
        Add-List '로컬에만 있는 커밋' (Get-Log "$target..HEAD") $MaxCommits
        Add-List 'GitHub 에만 있는 커밋' (Get-Log "HEAD..$target") $MaxCommits
        $mt = Invoke-Git merge-tree --write-tree --name-only --no-messages HEAD $target
        $report.Add('')
        if ($mt.Ok) { $report.Add('합칠 때 충돌 예상: 없음') }
        else { Add-List '합칠 때 충돌이 예상되는 파일' ($mt.Lines | Select-Object -Skip 1) $MaxFiles }
        return "DIVERGED — 로컬($ahead 개)과 GitHub($behind 개)가 서로 다른 커밋을 갖고 있습니다. 로컬은 바꾸지 않았습니다."
    }

    # behind 만 있음 → fast-forward. 미커밋 변경과 겹치는 파일이 있으면 건드리지 않는다.
    $incoming = (Invoke-Git diff --name-only --no-renames HEAD $target).Lines
    $dirty = Get-DirtyPaths
    $overlap = @($dirty | Where-Object { $incoming -contains $_ })
    if ($overlap.Count -gt 0) {
        Add-List '겹치는 파일(로컬 미커밋 변경 ↔ GitHub 새 내용)' $overlap $MaxFiles
        Add-List 'GitHub 에만 있는 커밋' (Get-Log "HEAD..$target") $MaxCommits
        return "BLOCKED — GitHub 가 $behind 개 앞서 있지만, 저장하지 않은 로컬 변경과 같은 파일이 있어 받지 않았습니다."
    }

    $before = (Invoke-Git rev-parse HEAD).Text
    $merge = Invoke-Git merge --ff-only --no-overwrite-ignore --quiet $target
    $after = (Invoke-Git rev-parse HEAD).Text
    if (-not $merge.Ok -or $after -ne (Invoke-Git rev-parse $target).Text) {
        Add-List 'git 메시지' $merge.Err 10
        return "BLOCKED — GitHub 가 $behind 개 앞서 있지만 받는 데 실패했습니다."
    }

    Add-List '받은 커밋' (Get-Log "$before..$after") $MaxCommits
    $config = @($incoming | Where-Object { $_ -match '^(CLAUDE\.md|AGENTS\.md|\.mcp\.json|\.claude/)' })
    Add-List '이 세션이 시작된 뒤 바뀐 Claude 설정·지침(다시 읽을 것)' $config $MaxFiles
    return "UPDATED — GitHub 의 커밋 $behind 개를 받아 최신이 됐습니다($($before.Substring(0, 7)) → $($after.Substring(0, 7)), 파일 $($incoming.Count)개)."
}

try { $result = Sync-FromRemote } catch { $result = "ERROR — 동기화 스크립트 오류: $($_.Exception.Message)" }

$out = [System.Collections.Generic.List[string]]::new()
$out.Add("SYNC: $result")
$out.AddRange($report)
try {
    $report.Clear()
    $report.Add('')
    $report.Add("현재: $((Invoke-Git log -1 --pretty=format:'%h %ad %s' --date=format:'%Y-%m-%d %H:%M').Text)")
    $dirtyNow = Get-DirtyPaths
    if ($dirtyNow.Count -eq 0) { $report.Add('작업 트리: 깨끗함') } else { Add-List '커밋되지 않은 변경' $dirtyNow $MaxFiles }
    Add-List '최근 커밋' (Invoke-Git log -10 --pretty=format:'%h %ad %s' --date=format:'%m-%d %H:%M').Lines 10
    $out.AddRange($report)
} catch { $out.Add("상태 요약 실패: $($_.Exception.Message)") }

[Console]::Out.WriteLine(($out -join "`n"))
exit 0
