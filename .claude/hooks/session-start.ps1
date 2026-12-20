. (Join-Path $PSScriptRoot 'lib\_common.ps1')

# SessionStart — 새 세션·재개·/clear·압축 직후에 한 번. 지금 상태를 짧게 알린다.
# 변하지 않는 규칙은 여기 두지 않는다(CLAUDE.md 가 매 세션 로드된다). GitHub 와의 비교는 /pickup 이 한다.
Invoke-HookSafely {

$payload = Read-HookInput
$source = if ($payload) { [string]$payload.source } else { '' }
$root = Get-ProjectRoot
$lines = New-Object System.Collections.Generic.List[string]

if ($source -eq 'compact') {
    $today = Join-Path (Get-SessionsDir) "$(Get-Date -Format 'yyyy-MM-dd').md"
    if (Test-Path $today) { $lines.Add("대화가 압축됐습니다. 압축 전 턴별 기록은 docs/sessions/$(Split-Path $today -Leaf) 에 있습니다.") }
} else {
    # 가장 최근 「세션 정리」 블록의 제목과 「다음」 절만 — 전문은 /pickup 이 동기화한 뒤 읽는다.
    $wrapup = Get-LatestWrapup
    if ($wrapup) {
        $lines.Add("마지막 세션 정리 — docs/sessions/$($wrapup.File): $($wrapup.Title)")
        if ($wrapup.Next) { $lines.Add($wrapup.Next) }
        $lines.Add('이 내용은 로컬 기록이며 GitHub 최신 여부는 확인하지 않았습니다. `/pickup` 이 동기화와 이어받기 정리를 합니다.')
    }
}

Push-Location $root
try { $dirty = @(git -c core.quotepath=false status --porcelain 2>$null) } finally { Pop-Location }
if ($dirty.Count -gt 0) {
    $lines.Add('')
    $lines.Add("커밋되지 않은 변경 $($dirty.Count)건 (이전 세션 또는 작업 중인 다른 세션의 것일 수 있음):")
    foreach ($d in ($dirty | Select-Object -First 15)) { $lines.Add("  $d") }
    if ($dirty.Count -gt 15) { $lines.Add("  …외 $($dirty.Count - 15)건") }
}

$ahead = Get-UnpushedCommitCount
if ($ahead -gt 0) { $lines.Add(''); $lines.Add("푸시되지 않은 커밋 $ahead 개가 있습니다.") }

# 최근 7일의 hook 오류만 — 오래된 오류를 매번 다시 알리지 않는다.
$errLog = Join-Path (Get-StateDir) 'hook-errors.log'
if (Test-Path $errLog) {
    $since = (Get-Date).AddDays(-7).ToString('yyyy-MM-dd HH:mm:ss')
    $recent = @(Get-Content -Path $errLog -Tail 20 -Encoding UTF8 | Where-Object { $_ -match '^\[([^\]]+)\]' -and $matches[1] -ge $since } | Select-Object -Last 3)
    if ($recent.Count -gt 0) {
        $lines.Add('')
        $lines.Add('최근 hook 오류 (.claude/state/hook-errors.log):')
        foreach ($e in $recent) { $lines.Add("  $e") }
    }
}

if ($lines.Count -gt 0) {
    Write-HookOutput @{ hookSpecificOutput = @{ hookEventName = 'SessionStart'; additionalContext = ($lines -join "`n").Trim() } }
}
exit 0

}
