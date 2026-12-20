. (Join-Path $PSScriptRoot 'lib\_common.ps1')

# Stop — 턴이 끝날 때 한 번: (1) 미푸시 커밋 푸시 (2) 세션 로그에 턴 기록 (3) 문서 동기화 알림.
Invoke-HookSafely {

$payload = Read-HookInput
$root = Get-ProjectRoot

# (1) 커밋 = 항상 푸시까지
$pushNote = ''
$pushFailed = $false
$ahead = Get-UnpushedCommitCount
if ($ahead -gt 0 -and -not (Get-UnfinishedGitWork)) {
    $result = Invoke-Push
    $pushFailed = $result -ne 'pushed'
    $pushNote = if ($pushFailed) { "자동 푸시 실패($result) — 커밋 $ahead 개가 이 장비에만 있습니다. /pickup 의 동기화 결과로 원인을 확인하세요." }
                else { "자동 푸시 완료 — 커밋 $ahead 개" }
}

# (2) 턴 기록 — 마지막 응답은 hook 입력의 last_assistant_message 로 받는다(transcript 를 읽지 않는다:
#     늦게 기록될 수 있고, 이미지가 든 긴 줄 때문에 60초를 넘겨 강제 종료된 적이 있다).
$text = if ($payload) { Hide-Secrets ([string]$payload.last_assistant_message) } else { '' }
$text = ($text -replace '```', "'''" -replace "`r?`n", ' ').Trim()
if ($text.Length -gt 400) { $text = $text.Substring(0, 400).TrimEnd() + '…' }
$block = @('', "## [$(Get-Date -Format 'HH:mm')] turn", '', "> $(if ($text) { $text } else { '(텍스트 응답 없음)' })")
if ($pushNote) { $block += @('', "**$pushNote**") }
Add-SessionBlock -Path (Get-TodaySessionFile) -Content ($block -join "`n")

# (3) 알림 — Stop 의 additionalContext 는 그 자리에서 모델을 다시 깨운다. 그래서 hook 이 일으킨 연속 턴이거나
#     직전에 보낸 것과 같은 내용이면 보내지 않는다. 안 그러면 커밋할 때까지 빈 턴이 반복된다.
$changed = Get-DirtyPaths
$docs = @(Get-DocSyncTargets -Files $changed)
$notes = @()
if ($docs.Count -gt 0) { $notes += "커밋되지 않은 코드·설정 변경이 있습니다. 함께 갱신할 문서 후보: $($docs -join ', '). 이미 반영했거나 바뀔 내용이 없으면 무시하세요." }
if ($pushFailed) { $notes += $pushNote }

$state = Get-StateDir
$sentFile = Join-Path $state 'stop-context.last'
$decision = 'nothing-to-send'
if ($notes.Count -gt 0) {
    $fingerprint = (@($notes) + @($changed | Where-Object { @(Get-DocSyncTargets -Files @($_)).Count -gt 0 } | Sort-Object)) -join "`n"
    $last = if (Test-Path $sentFile) { [System.IO.File]::ReadAllText($sentFile) } else { '' }
    if ($payload -and $payload.stop_hook_active) { $decision = 'skip-stop-hook-active' }
    elseif ($fingerprint -eq $last) { $decision = 'skip-duplicate' }
    else {
        [System.IO.File]::WriteAllText($sentFile, $fingerprint)
        Write-HookOutput @{ hookSpecificOutput = @{ hookEventName = 'Stop'; additionalContext = ($notes -join "`n") } }
        $decision = 'emitted'
    }
} elseif (Test-Path $sentFile) {
    Remove-Item $sentFile -Force
    $decision = 'reset'
}

# "알림이 없었다"가 중복 억제인지 hook 무동작인지 가르는 흔적.
$trace = [ordered]@{ at = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'); decision = $decision; push = $pushNote; text_chars = $text.Length }
[System.IO.File]::WriteAllText((Join-Path $state 'stop-last.json'), ($trace | ConvertTo-Json -Compress))
exit 0

}
