---
name: feedback-workflow-rules
description: "KoEnVue 의 두 워크플로우 규칙 — 빌드는 debug + release publish 항상 둘 다, 커밋은 push 까지 항상 같이."
metadata: 
  node_type: memory
  type: feedback
  originSessionId: c492f502-5d0a-450d-853d-101a243df772
---

KoEnVue 의 워크플로우 규칙 2건 (2026-05-22 사용자 지시).

## 규칙 1 — 빌드는 항상 둘 다

`dotnet build` (debug) + `dotnet publish -r win-x64 -c Release` (AOT) 항상 둘 다 실행. 한쪽만 하면 release exe 가 outdated 가 됩니다.

**Why**: 사용자 명시 — "빌드할 때 릴리즈 빌드도 항상 같이 해야 해". 과거에 debug 만 돌고 release 가 stale 상태로 commit/push 된 사고 발생 가능성을 차단.

**How to apply**: 
- 코드 변경 후 `dotnet build` 호출했다면 즉시 `dotnet publish -r win-x64 -c Release` 도 실행
- verifier 서브에이전트가 두 단계를 모두 실행 — 가능하면 verifier 에 위임
- "debug 만 통과했어요" 라고 보고하지 말 것 — release publish 까지 마쳐야 검증 완료

## 규칙 2 — 커밋은 푸시 항상 같이

`git commit` 후 즉시 `git push`. 턴이 끝나면 Stop hook (`stop-record.ps1`) 이 미푸시 커밋을 자동 push. SessionEnd hook 도 fallback 으로 push.

**Why**: 사용자 명시 — "커밋, 푸시 항상 같이 해야 해". 다른 장비에서 즉시 받을 수 있게 보장.

**How to apply**:
- `git commit` 하면 턴 끝에 자동 push 가 일어남 — 별도 호출 불필요 (즉시 필요하면 직접 `git push`)
- 사용자가 직접 commit 한 것도 다음 턴 끝이나 세션 종료 때 함께 push 된다. 남아 있으면 SessionStart 안내와 `/pickup` 의 `AHEAD` 로 보인다
- upstream 미설정 시 (`-u origin <branch>` 없이 첫 push) 한 번은 수동 필요
- push 거부 = GitHub 가 앞서 있음. `/pickup` 의 동기화 결과(`DIVERGED`)로 양쪽 커밋을 보고 사용자에게 물은 뒤 합친다

## 관련 메모리
- [[feedback-harness-design]]
