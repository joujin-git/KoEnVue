# PR-32: 컨텍스트 메뉴 위 플로팅 배지·커서 헤일로 일관 숨김 (WFP 이중축)

> 상태: **✅ implemented** — 2026-07-24, main 직접. Tier-1 build/test/publish + reviewer ✅. 수동 smoke는 사용자 확인.
>
> 후속 (2026-09-17): 포인터 판정 대상을 `OverlaySuppressTarget { Badge, CursorHalo }` 로 분리(`includeSystemInputProcesses` 대체) — **바탕화면·작업 표시줄 위에서는 한/영 배지를 숨기지 않음**(커서 헤일로는 유지, 클릭해 포커스가 넘어가면 FG 축이 숨김). 아래 본문(설계·smoke)은 당시 기록이며, 현행은 [implementation-notes § System filter](../implementation-notes.md#system-filter-8-conditions). **사용자 실기 확인 (2026-09-17, 커밋 `1f6c558` publish 빌드) — 4항목 정상**: ① 바탕화면·작업 표시줄 위 배지 표시 ② 작업 표시줄·바탕화면 우클릭 메뉴 위 배지 숨김 유지 ③ 바탕화면 클릭 시 배지 숨김 ④ 작업 표시줄 버튼으로 앱 전환 시 배지 깜박임 없음.
>
> 후속 (2026-11-04): 화면 보호기 프로세스(`*.scr`, `DefaultConfig.IsScreenSaverProcess`) 위는 배지·헤일로 공통 숨김 — 헤일로가 주기 재-topmost 로 화면 보호기 위에 보이던 문제. 클래스명 현지화로 프로세스 판정. 상세는 위 implementation-notes 절.
>
> 후속 (2026-12-10): 바탕화면(`Progman`/`WorkerW`) 위에서는 커서 헤일로도 숨기지 않음 — 바탕화면은 맨 아래 창이라 topmost 헤일로가 가려지지 않는다(사용자 결정). 판정 함수를 `DefaultConfig.IsDesktopClass`(두 대상 공통 예외)·`IsTaskbarClass`(배지만 예외)로 분리. 위 2026-09-17 후속의 「커서 헤일로는 유지」는 이제 작업 표시줄에만 해당. **확인 (커밋 `4425862` publish 빌드)**: 메인 실측 — 빈 폴더·기본 설정, 커서를 바탕화면(루트 `Progman`)에 두면 헤일로 창이 커서 중심으로 이동·CAPTUREBLT 캡처에 보임, 공식 v1.0.5.0 대조군은 안 보임, 작업 표시줄 위는 둘 다 숨김. 사용자 실기 — 포터블 교체 후 바탕화면 위 헤일로 표시 정상. **사용자 실기 2 (`cedbe50` 빌드)** — 바탕화면 우클릭 **클래식 메뉴**(「추가 옵션 표시」) 위 헤일로 숨김 ✅, **Win11 새 메뉴** 위에서는 헤일로가 **보임** ✗. 실측으로 원인 확인: 새 메뉴는 WinUI 팝업(`Microsoft.UI.Content.PopupWindowSiteBridge`, 소유자 `XamlExplorerHostIslandWindow_WASDK`)이라 루트 클래스 판정이 놓쳤다 — 바탕화면 예외와 무관한 기존 빈틈. 포인터 축에 소유자 클래스 판정을 더했다(아래 후속). 상세 설정 창 열고 닫기·설정 저장 순간 헤일로 표시 ✅. Win+D 로 보인 바탕화면 위 헤일로 표시 — 사용자 실기 ✅ (2026-12-10, `e128cd0` 빌드). 보조 모니터 작업 표시줄 위 헤일로 숨김 — 사용자 실기 ✅ (같은 날, 이후 포터블 빌드).
>
> 후속 (2026-12-10 오후): 포인터 축이 루트가 아니면 소유자 사슬을 클래스 규칙 + 같은 프로세스 조건으로 한 번 더 판정(`OverlaySuppressProbe.IsSuppressRootOrOwner` / `MatchesSuppressOwner` — FG 조건 4-b 와 같은 규칙). Win11 새 컨텍스트 메뉴 위에서 배지·헤일로 모두 숨김. 다른 WinUI 앱 팝업(소유자 = 그 앱 창)·바탕화면 소유 대화상자는 숨기지 않음. 상세는 [implementation-notes → Pointer suppress 축](../implementation-notes.md). **1차(`1a3a3d2`) 사용자 실기 ✗** — 새 메뉴 위 헤일로 여전히 보임: 헤일로가 루트 판정만 직접 불러 소유자 판정이 닿지 않았다(배지 쪽은 로그에 「Pointer suppress HIDE」). 2차에서 진입점을 하나로 모으고 루트 판정을 private 으로 닫았다. **확인**: 단위 테스트(클래스·프로세스 규칙 + 실제 창 진입점 — 소유자 사슬을 끄면 실패하는 음성 대조) ✅. **2차(`7e14fd3`) 사용자 실기** — 바탕화면 새 메뉴 위 헤일로 숨음 ✅, 탐색기 창 안의 새 메뉴 위는 보임 ✗(실측: 같은 WinUI 팝업인데 소유자가 탐색기 창 `CabinetWClass` 라 소유자 판정 밖).
>
> 후속 3차 (2026-12-10): **explorer 프로세스의 WinUI 팝업 = 컨텍스트 메뉴**(`DefaultConfig.IsShellWinUiPopup`) — `#32768` 처럼 배지·헤일로 공통 숨김, 고정 정책. 사용자 결정 「탐색기가 띄운 WinUI 팝업만」(다른 앱 WinUI 팝업은 Tier D 그대로 비대상). **확인**: 테스트(규칙을 끄면 실패하는 음성 대조) ✅ · **3차(`e128cd0`) 사용자 실기 ✅** — 탐색기 창 안의 새 메뉴·바탕화면 새 메뉴 위에서 헤일로·한/영 배지 모두 숨고, 메뉴를 닫으면 둘 다 다시 보임. Win+D 도 같은 빌드로 사용자 실기 ✅. 보조 모니터 작업 표시줄 위 헤일로 숨김도 사용자 실기 ✅. ⊘ 탐색기 명령 모음 드롭다운은 따로 확인 안 함.
>
> 선행: PR-26 (강제 Show + 레벨 HIDE) · 세션 2026-07-24 (우클릭 dismiss 보류, `#32768` 축 권고)

## 동기

클래식 컨텍스트 메뉴(`#32768`)는 **포그라운드를 뺏지 않는** 경우가 많다. 메인은 FG+`SystemFilter`, 커서는 `WindowFromPoint`+같은 hide 목록이라, 목록에만 `#32768`을 넣으면 **커서만 숨고 메인은 앱 위에 남는다**.

목표: **식별 가능한 컨텍스트 메뉴·기존 셸 hide 표면** 위에서 메인·커서가 **최대한 동일하게** 숨김. 기존 Show/HIDE 레이스(히스테리시스·Forced Show·clickDismiss)를 깨지 않음.

## 범위

| Tier | 대상 | v1 |
|------|------|----|
| A | 클래식 팝업 `#32768` (탐색기·앱 `TrackPopupMenu`) | **필수** |
| B | 기존 `SystemHideClasses` / `ShellExperienceHost` 등 | **유지 + WFP 보강** |
| C | 앱 자체 메뉴 (`#32768`) | A에 포함 |
| D | WinUI/`Popup`/브라우저 커스텀 | **비보장** |

**비포함**: 우클릭 dismiss 확장 · WinEvent `MENUPOPUPSTART/END` · Start/Search 메인 숨김 통일 · `WS_EX_TOOLWINDOW` 단독.

## 설계 (A안)

```text
hideMain = FgFiltered(히스테리시스 유지)  OR  PointerSuppress(즉시)
showMain = !FgFiltered AND !PointerSuppress  (+ UserHidden / clickDismiss)
```

| 축 | 판정 | 타이밍 |
|----|------|--------|
| FG | `SystemFilter.ShouldHide` (기존 8조건) | `HideHysteresisPolls` |
| Pointer | `WindowFromPoint` → `GA_ROOT` → `#32768` ∪ SystemHide* | **즉시** |

- **단일 진실원**: `App/Detector/OverlaySuppressProbe` — 커서 `IsOverShellUi` 치환.
- **Start/Search**: 커서만 `IsSystemInputProcess` (메인 표시 정책 불변).
- **`#32768`**: `Win32Constants.PopupMenuClass` const. FG `DefaultSystemHideClasses`에는 **넣지 않음**(프로브 전용 — 목록 오염 방지). FG가 드물게 `#32768`이어도 Pointer 축이 잡음.

### 우클릭 dismiss 보류

메뉴 생존을 모르고, Shift+F10/앱키/터치를 못 잡으며, 메뉴 생성 전 dismiss → 이후 Show 레이스만 키움. **창 판정(WFP)** 이 정답.

## 구현 체크리스트

1. [x] `Core/Native/Win32Types.cs` — `PopupMenuClass = "#32768"`
2. [x] `App/Detector/OverlaySuppressProbe.cs` — `MatchesSuppressRoot` / `IsSuppressRoot` / `IsPointerOverSuppressSurface`
3. [x] `Program.TryHandleFilter` — Pointer 즉시 HIDE (히스테리시스 우회)
4. [x] `Program.TryShowIndicatorIfForegroundAllowed` — Pointer면 Show 스킵
5. [x] `CursorOverlay` — 동일 프로브 (`includeSystemInput: true`)
6. [x] 단위테스트 — `MatchesSuppressRoot` (라이브 WFP 비의존)
7. [x] docs: INDEX / CHANGELOG / architecture / implementation-notes / config-reference

## 검증

**Tier-1** (2026-07-24): `dotnet build` 0/0 · `publish` 5,094,400 B · `dotnet test` **117/117 PASS** · DllImport(cs) 0 · reviewer ✅.

**수동 smoke** (사용자)1. 탐색기 빈곳 우클릭 → 메인·커서 둘 다 숨김
2. 메모장 등 앱 우클릭 메뉴 위: 동일
3. 작업표시줄/바탕 우클릭 (Win11): 둘 다 숨김 (회귀)
4. 메뉴 닫은 직후: 메인 복귀·깜박임 없음
5. 메뉴 연 채 한/영 토글: 메뉴 위면 계속 숨김
6. 트레이 KoEnVue 메뉴: 회귀 없음
7. Start/Search: 메인 표시 · 커서 숨김
8. 탐색기 클릭 직후: FG 히스테리시스 깜박임 없음
9. clickDismiss 후 복귀·직후 메뉴: 정상
10. (비보장) Chrome 페이지 메뉴

## 대안 (기각·보류)

| 안 | 판정 |
|----|------|
| 목록에 `#32768`만 추가 | **기각** — 메인 잔류 |
| 우클릭 dismiss | **보류** |
| WinEvent 메뉴 훅 | **보류** (smoke 실패 시) |
| Core 풀 프로브 | **기각** (P6 — const만 Core) |
