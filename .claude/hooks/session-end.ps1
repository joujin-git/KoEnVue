. (Join-Path $PSScriptRoot 'lib\_common.ps1')

# SessionEnd — `/wrap-up` 없이 끝나도 작업이 이 장비에만 남지 않게 하는 안전망: wip 커밋 + 푸시.
# 같은 폴더의 다른 세션이 남긴 미커밋 변경은 대신 커밋하지 않는다(판정 기준은 Get-OtherSessionStates).
# 병합·리베이스를 끝내지 않은 상태와 worktree 세션도 건드리지 않는다.
Invoke-HookSafely {

$payload = Read-HookInput
$reason = if ($payload) { [string]$payload.reason } else { 'other' }
$transcript = if ($payload) { [string]$payload.transcript_path } else { '' }
$sessionId = if ($payload) { [string]$payload.session_id } else { '' }
$cwd = if ($payload) { [string]$payload.cwd } else { '' }

$dirty = Get-DirtyPaths
$unfinished = Get-UnfinishedGitWork
$states = Get-OtherSessionStates -TranscriptPath $transcript -SessionId $sessionId
$live = @(if ($states) { $states.Live })
$idle = @(if ($states) { $states.Idle })
$own = @(); $left = @()
$decision = 'clean'

if (Test-WorktreeSession -Cwd $cwd) {
    $decision = 'worktree-session'   # 본 폴더의 변경은 이 세션 것이 아니다. worktree 의 작업은 그 폴더에 남는다.
} elseif ($dirty.Count -gt 0 -and $unfinished) {
    # 세션 파일도 쓰지 않는다 — 그 파일이 충돌 중일 수 있다.
    $decision = 'left-unfinished-git-work'
    $left = $dirty
    Write-HookError -HookName 'session-end.ps1' -Message "끝나지 않은 git 작업($unfinished)이 있어 커밋하지 않음 — 변경은 디스크에 남아 있음"
} elseif ($dirty.Count -gt 0) {
    # 마무리 블록을 먼저 적고 커밋해야 블록까지 같은 커밋에 들어간다.
    $sessionFile = Get-TodaySessionFile
    $sessionRel = "docs/sessions/$(Split-Path $sessionFile -Leaf)"
    $block = @('', "## [$(Get-Date -Format 'yyyy-MM-dd HH:mm')] session-end ($reason)", '')

    if ($live.Count -gt 0) {
        $decision = 'skip-other-live'
        $left = $dirty
        $block += "**wip 커밋 생략** — 다른 세션이 작업 중입니다: $($live -join ', '). 남은 변경은 그 세션이 처리합니다."
    } elseif ($idle.Count -gt 0) {
        $decision = 'committed-own-only'
        $edited = Get-SessionEditedFiles -TranscriptPath $transcript -SessionId $sessionId
        $own = @($dirty | Where-Object { $edited -contains $_ -and $_ -ne $sessionRel })
        $left = @($dirty | Where-Object { $own -notcontains $_ -and $_ -ne $sessionRel })
        $block += "**이 세션이 편집한 파일만 wip 커밋** — 쉬는 중일 수 있는 다른 세션이 있습니다: $($idle -join ', ')."
        if ($own.Count -gt 0) { $block += @('', "커밋한 파일 ($($own.Count)):") + @($own | Select-Object -First 30 | ForEach-Object { "- ``$_``" }) }
        if ($left.Count -gt 0) { $block += @('', "남겨 둔 변경 ($($left.Count)) — 다른 세션의 것이거나 셸 명령으로 고친 것:") + @($left | Select-Object -First 30 | ForEach-Object { "- ``$_``" }) }
    } else {
        $decision = if ($null -eq $states) { 'committed-sessions-unknown' } else { 'committed' }
        $block += "**자동 wip 커밋** — ``/wrap-up`` 없이 끝난 세션입니다."
    }
    Add-SessionBlock -Path $sessionFile -Content (($block + @('', '---')) -join "`n")

    $committed = switch ($decision) {
        'skip-other-live'    { $true }
        'committed-own-only' { Invoke-WipCommit -Note "session end ($reason), own files only" -Paths (@($own) + $sessionRel) }
        default              { Invoke-WipCommit -Note "session end ($reason)" }
    }
    if (-not $committed) { Write-HookError -HookName 'session-end.ps1' -Message "wip 커밋 실패($decision) — 변경은 디스크에 남아 있음" }
}

# 종료 시점에는 사용자에게 알릴 수 없다 — 실패는 로그에 남겨 다음 세션 시작 때 보인다.
$ahead = Get-UnpushedCommitCount
if ($ahead -gt 0 -and -not $unfinished) {
    $result = Invoke-Push
    if ($result -ne 'pushed') { Write-HookError -HookName 'session-end.ps1' -Message "자동 푸시 실패($result) — 커밋 $ahead 개가 이 장비에만 있음" }
}

# "커밋 안 됨"이 다른 세션 보호인지 hook 무동작인지 가르는 흔적.
$trace = [ordered]@{
    at = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'); session_id = $sessionId; reason = $reason; decision = $decision
    live = $live; idle = $idle; own_files = $own; left_paths = $left
}
[System.IO.File]::WriteAllText((Join-Path (Get-StateDir) 'session-end-last.json'), ($trace | ConvertTo-Json -Compress -Depth 4))
exit 0

}
