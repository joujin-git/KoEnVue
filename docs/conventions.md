# Conventions

Enforcement rules, code style policies, and .NET 10 / NativeAOT compatibility notes. Companion to [CLAUDE.md](../CLAUDE.md) — this file is the normative source for "what gets rejected in review".

Related: [architecture.md](architecture.md) (structural rules), [implementation-notes.md](implementation-notes.md) (non-obvious implementation choices).

> **모든 invariant grep 명령에 `--untracked` 옵션을 붙인다** (2026-12-11). 리뷰는 보통 커밋 전에 도는데, 이 옵션이 없으면 git 의 grep 은 아직 커밋하지 않은 새 파일을 건너뛰어 그 안의 위반을 놓친다. `--untracked` 는 `.gitignore` 를 지키므로 `bin/`·`obj/` 는 여전히 제외된다. 커밋된 트리에서는 결과가 같다. Tessel 하네스 이식 중 발견 — 새 grep 을 추가할 때도 이 옵션을 붙인다.

---

## Hard constraints (P1–P6)

| Rule | Description |
|------|-------------|
| **P1** | Zero external NuGet packages. .NET 10 BCL + Windows API only |
| **P2** | UI text defaults to Korean. Log messages and config keys in English |
| **P3** | No magic numbers → `const`/`enum`/config. No string comparisons → `enum`. koenvue_config.json 의 3-상태 이상 키는 enum + `[JsonStringEnumMemberName]` (PR-06 D4) |
| **P4** | No duplicate implementations — the same functionality must never be re-implemented in a second location; always reach for the shared module |
| **P5** | `app.manifest` UAC `asInvoker` (PR-03, v0.9.3.0) — **invariant 유지** (런타임/매니페스트 둘 다 admin 전제 금지). exe 폴더가 user-non-writable 인 경우 `%LOCALAPPDATA%\KoEnVue\` 로 koenvue_config.json/koenvue.log 자동 fallback ([App/Config/PortablePath](../App/Config/PortablePath.cs)). schtasks 시작 등록은 기본 `LeastPrivilege`. **PR-15 (v0.9.4.0)** — 사용자 선택적 `admin_elevation: bool` (default `false`) 옵션 도입: ON 시 (a) 단일 실행은 [App/Bootstrap/AdminElevation](../App/Bootstrap/AdminElevation.cs) 가 `ShellExecuteW("runas")` 로 자기 재실행 (UAC 1회), (b) 부팅 자동 시작은 schtasks `<RunLevel>HighestAvailable</RunLevel>` 분기 (UAC 등록 시 1회, 부팅마다 0). 매니페스트는 `asInvoker` 그대로 — PR-03 의 default UAC 0 정책 보존 (옵션 비활성이 default) |
| **P6** | One-way layer dependency: `App/` may import `Core/`, but `Core/` must not import `App/` |

### P4 in practice

Centralized modules enforced across the codebase:

| Concern | Authoritative module |
|---------|----------------------|
| DPI | [Core/Dpi/DpiHelper](../Core/Dpi/DpiHelper.cs) |
| Color conversion | [Core/Color/ColorHelper](../Core/Color/ColorHelper.cs) |
| GDI handles | [Core/Native/SafeGdiHandles](../Core/Native/SafeGdiHandles.cs) (`SafeFontHandle`, `SafeIconHandle`, ...) |
| P/Invoke | [Core/Native/*](../Core/Native/) |
| Structs / constants | [Core/Native/Win32Types.cs](../Core/Native/Win32Types.cs) (`Win32Constants` class — SM/WS/DWMWA/`LOWORD_MASK`/`KEY_PRESSED`/etc.) |
| 32bpp DIB 픽셀당 바이트 (`BytesPerPixel`) | [Core/Windowing/DibSectionFactory](../Core/Windowing/DibSectionFactory.cs) (`public const int BytesPerPixel = 4` — DIB 생성처가 stride 단일 진실원, 두 렌더 엔진이 참조) |
| Win32 dialog metrics + `WNDCLASSEXW` 등록 | [Core/Windowing/Win32DialogHelper](../Core/Windowing/Win32DialogHelper.cs) |
| Modal dialog loop | [Core/Windowing/ModalDialogLoop](../Core/Windowing/ModalDialogLoop.cs) |
| Dialog scroll helpers | [Core/Windowing/ScrollableDialogHelper](../Core/Windowing/ScrollableDialogHelper.cs) |
| Layered overlay engine | [Core/Windowing/LayeredOverlayBase](../Core/Windowing/LayeredOverlayBase.cs) |
| Overlay animation | [Core/Animation/OverlayAnimator](../Core/Animation/OverlayAnimator.cs) |
| JSON settings pipeline | [Core/Config/JsonSettingsManager\<T\>](../Core/Config/JsonSettingsManager.cs) |
| Tray icon | [Core/Tray/NotifyIconManager](../Core/Tray/NotifyIconManager.cs) |
| HTTP(S) GET (lightweight) | [Core/Http/HttpClientLite](../Core/Http/HttpClientLite.cs) |
| Async logging | [Core/Logging/Logger](../Core/Logging/Logger.cs) |
| HWND → class/process | [Core/Windowing/WindowProcessInfo](../Core/Windowing/WindowProcessInfo.cs) |

Before adding a new helper: **grep Core/ first**.

#### P4 sub-rule — 수치/색상 디폴트는 `DefaultConfig` 단일 진실원 (PR-05)

`AppConfig` 의 init 디폴트 / `Settings.Validate` 의 `Math.Clamp` 인자 / `SettingsDialog.Fields.cs` 의 `Int/Dbl` min/max 인자 / `ScaleInputDialog.Scale{Min,Max}Value` 의 4-축이 모두 [App/Config/DefaultConfig.cs](../App/Config/DefaultConfig.cs) 의 const 를 참조한다. **한 곳에서 값을 변경하면 자동으로 네 곳이 따라가야 한다** — 리터럴을 손으로 동기화하면 다이얼로그 입력 → Validate 사이에서 silent 보정이 발생할 수 있다.

규약:

- 새 `AppConfig` 수치 필드 디폴트: `public int X { get; init; } = DefaultConfig.X;` 형태로 const 참조 — 인라인 리터럴 금지.
- 새 `Settings.Validate` clamp 범위: `Math.Clamp(value, DefaultConfig.MinX, DefaultConfig.MaxX)` — 0/100 등 리터럴 인자 금지.
- 새 다이얼로그 입력 필드: `Int("...", DefaultConfig.MinX, DefaultConfig.MaxX, getter, setter)` — 다이얼로그 hand-sync 금지.
- 4-색 preset 추가 시 [App/Config/ThemePresets.cs](../App/Config/ThemePresets.cs) 의 `ThemeColors` record + `_presets` Dictionary 항목 추가 — `Theme.X => backed with { HangulBg=..., ..., NonKoreanFg=... }` 의 6-필드 반복 금지.
- `AppConfig.cs` 의 모든 numeric init 디폴트가 `DefaultConfig.*` const 를 참조한다 (PR-17, v0.9.5.0). 동일 값을 두 곳에 두면 `fd4373c` 의 "빌드 디폴트 동기화" 류 작업이 누락 누적을 못 잡는다. 검증: `git grep --untracked -nE "\}\s*=\s*-?[0-9]+(\.[0-9]+)?\s*;" App/Models/AppConfig.cs` → 0 매치 (array `];` / enum cast `(X)0` / nested record nullable 디폴트는 의도적으로 제외).
- `TrayQuickOpacityPresets` 배열 디폴트 `[0.95, 0.85, 0.6]` 도 `DefaultConfig` 단일 진실원으로 통일 (감사 High ④, 2026-06-01) — `TrayQuickOpacity1/2/3` const 3개 + `static double[] TrayQuickOpacityPresets => [...]` property. property(`=>`) 라 호출마다 새 배열을 반환해 `static readonly` 배열 공유로 인한 의도치 않은 변형 위험 0. 이전엔 같은 리터럴이 5곳(`AppConfig` init / `Settings.EnsureSubObjects` 폴백 / `SettingsDialog.Fields` getter fallback 3 + `SetPresetAt` 확장 기본값 2)에 흩어져 있었음. getter fallback 은 개별 const(`TrayQuickOpacity1/2/3`) 를, 배열 폴백은 property 를 참조. **위 array `];` 제외 규칙이 이 배열 디폴트를 자동으로는 못 잡으므로** `AppConfig.TrayQuickOpacityPresets` 가 `DefaultConfig.TrayQuickOpacityPresets` 를 참조하는지 수동 확인 필요.
- `Math.Clamp` 류 표현식 인자의 리터럴도 const 화 대상 (감사 High ⑤, 2026-06-01). `Tray.ApplyQuickOpacity` 의 `Math.Clamp(preset * idleRatio, 0.1, 1.0)` → `Math.Clamp(..., DefaultConfig.MinOpacity, DefaultConfig.MaxOpacity)` (SettingsDialog opacity 필드가 이미 쓰던 const 재사용). **invariant grep 한계 메모**: 위 `\}\s*=\s*리터럴\s*;` 가드는 *init 디폴트* 만 잡고 **(a)** `Math.Clamp(expr, 리터럴, 리터럴)` 처럼 식 인자에 박힌 매직 넘버와 **(b)** getter fallback 의 디폴트 리터럴(`GetPresetAt(..., 0.95)`) 은 못 잡는다 — 감사가 ④⑤를 수동 리뷰로 발견한 이유. 새 clamp/fallback 작성 시 리터럴 금지를 코드 리뷰에서 직접 확인.
- **비-numeric(색상/문자열/배열) 디폴트도 `DefaultConfig` 단일 진실원** (감사 묶음 2, DUP-1, 2026-06-02 — PR-17 numeric 축의 비-numeric 완성). 위 numeric init invariant 가 잡는 `AppConfig` 수치 디폴트와 동일 정신으로, 상태 색상 7개 (`DefaultHangulBg`=`#1A73E8` 등 Bg/Fg 6 + `DefaultBorderColor`; 2026-11-04 `DefaultCapsLockColor`=`#9333EA` 추가로 8개) · 인디케이터 폰트/라벨 4개 (`DefaultIndicatorFontFamily`=`맑은 고딕` + 라벨 3) · 오버레이 클래스명 (`DefaultOverlayClassName`=`KoEnVueOverlay`) const + 시스템 숨김 배열 2개 (`DefaultSystemHideClasses`/`DefaultSystemHideProcesses`) property 를 [DefaultConfig.cs](../App/Config/DefaultConfig.cs) 단일 진실원으로 추출. `AppConfig` 14 init 디폴트 (`CapsLockColor` 추가로 15) + `Settings.EnsureSubObjects`/`ValidateAdvanced` 폴백이 모두 본 const/property 참조 — 이전엔 같은 리터럴이 양쪽에 흩어져 "양쪽 수기 유지" 주석에 의존했음 (한쪽만 바꾸면 silent 불일치). 배열은 property(`=>`) 라 호출마다 새 배열 반환 (`TrayQuickOpacityPresets` 패턴 — 공유 변형 위험 0). **위 numeric init `\}\s*=\s*리터럴\s*;` 가드는 string/array 디폴트를 의도적으로 제외(array `];` 제외 규칙)하므로** 비-numeric 축은 별도 회귀 차단 invariant 로 가드 — `git grep --untracked '"#1A73E8"\|"#9333EA"\|"맑은 고딕"\|"KoEnVueOverlay"\|"Progman"\|"ShellExperienceHost"' App/Models/AppConfig.cs App/Config/Settings.cs` → **0 매치** (색상/폰트/클래스명/숨김 클래스·프로세스 리터럴은 `DefaultConfig.cs` 만 정의 보유, 두 소비처는 const/property 참조만). 색상 리터럴은 **현재 `DefaultHangulBg`·`DefaultCapsLockColor` 값**을 따라간다 — 기본값을 바꾸면 이 grep 도 함께 갱신(2026-11-04 `#16A34A`→`#1A73E8`, 같은 날 `#9333EA` 추가). PR-17 의 numeric init invariant 와 **형제 가드**.
- **"같은 의미의 const 가 다른 파일에 이미 존재하는데 인라인 매직 넘버가 잔존" 단일화** (감사 묶음 1, 2026-06-02). config 디폴트가 아닌 코드 상수도 같은 정신 — 이미 단일 진실원 const 가 있으면 인라인 리터럴 금지. 묶음 1 에서 통일한 자리: 32bpp DIB 픽셀당 바이트 `4` → [`DibSectionFactory.BytesPerPixel`](../Core/Windowing/DibSectionFactory.cs) (DIB 생성처가 stride 진실원, 두 렌더 엔진 `LayeredOverlayBase`·`LayeredCursorBase` 가 `w*h*BytesPerPixel`·`i*BytesPerPixel` 참조 — `CursorRenderer` 에 이미 있던 동명 const 의 Core 짝); `GetAsyncKeyState` 눌림 비트 `0x8000` → [`Win32Constants.KEY_PRESSED`](../Core/Native/Win32Types.cs) (`Program.IsDragModifierPressed` 의 지역 const + `LayeredOverlayBase` Shift 감지 인라인 단일화 — App·Core 공유라 Core 배치); WM_COMMAND/WM_VSCROLL `& 0xFFFF` → [`Win32Constants.LOWORD_MASK`](../Core/Native/Win32Types.cs) (다이얼로그 5곳 — `Program.cs` 만 쓰던 기존 const 로 통일); `points-per-inch 72` → `LayeredOverlayBase.PointsPerInch` (`Win32DialogHelper.PointsPerInch` 의 형제 — 공용화 대신 엔진 로컬 const 채택); premultiply 알파 최대 `255` → `byte.MaxValue` (곱셈·`a==255` 가드만; 나눗셈 `b*a/255` 류는 의미 보존 위해 리터럴 유지). HttpClientLite (`HttpStatusOk`/`MaxResponseBytes`)·UriLauncher (`ShellExecuteSuccessThreshold`) 등 모듈 로컬 단일 사용 const 는 해당 파일 안에 둠 (Win32 도메인 상수 아님). **보존 예외** — `WinHttp.cs` 미사용 const 4개 (감사 HC-17) 는 사용 중 상수의 짝/대안이라 제거하지 않음 (참고용 미사용 — dead 아님).

### P6 verification invariants

Run at the repo root. **Each grep must match the expected count in its trailing `#` comment; a grep with no annotation must return 0 matches.** 기대값의 단일 진실원은 각 줄의 주석이다 — 아래 블록에는 의도적으로 0 이 아닌 기대값(예: `1+` / `≥1` / `**3**`)을 가진 grep 이 섞여 있으므로, "전부 0" 으로 일괄 판정하면 정상 통과 중인 항목을 위반으로 오판한다. **그런 grep 의 개수는 여기 적지 않는다** — 가드가 추가될 때마다 낡는다(이 자리에 "13개" 가 적힌 채 실제 16개와 어긋나 있던 것을 2026-09-17 정정). 세는 기준: 주석의 **기대값 표기** — 출처 라벨 뒤 `:` 바로 다음(`PR-15: 3`, `PR-18: 0`)이나 굵게 쓴 값(`**5**`), `N+` · `≥N` — 가 0 보다 크면 0 이 아닌 항목이고, 기대값 표기가 없거나 `0` 이면 0 매치 항목이다. 주석 속 이슈·PR 번호(`확정 #28`, `PR-18 5/5`) 같은 다른 숫자는 기대값이 아니다. 판정은 개수 대조가 아니라 **줄마다** 실제 매치 수를 그 줄의 주석과 비교한다.

```bash
git grep --untracked "KoEnVue\.App"      Core/   # P6 namespace gate
git grep --untracked "ImeState"          Core/   # Risk 4 enum gate
git grep --untracked "NonKoreanImeMode"  Core/   # Risk 4 enum gate
git grep --untracked "DllImport" -- '*.cs'       # banned, use [LibraryImport] — docs 노이즈 제외
git grep --untracked -E "Hangul|English|NonKorean" Core/   # PR-08 IME 어휘 게이트
git grep --untracked "맑은 고딕"          Core/   # PR-08 한국어 폰트 어휘 게이트
git grep --untracked "requireAdministrator"     app.manifest   # P5: asInvoker only (manifest invariant)
git grep --untracked "RunAsVerb"                App/Bootstrap/ # PR-15: 1+ (AdminElevation 의 verb="runas" const 추출 후 실 호출 site 검증 — PR-15 도입 당시 "ShellExecuteW.*runas" grep 은 doc comment 만 매치하고 ShellExecuteW(..., RunAsVerb, ...) 실 호출은 미매치되는 stale 상태)
git grep --untracked "GetTokenInformation"      Core/Native/   # PR-15: ≥1 presence (선언·호출·주석 — 카운트 drift OK, Advapi32 RID 추출)
git grep --untracked "RunLevelHighestAvailable" App/Startup/   # PR-15: 3 (const + BuildStartupTaskXml 사용 1 + SyncStartupPathCore 기대값 비교 1)
git grep --untracked "RelaunchParentPidEnvVarName" App/Bootstrap/   # PR-15 후속 fix: 4 (const + 사용 3 — KOENVUE_RELAUNCH_PARENT_PID)
git grep --untracked "Win32Constants.MB_OK"        App/             # AUDIT 묶음 3 후: **3** (AdminElevation / SettingsDialog / Tray.ShowMessage). **핵심 invariant 는 카운트가 아니라** App/UI `MessageBoxW` 단일 OK 버튼이 100% named `Win32Constants.MB_OK` (positional uType=0 금지, 아래 두 줄) — 카운트는 헬퍼 추출마다 변하므로 정성 패턴이 단일 진실원
git grep --untracked -E "uType:\s*0\b"             App/             # PR-15 후속 fix #2: 0 (named argument 형태의 매직 넘버 0 잔존 없음)
git grep --untracked -nE "User32\.MessageBoxW\([^)]*,\s*0\s*\)" App/  # PR-15 후속 fix #2 cleanup: 0 — positional uType=0 금지
git grep --untracked "AdminElevationChangeNotice"  App/           # PR-15 후속 fix #3: 4 (I18n 3 + Tray 1)
git grep --untracked -E "ClearReentryGuard|SetRelaunchParentPidForTrayRestart" App/   # PR-15 후속 fix #3: 0
git grep --untracked "IsCurrentProcessElevated()" App/UI/   # 호출 site **2** (Tray.Menu.cs 메뉴 체크 OR + Tray.OpenConfigFile elevated→explorer 분기). 주석 매치 포함 시 텍스트 카운트는 더 클 수 있음 — **호출 카운트만** 게이트
git grep --untracked "MenuAdminElevationExternal" App/   # PR-15 후속 fix #5: 4 (I18n 3 + Tray.Menu 1)
git grep --untracked -n "User32.UpdateLayeredWindow" Core/Windowing/LayeredOverlayBase.cs   # PR-18: 0 (LayeredWindowBlit 위임)
git grep --untracked -n "User32.UpdateLayeredWindow" Core/Windowing/LayeredCursorBase.cs    # PR-18: 0 (LayeredWindowBlit 위임)
git grep --untracked -n "Gdi32.CreateDIBSection"     Core/Windowing/LayeredOverlayBase.cs   # PR-18: 0 (DibSectionFactory 위임)
git grep --untracked -n "Gdi32.CreateDIBSection"     Core/Windowing/LayeredCursorBase.cs    # PR-18: 0 (DibSectionFactory 위임)
git grep --untracked -nE "private static volatile IntPtr (_hwndMain|_hwndOverlay|_hwndCursorOverlay)" Program.cs   # PR-18 5/5: 3
git grep --untracked "ModalDialogLoop.RejectReentry()" App/ Core/   # AUDIT §A: **5** (다이얼로그 3종 Show 프롤로그 + Tray.ShowMenu 1차 방어 + DialogShell.Run 2차 방어). **카운트로는 "Show() 첫 문장인가"를 못 잡는다** — 위치가 프롤로그 뒤로 밀리면 이 grep 은 그대로 5 이면서 결함은 되살아나므로, 위치 invariant 는 `ModalReentryGuardTests` 가 정적 필드 보존으로 고정
git grep --untracked -nE "SetForegroundWindow\(ModalDialogLoop\.ActiveDialog\)" App/ Core/   # AUDIT §A: 0 — 재진입 시 포커스 복원은 RejectReentry 단일 구현 (P4). 호출처가 직접 복원하면 센티넬(-1) 예외 처리가 복제된다
git grep --untracked -n "Settings\.Save(" -- '*.cs'   # bug-hunt 확정 #28·#47: **1** (Program.SaveAndSync 단일 진입점). 저장 경로가 헬퍼를 우회하면 3-way 병합으로 들어온 값에 **전이 재적용이 통째로 빠진다** — 커서 헤일로·트레이·로거가 병합 전 값에 고정되고, Save 의 mtime self-bump 가 핫리로드까지 막아 자기치유도 없다
git grep --untracked -n "ApplyConfigTransition(" Program.cs   # bug-hunt 확정 #28·#47 + 3차 C: **4** (정의 1 + 호출 3 — HandleConfigChanged 핫리로드 · SaveAndSync 병합 · HandleMenuCommand 의 updateConfig 람다). 설정 교체를 앱 전역에 반영하는 경로는 이 셋뿐이어야 한다. **3차 C 로 늘었다** — 람다가 적용자를 자체 나열하던 동안 그 목록에서 Logger 만 빠져, 상세 설정에서 바꾼 로그 설정이 재시작 전까지 반영되지 않았다
git grep --untracked -nE "Logger\.(SetLevel|Initialize)\(" Program.cs   # bug-hunt 3차 C: **4** (부팅 2 + ApplyConfigTransition 2). 런타임 로그 설정 적용은 전이 함수 **안에만** 있어야 한다 — 호출자가 자체 나열로 되돌아가면 이 카운트는 그대로면서 그 경로만 조용히 빠진다
git grep --untracked -n "InvalidateSessionPositions(" Program.cs   # bug-hunt 3차 Q: **2** (정의 1 + ApplyConfigTransition 호출 1). 단위 테스트는 이 함수를 직접 부르므로 **호출되는지는 검증하지 못한다** — 그쪽은 이 grep 이 고정한다
git grep --untracked -n "Tray.RunShellCall\|private static void RunShellCall" App/UI/   # bug-hunt 3차 A·B: **1** (정의만 — 호출은 같은 파일 안이라 Tray. 접두가 붙지 않는다). 셸 호출 가드가 이 헬퍼 밖으로 흩어졌는지 보는 보조 신호
git grep --untracked -nE "if \(_drainThread is null\)" Core/Logging/   # bug-hunt G1 (확정 #3·#9·#20·#36·#50): 0 — 로그 라우팅 판정은 `_route`(FileLogRoute) 단독. 스레드 필드로 되돌아가면 "아직 부팅 중" 과 "파일 로깅 꺼짐" 과 "초기화 실패" 가 다시 한 조건에 뭉쳐, 뒤의 둘이 아무도 비우지 않는 pre-init 버퍼로 샌다
git grep --untracked -n "RunExternal(_hwndMain" App/   # bug-hunt G10 (확정 #41): 0 — 외부 모달(MessageBoxW)의 표식은 **센티넬**이어야 한다(IntPtr.Zero 전달). `_hwndMain` 을 넘기면 RejectReentry 가 그것을 진짜 다이얼로그로 오인해 보이지 않는 0×0 메시지 창으로 포커스를 옮기고, 감지 루프가 self-HWND 가드에 매 틱 걸려 배지가 되살아나지 않는다
git grep --untracked -n "IsWindowVisible(hwndOwner)" Core/Windowing/ModalDialogLoop.cs   # bug-hunt G10 (확정 #29): **1** — 모달 종료 시 포커스 복원은 **가시 소유자에 한한다**. KoEnVue 의 소유자는 0×0 스타일 0 메시지 창이라 무조건 복원하면 위와 같은 상태가 된다
git grep --untracked -nE "Remove\(TrayRemoveReason [A-Za-z_]+\s*=" -- '*.cs'   # B-2 후속(2026-08-03): 0 — `Tray.Remove` 의 맥락 인자에 **기본값을 두지 않는다**. 기본값이 생기는 순간 새 호출부가 종료 문구를 조용히 물려받아, 재생성·트레이 해제 경로가 다시 `on shutdown` 으로 보고된다. 문구의 고유성 자체는 `WindowLifecycleTests` 가 고정하고, 이 grep 은 **호출부가 맥락을 명시하도록 강제하는 컴파일 타임 계약**이 유지되는지만 본다
git grep --untracked -n "_indicatorVisible = true" -- '*.cs'   # bug-hunt G4 (확정 #7·#17·#25·#37): 0 — 가시성 플래그는 **요청이 아니라 결과**로만 세운다(`_indicatorVisible = Animation.TriggerShow(...)`). 선-대입하면 NonKorean+Hide 가드가 표시 없이 숨김으로 빠질 때 true 로 박제되고, 애니메이터가 이미 Hidden 이면 onHidden 훅조차 발화하지 않아 되돌릴 기회가 없다. 이 플래그는 감지 스레드가 읽는 유일한 가시성 계약이다
```

> `RunLevel.*HighestAvailable` 의 기존 0-매치 가드는 PR-15 에서 무효화됨 — `BuildStartupTaskXml` 가 config 분기로 `HighestAvailable` 을 정당하게 emit. 대체 invariant 는 위 `PR-15` / `PR-15 후속 fix` 주석이 붙은 grep 묶음이고, **기대값은 각 grep 우측 주석이 단일 진실원** — 1+ / ≥1 / 3 / 4 로 서로 다르며 "각 1매치" 가 아니다. PR-18 의 가드 4개는 overlay/cursor 두 엔진이 `UpdateLayeredWindow` / `CreateDIBSection` 을 직접 호출하지 않고 `LayeredWindowBlit` / `DibSectionFactory` helper 에 위임함을 검증 (호출 단일화) — `ApplyPremultipliedAlpha` 는 의미 차이로 의도적 분기 보존이라 동일 가드 미적용.

Additional sub-rule — `App/Config/` must not import `App/Detector/`:

```bash
git grep --untracked "using KoEnVue\.App\.Detector" App/Config/                   → 0
```

**Risk 4** (the critical failure mode): letting `ImeState` leak into `Core/` would couple the generic layered-overlay engine to KoEnVue's IME problem domain and break reuse. The `OverlayStyle.LabelText : string` + `MeasureLabels : string[]` primitive boundary is the defense (PR-08 E1 일반화 — 이전 3-tuple `(Hangul, English, NonKorean)` 가 record struct 안에 IME 상태 이름을 박아 두었음). Similarly `OverlayStyle.IsBold : bool` keeps `FontWeight` out, `AnimationConfig.AlwaysMode : bool` keeps `DisplayMode` out, and `OverlayAnimator.SetDimMode(bool)` keeps `NonKoreanImeMode` out. IME 메시지 / WinEvent / HKL 파싱 9 상수는 [`App/Detector/ImeConstants.cs`](../App/Detector/ImeConstants.cs) 에 위치 (PR-08 E2). 다이얼로그 폰트 패밀리는 호출자가 주입 — `Win32DialogHelper.CreateDialogFont(uint dpiY, string fontFamily)` 시그니처에 명시, App 측 [`DefaultConfig.DefaultDialogFontFamily`](../App/Config/DefaultConfig.cs) 가 `"맑은 고딕"` 단일 진실원 (PR-08 E3).

---

## Silent catch policy

Policy for `catch` blocks in this codebase:

### 1. Type narrowing over bare `catch`

Replace `catch { }` with `catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)` (or whichever specific types the `try` body can actually throw). Logic bugs (`NullReferenceException`, `IndexOutOfRangeException`) propagate instead of hiding.

### 2. Wide catch allowed when narrowing is impossible

If the `try` body is a single P/Invoke or COM call and expected exception types can't be listed (e.g., `[PreserveSig]` COM path in `SystemFilter.IsOnCurrentVirtualDesktop`, or WinHTTP marshalling edge cases in `HttpClientLite.GetString`), keep `catch (Exception ex)` + logging. A single-line `try` means a wide catch can't mask logic bugs.

### 3. Log level

- Hot-path / modal-internal swallowing → `Logger.Debug`
- Rare catastrophic paths (`CleanupPositions` `Process.GetProcesses` failure, `Tray.Remove` 의 `NIM_DELETE` failure) → `Logger.Warning` — **단, 실패가 정상인 경로는 뺀다**: `Tray.Remove(TrayRemoveReason.Recreate)` 는 Explorer 가 방금 죽어 지울 셸 등록이 애초에 없으므로 `Logger.Debug`. 심각도는 *호출이 실패했는가* 가 아니라 **그 경로에서 실패가 이상한가**로 가른다 (2026-08-03 B-2 후속)
- Silent failures that will propagate to users if ignored → `Logger.Error`

### 4. Intentionally empty catches

These are allowed without logging because they have no recovery path:

- `Program.Main`'s crash writer fallback — Logger may be uninitialized, can't log anything anyway
- `JsonSettingsManager.Load`'s nested mtime catch inside the outer catch that already logs

Both have single-line try bodies so wide catch poses no masking risk.

### 5. Logger self-catches stay silent + narrowed

`Logger.FlushQueue` and `Logger.Initialize` cannot recursively use `Logger.*` for their own file I/O failures, so they avoid `Logger.*`, but narrow to `IOException or UnauthorizedAccessException` so logic bugs in the drain loop / init path crash the drain thread and surface. Both write a single `Trace.WriteLine` breadcrumb (the only safe sink mid-drain) so the debugger has a hint — `Initialize` on init failure, `FlushQueue` on write/rotate failure (감사 Medium ⑥, 2026-06-01). `FlushQueue` no longer stays permanently silent after a failed rotation: it calls `TryReopenWriter()` each cycle to recover (see Logging conventions above).

`StopDrainThread` uses `_fileWriter?.WriteLine(...)` + `Console.Error.WriteLine` when `Join` times out, bypassing the already-closed queue.

### 6. Not every ignored Win32 return is a catch

`Program.Bootstrap.CleanupPreviousTrayIcon`'s `Shell_NotifyIconW(NIM_DELETE)` is a P/Invoke `bool` return value ignored, not an exception swallow. Missing icon (normal path for clean startup) returns false, so logging would spam on every boot.

### 7. Stage 5 catch narrowing wave

`JsonSettingsManager.Load`'s outer catch and all four schtasks-related catches (then in `Tray.cs`; since PR-04 in [App/Startup/StartupTaskManager.cs](../App/Startup/StartupTaskManager.cs)) (`IsStartupRegistered` had a *bare* catch violating rule 1, `ToggleStartupRegistration`, `SyncStartupPathCore`) were narrowed to:

- **`Load` outer catch**: `IOException or UnauthorizedAccessException or JsonException or NotSupportedException`
- **schtasks catches**: `Win32Exception or InvalidOperationException or PlatformNotSupportedException or FileNotFoundException`. `ToggleStartupRegistration` and `SyncStartupPathCore` additionally include `IOException or UnauthorizedAccessException` because the XML-based registration path writes a temp file (`%TEMP%\koenvue-task-{Guid:N}.xml`) before handing it to `schtasks /xml`.

Logic bugs in pipeline hooks (`Migrate`/`Validate`/`ApplyTheme`) and in path normalization helpers now propagate instead of being absorbed.

### 8. Core ↔ Logger 단방향 추상화 (PR-09)

Core 레이어 코드는 정적 `Logger.X(...)` 를 직접 호출하지 않는다 — 대신 `LogProvider.Sink?.X(...)` 를 사용한다.

- **이유**: Core 모듈을 다른 Windows 데스크톱 프로젝트로 lift-out 할 때, 거기서 채택한 다른 로깅 백엔드(또는 no-op) 와 결합 가능해야 한다. `Logger` 의 drain thread / 파일 로테이션을 전부 끌고 갈 필요가 없도록 인터페이스 한 점에서만 외부 의존을 받는다.
- **배선**: `Program.MainImpl` 의 첫 라인(Mutex 획득 전)에서 `LogProvider.Sink = new LoggerSink();`. `LoggerSink` 는 `Logger.X` 로 passthrough.
- **부트 순서 보장**: `LogProvider.Sink` 가 `Logger.Initialize` 이전에 set 되어도 무방 — `Logger` 내부에 pre-Initialize 큐가 있어 `Settings.Load` 단계(JsonSettingsManager 의 Info/Warning) 로그는 버퍼링됐다가 `Initialize` 직후 일괄 flush 된다. PR-06 Tier-3 ④ 의 "Settings.Load Warning 이 koenvue.log 에 안 남는다" 한계가 본 절차로 해소됨.
- **App 레이어**: App 코드는 `Logger.X` 직접 호출 그대로 OK — Core 만 단방향 추상화 대상.
- **검증**: `git grep --untracked "Logger\.\(Debug\|Info\|Warning\|Error\)" Core/` 가 Logger.cs(LoggerSink 정의) 외 0 매치 + `git grep --untracked "LogProvider\." Core/` 가 1+ 매치.
- **`LogLevel` STJ 의존**: Core `LogLevel` enum 은 `[JsonStringEnumMemberName]` 도 부착하지 않는 순수 enum. JSON 매핑(`"DEBUG"/"INFO"/"WARNING"/"ERROR"`) 은 App 레이어의 `LogLevelJsonConverter` 가 담당 — `AppConfig.LogLevel` 속성에 `[JsonConverter(typeof(LogLevelJsonConverter))]` 만 부착.

### 9. Debug 레벨 로그의 "failed" 단어 회피

Debug 레벨에서 "failed" 단어는 사용자가 로그 파일을 봤을 때 불필요한 불안을 유발한다 (Debug 레벨까지 켜는 사용자는 보통 진단 중이라 더 민감). 호출 자체는 정상 흐름인데 단발성 idempotent / silent fallthrough / 핫 패스 silent-drop 경로의 의도 노출이 깨진다.

- **대체 표현**: "skipped" / "rejected" / "already X" / "absent" 등 — 동작의 의미를 표현.
- **Warning/Error 레벨은 "failed" 허용**: 사용자가 봐야 할 진짜 실패는 "failed" 의 명확한 신호가 더 가치 있다.
- **검증**: `git grep --untracked "Sink?\.Debug.*failed" Core/` 0 매치 (Win32DialogHelper 의 `error=` 포함 Error 레벨 라인은 무관). `App/` 도 같은 정신을 적용 — PR-16 (v0.9.5.0) 에서 잔존 3건 (`SystemFilter` / `PositionCleanupService` / `UpdateChecker`) 정리 후 `git grep --untracked "Logger\.Debug.*failed" App/` 도 0 매치 baseline.

### 10. Detection loop catch

`DetectionService.RunLoop`(`App/Detector/DetectionService`)의 while 본문은 `catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or COMException or ArgumentException)`으로 래핑된다. 단일 폴링 예외(예: `WindowProcessInfo.GetProcessName` 내 `OpenProcess` 실패, UAC 전환 중 `COMException`)가 감지 스레드 전체를 종료시키지 않도록 보호하며, 다음 폴링 주기에서 정상 재개한다. `Thread.Sleep`은 try 바깥에 위치하여 예외 후에도 폴링 간격이 유지된다. Rule 2의 변형으로, P/Invoke + BCL 호출이 혼합된 긴 본문이므로 4-타입 narrowing 이 정당하며 로직 버그(`NullReferenceException` 등)는 Rule 1 에 따라 propagate 된다.

**지수 백오프 + 중복 로그 스팸 억제 (0.9.2.2 이후)**: 예외가 반복되면 `Thread.Sleep(PollIntervalMs + backoffMs)` 의 `backoffMs` 를 매 실패마다 `DefaultConfig.DetectionBackoffStepMs = 200` 씩 가산(`DetectionBackoffMaxMs = 2000` 상한, `_stopping` 신호 응답성 2초 이내 보장). 동일 예외 메시지가 연속 발생하면 첫 발생만 `Logger.Warning` 으로 기록하고 이후는 `Logger.Debug` 로 강등 — 드문 COM apartment 과도기 상황에서 초당 12건의 Warning 이 누적되어 로그 파일을 오염시키던 시나리오 차단. 성공 tick 이 돌아오면 `backoffMs = 0` 리셋 + "Detection loop recovered after backoff (prev=Nms)" Info 로그 1회.

### 11. `[UnmanagedCallersOnly]` 콜백 경계 가드

`WindowSnapHelper.EnumWindowsCallback` (드래그 스냅 후보 수집) 과 `WindowProcessInfo.EnumChildCallback` (UWP 자식 프로세스 해석) 의 본문 전체를 `try { ... return 1; } catch (Exception ex) { LogProvider.Sink?.Debug("...skipped a window: {ex.Message}"); return 1; }` 로 감싼다 (감사 High ②, 2026-06-01).

- **이유 (Rule 2 의 변형)**: 관리 예외가 `[UnmanagedCallersOnly]` 콜백을 빠져나가 unmanaged 열거 함수(`EnumWindows`/`EnumChildWindows`)의 경계를 넘으면 NativeAOT 런타임이 예외를 전파할 수 없어 **프로세스 전체를 종료**시킨다. 한 창(예: 권한 상승된 프로세스의 HWND, 전환 중인 UWP host)이 던진 예외가 전체 열거 + 앱을 죽이는 대신, 그 창만 누락하고 열거를 계속하는 것이 안전한 복구다 — 드래그 스냅·UWP 이름 해석 모두 best-effort 기능. 본문이 P/Invoke + BCL 혼합이라 narrowing 이 불완전(§10 과 동형)하지만, 경계 가드는 "런타임 종료 회피" 가 목적이라 wide catch 가 정당.
- **`return 1`** = Win32 `BOOL TRUE` = 열거 계속. 콜백 시그니처상 `1` 만 정상 흐름과 동일.
- **§9 정합**: "skipped" 단어로 Debug 레벨 "failed" 회피.
- **WndProc 는 미적용 (한정 조건)**: 다이얼로그 / 윈도우 클래스 `WndProc` 콜백은 OS 메시지 펌프가 호출하고 본문이 자체 좁은 분기라 예외 표면이 다르며, 일괄 `try/catch` 는 정상 메시지 처리의 로직 버그까지 삼킨다. 본 가드는 **임의 HWND 를 순회하며 외부 상태에 의존하는 `Enum*` 류 콜백** 에만 한정한다 (전수 가드 아님).

---

## .NET 10 compatibility notes

| Issue | Resolution |
|-------|------------|
| `ImplicitUsings` | `<ImplicitUsings>enable</ImplicitUsings>` in csproj — the default `Microsoft.NET.Sdk` global `using`s are active, but files still list their non-default `using` directives explicitly (consistency with `App/` ↔ `Core/` cross-namespace imports) |
| `Nullable` | Explicit `<Nullable>enable</Nullable>` for nullable reference warnings |
| `SYSLIB1051` | `IntPtr` promoted to error in `[LibraryImport]` source gen under .NET 10 → `<NoWarn>SYSLIB1051</NoWarn>` |
| `uint → nint` cast | Explicit `(nint)` cast required for `uint` constants passed to `IntPtr` params (e.g., `(nint)WS_CAPTION`) |
| `int & uint` mixed ops | `GetWindowLongW` returns `int` but Win32 constants like `WS_CAPTION` are `uint` → CS0034. Use `unchecked((int)...)` |
| STJ record `init` defaults | Source gen drops `init` defaults for properties absent from JSON under `JsonSerializerIsReflectionEnabledByDefault=false`. **Workaround**: `MergeWithDefaults()` (`Core/Config/JsonSettingsManager.cs`) — serializes a freshly constructed default record to JSON, overlays user keys via **recursive `MergeObjects`** (양쪽 객체인 키만 내려가 중첩 부분지정 시 형제 기본값 보존; 배열·dict 통째 교체), deserializes back. 사용자 JSON 은 `JsonDocumentOptions{ Skip comments + AllowTrailingCommas }` 로 파싱해 주석/콤마 든 정상 config 의 "손상" 오판 차단 — 둘 다 P0 fix (2026-06-01), [implementation-notes.md § STJ source-gen init default workaround](implementation-notes.md#stj-source-gen-init-default-workaround) |
| `CultureInfo` absent | `InvariantGlobalization=true` strips ICU. Use `CultureInfo.InvariantCulture` only; detect system language via `Kernel32.GetUserDefaultUILanguage` P/Invoke |
| `volatile` + `ref` | `ref` cannot be used with `volatile` fields. Use `Action<T>` callback pattern for config updates (`_config` is `volatile`) |

---

## NativeAOT specifics

### Reflection is disabled

`<JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>` is set in [KoEnVue.csproj](../KoEnVue.csproj). Every `JsonSerializer.Serialize` / `Deserialize` call **must** go through a `JsonTypeInfo<T>` from a source-gen context (`[JsonSerializable(typeof(T))]`).

`JsonSettingsManager<T>` takes `JsonTypeInfo<T>` as a constructor parameter for this reason — there is no reflection fallback path.

### AOT/Trim/SingleFile 분석기 정책

`KoEnVue.csproj` 에는 `PublishAot=true` 와 함께 분석기 3종이 빌드 시점에 활성화되어 있다:

```xml
<EnableAotAnalyzer>true</EnableAotAnalyzer>
<EnableTrimAnalyzer>true</EnableTrimAnalyzer>
<EnableSingleFileAnalyzer>true</EnableSingleFileAnalyzer>
```

`PublishAot=true` 자체는 ILC publish 시점에 trim/dynamic-code 위반을 최종 검출하지만, 그건 피드백 루프가 길다 (Release publish 가 필요). 분석기 3종은 Roslyn 단계에서 동일 분류의 위반을 `dotnet build` 즉시 노출 — 후속 PR 들이 reflection API(`Type.GetType(string)`, `Assembly.GetType`, `Activator.CreateInstance` 등) 를 새로 추가할 때 회귀를 IDE 의 빨간 줄로 즉시 발견.

정책:

- 새 trim/AOT/single-file 경고는 **같은 PR 안에서 fix** 또는 명시적 `<NoWarn>NNNNN</NoWarn>` + 사유 주석 + DECISIONS.md 항목.
- 묵음 누적 금지. 경고 0개가 baseline.
- `<NoWarn>` 으로 일시 처리한 경고는 `// TODO: PR-NN` 주석으로 정리 PR 을 명시.

검증:

```bash
git grep --untracked "EnableAotAnalyzer"        KoEnVue.csproj   → 1
git grep --untracked "EnableTrimAnalyzer"       KoEnVue.csproj   → 1
git grep --untracked "EnableSingleFileAnalyzer" KoEnVue.csproj   → 1
dotnet build                                          → 경고 0개
```

### `[LibraryImport]` only, `[DllImport]` banned

`[LibraryImport]` uses a source generator to emit marshalling code at compile time, which is NativeAOT-compatible. `[DllImport]` falls back to reflection-based marshalling at runtime and will break under ILC trimming.

Verification: `git grep --untracked "DllImport" -- '*.cs'` must return 0.

### `[UnmanagedCallersOnly]` + `delegate*` for Win32 callbacks

Prefer function pointer + `[UnmanagedCallersOnly]` over delegate marshaling for Win32 callbacks. Used by `EnumWindows`, `EnumChildWindows`, dialog `WndProc`, window class `WndProc`, etc.

Example (from drag snap):

```csharp
[UnmanagedCallersOnly]
private static int EnumWindowsCallback(IntPtr hwnd, IntPtr lParam)
{
    // ...
    return 1; // Win32 BOOL = 4 bytes, not 1
}

// Registration:
unsafe
{
    delegate* unmanaged<IntPtr, IntPtr, int> callback = &EnumWindowsCallback;
    User32.EnumWindows(callback, IntPtr.Zero);
}
```

Return type is `int` (not `bool`) because Win32 `BOOL` is 4 bytes.

**콜백 본문은 `try/catch (Exception ex)` 로 경계 보호.** 관리 예외가 `[UnmanagedCallersOnly]` 콜백을 빠져나가 unmanaged 경계(`EnumWindows`/`EnumChildWindows` 등)를 넘으면 NativeAOT 런타임이 프로세스를 종료시킨다. 한 창에서 던진 예외가 전체 열거(나아가 앱)를 죽이지 않도록 본문 전체를 wide `catch` 로 감싸고 `LogProvider.Sink?.Debug("...skipped...")` 로 기록한 뒤 `return 1` (열거 계속) 한다 — 스냅 후보 수집·UWP 이름 해석은 best-effort. 자세한 사유는 [Silent catch policy §11](#11-unmanagedcallersonly-콜백-경계-가드). 적용 site: `WindowSnapHelper.EnumWindowsCallback`, `WindowProcessInfo.EnumChildCallback`.

### Delegate GC prevention

For callbacks that *must* use a managed delegate (e.g., `SetWinEventHook`), retain the delegate in a `private static` field. Without the static reference, the GC collects the delegate mid-flight and the Win32 call crashes with `AccessViolation`.

Example: `_imeChangeCallback` in [ImeStatus.cs](../App/Detector/ImeStatus.cs).

### ILC byte-size discipline

Every structural refactor tracks the NativeAOT publish exe size before and after. The informal gate is **≤+100 KB per stage**.

---

## Dialog patterns

All three dialogs (`CleanupDialog`, `ScaleInputDialog`, `SettingsDialog`) share:

- **`Win32DialogHelper.RegisterStandardClass(className, &DlgProc, (IntPtr)(COLOR_BTNFACE + 1));`** for class registration — single entry point that always loads `IDC_ARROW` (defends `IDC_APPSTARTING` cursor leak on first-launch hover)
- **`using var hFont = Win32DialogHelper.CreateDialogFont(dpiY);`** at the top of `Show`, scope covers the full modal loop + `DestroyWindow`
- **`ModalDialogLoop.Run(hwndDialog, hwndOwner, ref _isClosed);`** for the modal loop
- **`Win32DialogHelper.ApplyFont(child, hFont.DangerousGetHandle())`** via `WM_SETFONT` on each child control
- **`Win32DialogHelper.CalculateDialogPosition(hMonitor, w, h, anchor?)`** for positioning (null = centered, POINT = anchored)
- **`Win32DialogHelper.ShowFieldError(hwndOwner, hwndField, message, title)`** for EDIT-field validation failure — MessageBox(`RunExternal` 가드) + `SetFocus` + `SendMessage(EM_SETSEL,0,-1)` 단일화 (감사 묶음 3 DUP-5, 현재 `ScaleInputDialog` 만; `SettingsDialog` commit 에러는 ScrollIntoView 선행 동작 얽힘으로 보류). EDIT 전용 — 호출자가 EDIT 필드일 때만 사용
- **`ScrollableDialogHelper.SetupVScrollbar(hwndViewport, totalContentHeight, viewportClientHeight)`** for the initial vertical `SCROLLINFO` setup — **스크롤형 다이얼로그(`SettingsDialog` / `CleanupDialog`)만** (`ScaleInputDialog` 은 비스크롤). `ScrollTo`/`ResolveVScrollPosition`/`CalculateWheelScrollPos` 공유면에 셋업까지 합쳐 SCROLLINFO 복제 제거 (감사 묶음 3 DUP-2)
- **`[UnmanagedCallersOnly]` `WndProc`** function pointer private to each file (no NativeAOT export name collision)
- **Tab/Enter/ESC** routed through `IsDialogMessageW` in `ModalDialogLoop`
- **Detection-thread gate** via the **foreground PID** — `DetectionService` hides the badge and skips its per-tick foreground processing whenever the foreground window belongs to our own process (any dialog or message box), so polling-side effects (indicator jumping to the dialog HWND, focus-interfering `TriggerShow` renders) do not reach the UI thread; the forced-show path (`TryShowIndicatorIfForegroundAllowed`) applies the same PID check. **Until bug-hunt 2026-11-05 the gate also required `ModalDialogLoop.IsActive`, and this bullet claimed side effects "never" reach the UI thread — false**: the flag was raised after `ShowWindow`/`SetForegroundWindow` and lowered before `DestroyWindow`, and a tick landing in that gap anchored the badge on our settings dialog. New dialogs inherit the gate without any call-site hide logic as long as they are created by this process; dialogs built on `DialogShell.Run` also get the modal flag raised **before** showing and lowered **after** destruction (`ModalDialogLoop.MarkActive`/`MarkInactive`), which the reentry guard (`RejectReentry`) relies on. 외부 모달(`User32.MessageBoxW` 등 Win32 가 자체 메시지 루프를 돌리는 경우)은 `ModalDialogLoop.RunExternal(hwndSentinel, action)` 으로 감싸 재진입 가드용 `IsActive` 센티넬을 세운다 (메시지 펌프/`EnableWindow` 건드리지 않음 — 감지 루프 쪽은 PID 게이트가 이미 덮는다)

The `SafeFontHandle` `using` pattern is critical — early release would crash `DrawTextW` while child controls still reference the HFONT.

---

## Logging conventions

- Log messages in English (P2). Config keys in English (P2)
- UI text in Korean default + English fallback via [I18n.cs](../App/Localization/I18n.cs) — bool flag + ternary pattern (NativeAOT-friendly, zero allocation)
- Logger is async — `ConcurrentQueue` + `ManualResetEventSlim` + dedicated drain thread. Single `.log → .log.old` rotation at `LogMaxSizeMb`. Queue is capped at `MaxQueueSize = 10_000` to defend against rotation failures that could otherwise grow the backing queue indefinitely; oldest messages are dropped and a single summary warning is written once writing resumes
- **Rotation-failure recovery (감사 Medium ⑥, 2026-06-01)**: a rotation (`File.Move` → new `StreamWriter`) that throws `IOException` (e.g. `.old` locked by AV / open handle) used to leave `_fileWriter` permanently null, after which `FlushQueue`'s `if (_fileWriter is null) return;` silently dropped every later log line *plus* the drop summary for the rest of the session, retrying 0 times. The guard is now `if (_fileWriter is null && !TryReopenWriter()) return;` — `TryReopenWriter` (`[MemberNotNullWhen(true, …)]`, append mode, `_filePath`-empty guard, narrowed to `IOException or UnauthorizedAccessException`) re-attempts writer creation **every flush cycle**, so logging self-heals once the transient lock clears. The rotate-failure catch also emits a single `Trace.WriteLine` breadcrumb (drain itself, so `Logger.*` recursion is forbidden — see Silent catch policy Rule 5)
- Initialize with primitives: `Logger.Initialize(enabled, path, maxSizeMb)` (since Stage 3-A). `LogLevel` set separately via `SetLevel`
- Default log path: `Path.Combine(AppContext.BaseDirectory, "koenvue.log")` — next to the exe, matching the portable config policy

---

## Testing

[tests/KoEnVue.Tests/](../tests/KoEnVue.Tests/) xUnit project (PR-10, dev-only — release exe 미포함 → P1 예외). `InternalsVisibleTo("KoEnVue.Tests")` 가 KoEnVue.csproj 에 박혀 internal API 접근 가능. 검증 매트릭스:

- **Debug + Release build both clean** (0 warnings, 0 errors). A debug-only build leaves the release exe outdated
- **`dotnet test tests/KoEnVue.Tests/`** — **전부 통과**가 기준. 테스트·파일 개수는 적지 않는다 — 테스트가 늘 때마다 낡는다(이 자리에 남아 있던 옛 baseline 수치를 2026-09-17 제거, [release-procedure §1](release-procedure.md) 과 같은 원칙). 개수가 필요하면 실행 결과의 `통과:` 값이나 `ls tests/KoEnVue.Tests/Unit/*.cs | wc -l` 로 센다. ⚠️ **테스트 csproj/디렉토리 명시 필수** — repo 루트에서 인자 없이 `dotnet test` 하면 cwd 의 메인 `KoEnVue.csproj`(테스트 0개)를 잡아 **0개 실행 후 exit 0** 으로 통과처럼 보이는 착시. 반드시 `dotnet test tests/KoEnVue.Tests/` 또는 `tests\KoEnVue.Tests\KoEnVue.Tests.csproj` 로 실행:
  - **PR-10** (G1): `ColorHelperTests` / `DpiHelperTests` / `SettingsValidateTests`
  - **PR-20**: `StartupTaskXmlTests` / `XmlEntityCodecTests` / `SanitizeLogPathTests` (문자열 traversal + reparse/junction 거부)
  - **config 머지 P0**: `JsonSettingsMergeTests`
  - **감사 ⑩ + 합성**: `OverlayAnimatorTests`
  - **PR-22**: `AnimationFacadeTests`
  - **IMP-2**: `SettingsLayoutTests`
  - **PR-29/30/31**: `CursorMotionDimTests`
  - **PR-32**: `OverlaySuppressProbeTests`
  - **위치 정리**: `PositionCleanupServiceTests`
  - **PR-33**: `UpdateCheckerTests` / `SettingsProfileMergeTests` / `ThemePresetsBackupTests`
  - **트레이 좌클릭 순환** (2026-07-29): `TrayLeftClickToggleTests` — 4단계 전이(`ComputeLeftClickCycle`) + 단계별 도형(`Tray.GetShapes`) 대응
  - **AUDIT-2026-07-30 동시성 bug-hunt**: `ModalReentryGuardTests`(§A 재진입 가드 위치) / `ConfigCommitBaseTests`(§B 커밋 베이스 = 지금 값) / `ProfileCacheTests`(§D LRU 불변식 + 무효화 세대) / `ConfigLoadFailureTests`(§G 파싱 실패의 호출자 전달) / `DragHideDeferralTests`(§M 드래그 중 숨김 보류) / `LoggerReinitTests`(§C 세대 단조성 + 재초기화 라운드트립) / `SaveMergeTests`(§N-48 3-way 병합)
  - **bug-hunt 2026-08-02 2차**: `WindowLifecycleTests`(G5 창별 hwnd 필드 리셋 + 다른 필드 보존, G17 핫리로드 재진입 보류 표식) / `IndicatorVisibilityTests`(G14 `PositionMode` 전환 시 이동 래치 해제 3케이스) + `SaveMergeTests`(G11 되읽기 실패 롤백) · `LoggerReinitTests`(G1 OFF·초기화 실패 시 드롭) 확장. **G2·G3·G10·G16 은 스레드 타이밍/실제 창 의존이라 단위 테스트가 불가능** — invariant grep 이 대신 고정
  - **B-2 후속 (2026-08-03)**: `WindowLifecycleTests` — 트레이 제거 경로별 로그 문구 고유성(`DescribeRemoveReason` × `TrayRemoveReason` 전 값). 종료 문구를 세 경로가 공유해 **탐색기 재시작이 종료 실패처럼 읽히던** 것을 고정하고, `switch` fallback(`"unknown"`) 누출 — enum 에 값을 추가하고 매핑을 빠뜨리는 경로 — 까지 함께 잡는다
  - **bug-hunt 2026-11-04**: `BugHunt20261104Tests` — 배지 엔진 캐시 무효화 뒤 마지막 모양 재그리기·같은 DPI 중첩 `WM_DPICHANGED` 무시(#10·#37), 헤일로 창이 받은 시스템 메시지 무시(#1·#2), 잠금 중 표시 요청 무시(#13), 셸 호출 중 트레이 재등록 보류(#16), 설정 읽기 실패 경로 mtime(#7), 원문 JSON 기준 표시 모드 마이그(#12). `Program`·`Tray` 정적 필드를 공유하므로 클래스 전체가 `WindowLifecycleTests` 컬렉션으로 직렬 실행
  - **bug-hunt 2026-11-05**: `BugHunt20261105Tests.cs` (클래스 셋 — `…ConfigTests` / `…AnimatorTests` / `…CommitTests`) — 목록·위치 기록의 null 원소 로드 정리 + 필터 매칭 null 안전, `overlay_class_name` 의 내부·시스템 클래스 이름 거부, 깨진 파일 `.broken` 보관, 기준선 없는 저장의 사용자 값 보존, 파일 없음 = `LoadFailure.Missing`, mtime 같아도 길이로 변경 감지, 저장 실패 시 `HasUnsavedChanges`, theme=system 전경색 백업 복원 / 애니메이션 트랙 수명(새 슬라이드 없는 표시가 옛 슬라이드를 끊음 · 강조 길이 시작 시 고정 · 제자리 갱신이 흐려진 배지를 밝히지 않음 · 드래그 취소) / 트레이 메뉴 토글 = 보였던 값의 반대, 상세 설정 = 바꾼 칸만 적용 시점 설정 위에. 트레이·다이얼로그 정적 상태를 쓰는 `…CommitTests` 는 `SettingsDialogStaticsCollection` 으로 직렬 실행
  - **bug-hunt 2026-12-10**: `BugHunt20261210Tests.cs` (클래스 셋 — `…AnimatorTests` / `…EngineTests` / `…TrayTests`) — `animation_enabled=false` 의 on_event 표시 시간 만료 = 즉시 숨김 · 페이드아웃 중 꺼진 뒤 재표시 = 즉시 목표 투명도 · 즉시 숨김 뒤 애니메이션 켠 첫 표시는 투명도 0 부터 / 드래그 중 블리트 없이 바뀐 크기를 드롭 좌표 환산에 안 씀 / 기본 위치 초기화 = 메뉴에 보였던 모드. `…TrayTests` 는 `SettingsDialogStaticsCollection` 으로 직렬 실행. 메시지 루프·실제 포그라운드가 필요한 묶음은 단위 불가 — [implementation-notes](implementation-notes.md#활성화-없는-표시--숨김-판정-게시-순서--드래그-중-중첩-처리기-bug-hunt-2026-12-10) 의 실측·검증 상태 참조
  - **배지 오른쪽 클릭 메뉴 (2026-12-10)**: `BadgeContextMenuTests.cs` — `WM_RBUTTONUP` 이 배지 창에서만, 왼쪽 버튼 추적 중이 아닐 때만 메뉴 열기 경로(`OpenMenuFromBadge` → `OpenTrayMenu`)를 타는지 `_fileConfigGenerationAtMenuOpen` 기록으로 고정(`_hwndMain`=Zero 라 실제 메뉴는 안 뜸). 되돌릴 경로(트레이 아이콘 등록 성공 상태 — `Tray.IsIconRegistered`)가 없으면 「한/영 배지 표시」 회색(`Tray.BadgeShownMenuFlags` — 체크 = 지금 보이는 중, 숨김 상태에서 다시 표시하는 방향은 안 막음. 같은 날 라벨 「한/영 배지 숨김」·`UserHiddenMenuFlags` 에서 뒤집음) — 명령 적용 시점 재확인은 `BugHunt20261210TrayTests`. `WindowLifecycleTests` 컬렉션으로 직렬 실행
  - **시작·검색 창의 실제 왼쪽 끝 (2026-12-10)**: `SystemInputPanelProbeTests.cs` — `SystemInputPanelProbe.FindLeftmostHit` 의 경계 탐색(실측 좌표·걸음 배수 경계·화면 끝·음수 좌표·호출 수 상한 + **가로선 중간이 가려져도 같은 값**·프레임 왼쪽 상한·탐색 도중 소실·빈 구간·**모니터 왼쪽 끝부터 잡히면 미확정**(열리는 순간의 창 전체 판정))과 감지 루프의 기준점 판정 `DetectionService.SystemInputAnchorChanged`(프레임이 같아도 왼쪽 끝이 다르면 재게시) + 패널 식별 규칙 `SystemInputPanelProbe.IsShellPanel(className, processName)`(클래스가 같아도 프로세스가 다르면 패널 아님)·가림 내성의 한계(패널 왼쪽 끝 바로 안쪽에서 시작하는 가림) + 배지 가로 위치 `Overlay.SystemInputBadgeX`(왼쪽 끝 + 그림자 여백 12 + 들여쓰기 12 논리 px = 보이는 테두리 선에서 12px 안쪽, 실측 4 좌표·배율 3종). 실제 창을 짚는 `ResolveVisibleLeft` 는 시작 메뉴가 떠 있어야 해 단위 불가 — 실기 측정으로 확인
- **Smoke gate matrix** exercised manually: boot → tray icon appears → indicator follows foreground → IME toggle changes color → drag works → drag with Shift locks axis → drag with snap sticks to edges → CAPS LOCK toggles the purple badge border + purple outer halo band → config hot-reload → corrupted config spam check → update check (both branches: no update / new version) → Start Menu ESC dismissal hides indicator → Search bar ESC dismissal hides indicator
- **`git grep` invariants** (listed above) each match their annotated expected count — unannotated = 0 matches
- **Byte-size tracking** against the previous stage's baseline

자동화 가능한 표면 — XML 조립, 문자열 codec, 경로 정규화처럼 입출력이 명확하고 외부 의존성 0 — 은 단위 테스트로 박제 (PR-20 의 19 메서드 매트릭스 = 회귀 차단 baseline). 외부 의존성이 큰 표면 — `LayeredOverlayBase` 의 GDI 핫 패스, `OverlayAnimator` FSM 의 실 렌더/타이머 펌프 의존 부분(페이드 보간·hold 만료·idle dim), IME 스택과의 상호작용, schtasks.exe 실 호출 — 은 여전히 수동 smoke 가 정직한 검증 ([dev-notes/2026-05-28-pr-20-unit-tests.md](dev-notes/2026-05-28-pr-20-unit-tests.md)). 단 감사 ⑩ 의 `OverlayAnimatorTests` 처럼 콜백 spy 로 관측 가능한 좁은 분기 규칙(slide↔highlight 경합 회피)은 GDI 없이 단위로 떼어낼 수 있다 — FSM 이라고 통째로 수동 영역인 건 아니고, 외부 의존이 콜백 경계 밖에 있는 조각만 추려 박제한다.
