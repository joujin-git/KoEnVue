# Claude Code 하네스 — KoEnVue

Claude Code 가 이 프로젝트에서 일관되게 동작하도록 잡아 주는 설정 묶음(`.claude/`)의 설명서. 프로젝트 규칙(P1–P6)은 [CLAUDE.md](../CLAUDE.md), 세션 기록 규칙은 [sessions/README.md](sessions/README.md).

## 1. 하루 흐름

1. 새 세션을 열고 **`/pickup`** — 로컬을 GitHub 최신으로 맞추고, 지난 작업과 다음 할 일을 정리해 준다.
2. 하고 싶은 일을 말로 요청한다.
3. 끝낼 때 **`/wrap-up`** — 문서 확인, 세션 정리, 커밋, 푸시까지.

`/wrap-up` 없이 창을 닫아도 SessionEnd hook 이 wip 커밋과 푸시를 해 둔다.

## 2. 구성

```
.claude/
├── settings.json            모델·effort·권한·hook 등록
├── skills/pickup/           /pickup (scripts/sync.ps1 = GitHub 동기화)
├── skills/wrap-up/          /wrap-up
├── agents/                  docs-keeper · reviewer · verifier
├── workflows/               /release-review · /bug-hunt
├── hooks/                   session-start · stop-record · session-end + lib/_common.ps1
├── memory/                  자동 메모리 (git 추적)
└── state/                   hook 실행 흔적·오류 로그 (git 제외)
```

| 명령 | 하는 일 |
|------|---------|
| `/pickup` | GitHub 동기화 + 이어받기 정리 |
| `/wrap-up` | 마무리 — 문서·세션 정리·커밋·푸시 |
| `/release-review [범위]` | 릴리즈 전 4관점 병렬 리뷰 + 반증 검증 + 빌드 게이트. 여러 에이전트가 돌아 비용이 크다 |
| `/bug-hunt [대상]` | 동시성·수명 결함을 더 안 나올 때까지 반복 탐색. 비용이 가장 크다 |

| 에이전트 | 맡기는 일 |
|----------|----------|
| docs-keeper | 코드 변경을 docs/ 와 CHANGELOG 에 반영 |
| reviewer | conventions.md 의 규칙 grep 전수 + 품질 점검 (고치지 않음) |
| verifier | debug 빌드 + publish + 테스트 (sonnet) |

나머지는 Claude Code 내장 기능을 쓴다: 설계 `/plan`(plan mode), 코드 탐색 Explore 에이전트, 일상 코드 리뷰 `/code-review`, 정리 `/simplify`, 보안 `/security-review`, 하네스 점검 `/doctor` 와 `/doctor prompt-audit`, 사용량 `/usage`.

## 3. `/pickup` 의 GitHub 동기화

[sync.ps1](../.claude/skills/pickup/scripts/sync.ps1) 이 `git fetch` 로 GitHub 를 확인하고 첫 줄에 결과를 적는다. 자동으로 하는 일은 **뒤처지기만 했을 때 그대로 따라가는 것(fast-forward) 하나**다.

| 결과 | 뜻 | 로컬 변화 |
|------|-----|----------|
| `UP_TO_DATE` | 같음 | 없음 |
| `UPDATED` | GitHub 의 새 커밋을 받음. 겹치지 않는 미커밋 변경은 그대로 둔다 | 최신이 됨 |
| `AHEAD` | 로컬에만 있는 커밋이 있음 | 없음 |
| `DIVERGED` | 양쪽에 서로 다른 커밋. 예상 충돌을 함께 보여 줌 | 없음 — 사용자에게 묻는다 |
| `BLOCKED` | 미커밋 변경과 겹치거나, 병합이 끝나지 않았거나, 브랜치가 아님 | 없음 — 사용자에게 묻는다 |
| `FETCH_FAILED` 등 | 확인하지 못함 | 없음 — "최신"이라고 말하지 않는다 |

스크립트에는 프로젝트에 묶인 값이 없어 다른 저장소에 그대로 복사해 쓸 수 있다. 사용자 폴더(`~/.claude/skills/`)에 두지 않는 이유: 같은 이름이면 개인 스킬이 프로젝트 스킬을 가리고, C: 드라이브는 주기적으로 초기화된다.

## 4. Hook

| 시점 | 스크립트 | 하는 일 |
|------|----------|---------|
| 세션 시작·재개·압축 직후 | session-start.ps1 | 마지막 세션 정리의 제목과 「다음」, 미커밋 변경, 미푸시 커밋, 최근 7일 hook 오류를 짧게 알린다 |
| 턴 끝 | stop-record.ps1 | 미푸시 커밋을 푸시하고, 응답 앞부분 400자를 세션 파일에 적고, 코드만 바뀌고 문서가 그대로면 한 번 알린다 |
| 세션 종료 | session-end.ps1 | 남은 변경을 wip 커밋하고 푸시한다 |

**다른 세션 보호** — session-end 는 같은 폴더에서 다른 세션이 최근(대화형 2시간, 비대화형 10분) 움직였으면 커밋하지 않고, 7일 안에 쉬고 있는 세션이 있으면 이 세션이 편집 도구로 고친 파일만 커밋한다. 남의 미완성 작업을 대신 푸시하지 않기 위해서다. 셸 명령으로 고친 파일은 가려낼 수 없어 디스크에 남는다. worktree 에서 일한 세션이 끝날 때는 본 폴더를 건드리지 않는다(worktree 세션의 hook 도 본 폴더에서 돈다).

**끝나지 않은 git 작업** — 병합·리베이스·stash 충돌을 풀던 중이거나 브랜치 밖이면 커밋도 푸시도 하지 않고 오류 기록에 남긴다. 2026-12-20 까지는 이때 충돌 표시(`<<<<<<<`)가 든 파일이 main 에 올라갈 수 있었다.

**확인 방법** — hook 이 조용할 때 "할 일이 없었다"와 "돌지 않았다"는 `.claude/state/stop-last.json` · `session-end-last.json` 의 시각과 `decision` 으로 가른다. 오류는 `.claude/state/hook-errors.log`.

문서 알림 매핑은 [_common.ps1](../.claude/hooks/lib/_common.ps1) 의 `$DocSyncRules` 가 정본이다. hook 은 PowerShell 7(`pwsh`)이 필요하다: `winget install --id Microsoft.PowerShell`.

## 5. 설정과 이유

| 설정 | 값 | 이유 |
|------|-----|------|
| `model` | `opus` | 최신 Opus 를 자동으로 따라간다 |
| `effortLevel` | `xhigh` | 사용자 결정(2026-11-04). **프로젝트 설정에 있어야 한다** — 사용자 전역 설정의 이 키는 Opus 5.5 이상에서 무시된다 |
| `fastMode` | `false` | 사용자 결정(2026-07-30, 속도보다 품질). 기본값과 같지만 결정의 표시로 남긴다 |
| `attribution` | 빈 값 | 커밋에 작성 도구 문구를 넣지 않는다 |
| `permissions.deny` | 강제 푸시(`--force`·`-f`), `reset --hard`, `filter-branch` | 되돌릴 수 없는 명령만 막는다. `--force-with-lease` 는 허용 — 원격이 아는 상태일 때만 덮는다 |
| `autoMemoryDirectory` | `E:/dev/KoEnVue/.claude/memory` | C: 드라이브가 주기적으로 초기화돼 메모리를 저장소에 둔다 |

권한 확인 생략(`bypassPermissions`)은 프로젝트 설정으로 켤 수 없고(2.1.257 부터) 사용자 전역 `~/.claude/settings.json` 에 있다. C: 가 초기화되면 그 파일에서 다시 켜야 한다.

브랜치와 PR 없이 main 에 바로 커밋하고, 커밋은 항상 푸시까지 한다.

## 6. 메모리와 비밀 정보

- `.claude/memory/` 가 자동 메모리의 실제 위치이며 git 으로 추적한다. 새 메모리는 커밋해야 다른 장비로 간다. 저장소 경로가 다른 장비에서는 `autoMemoryDirectory` 를 그 경로로 바꿔야 한다.
- 메모리와 `docs/sessions/` 는 GitHub 에 올라간다. 비밀번호, API 키, 개인정보, 회사 기밀을 적지 않는다.
- 턴 기록은 흔한 비밀값 형식(GitHub·Anthropic·AWS·Slack 토큰, JWT, 개인 키, `password=` 류)을 가리지만 개인정보나 비표준 형식은 걸러내지 못한다. 메모리와 커밋 내용은 가리지 않는다.

## 7. 고칠 때 알아 둘 것

- **스킬의 명령 자동 실행** — `!` 는 줄 맨 앞이나 공백 바로 뒤에서만 인식된다. `` `!`cmd`` `` 처럼 백틱으로 한 번 더 감싸면 실행되지 않고 글자로 남는다. 명령이 0 이 아닌 코드로 끝나면 스킬 전체가 중단된다.
- **같은 이름** — 프로젝트 스킬이 내장 명령과 이름이 같으면 내장 명령을 가린다(`plan`, `resume` 등을 쓰지 않는다).
- **Stop 의 additionalContext** 는 다음 턴이 아니라 그 자리에서 Claude 를 다시 깨운다. 같은 내용을 반복해 보내면 커밋할 때까지 빈 턴이 이어지므로 지문과 `stop_hook_active` 로 막는다.
- **출력이 버려지는 이벤트** — InstructionsLoaded 와 SessionEnd 의 출력은 쓰이지 않고, PreCompact 의 출력은 요약 지침으로 쓰인다. 압축 뒤 안내는 SessionStart(`source=compact`)에서 한다.
- **transcript 를 읽지 않는다** — 마지막 응답은 Stop 입력의 `last_assistant_message` 로 받는다. (session-end 는 편집 파일 목록 때문에 예외)
- **세션 시작 안내에 규칙을 넣지 않는다** — 변하지 않는 규칙은 CLAUDE.md 에 둔다. hook 출력은 10,000자에서 잘린다.
- **워크플로우 인자** 는 객체로도 문자열로도 온다. `readArg` 를 거쳐 읽는다.
- **검증** — hook 과 스크립트는 정상 상태만 보지 말고 임시 저장소에서 실패 상황(연결 실패, 충돌, 다른 세션, 커밋 거부)을 만들어 확인한다.

## 8. 변경 이력

**2026-12-20 정비** — 공식 문서(Claude Code 2.1.353)와 대조해 효과가 없거나 내장 기능과 겹치는 것을 걷어 냈다. 되살리려면 `git show e38ba8c:<경로>`.

| 뺀 것 | 이유 |
|-------|------|
| hook: CLAUDE.md 줄 수 검사 | InstructionsLoaded 의 출력은 버려져 한 번도 전달되지 않았다 |
| hook: 압축 직전 안내 | 지원되지 않는 출력 방식. 압축 뒤 SessionStart 가 대신한다 |
| hook: statusline | 데스크탑 앱에 표시되지 않는다(2026-07-29 화면 확인) |
| C:↔E: 메모리 복사(`Sync-Memory`) | 메모리를 저장소에서 직접 읽고 쓰는 것이 확정돼, 아무도 읽지 않는 사본이었다 |
| 스킬: plan · harness-status · cleanup-worktrees · sync-docs | 내장 `/plan` · `/doctor` · 워크트리 자동 정리와 겹침. sync-docs 는 docs-keeper 호출 한 줄과 같다 |
| 에이전트: explorer · planner · historian | 내장 Explore·Plan 과 겹침. 세션 정리는 대화를 가진 메인 세션이 직접 쓰는 편이 정확하고 싸다 |
| 워크플로우: codebase-audit · design-compare · harness-optimize | 세션 기록에 7월 이후 실행 흔적이 없거나 `/doctor prompt-audit` 로 대체 |
| 설정: `alwaysThinkingEnabled` 등 기본값과 같은 키, 프로젝트의 `defaultMode` | 있으나 없으나 같다 |

이전 경위는 git 이력과 [improvement-plan/](improvement-plan/INDEX.md) 의 AUDIT 문서에 있다.
