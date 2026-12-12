# Implementation notes

Deep-dive details on render pipeline, drag/snap, animation, detection, hot reload, dialogs, and shutdown. Companion to [CLAUDE.md](../CLAUDE.md) and [KoEnVue_PRD.md](KoEnVue_PRD.md) — this file is where "why" explanations and non-obvious workarounds live.

Conventions and policies (P1–P6, catch narrowing, .NET 10 quirks) are in **[conventions.md](conventions.md)**.

---

## Indicator rendering

### Style is hardcoded

Text label (`한` / `En` / `EN`) + `RoundedRect` shape. No style/shape selection is exposed. GDI-based pipeline: DIB section → `RoundRect` → `DrawTextW` → premultiplied alpha post-processing → `UpdateLayeredWindow`.

### CAPS LOCK border

When CAPS LOCK is toggled on, a border in a lighter tint of the dedicated CAPS LOCK color (`OverlayStyle.CapsLockHex` ← `ColorHelper.MixWithWhite(config.CapsLockColor, CapsLockBorderWhiteMix = 0.45)`, default `#9333EA` → `#C48FF3` — the full-strength purple was too strong on the badge; the user picked 45% from 30/45/60% mock-ups, 2026-11-04. The cursor halo keeps the untinted color because its fog already mixes in 77% white, and a tinted purple vanished there in a render comparison) is drawn around the whole badge and replaces the user border (`BorderWidth`) while on. It is drawn by **filling**, not stroking: the whole badge `RoundRect(0,0,w,h,radius)` is filled with the CAPS LOCK color, then the inner `RoundRect(capsW, capsW, w-capsW, h-capsW, max(0, radius - 2·capsW))` is filled with the background color, with `capsW = max(1, Scale(OverlayStyle.CapsLockBorderWidthLogicalPx))`. That field is composed by the facade `BuildStyle` as `max(1, round(CapsLockBorderWidthPerScale (= 2.0) × IndicatorScale))` — 4 at the default scale 2.0, same as before. It follows `IndicatorScale` like every other badge dimension: a fixed 4px left only 4px inside a scale-1, height-12 badge, so the frame touched the glyphs (release-review 2026-11-04). The first version stroked it with a `PS_SOLID` pen inset by half the pen width and the same corner radius, which left a wedge of background color outside the frame at each corner (release-review 2026-11-04: ≈0.8px at 100%, ≈2.5px along the diagonal at 300%). Filling uses the same call as the background for the outer edge, so the silhouette matches exactly — measured with GDI at 100/125/150/200/300%: 0 background-colored edge pixels, 0 pixels outside the background shape. The CAPS LOCK brush is created/deleted in its own try/finally. The DC's original brush is saved **once on entry** (`SelectObject(hdc, hBrush)`) and restored after both branches; if `CreateSolidBrush` for the CAPS LOCK color fails (GDI pressure) the badge is drawn without the frame. Previously the CAPS branch took the original from its first `SelectObject(hCapsBrush)` — a failed brush stored 0 there, the background brush stayed selected, and the `finally` `DeleteObject` was refused ("selected object"), leaking one brush per render (bug-hunt 2026-11-04 #57).

**Pure black in the layered DIB**: GDI never writes alpha, so `LayeredOverlayBase.ApplyPremultipliedAlpha` treats `RGB != 0` as opaque and leaves `RGB == 0` transparent. A pure-black color therefore drew as a see-through hole (release-review 2026-11-04: CAPS LOCK color `#000000` made the border look like a transparent band, while the cursor halo — which writes ARGB itself — showed black). All four badge colors (background, text, user border, CAPS LOCK) now go through `ColorHelper.HexToLayeredColorRef`, which maps pure black (and invalid hex, which parses to black) to `#010101`.

History (2026-11-04): this replaced two vertical bars on the left/right edges in the per-state `fg` color (constants `CapsLockBarWidthLogicalPx` / `CapsLockBarInsetLogicalPx` / `CapsLockRightCompensationPx`, all removed). White bars sat next to the glyphs and were easy to miss, and purple bars got lost on the blue Hangul badge — a mock-up comparison picked the border. The color is state-independent so CAPS LOCK never reads as a language color (see [색상 합성](#색상-합성-app-측-책임) for the cursor halo side).

`CapsLockBorderWidthPerScale` (logical px per 1.0 of `IndicatorScale`; replaced the fixed `CapsLockBorderWidthLogicalPx = 4` const) lives as `private const` in [Overlay.cs](../App/UI/Overlay.cs) next to `SystemInputGapLogicalPx`; the scaled result rides in `OverlayStyle.CapsLockBorderWidthLogicalPx` (part of the explicit `Equals`/`GetHashCode`).

See [CAPS LOCK detection](#caps-lock-detection) below for the polling mechanism.

### DT_VCENTER glyph-vs-cell asymmetry fix

`DT_VCENTER` centers the font *cell* (`tmAscent + tmDescent`), not the visible glyph box. Most Korean fonts (맑은 고딕 included) have `tmInternalLeading > tmDescent` — the top of the cell reserves space for Latin diacritics that Korean and ASCII-uppercase glyphs don't use, so the visible glyph midpoint sits below the cell midpoint by `(tmInternalLeading - tmDescent) / 2` physical px. Without correction, "한"/"En"/"EN" labels appear visibly low inside the rounded background.

- **Measurement**: `LayeredOverlayBase.EnsureFont` calls `Gdi32.GetTextMetricsW` once per HFONT creation (after `SelectObject(hFont)` into `_memDC`) and caches `_textVCenterOffsetPx = (tm.tmInternalLeading - tm.tmDescent) / 2`. Gated by the font cache key (family + size + bold + DPI), so it only runs on boot + font/size/weight/DPI changes (~1–2 calls per session)
- **Exposure**: `OverlayMetrics.TextVCenterOffsetPx` (positive = shift textRect up by N physical px)
- **Application**: `Overlay.OnRenderToDib` constructs the textRect as `{ Top = -vOffset, Bottom = h - vOffset }` — height is preserved so `DT_VCENTER` still centers the cell normally inside the shifted rect, and the rect itself moves up so the visible glyph midpoint lands exactly at `h/2`
- **Limitation**: Formula is descender-free. Works for `한`/`En`/`EN` because none have descenders. Adding labels with `g`/`p`/`q` would over-correct and require re-derivation from per-glyph metrics

### GDI handle safety

`Overlay.OnRenderToDib` wraps the two created GDI handles (`hBrush` from `CreateSolidBrush` and the optional `hBorderPen` from `CreatePen`) in nested `try/finally` blocks so `DeleteObject` runs on every exit path. The outer `finally` also restores the NULL_PEN selection on the HDC. The discipline is kept visible because adding a future `throw`/`return` inside the callback must not leak GDI handles.

The stock pen from `GetStockObject(NULL_PEN)` is intentionally NOT deleted — it's a system-owned handle.

`TrayIcon` 은 GDI 도형 API (`Rectangle`/`Ellipse`) 를 아예 쓰지 않는다 — `PaintIcon` 이 32bpp DIB 픽셀에 직접 쓰므로 brush/pen 을 만들 일이 없고, 정리 대상 GDI 핸들은 DIB section·mask bitmap·memory DC 뿐이다 (`CreateIcon` 의 `finally`). 브러시/펜 prologue-finally 보일러를 공유하던 `private readonly ref struct SolidFillScope` (AUDIT DUP-12) 는 이 전환으로 사용처가 0 이 되어 함께 제거됐다.

### Premultiplied alpha

`UpdateLayeredWindow` with `ULW_ALPHA` requires premultiplied RGB values. GDI output (`RoundRect`/`DrawTextW`) is non-premultiplied, and `DrawTextW` AA edges produce partial alpha pixels, so post-processing is required to multiply each pixel's RGB channels by its alpha.

### DIB is top-down

Negative `biHeight` in the BITMAPINFO so `(0, 0)` is top-left. Keeps the pixel arithmetic in the post-processing loop consistent with GDI's top-left origin. PR-18 부터 DIB section 생성 + memory DC `SelectObject` 호출은 [Core/Windowing/DibSectionFactory.TryCreate](../Core/Windowing/DibSectionFactory.cs) 단일 helper 로 위임 — overlay / cursor 두 엔진이 같은 형식 (top-down 32bpp BI_RGB) 의 DIB 를 만들던 ~25 LOC × 2 = 50 LOC 중복 차단. `UpdateLayeredWindow` 호출 + `BLENDFUNCTION`/`POINT`/`SIZE` 인라인 구성도 동일하게 [Core/Windowing/LayeredWindowBlit.Blit](../Core/Windowing/LayeredWindowBlit.cs) 로 위임 (overlay 2 호출 site + cursor 1 호출 site).

### DIB / DC creation safety

`LayeredOverlayBase` 생성자는 `CreateCompatibleDC` 반환값이 `IntPtr.Zero`이면 `InvalidOperationException`을 던져 null DC로 후속 GDI 작업이 진행되는 것을 방지한다. `EnsureDib`의 `CreateDIBSection` 호출은 `out IntPtr ppvBits` 로컬 변수로 수신한 뒤 성공 시에만 `_ppvBits` 필드를 갱신한다. 실패 시 기존 유효 비트맵과 `_ppvBits`가 보존되어 해제된 메모리를 참조하는 위험을 제거한다.

### EnsureFont resource safety

`LayeredOverlayBase.EnsureFont` 는 `CreateFontW` 호출 결과를 먼저 검사해 `IntPtr.Zero` 이면 `Logger.Warning(family/size/bold)` + 조기 반환한다. 기존 `_currentFont` 와 캐시 키(`_cachedFontFamily/Size/IsBold/DpiScale`) 는 갱신하지 않아 다음 `EnsureFont` 호출에서 동일 파라미터로 재시도가 가능. 이 순서가 중요한 이유는 **먼저** Dispose 한 뒤 Create 하던 이전 흐름이 실패 시 (1) 이전 유효 폰트를 잃고 (2) 빈 HFONT 가 래핑된 `SafeFontHandle` 이 캐시에 고착되어, `_cachedFont*` 필드가 이미 "현재와 동일" 을 가리키므로 이후 호출이 조기 return 하여 영원히 재진입 없이 렌더가 실패하는 상태에 빠지는 회귀를 막기 위함이다. 성공 경로에서만 `_currentFont?.Dispose() → new SafeFontHandle(hFont, true) → 캐시 키 갱신 → GetTextMetricsW` 순서로 진행. 렌더러 측 3개 호출 지점(`Overlay.OnRenderToDib` 등)은 모두 `if (_currentFont is not null)` 가드를 가지고 있어 실패 경로에서 `_currentFont` 가 null 이거나 이전 값이더라도 크래시 없이 한 프레임을 스킵하고 다음 틱에서 자연 재시도한다.

### Label DIB flip-flop prevention

`_fixedLabelWidth` is cached inside `LayeredOverlayBase` after measuring all three labels (`OverlayStyle.MeasureLabels` tuple) and taking the max. This prevents the DIB from churning in width on state transitions (한→En, En→EN, etc.) because all three labels are computed at the same width.

The per-render skip uses `OverlayStyle` `record struct` value equality — `newStyle == _lastStyle` returns `true` when nothing visible has changed. Because `CapsLockOn` is a field inside the record, toggling it automatically breaks equality and forces a re-render.

`CalculateFixedLabelWidth` also skips its own work via a 7-key measurement cache (`MeasureLabels` tuple + `PaddingXLogicalPx` + `LabelWidthLogicalPx` + `_currentDpiScale` + `_cachedFont{Family,Size,IsBold}`) + `_fixedLabelWidth > 0` guard. Cache hit elides three `GetTextExtentPoint32W` GDI calls, the `Max` reduction, and the downstream `EnsureDib` call — `EnsureResources` has already sized the DIB to `_fixedLabelWidth` before `CalculateFixedLabelWidth` runs, so no additional resize is needed. Invalidation is a single `_cachedLabelDpiScale = 0` write inside `HandleDpiChanged` (forces a DPI-match miss on next call); font-signature mismatch is caught automatically because `EnsureFont` updates `_cachedFont*` before `CalculateFixedLabelWidth` compares them.

**Last-painted style survives invalidation (bug-hunt 2026-11-04 #10·#24·#30·#34·#37).** `HandleDpiChanged` also clears `_lastRenderedStyle` (the flip-flop key), and the resources rebuilt after it are a **fresh, all-zero DIB**. Any frame that only blits (`UpdateAlpha` fade-out, `UpdatePosition`, `UpdateScaledSize`) before the next `Render` puts that blank DIB on screen. The engine therefore keeps a second field, `_lastPaintedStyle`, which invalidation does **not** clear, and exposes three helpers:
- **`RepaintLastPainted() → bool`** — redraws the DIB with the last painted style (no blit); false if nothing was painted yet. The facade's `Overlay.RebuildResources` (shared by `HandleDpiChanged` and `HandleConfigChanged`) calls it first and falls back to `PrepareResources(BuildStyle(_config, Hangul))` only before the first paint. Fixes the badge vanishing when a config save lands mid-fade-out (`_indicatorVisible` is already false there, so `RefreshVisibleIndicator` skips it — #10).
- **`Paint(style)`** — draws into the DIB without blitting (no-op if already that style). Used (a) by `Animation.RefreshColor` during a highlight pop, so a CAPS LOCK toggle no longer blits one base-size frame mid-pop (#30), and (b) by `ShowIndicatorAtForeground` / `HandlePositionUpdated` **before** `GetAppPosition`, so position math (work-area center, system-input height, edge clamp) reads the DIB size of the per-app style about to be shown, not the previous app's or the global one (#24). Program wraps (b) in `PaintForPositioning`, which skips the pre-paint for NonKorean + `non_korean_ime=hide` — `TriggerShow` fades out instead of showing in that case, and a pre-painted NonKorean label would ride the fade-out frames (review 2026-11-04).
- **`IsAtDpi(dpiX) → bool`** — whether the engine already holds resources for that DPI; see [DPI change handling](#dpi-change-handling-programhandledpichanged).

`HandleMoving`'s drag-time DPI re-render also inherits `_lastPaintedStyle` instead of the facade's globally-composed style, so a badge restyled by an app profile keeps its look when dragged across a DPI boundary (#34).

---

## Cursor halo rendering

> 본 섹션은 PR-B (커서 추종 인디케이터) 의 렌더 + 정지 검출 + 파사드 통합 파이프라인. 한/영 배지와는 별도 엔진 (`LayeredCursorBase`) + 별도 HWND (`_hwndCursorOverlay`) 로 처리된다. PR-B 완료 — 사용자가 트레이 메뉴 "커서 헤일로" 체크박스로 활성화 가능.

### 별도 엔진 사용 (P4 예외)

`Core/Windowing/LayeredCursorBase` 는 `LayeredOverlayBase` 와 책임이 겹치는 ~120 LOC (DIB 생성 / premultiply / `UpdateLayeredWindow`) 를 의도적으로 중복 보유한다. P4 ("하나의 구현만") 예외 정당화: 한/영 배지 알파 race 미해결 영역에 변경면을 추가하지 않기 위한 의도적 분리. 메인 엔진은 폰트 / 드래그 / 라벨 측정 / `WindowSnapHelper` 책임이 있어 콜백 시그니처가 `Func<IntPtr hdc, OverlayStyle, OverlayMetrics, (int w, int h)>` (hdc 전달, DIB ppvBits 는 내부에서 `GetCurrentObject` + `GetObjectDibSection` 으로 재추출) 인 반면, cursor 엔진은 GDI 그리기 사용 없이 픽셀 셰이딩만 수행하므로 `Func<IntPtr ppvBits, CursorStyle, CursorMetrics, (int w, int h)>` 로 ppvBits 를 직접 전달 — main 의 `Gdi32.cs` 의 `GetCurrentObject` / `GetObjectDibSection` 헤더 변경 0. 자세한 결정 근거 + cursor-tray 학습 결과는 [dev-notes/2026-05-27-cursor-indicator.md](dev-notes/2026-05-27-cursor-indicator.md).

### Distance-field 분석적 AA 픽셀 셰이딩

`App/UI/CursorRenderer.Render` 는 DIB 의 BGRA32 픽셀에 직접 쓴다 — `DrawTextW` / `RoundRect` 등 GDI 그리기 미사용. 각 픽셀의 원 중심선까지 거리 `d_offset = |d - radius|` 가:
- `≤ coreT/2` → 코어 색상 (사용자 지정 ARGB) alpha 1.0 (양옆 0.5px AA via `Clamp01(coreHalf + 0.5 - dOffset)`)
- `≤ haloT/2` → 헤일로 색상 (흰색 × `HaloOpacity`, 코어 영역 제외 영역만)

코어 vs 헤일로 winner 는 각 픽셀에서 alpha 비교 — 큰 쪽 채택. 여러 동심원이 겹치는 경계 영역에서도 가장 강한 ring 의 alpha 가 채택된다 (`EvaluateRing` 의 `ringAlpha > bestAlpha` 비교).

### 헤일로 = 코어 양옆 (haloT - coreT) / 2 확장

사용자 명세 "코어 2px 양옆으로 흰 헤일로 0.5px 씩 비침 → 총 시각 두께 3px" 를 정확히 모델링: 헤일로 (3px) 가 코어 (2px) 보다 양옆 0.5px 씩 외부로 확장. `CursorStyle.BoundingBoxLogicalPx` 는 외측 반지름 + `(haloT - coreT + 1) / 2` (헤일로 외측 확장) + AA 여유 1px 로 DIB 정사각형 한 변을 계산.

### 동심원 3개 + CAPS OFF 시 외측 skip

`Inner` / `Middle` / `Outer` 3 원 — CAPS LOCK ON 시 모두 그려지고, OFF 시 외측 원의 `EvaluateRing` 호출 자체를 건너뜀 (`if (capsOn) EvaluateRing(d, outerR, ...)`). DIB bbox 는 CAPS 상태에 무관하게 항상 외측 반지름 기준이라 CAPS 토글 시 DIB 재생성 없이 같은 bbox 안에서 픽셀만 재계산.

`Render` 루프는 `dy * dy > maxOuterRSq` early exit (한 행 통째 skip) + `distSq > maxOuterRSq` per-pixel skip 으로 외곽 모서리의 빈 영역을 거른다.

### 안개 거리표 + 4분면 대칭 (렌더 비용, 2026-11-04)

기본값 상향(외측 96·헤일로 12·softness 0.8)으로 DIB 가 468px(100% DPI)/702px(150%)로 커져 IME 스케일 팝 매 프레임 렌더가 20~63ms 까지 늘어 두 가지를 적용했다.
- **4분면 대칭** (모든 모드): 중심이 `w/2, h/2` 라 거울 픽셀의 서브샘플 거리가 같다 — `ShadeDib` 는 왼쪽 위 1/4 만 계산해 네 곳에 쓴다(홀수 변 가운데 줄은 자기 자신에 두 번). 이전 렌더러와 비트 동일.
- **안개 거리표** (soft&gt;0 만, 선명하게는 미사용): 안개는 중심 거리 d 만의 함수라 `BuildFogLut` 가 렌더마다 d 축 1차원 표(`FogLutStepsPerPx`=16칸/px, `SampleRings` 결과)를 만들고 `LookupFog` 가 알파는 이웃 두 칸 선형 보간·색은 가까운 칸(알파 0 칸이면 이웃 칸)으로 조회 — 픽셀×서브샘플마다 하던 `Math.Exp` 를 반지름 길이만큼으로 줄임. 정밀 경로와 차이는 알파 ≤1/255, 색 0 (CAPS 색 섞기 도입 후 재측정 — 도입 전엔 CAPS Outer 교차선에서 보이는 픽셀 0.2% 이하의 색 차이가 있었다). 표 버퍼는 정적 재사용(UI 스레드 단일 호출 전제).
- **넓은 안개 1점 샘플** (σ ≥ `SingleSampleMinFogSigmaPx`=8px 안개만, 2026-11-04): 넓은 안개는 한 픽셀 안에서 거의 변하지 않아 `ShadeDibFogCenterSample` 이 거리표를 픽셀 중심 1점으로만 조회(2×2 서브샘플 대신, 4분면 대칭은 동일). 거리 함수가 중심에서 원뿔 꼭짓점이라 작은 반지름 설정(σ≈9px)에서 중앙 픽셀만 4~5/255 어긋나, 중심 `CenterSupersampleRadiusPx`=1px 안쪽 픽셀만 `LookupFogSupersampled` 로 2×2 유지(거리표 2×2 누적의 유일한 구현 — `ShadeDib` 의 거리표 분기도 이것을 호출, 정밀 경로 `useFogLut:false` 만 `ShadeDib` 자체 루프; release-review 2026-11-04 P4 중복 제거, 렌더 해시 18케이스 전후 비트 동일). 기본값(halo 12·soft 0.8)은 σ≈68px 이상이라 항상 이 경로; 선명하게(soft=0)와 σ&lt;8 안개는 기존 2×2 그대로. 정밀 경로 대비 알파 ≤2/255(원 알파 0.55·1.0 모두; 2 는 3σ 안개 끝 절단 계단에서만, 그 밖 ≤1), 알파곱 색차 ≤1. 8px 문턱은 두 원이 만나는 접힌 선의 오차가 σ 에 반비례해서(σ 4.9px 에서 3/255). 실측(팝 ×1.3·CAPS ON·기본 헤일로, 팝 프레임): 100% 4.7→1.5ms, 150% 9.9→3.0, 200% 8.7→3.0, 250% 12.6→3.7, 300% 18.3→5.2ms — v1.0.3.0 검증 기록의 300% 19.7ms 가 15ms 주기를 넘던 문제 해소.
- **DIB 경계 흐림** (`RadialFade` 의 Edge 구간 — 도입 시 이름 `EdgeFade`, release-review 2026-11-04): DIB 의 안개 여백은 σ 비례가 아닌 고정 28 logical px 라, 새 기본값에서 안개 3σ 가 정사각 DIB 를 넘어 변에서 직선으로 잘렸다(가장자리 알파 CAPS ON 정지 ≈17/255, CAPS ON+전환 팝 ×1.3 ≈62/255, CAPS OFF 팝 ≈9/255). 그릴 범위(maxRing+3σ+`EdgeMarginPx` 1px)가 DIB 내접원을 넘을 때만 중심 거리 [max(maxRing, 내접원−σ), 내접원] 에서 smoothstep 으로 알파를 0 까지 줄이고 그릴 범위를 내접원으로 제한 — `SampleRings` 에서 곱하므로 거리표·정밀 경로 공통. DIB 크기 불변이라 속도 동일. 이전 기본값·선명하게·작은 안개는 흐림이 켜지지 않아 이전 렌더러와 비트 동일(30 케이스 실측); 새 기본값도 정지·CAPS OFF 는 내접원 안(226&lt;234px)이라 미작동, 전환 팝·CAPS ON 때만 작동해 안개가 조금 덜 퍼진다.
- **커서 비움** (`RadialFade` 의 Clear 구간, `cursor_clear_radius`, 2026-11-04 사용자 요청 — 헤일로 때문에 커서 부근 글자가 부옇게 보임): 안개 모드(soft&gt;0 — 흐릿하게 상시·이동 중 흐릿하게의 이동 중)에서만 중심 거리 `ClearRadiusLogicalPx`×DPI 안쪽 알파 0, 거기서 `DefaultConfig.CursorClearFadeWidth`(16 logical px)×DPI 바깥까지 smoothstep 으로 1. `EdgeFade` 를 `RadialFade(ClearStart, ClearEnd, EdgeStart, EdgeEnd)` 로 넓혀 두 구간을 곱하므로 경계 흐림과 같이 `SampleRings` 에서 적용돼 거리표·1점 샘플·정밀 경로 공통. 팝 배율(`HighlightScale`)을 곱하지 않는 고정 크기라 전환 팝 중에도 비움이 커지지 않음. 선명하게(soft=0)는 가는 고리라 안쪽이 이미 비어 있어 미적용(비트 동일). 0 = 끔. **비움 한도** (release-review 2026-11-04): 비움 끝이 `max(middleR, innerR) + ClearMaxReachSigmas(1.5)×fogSigma` 를 넘으면 그 값으로 낮추고 시작은 같은 흐림 폭만큼 앞당김(0 미만은 0) — 고정 크기 비움(기본 48px)이 원이 작거나 안개가 좁은 설정에서 안개 몸통을 통째로 지워 헤일로가 사라졌다(v1.0.2.0 기본값 45/35/30·halo 2·soft 0.35 를 설정 파일에 그대로 가진 업그레이드 사용자 — 최대 알파 0.4/255). 현재 기본값(σ≈68px)은 한도 ≈122px 가 비움 끝 64px 보다 커서 영향 없음 — 렌더 해시 18케이스 중 한도가 걸리는 얇은 헤일로 1케이스만 달라지고 나머지 비트 동일. 맞교환: 한도를 더 풀면 커서 옆 글자가 다시 뿌옇게 됨.
- **안개 CapsLock 색 섞기** (`SampleRingsUnfaded`, 2026-11-04 사용자 보고): 원별로 「가장 진한 원의 색」만 칠하면(winner-take-all), 넓은 가우시안끼리 겹칠 때 안쪽 원(현재 상태 색)과 CAPS 바깥 원(당시 반대 상태 색 — 현재는 CapsLock 전용 색)의 알파가 같아지는 반지름에서 색이 뚝 바뀌어 칼로 자른 듯한 원형 경계가 보였다. 단순 알파 비율 섞기는 보색(파랑 `#1A73E8` ↔ 주황 `#D97706`)이 회색이 되고 교차점 알파 골로 어두운 고리가 생겨 기각(미리보기 확인). 채택: 안개 모드+CAPS ON 에서만 (1) 진하기 = 안쪽 최댓값 위에 바깥 원을 over 로 쌓음(`a += aOut·(1−a)` — 알파 골 제거) (2) 색 = 원별 알파의 `FogCapsColorSharpness`(=4) 제곱 가중 평균 — 미리보기 4 vs 8 비교로 결정, 회색 띠 없이 안쪽=현재 색·바깥=CAPS 색을 좁은 구간에서 이음(1 이면 넓게 섞여 회색, 너무 크면 다시 끊김). 선명하게 모드와 CAPS OFF 는 기존 winner-take-all 그대로(CAPS OFF 는 이전 렌더러와 픽셀 동일 확인).
- **안개 CapsLock 바깥 원 σ 좁히기** (`CapsFogSigma`, 2026-11-04 사용자 요청 「한/영 헤일로 바깥에 CapsLock 보라」): 바깥 원을 세 원 공통 σ 로 그리면 넓은 CAPS 안개가 한/영 안개를 통째로 덮어 CAPS 색만 보였다. 바깥 원만 σ' = σ ≤ `CapsFogMinSigmaPx`(4px) 면 σ 그대로, 아니면 max(σ×`CapsFogSigmaRatio`(0.25), 4px) 로 좁혀 한/영 안개는 안쪽에 그대로, CAPS 색은 바깥 원 반지름 근처 띠로 둘러지게 함(비율 0.35 vs 0.25 렌더 비교로 결정). 위 색 섞기·over 는 그대로 적용. 1점 샘플 문턱(`SingleSampleMinFogSigmaPx`)은 CAPS ON 이면 좁힌 σ' 기준(기본값 σ≈68px → σ'≈17px 라 여전히 1점 경로). 선명하게 모드는 영향 없음(색만 CAPS 색).
- 실측: 150%+CAPS 63→5.6ms(경계 흐림 후 5.0ms), 100% 28→2.9ms, 구 기본값도 3~4배. 회귀 테스트 [`CursorRendererFogLutTests`](../tests/KoEnVue.Tests/Unit/CursorRendererFogLutTests.cs) — `RenderCore(useFogLut:false)` 기준 정확도 5(알파 허용 1점 샘플 케이스 ≤2·2×2 케이스 ≤1 — 1점 샘플 도입 후 케이스별; 작은 반지름 1점 샘플 케이스는 중심 2×2 보정 없으면 3/255 로 실패(CapsLock OFF 케이스)) + 대칭 1 + 경계 흐림 2(`WideFog_FadesToZeroAtDibEdge` dpi 1.0/1.5 — 테두리 알파 0 + 바깥 원 근처 안개 유지; 흐림 끄면 테두리 63/255 로 실패) + CAPS 색 섞기 2(`CapsFog_ColorChangesSmoothlyAcrossRings` scale 1.0/1.3 — 중심선 이웃 픽셀 색 변화 ≤4/255; winner-take-all 이면 52 로 실패) + CAPS 띠 2(`CapsFog_LanguageInsideCapsBandOutside` 파랑/주황 — 중심 70px 은 언어 색, 96px 은 CAPS 보라에 더 가까움; σ 좁히기를 끄면 실패) + 커서 비움 5(`ClearZone_FogIsZeroNearCursorAndUnchangedOutside` dpi 1.0/1.5 — 비움 안쪽 보이는 픽셀 0 + 비움 끝 바깥은 비움 없을 때와 동일 + 거리표/정밀 경로 알파 ≤2; 비움 끄면 안쪽 보이는 픽셀 1664/3852 로 실패. `ClearZone_DoesNotAffectSharpMode` — 선명하게 비트 동일. `ClearZone_NeverErasesWholeFog` v1.0.2.0 기본값 / 현재 원+halo 2 — 비움 48 일 때 최대 알파가 비움 없을 때의 1/3 이상·32/255 이상(실측 얇은 헤일로 59/140); 한도를 끄면 둘 다 0 으로 실패).

### MinVisibleAlpha 가드 + cursor 전용 premultiply 정리 (외곽 잡티 차단)

2x2 supersampling 의 평균 알파 (`avgAlpha = accumA * 0.25`) 가 양수더라도 `Math.Round(avgAlpha * 255)` 가 0 으로 떨어지는 외곽 sub-sample 1개만 살짝 들어오는 픽셀 ("round-down 부산 픽셀") 이 발생한다. 이 픽셀이 출력에 들어가면 alpha=0 + RGB!=0 상태로 DIB 에 잔류해 `LayeredCursorBase.ApplyPremultipliedAlpha` 단계에 도달한다.

- **셰이더 가드** (`App/UI/CursorRenderer.cs`): `MinVisibleAlpha = 1.0 / 255.0` 상수를 두고 `ShadeDib` 픽셀 출력 분기를 `avgAlpha > 0.0` → `avgAlpha >= MinVisibleAlpha` 로 강화 — round-down 부산 픽셀 자체를 출력에서 제외
- **엔진 가드** (`Core/Windowing/LayeredCursorBase.cs`): `ApplyPremultipliedAlpha` 의 `a == 0 && (r | g | b) != 0` 분기에서 메인 `LayeredOverlayBase` 동명 가드 (GDI AA 엣지 보존 — `a = 255` 복구) 와 **의미가 다르게** RGB 도 0 으로 정리. cursor 셰이더는 GDI 그리기를 안 쓰고 alpha 를 명시적으로 쓰므로, 그 패턴의 픽셀은 GDI AA 엣지가 아니라 셰이더의 round-down 부산물이라 fully-opaque 점으로 복구하면 안 됨

두 가드는 중복 방어 — 셰이더 가드가 1차 차단, 엔진 가드가 셰이더 외 경로에서도 안전망. 한/영 배지는 `DrawTextW` AA 가 alpha=0 RGB!=0 픽셀을 유효 엣지로 출력하므로 동명 가드의 의미가 정반대. 동일 이름 함수의 의미 차이가 cursor 도입 시 메인 가드의 무의식적 복사로 외곽 잡티 회귀를 만들었던 학습 — [dev-notes/2026-05-27-cursor-indicator.md "잠재 버그 fix — 외곽 잡티"](dev-notes/2026-05-27-cursor-indicator.md). PR-18 이 DIB 생성 + `UpdateLayeredWindow` 블리트 ~50 LOC 를 공유 helper 로 추출할 때 본 `ApplyPremultipliedAlpha` 는 의미 차이로 의도적 분기 보존 — 자세한 결정 근거 (옵션 A enum 전달 / 옵션 B 콜백 디스패치 양쪽의 거부 이유): [dev-notes/2026-05-28-pr-18-core-windowing.md](dev-notes/2026-05-28-pr-18-core-windowing.md).

### 색상 합성 (App 측 책임)

`CursorStyle` 의 3 색상 (`InnerColorArgb` / `MiddleColorArgb` / `OuterColorArgb`) 합성은 App 측 파사드 [`CursorOverlay.BuildStyle`](../App/UI/CursorOverlay.cs) 의 책임. Inner/Middle 은 현재 IME 색상 (`config.HangulBg` / `EnglishBg` / `NonKoreanBg` 중 하나). Outer (CAPS LOCK ON 시 표시) 는 IME 상태와 무관한 CapsLock 전용 색 `config.CapsLockColor` (기본 보라 `#9333EA` — 한/영 배지 CAPS 테두리와 같은 색). 2026-11-04 이전엔 "한글/비한글을 같은 카테고리로 묶고 영문만 반대편" 정책(영문 IME → 한글 색, 한글/비한글 IME → 영문 색, 사용자 인터뷰 결정)이었으나, 한글+CAPS 가 영문처럼 보여 헷갈린다는 사용자 보고로 대체 — 한/영 색은 언어만 뜻하도록 분리. Core 는 IME 상태를 모르므로 primitive `uint` (ARGB) 만 받는다. ARGB 조립 자체는 [`ColorHelper.HexToArgb`](../Core/Color/ColorHelper.cs) (`0xFFRRGGBB` — 기존 `HexToColorRef` BGR 의 형제, P4 색상 변환 단일 진실원) 에 위임하며 파사드는 IME→색상 라우팅만 담당한다.

**상태 배경색은 한/영 배지 + 커서 헤일로 공용 단일 진실원**: `BuildStyle` 이 IME 상태별 배경색 (`HangulBg` / `EnglishBg` / `NonKoreanBg`) 을 **그대로** 커서 동심원 색 (`innerArgb` = Inner/Middle) 으로 라우팅하므로, 메인 라벨 배경에 쓰이는 동일 3 색이 커서 동심원에도 동시에 적용된다. 커서 전용 색 config 키는 없다 (의도 — 두 인디의 IME 색 정체성을 한 곳에서 관리). CAPS 색 `CapsLockColor` 도 같은 원칙으로 배지 테두리 + 커서 Outer (`outerArgb`) 공용 한 키 (2026-11-04). 이 공용성이 SettingsDialog 색상 섹션 구성의 근거다 ([Settings 다이얼로그 노출](#settings-다이얼로그-노출-pr-c--pr-21) 의 **"공통 — 색상"** (`Shared — Colors`) 섹션 = 테마 + 배경색 3 + CapsLock 색 → 메인·커서 공용이라 트레이 메뉴 공통 블록과 같은 접두 "공통" + 메인·커서 모든 인디 섹션보다 앞에 배치, 글자색·투명도는 메인 전용이라 "한/영 배지 — 글자색·투명도" 로 분리). 반면 글자색 (`*Fg`) 은 메인 라벨 텍스트 전용 — 커서는 글자가 없어 헤일로를 흰색 고정으로 그리고, 투명도도 메인 전용 (커서 본체는 항상 불투명, 커서 헤일로 투명도는 `CursorHaloOpacity` 별도 키).

### IME 전환 스케일 팝 (PR-21)

IME 한↔영 전환 시 동심원이 잠깐 확대됐다 복귀하는 강조 효과 — 한/영 배지 `OverlayAnimator` 의 Highlight 서브페이즈와 **동형이되 별도 구현**. config 키 3종 (`cursor_change_highlight` on/off 기본 ON / `cursor_highlight_scale` 시작 배율 1.3 / `cursor_highlight_duration_ms` 복귀 시간 300) 은 메인의 `change_highlight` / `highlight_scale` / `highlight_duration_ms` 와 평행.

**bbox 고정 → 팝 중 DIB 재생성 0**: `CursorStyle` 에 `HighlightScale` (매 프레임 배율, 기본 1.0) 필드 + `public const double MaxHighlightScale = 2.0` (팝 상한) 추가. `BoundingBoxLogicalPx` 가 매 프레임 변동하는 `HighlightScale` 이 아닌 **고정 상수 `MaxHighlightScale` 기준** 으로 DIB 한 변을 `Math.Ceiling((maxRadius + outsideMargin) * MaxHighlightScale)` 로 확대 계산한다. 그래서 `HighlightScale` 이 1.0↔`CursorHighlightScale` 사이에서 매 `AnimationFrameMs`(15) 프레임마다 바뀌어도 DIB 크기는 불변 — CAPS 토글 시 DIB 재생성 0 과 동일 원리 (외측 반지름 기준 고정 bbox 안에서 픽셀만 재계산). App 측 `DefaultConfig.MaxCursorHighlightScale = CursorStyle.MaxHighlightScale` 로 clamp 상한이 Core bbox 상한을 참조 (App→Core 단일 진실원, P6 정방향) — 사용자가 `cursor_highlight_scale` 를 2.0 까지 올려도 정점이 항상 bbox 안. `App/UI/CursorRenderer.Render` 는 반지름 3종 + 두께 2종에 `style.HighlightScale` 을 곱해 동심원을 통째로 확대 (평상시 1.0 → 셰이더 무변화).

**경량 상태머신 (메인 `OverlayAnimator` 비재사용)**: 커서 헤일로는 별도 엔진 (P4 예외 영역) 이라 메인 `OverlayAnimator` (4-state + 5 트랙) 를 재사용하지 않고 `CursorOverlay` 내부 경량 상태 (`_popActive` + `_popStartTick` + `_hwndTimer`) 로 구현. 3 헬퍼:
- **`TriggerPop()`** — `SetImeState` 가 가시 상태 + **`AnimationEnabled && CursorChangeHighlight`** 일 때 호출 (마스터 게이팅 — 아래 PR-22 항목 참조). `_popActive=true` + `_popStartTick=TickCount64` + `SetTimer(_hwndTimer, TIMER_ID_CURSOR_POP, AnimationFrameMs=15)` + **즉시 `HandleCursorPopTimer()` 1회 호출** (한 프레임 대기 없이 시작 배율로 첫 프레임 렌더). 가시 상태에서 IME 가 실제로 바뀌면 첫 프레임이 새 색 + 시작 배율로 렌더되므로 별도 색 갱신 `Render` 불요 — 마스터 OFF 또는 `CursorChangeHighlight` OFF 일 때만 색만 즉시 `Render`.

**IME-전환 한정 트리거 (앱 포커스 변경으로는 강조 없음 — BEH-2 방향 A, 2026-07-24)**: 팝은 `SetImeState` 에서만 시작되고, `SetImeState` 는 (a) `Program.cs` 의 `HandleImeStateChanged` (= IME 상태 변경 통지) 에서만 호출 + (b) 진입부 `if (_lastImeState == state) return;` early-return 으로 **실제 IME 변경 시에만** 본문 진입한다. 앱 포커스 변경(`HandleFocusChanged`)은 커서 헤일로를 거치지 않으므로 **동일 IME 앱 사이 전환(한글앱→한글앱)은 강조 없음이 정상**, 다른 IME 앱 전환(한글↔영문)만 강조가 뜬다. 한/영 배지와 일관 — 메인도 포커스 변경엔 `imeChanged:false` 라 highlight 안 함.
- **`HandleCursorPopTimer()`** (public — `Program.cs` WM_TIMER 분기에서 디스패치) — `AnimationFrameMs`(15) 프레임. `ratio = clamp(elapsed / durationMs, 0, 1)` (durationMs=0 이면 ratio=1 즉시 종료), `scale = CursorHighlightScale + (1.0 - CursorHighlightScale) * ratio` (메인 Highlight 와 동일 선형식 — 시작 배율에서 1.0 으로 수렴) → `_currentStyle with { HighlightScale = scale }` 재렌더. `ratio >= 1.0` 도달 시 `StopPop()`.
- **`StopPop()`** — `KillTimer` + `HighlightScale` 1.0 복원. 팝 자연 완료 (ratio 1.0) + 숨김 (셸 UI / 이동) + `HandleConfigChanged` (스타일 재합성 전 정리) + `Dispose` 에서 호출. `_popActive` 가드로 멱등 (이미 정지면 no-op).

`TIMER_ID_CURSOR_POP = 9` 는 `TIMER_ID_CURSOR_MOTION = 8` (모션 폴링) 과 별개 타이머 — 둘 다 메인 윈도우 (`_hwndTimer` = `_hwndMain`, `Program.EnableCursorOverlay` 가 `CursorOverlay.Initialize` 두 번째 인자로 주입) 에 걸린다. 트레이 메뉴 "커서 헤일로 ▸ 전환 강조" (`IDM_CURSOR_HIGHLIGHT = 4013`) 토글이 `CursorChangeHighlight` on/off 를 제어 — 한/영 배지 `IDM_CHANGE_HIGHLIGHT` 와 동형 (`MF_CHECKED` = ON). 설계 단일 진실원: [improvement-plan/PR-21-cursor-pop-animation.md](improvement-plan/PR-21-cursor-pop-animation.md).

### 정지 검출 FSM + 항상 표시 모드

`CursorOverlay.HandleCursorMotionTimer` 는 두 모드로 동작:

- **정지 검출 모드 (`CursorAlwaysShow = false`)** — `TIMER_ID_CURSOR_MOTION` 이 `CursorMotionPollMs = 50ms` 로 호출. 매 tick `GetCursorPos` → 이전 좌표와 맨해튼 거리 `(|dx| + |dy|) > CursorMotionThresholdPx (5)` 이면 "이동" 으로 분류해 `_idleStartTick = 0` 리셋 + 가시 중이면 즉시 `Hide()`. "정지" 분류면 `_idleStartTick` 가 0 이면 현재 tick 으로 마킹, 이후 매 tick `now - _idleStartTick >= CursorIdleDelayMs (100ms)` 검사 → 도달 시 `RenderAtCursor` 호출 + 마킹 해제. 가시 상태에서는 정지 추가 검출 skip (이미 표시 중)
- **항상 표시 모드 (디폴트, `CursorAlwaysShow = true`)** — 타이머가 `CursorAlwaysPollMs = 15` 로 빠르게 호출 (`SetTimer` 양자화로 실배달 ~15.6ms≈64fps; 이전 16은 ~31ms≈32fps — [dev-notes/2026-07-22-settimer-tick-quantization.md](dev-notes/2026-07-22-settimer-tick-quantization.md)). 이동/정지 분류 자체를 skip 하고 매 tick `RenderAtCursor` 만 호출 → cursor 위치 추종. 숨기지 않음

**커서 표시 (PR-29/30/31, AlwaysShow 전용)**: `cursor_display_mode` — **`soft`**(기본)=흐릿하게 · **`sharp`**=선명하게 · **`motion`**=이동 중 흐릿하게. Motion은 맨해튼 δ > **`CursorMotionDimThresholdPx`(=1)** 즉시 딤, 연속 **`CursorMotionDimSettlePolls`(=8)** 틱 후 Full (enter/exit 동일 δ). 숨김 모드 Hide는 `CursorMotionThresholdPx`(=5). 안개 셰이더: σ≈`baseHalo`×(1+soft×(FogSigmaMul−1)), α 디폴트 **0.55**/softness **0.8** (2026-11-04 기본 반지름 96/20/10·헤일로 두께 12 와 함께 상향 — 고리 대신 넓은 빛 덩어리). IME 스케일 팝은 HighlightScale만 — Soft/딤 안개 유지. 구 `cursor_motion_dim_enabled` → soft 키 없을 때 true→motion / false→sharp 마이그. [`CursorMotionDim`](../App/UI/CursorMotionDim.cs) + `CursorOverlay`. [PR-31](improvement-plan/PR-31-cursor-display-mode.md).

두 모드 전환은 `HandleConfigChanged` 의 "값 변경" 분기가 `KillTimer` + `SetTimer` 로 polling 주기를 즉시 교체해 흡수한다.

**설정 적용 시 재그리기는 모션 타이머와 같은 경로 (bug-hunt 2026-11-04 확정 #3·#23)**: `CursorOverlay.HandleConfigChanged` 는 가시 중이면 `GetCursorPos` 로 커서 위치를 읽어 항상 표시 모드는 `ApplyMotionDimAndRender(cursor, moving: false)`, 숨김 모드는 `ResetMotionDim` + `SetDisplayAlpha(FullAlpha)` + `RenderAtCursor(cursor)` 로 그린다. 예전엔 `BuildStyle` 결과(안개 0·안개 여백 0·원 알파 1)를 위치 재계산 없이 바로 `Render` 해, 기본값(항상 표시 + 흐리게)에서 설정 저장마다 선명한 고리가 안개 여백(28 logical px)만큼 왼쪽 위로 한 프레임 튀었고, 숨김 모드(멈췄을 때만 표시)에서는 다음 렌더가 없어 크기가 바뀐 헤일로가 어긋난 채 남았다. 이동 딤 상태(`_motionDimActive`)는 항상 표시 모드에서 유지 — 표시 모드가 바뀌었으면 `AdvanceForMode` 가 새 모드로 판정한다. 커서 좌표를 못 읽는 드문 경우(보안 데스크톱 전환 등)만 종전처럼 제자리 `Render` + `UpdateAlpha(FullAlpha)`.

**숨김 블리트는 선택된 DIB 크기 기준 (확정 #6)**: `LayeredCursorBase.Hide` 는 캐시 무효화(DPI·설정 변경)에 0 이 되는 `_currentWidth` 대신, DIB 를 바꿀 때만 갱신되는 `_dibWidth/_dibHeight` 로 알파 0 블리트한다. 이 창은 `SW_HIDE` 없이 알파 0 블리트로만 숨으므로, 무효화 직후 DIB 재생성이 실패(GDI 압박·300% 큰 bbox)하면 예전 가드(`_currentWidth > 0`)가 숨김을 건너뛰어 마지막 헤일로 프레임이 화면에 고착됐다. **`Render` 의 같은 실패도** 이제 그 투명 블리트(`BlitTransparent`, `Hide` 와 공용)로 마지막 프레임을 지우고 `false` 를 돌려준다 — 종전엔 그냥 반환해 창이 알파 255 인 채 직전 프레임을 옛 자리에 남겼다(확정 #6 이 `Hide` 경로만 고친 잔여). `CursorOverlay.RenderAtCursor` 는 `false` 면 가시로 치지 않아(`_isVisible = false`) 다음 폴링이 다시 시도한다 (bug-hunt 2026-12-10).

### cursor 윈도우 z-order 정책 — `WS_EX_TOPMOST` 생성 시 제거 + 첫 표시 시 명시 set + 주기 재적용

cursor 인디 enable 부팅 + 탐색기 실행 시 한/영 배지가 ~2.5초 후 사라지던 회귀의 **진짜 원인** — cursor 윈도우의 첫 `UpdateLayeredWindow(alpha=255)` 가 DWM 합성 단계에서 `WS_EX_TOPMOST` z-band 의 다른 윈도우 (`Shell_TrayWnd` 도 topmost) 재정렬 trigger → ~1초 후 `Shell_TrayWnd` 가 잠시 foreground 변경 → detection thread `SystemFilter` 매칭 → `WM_HIDE_INDICATOR` → 한/영 배지 hide. **explorer.exe** 가 shell process 라 `Shell_TrayWnd` 와 메시지 큐 공유 → race 빈도 높음. **Total Commander** 등 일반 third-party launcher 에서는 race 없음 (사용자 진단 확정).

fix:
- [`Program.Bootstrap.CreateCursorOverlayWindow`](../Program.Bootstrap.cs) 에서 `WS_EX_TOPMOST` **제거** — cursor 윈도우 생성 시 일반 z-order 로 시작. 부팅 sequence 동안 다른 topmost 윈도우 영향 0.
- [`CursorOverlay.RenderAtCursor`](../App/UI/CursorOverlay.cs) 첫 가시화 시 `ApplyTopmost()` → `SetWindowPos(HWND_TOPMOST, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOSENDCHANGING)` 명시 호출 — topmost 진입 + `SWP_NOSENDCHANGING` 으로 `WM_WINDOWPOSCHANGING` 알림 차단 (다른 윈도우 z-order 재정렬 trigger 없음).
- `Win32Constants.SWP_NOSENDCHANGING = 0x0400` 신규 const.

이전 안전망 `BootGracePeriodMs (500→1500ms)` 는 z-order fix 가 진짜 원인 차단 후 불요 — 제거. cursor 첫 표시는 `idle_delay_ms` (100ms) 후 정상 등장.

**topmost 주기 재적용 (2026-06-01 후속 fix)** — 위 첫 표시 `SetWindowPos` 는 **1회**라, 다른 topmost 창 (풀스크린 게임 / 알림 토스트 / UAC) 이 위로 올라오면 cursor 인디가 그 아래 깔린 채 복구되지 않던 누락 (사용자 보고 "잘 동작하다가 갑자기 안 보임"). `ApplyTopmost()` (첫 표시 + 주기 재적용 단일 경로) 와 `MaybeReassertTopmost()` (`Environment.TickCount64` 게이트로 `DefaultConfig.CursorForceTopmostIntervalMs` 경과 시에만 `ApplyTopmost` (기본 5초) — 매 tick 호출되나 실제 `SetWindowPos` 는 5초당 1회) 헬퍼 신규. `HandleCursorMotionTimer` 의 **항상 표시 모드 + 정지 검출 모드 (가시 상태)** 양쪽 분기에서 `MaybeReassertTopmost()` 호출 — 두 모드 모두 보강 (정지 검출 모드도 가시 상태로 정지 중 다른 창에 가려질 수 있음). `CursorForceTopmostIntervalMs` 는 내부 const (AppConfig 키 아님 — koenvue_config.json 오버라이드 불가, 한/영 배지 `ForceTopmostIntervalMs` 와 같은 기본값이나 의미 분리, 0 이면 비활성). 가설 CC 회귀는 첫 표시와 동일한 `SWP_NOSENDCHANGING` 플래그 세트 + 주기 빈도 제어로 차단 (생성 시 `WS_EX_TOPMOST` 재도입 안 함). cursor 전용 게이트 1줄 재사용으로 메인 `TopmostWatchdog` 미재사용 (P4 예외) — 옵션 A/B 비교 + 가설 CC 차단 메커니즘: [dev-notes/2026-05-27-cursor-indicator.md "topmost 유실 후속 fix (주기 재적용)"](dev-notes/2026-05-27-cursor-indicator.md). 본 재적용은 무로깅이라 육안 검증에만 의존했으나 (2026-06-01) `MaybeReassertTopmost` 의 실제 `ApplyTopmost` 호출 시 `Cursor halo topmost reasserted (interval=...ms)` Debug 로그를 추가 — 표시/숨김 전환·IME/CAPS 변경·config 반영·dispose 까지 상태 전환 엣지 7곳에 로그를 넣어 (핫패스 본문 제외, 스팸 0) 동작을 로그로 추적 가능하게 했다.

**시스템 UI z-order — 셸 UI 위에서 cursor 인디 숨김 (2026-06-01 추가 후속, 시행착오 → 재반전)** — 작업 표시줄 / 시작 버튼 / 검색 박스 / 트레이 아이콘 위에서 cursor 인디가 그 아래로 가려지던 문제. **초기 시도** (정지 주기 5초→1초 단축 + 항상 표시 모드 이동 중 매 tick 즉시 재적용 `ApplyTopmostNow`) 로 **작업 표시줄/트레이는 해결** (같은 `WS_EX_TOPMOST` 밴드라 재적용 빈도를 높이면 위로 올라감) 됐으나, **시작 메뉴/검색은 미해결** — 이들은 Windows immersive z-band (일반 topmost 위 계층) 라 `SetWindowPos(HWND_TOPMOST)` 빈도를 아무리 높여도 위로 못 올라간다 (게임 오버레이도 시작 메뉴 위엔 안 그려지는 알려진 OS 한계; `CreateWindowInBand` 비공개 API 만 가능 — P1/안정성 부적합). **사용자 결정** — z-order 싸움을 포기하고 **셸 UI 영역 위에서는 cursor 인디를 일관되게 숨긴다** (가려진 채 어색하게 두지 않음). 초기 시도의 즉시 재적용/1초 단축은 목적 소멸로 **롤백** (`ApplyTopmostNow` 제거, `CursorForceTopmostIntervalMs` 5초 원복) — `MaybeReassertTopmost` 5초 주기만 유지 (풀스크린/토스트/UAC 대비, 셸 UI 와 무관). 구현: `HandleCursorMotionTimer` 가 매 tick `IsOverShellUi(cursor)` 판정 → 셸·메뉴 면 `Hide()` + return. `IsOverShellUi` = `WindowFromPoint` (WS_EX_TRANSPARENT 통과 → cursor 인디 자체 미감지, dev-notes F2) → `GetAncestor(GA_ROOT)` → **(PR-32)** [`OverlaySuppressProbe.IsSuppressRootOrOwner`](../App/Detector/OverlaySuppressProbe.cs)(`OverlaySuppressTarget.CursorHalo` — 루트에 이어 소유자 사슬까지 보는 단일 진입점, 2026-12-10. 종전에 직접 부르던 `IsSuppressRoot` 는 private) — `#32768`(`PopupMenuClass`) ∪ `SystemHideClasses`(바탕화면 `Progman`/`WorkerW` 제외 — 2026-12-10)/`SystemHideProcesses` ∪ Start/Search ∪ 탐색기의 WinUI 팝업(Win11 새 우클릭 메뉴 — 2026-12-10) ∪ 화면 보호기(`*.scr`, 아래 Pointer suppress 축). 메인 Pointer 축과 단일 진실원(P4) — 배지는 `Badge` 대상이라 Start/Search·바탕화면·작업 표시줄 위에서 표시 유지, 헤일로도 바탕화면 위에서는 표시 (맨 아래 창이라 가려지지 않아 숨길 이유가 없음 — 2026-12-10 사용자 결정; [System filter § 대상별 차이](#system-filter-8-conditions)); 루트 hwnd 캐시 (`_lastShellHwnd`/`_lastShellResult`) 로 같은 창 호버 중 `GetProcessName` 반복 회피. **캐시 무효화 (2026-06-01 감사 Medium ⑧)**: `HandleConfigChanged` 가 `_lastShellHwnd = IntPtr.Zero` 로 캐시를 리셋 — hide 목록 hot-reload 직후 stale 판정 차단 (`Initialize` 는 이미 0). 이전 인라인 `MatchesAny`+`IsSystemInputProcess` 판정은 프로브로 이전 (`06d0d3f` 도입 → `cc25bf6` '일관 표시' revert → 2026-06-01 재반전 → PR-32 공유).

### 시스템 창 호버 시 cursor 인디 정책 — 일관 표시

마우스가 작업 표시줄 / 시작 버튼 / 검색 박스 / 트레이 아이콘 위에 있을 때 cursor 인디는 일반 영역과 동일하게 표시. 시스템 창은 system topmost 라 cursor 인디 (일반 `WS_EX_TOPMOST`) 가 시각적으로 가려질 수 있으나, 사용자 결정 — "작업 표시줄에 가려지겠지만 일관적이면 괜찮음". 이전 `WindowFromPoint + SystemHideClasses` 매칭 시 hide 분기는 제거됨 + `User32.WindowFromPoint` LibraryImport 도 제거 (cursor 만의 사용처였음). **(2026-06-01 재반전)** 위 '일관 표시' 결정을 사용자가 번복 — 셸 UI (작업 표시줄/시작/검색/트레이) 위에서는 cursor 인디를 **숨긴다** (위 "셸 UI 위에서 숨김" 문단). 시작 메뉴/검색이 immersive z-band 라 일반 topmost 가 위로 못 올라가는 OS 한계 때문에, 가려진 채 두기보다 깔끔히 숨기는 쪽으로 전환. **(PR-32)** 판정은 `IsOverShellUi` → `OverlaySuppressProbe`(클래식 메뉴 `#32768` 포함, 메인 Pointer 축 공유).

### 시작·검색 창에 비친 헤일로 잔상 — 감수 (2026-12-10)

마우스가 시작·검색 창 위로 넘어가면 헤일로는 즉시 숨는다(알파 0 블리트) — 그런데 그 창 **안쪽에** 헤일로가 멈춘 채 남아 보일 수 있다(사용자 실기). 실측(2026-12-10, 포터블 빌드 — 헤일로 창 사각형·커서·그 주변 화면을 기록하는 스크래치 프로브, 시작 창 위에 머무는 동안 0.1초 간격 캡처, 헤일로 색 번짐 픽셀 수로 가시 여부 판정): 경계를 넘는 순간 헤일로 창은 멈추고 **창 바깥 영역에서는 모든 캡처에서 바로 사라졌다** — KoEnVue 의 숨김은 제때 동작한다. 남는 것은 시작·검색 창의 **아크릴(뒤 화면을 흐리게 비추는) 배경에 비친 잔상**이다: 헤일로 bbox 가 커서(약 470px) 경계에 닿을 때 이미 절반이 그 창(immersive 밴드라 헤일로보다 위) 뒤에 들어가 비쳐 보이고, 헤일로가 투명해져도 DWM 이 그 비침을 곧바로 다시 그리지 않는다. 커서를 가만히 둔 세 번의 진입에서 잔상은 약 0.1초 · 0.4초 · 1.0초 뒤 사라졌다 — 들쭉날쭉한 것으로 보아 그 창이 다른 이유로 다시 그려질 때 갱신되는 듯하고, 그 계기가 없으면 더 남을 수 있다.

**감수 (사용자 결정)** — 원인이 OS 의 합성 방식이다. 숨김 방식(제자리 알파 0)은 v1.0.5.0 과 같아 이번 변경의 회귀는 아닐 가능성이 높다(직접 대조하지는 않음). 줄여 볼 후보 하나는 시험하지 않았다: 끌 때 **보이는 채로 화면 밖으로 먼저 옮긴 뒤** 투명하게 — 헤일로가 움직이는 동안에는 비침이 실시간으로 따라오므로(창 뒤로 들어가는 모습이 비쳐 보인 것이 근거) DWM 이 「떠났다」 로 받아들일 가능성이 있다. 다시 다루게 되면 같은 프로브로 전후를 비교할 것.

### 트레이 메뉴 lazy 생성 / dispose 흐름

디폴트 (`CursorIndicatorEnabled = true`) 에서는 부팅 시 윈도우/엔진/타이머가 정상 생성. 사용자가 트레이 "커서 헤일로 표시" 체크박스를 클릭해(체크 해제) `CursorIndicatorEnabled = false` 로 끈 동안에는 윈도우/엔진/타이머 **모두 해제** — 메모리/CPU 비용 0. 다시 켜면 트레이 메뉴 클릭 → `IDM_CURSOR_TOGGLE` → `updateConfig(config with { CursorIndicatorEnabled = true })` → `HandleConfigChanged` OFF→ON 분기 → `Program.EnableCursorOverlay()` 가 (1) `CreateCursorOverlayWindow` (별도 HWND, `WS_EX_TRANSPARENT` 영구 ON) → (2) `CursorOverlay.Initialize(hwnd, config, _lastImeState, _lastCapsLockState)` 가 엔진 + 첫 DIB 사전 생성 → (3) `SetTimer(TIMER_ID_CURSOR_MOTION, CursorMotionPollMs or CursorAlwaysPollMs)`. koenvue_config.json 으로 `cursor_indicator_enabled = false` 를 명시 저장한 채 부팅하면 lazy 게이트가 동일하게 작동해 비용 0 보장.

메뉴 체크 의미는 한/영 배지 `IDM_USER_HIDDEN` 과 같은 방향 — 라벨 "커서 헤일로 표시" + `MF_CHECKED` = **지금 보이는 중** (= `CursorIndicatorEnabled = true`; 배지 쪽은 `UserHidden = false`). 클릭 시 enabled 반전(메뉴에 보였던 값의 반대). 2026-12-10 에 라벨 "커서 헤일로 숨김" + `MF_CHECKED` = 현재 숨김 에서 뒤집었다 — 숨김에 체크가 붙는 이중 부정이 읽기 어려웠다(사용자 요청). 설정 키와 명령 ID(`IDM_CURSOR_TOGGLE`)는 그대로 — [Badge right-click menu → 라벨 뒤집기](#badge-right-click-menu-2026-12-10).

OFF 토글 시 `DisableCursorOverlay()` 가 역순으로 `KillTimer` → `CursorOverlay.Dispose()` (엔진/DIB/GDI 핸들 해제) → `DestroyWindow(_hwndCursorOverlay)` → `_hwndCursorOverlay = IntPtr.Zero` (lazy 재생성 게이트 복귀). `OnProcessExit` 도 동일 cleanup 을 명시적으로 호출. `CursorOverlay.Initialize` 는 진입 시 `StopPop()` + 이전 엔진 `Dispose` 를 먼저 한다 — 정상 경로에선 `DisableCursorOverlay` 가 이미 정리해 no-op 이지만, 덮어쓰기만 하면 옛 엔진의 메모리 DC·DIB 가 회수되지 않고 팝 타이머가 살아 남았다 (bug-hunt 2026-11-04 확정 #4·#41).

3 분기 (OFF→ON / ON→OFF / 값 변경) 는 `Program.ApplyCursorConfigChange()` 헬퍼로 추출되어 **두 경로**에서 호출된다: (1) `HandleConfigChanged()` — `koenvue_config.json` 직접 편집의 mtime 폴러 리로드 경로, (2) `HandleMenuCommand` 람다 — 트레이 메뉴 즉시 적용 경로. 후자가 헬퍼를 직접 호출하지 않으면 트레이 토글이 작동 안 한다 — 람다 내부 `Settings.Save` 는 mtime self-bump 로 `WM_CONFIG_CHANGED` 를 차단 (감지 스레드 폴러가 본인 변경을 다시 알리지 않게 막는 의도된 정책) 하므로 `HandleConfigChanged` 가 호출되지 않음.

별도 HWND 선택 이유: 메인 `_hwndOverlay` 는 사용자 드래그 (HTCAPTION) 와 hit-test 가 필요해 `WS_EX_TRANSPARENT` 를 켤 수 없는데, cursor 인디는 마우스를 절대 가로채면 안 되므로 영구 클릭 통과가 필수. [dev-notes/2026-05-15-click-through-attempts.md](dev-notes/2026-05-15-click-through-attempts.md) F2 (WS_EX_TRANSPARENT 영구 ON) 패턴 재사용.

### cursor 중심 정렬 — `ShowAtCenter` API

`LayeredCursorBase.Show(x, y)` 는 좌상단 좌표만 받으므로 호출자가 `halfBbox = GetBaseSize().w / 2` 로 좌상단 계산. 그러나 DPI 다른 모니터로 cursor 가 진입한 직후 첫 호출은 `GetBaseSize` 가 **이전 모니터 DPI 기준** 의 DIB 크기를 반환 → 새 모니터의 정확한 halfBbox 와 어긋남. `Show` 가 `UpdateDpiFromPoint` 로 `_currentDpiScale` 갱신 + 캐시 무효화 → 다음 `Render` 가 새 DPI 기준 DIB 재생성하지만, 이미 잘못된 좌상단으로 한 프레임 표시된 후 `UpdatePosition` 으로 보정하는 비대칭이 사용자에게 "원 크기 변화가 살짝 이상함" 으로 가시화.

`LayeredCursorBase.ShowAtCenter(centerX, centerY, style)` 는 (1) `UpdateDpiFromPoint(centerX, centerY)` 로 새 DPI 갱신, (2) `DpiHelper.Scale(style.BoundingBoxLogicalPx, _currentDpiScale)` 로 정확한 새 bbox 계산, (3) `_lastX = centerX - bbox/2`, `_lastY = centerY - bbox/2` 로 좌상단 직접 산출 — race 없이 정확한 중심 보장. `CursorOverlay.RenderAtCursor` 가 본 API 를 사용해 좌표 정밀도 + DPI 전환 시각 일관성 동시 확보.

### 표시 호출 — 생성 직후 `SW_SHOWNA` 1회 + alpha 디폴트 255

(구 제목 「Render 후 SW_SHOW 호출자 패턴」.) `LayeredCursorBase.Show(x, y)` 는 좌표/DPI 캐시만 갱신하고 `ShowWindow` 를 부르지 않는다. 처음엔 CursorOverlay (호출자) 가 `Render` 직후 명시 `ShowWindow(SW_SHOW)` 를 불렀으나 — [dev-notes/2026-05-20-post-pr10-attempts-reverted.md](https://github.com/joujin-git/KoEnVue/blob/feat/v094-integration/docs/dev-notes/2026-05-20-post-pr10-attempts-reverted.md) 가설 A 함정 (Render 전 SW_SHOW 가 layered window 비트맵 없이 visible 캐싱 → 후속 UpdateLayeredWindow 가 화면에 안 나타남) 회피 — 트레이 메뉴 dismiss 회귀로 그 호출을 없앴다(`06d0d3f`, `PrepareResources` 의 첫 알파 0 블리트가 가설 A 를 대신 막는다). 지금은 [`Program.Bootstrap.CreateCursorOverlayWindow`](../Program.Bootstrap.cs) 가 창을 **`WS_VISIBLE` 없이** 만들고 생성 직후 `ShowWindow(SW_SHOWNA)` 한 번으로 보인다. 그 뒤 `ShowWindow` 호출은 없고 표시·숨김은 알파 블리트로만 한다. `WS_VISIBLE` 생성도 `SW_SHOW` 처럼 `WS_EX_NOACTIVATE` 창을 활성화하므로(2026-12-10 실측 — [bug-hunt 2026-12-10](#활성화-없는-표시--숨김-판정-게시-순서--드래그-중-중첩-처리기-bug-hunt-2026-12-10)) 처음부터 박던 방식은 실행 직후 헤일로 창이 포그라운드를 가져갔다. 한/영 배지([`Animation.TriggerShow`](../App/UI/Animation.cs) 의 `wasHidden` 분기)도 같은 이유로 `SW_SHOW` 대신 `SW_SHOWNA` + `Overlay.ForceTopmost()` 로 복원한다.

`_displayAlpha` 디폴트 0 으로 두면 첫 `Render → UpdateLayeredWindow` 가 `SourceConstantAlpha=0` (완전 투명) 으로 그려져 사용자가 못 본다. cursor 인디는 페이드 없이 항상 100% 표시이므로 [`LayeredCursorBase`](../Core/Windowing/LayeredCursorBase.cs) 에서 `_displayAlpha = 255` 디폴트로 초기화. Hide/Prepare 의 임시 0 블리트는 `_displayAlpha` 를 덮지 않는다(PR-29 Commit0 — 과거 `_lastAlpha=0` 캐시 회귀 차단). 한/영 배지의 OverlayAnimator 알파 보간과 무관. 이동 딤(PR-29)도 창 알파는 Full 유지하고 셰이더 원별 알파만 낮춘다.

### Settings 다이얼로그 노출 (PR-C / PR-21)

PR-C 에서 cursor 10 config 키를 트레이 메뉴 "상세 설정" 다이얼로그의 12번째 섹션 "커서 헤일로" 로 GUI 노출. 새 컨트롤/팩토리/I18n 테이블 변경 0 — 기존 Bool/Int/Dbl 팩토리 + 인라인 `("한국어", "English")` 튜플 패턴 재사용. Min/Max 는 `DefaultConfig.MinCursor*` / `MaxCursor*` const 를 직접 참조해 **단일 진실원** 유지 (config-reference.md 표의 범위와 자동 일치). PR-C 당시는 디폴트 OFF 였으나 디폴트가 ON + 항상 표시 모드로 전환 — 다이얼로그 노출은 끄거나 세부 조정하려는 사용자의 발견 가능성을 보장.

**PR-21 — 13→14 섹션 + 3 대분류 재배치**: 기존 13 섹션이 메인·커서·전역 설정이 뒤섞인 순서였던 것을 **일반 (앱 전역) → 한/영 배지 → 커서 헤일로** 3 대분류로 재정렬. `BuildRowDefs` 변경: (1) "일반" + "일반 — 트레이" 를 맨 앞으로 이동 (기존 "시스템" 섹션의 언어/로그/업데이트/관리자 권한 → "일반", 기존 "트레이" 섹션 → "일반 — 트레이"). (2) 한/영 배지 8 섹션 모두 `"한/영 배지 — XXX"` (`Floating badge — XXX`) 접두. (3) 커서 헤일로 = `"커서 헤일로 — 동심원"` (`Cursor halo — Rings`, 기존 10 필드) + 신규 `"커서 헤일로 — 전환 효과"` (`Cursor halo — Transition`) 섹션 (`cursor_highlight_scale` / `cursor_highlight_duration_ms` 2 필드). (4) "고급" 은 14번째 말미. `cursor_change_highlight` on/off 는 메인 `change_highlight` 와 동일하게 트레이 메뉴 토글 전용이라 다이얼로그 제외 (애니메이션 on/off 는 메뉴, 세부 수치는 다이얼로그). 각 `FieldDef` 의 get/Commit 람다가 독립적이라 섹션 순서 변경에도 동작 정합 — `_fields` 인덱스와 컨트롤 짝은 `Add` 순서만 보장하면 됨 (70→72 필드). 컨트롤/팩토리/I18n 키 변경 0 (섹션 제목 문자열만 이동·개명).

**2026-06-01 후속 — 색상 섹션 2분할 + 테마 흡수 + "인디" → "인디케이터" 전체 표기 (섹션 수 14 유지)**: PR-21 의 색상 섹션 구성을 색상의 적용 범위(공용 / 메인 전용) 기준으로 재분할. (1) PR-21 의 "한/영 배지 — 색상·투명도" (배경 3 + 글자 3 + 투명도 2) + 독립 "한/영 배지 — 테마" 두 섹션을 → **"인디케이터 — 색상 (한/영 배지/커서 헤일로 공통)"** (`Indicator — Colors (Shared by Floating badge/Cursor halo)`, 테마 + 배경색 3) + **"한/영 배지 — 글자색·투명도"** (`Floating badge — Foreground & Opacity`, 글자색 3 + 투명도 2) 로 재편. 배경색 3 (`HangulBg`/`EnglishBg`/`NonKoreanBg`) 은 [색상 합성](#색상-합성-app-측-책임) 의 공용 단일 진실원 (메인 배경 = 커서 동심원 색) 이라 메인/커서 접두 없이 "인디케이터" 로 + 라벨에 `(한/영 배지/커서 헤일로 공통)` 명시, 테마는 그 배경색(+글자색)을 일괄 지정/복원하는 프리셋이라 같은 섹션으로 흡수 (PR-21 의 독립 테마 섹션 소멸). 글자색·투명도는 메인 라벨 전용이라 "한/영 배지" 접두 유지. 공용 색이라 이 "색상" 섹션을 **인디케이터 섹션들 맨 앞(3번)** 으로 배치 (일반·일반-트레이 2 섹션 다음, 메인·커서 모든 인디 섹션보다 앞) → "한/영 배지 — 표시 모드" 3→4, "한/영 배지 — 크기·테두리" 4→5 로 밀림. (2) PR-21 의 모든 `"한/영 배지 — XXX"` / `"커서 헤일로 — XXX"` 라벨을 `"한/영 배지 — XXX"` / `"커서 헤일로 — XXX"` 전체 표기로 통일. 섹션 수 14 불변 (2 섹션 → 2 섹션 재편, 순증 0), 필드 수·get/Commit 람다·config 키·컨트롤·팩토리·I18n 키 변경 0 (섹션 제목 + ColorField 재배치만). `_fields` 인덱스/컨트롤 짝은 `Add` 순서가 보장.

**현재 Settings 색상 섹션명**: 위 2026-06-01 제목을 **"공통 — 색상"** (`Shared — Colors`) 로 단축 (트레이 메뉴 공통 블록과 용어 정합). 섹션 순서·필드·config 키 불변. 2026-11-04 「비한국어 배경색」 아래 **「CapsLock 색」** (`Caps Lock color`, `CapsLockColor`) ColorField 1개 추가 — 테마 프리셋이 덮어쓰지 않는 독립 색.

---

## Indicator positioning

### Draggable floating window

The indicator is a separate TOPMOST window, not tied to any foreground window's geometry.
Client hit-test (`WM_NCHITTEST → HTCLIENT`) plus capture distinguishes short click vs drag:
short left-click temporarily hides the indicator (`_clickDismissed`); movement past
`SM_CXDRAG`/`SM_CYDRAG` with a passing `drag_modifier` promotes to native drag via
`WM_NCLBUTTONDOWN`/`HTCAPTION`. `WM_ENTERSIZEMOVE` / `WM_EXITSIZEMOVE` track drag lifecycle.
Click-dismissed indicators reappear on focus change or IME (한/영) change — not via
`UserHidden` (unchecking tray “한/영 배지 표시” remains the persistent path). While hidden the
overlay window is gone, so mouse clicks pass through to whatever is underneath.

**Save target = the app the drag started on (bug-hunt 2026-11-04 #18).** The sizemove modal loop
still dispatches `WM_POSITION_UPDATED`, so if another app comes to the foreground mid-drag,
`_lastForegroundHwnd` / `_currentProcessName` change under the drag. `WM_ENTERSIZEMOVE` (badge
window) records `_dragTargetHwnd` / `_dragTargetProcess`; `HandleOverlayDragEnd` saves the dropped
position for that pair (falling back to the current values if no ENTERSIZEMOVE was seen), resolves
`position_mode` from that app's profile, and clears both fields.

**Drag vs. animation tracks and the post-drop redraw (bug-hunt 2026-11-05).** During the sizemove loop the slide/highlight timers keep running while their blits are blocked, so after the drop the leftover frames blitted to the pre-drag coordinates and the badge jumped back (with the dropped position saved). `WM_ENTERSIZEMOVE` and `HandleOverlayDragEnd` now call `Animation.CancelMotion(x, y)` (→ `OverlayAnimator.CancelMotion`). `LayeredOverlayBase.EndDrag` converts the window rect to a **same-center base-size** rect, so dragging while a highlight pop is enlarged no longer saves a position shifted by (scale−1)·width/2. Finally `ShowAfterDrop` redraws: if another app came to the front mid-drag (`dragTargetHwnd != _lastForegroundHwnd`), it re-places the badge for **that** app (or hides it if that app's profile is `enabled:false`) instead of painting it at the dropped spot with the new app's style — the detection loop has already sent that app's position message and will not send it again.

**Handlers nested in the sizemove loop (bug-hunt 2026-12-10).** The loop also dispatches reload / IME / DPI handlers mid-drag, which run with pre-drag state. (1) The base size used by `EndDrag`'s same-center conversion is now the size of the **last actual blit** (`_blitBaseWidth/Height`, recorded only when `LayeredWindowBlit.Blit` succeeds) instead of the engine cache `_currentWidth/Height`, which those handlers could change without blitting (or zero on a failed DIB rebuild) — mixing it with the window width saved a spot off by half the difference. (2) `ShowAfterDrop` no longer redraws when a hide started during the drag (`!_indicatorVisible`, `UserHidden`, lock): a reload's 「배지 숨김」/lock/profile-off/non-Korean hide starts a fade-out and drops the flag, but the hide itself only lands when the fade ends, so nothing was pending at drop and the badge was redrawn (stuck with 「배지 숨김」 on, or with the global style over a disabled app). The leftover fade ends at the dropped spot. The redraw uses `TryResolveCurrent` (hides over a disabled app) rather than `ResolveCurrent`. (3) DPI and snap settings — see [WM_MOVING drag DPI](#wm_moving-drag-dpi) and [Snap to windows during drag](#snap-to-windows-during-drag).

### Drag modifier (drag initiation gate)

`config.drag_modifier` (`DragModifier` enum: `None` / `Ctrl` / `Alt` / `CtrlAlt`) gates whether
movement past the system drag threshold promotes to a native drag. The gate is checked on
`WM_MOUSEMOVE` while the overlay holds capture (`GetAsyncKeyState` for Ctrl/Alt).

- **None (default)** — threshold exceeded → always promote to `HTCAPTION` drag.
- **Ctrl / Alt / CtrlAlt** — promote only when the exact modifier chord is held. Otherwise the
  button-up path treats the gesture as a short click (temporary hide).
- **Short left-click (any `drag_modifier`)** — temporary hide; re-show on focus or IME change.

Key properties:

- Hot reload of `drag_modifier` costs nothing extra — the next pointer track reads `_config.DragModifier`.
- Once a drag begins, Windows enters a modal `WM_ENTERSIZEMOVE` loop with mouse capture.
- `Shift` is reserved for axis-lock during an active drag (see [`LayeredOverlayBase.HandleMoving`](../Core/Windowing/LayeredOverlayBase.cs)).
- **Class cursor must be `IDC_ARROW` explicit.** Without `hCursor`, the OS applies `IDC_APPSTARTING` over the client area during the per-process startup grace period. All `WNDCLASSEXW` registration goes through [`Win32DialogHelper.RegisterStandardClass`](../Core/Windowing/Win32DialogHelper.cs).

UI exposure: tray menu "드래그 활성 키" radio submenu (4 items) and settings dialog combo in the "인디케이터 조작" section.

### Position modes

`config.position_mode` (`PositionMode` enum: `Fixed` / `Window`) selects how the indicator is placed:

- **Fixed** (default) — screen-absolute coordinates. Existing two-tier memory (runtime hwnd + config process-name) is used
- **Window** — relative to the foreground window's DWM visible frame. Only config-level process-name storage is used (no runtime hwnd cache), because coordinates are re-resolved from `window rect + offset` every time

Mode selection is available in the tray menu as a radio submenu ("위치 모드 ▸ 고정 위치 / 창 기준") with `CheckMenuRadioItem`. System input processes (Start Menu, Search) always use the existing fixed-mode logic regardless of the selected mode.

### Two-tier position memory (Fixed mode)

1. **Runtime (`Dictionary<IntPtr, (int, int)>`)** — per-hwnd positions, enables distinguishing multiple windows of the same process (e.g., multiple Notepad/Chrome windows). Lost on restart
2. **Config (`indicator_positions`)** — per-process-name positions, persists across sessions as fallback

Process names are resolved via `WindowProcessInfo.GetProcessName(IntPtr hwnd)`. UWP apps (Settings, Microsoft Store, Calculator, etc.) are hosted by `ApplicationFrameHost.exe` — `GetWindowThreadProcessId` returns the frame host PID, not the actual app. `WindowProcessInfo` detects this and enumerates child windows via `EnumChildWindows` to find a child with a different PID, returning that child's process name (e.g., `"SystemSettings"`, `"WinStore.App"`). This ensures each UWP app gets its own position entry instead of all sharing `"ApplicationFrameHost"`.

On foreground change, lookup order is: runtime hwnd → config process name → default position.

### Window-relative position memory (Window mode)

`config.indicator_positions_relative` stores per-process-name entries as `int[3]`: `[(int)Corner, DeltaX, DeltaY]`. `DeltaX` / `DeltaY` are **logical pixels** (96 DPI baseline), not physical pixels. On foreground change, `GetAppPositionWindow` decodes the array, validates `Corner` via `Enum.IsDefined`, obtains the current window's DWM frame via `Dwmapi.TryGetVisibleFrame`, queries the target monitor's DPI scale via `DpiHelper.GetScale(User32.MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST))`, and resolves absolute coordinates with `Overlay.ResolveRelativePosition(frame, relConfig, dpiScale)`. The resolver multiplies the logical delta by the target monitor's DPI scale (via `DpiHelper.Scale` with `Math.Round`) before adding to the frame corner, so the indicator lands at the same logical-pixel offset from the window corner on every monitor regardless of DPI. Result is clamped to the visible area.

This design naturally handles the "same app, multiple windows" case: a single process-name entry (e.g., `"notepad": [1, -50, 10]`) produces different absolute coordinates for each window because each window has a different rect on screen. No runtime per-hwnd cache is needed.

On drag end, `Overlay.ComputeRelativeFromCurrentPosition(hwndForeground)` computes the nearest of the 4 DWM frame corners by Manhattan distance in physical pixels, then divides by the foreground window's monitor DPI scale to normalize the delta into the 96 DPI logical baseline before storing. This save-time normalization plus the apply-time multiplication keeps the indicator's visual position invariant across monitors with different DPI.

### Window movement tracking (Window mode)

In Window mode, the detection loop (80 ms) tracks `lastWindowFrame` and a `windowMoving` flag for the foreground window. When the DWM frame changes (window being moved/resized), the indicator is hidden (`WM_HIDE_INDICATOR`). When the frame stabilizes (no change for 1 tick ≈ 80 ms), `foregroundChanged` is set to `true`, triggering `WM_POSITION_UPDATED` → position re-resolve → indicator re-shown at the new window-relative position.

**The hide is a level trigger (bug-hunt 2026-12-10)** — `WM_HIDE_INDICATOR` is posted on **every** moving tick while the badge is visible (same rule as the filter/modal paths, PR-26), after `MarkSuppressed` for that window. The former once-per-move latch (`HideSentForMove`, bug-hunt 3차 J) was removed: when another path (focus change, a reload's forced show) re-showed the badge mid-move, the latch kept it from being hidden again until the move ended, so the badge stuck at an intermediate spot instead of following the window. 3차 J's original case (the badge just coming up, `IsIndicatorVisible` still false) is covered by the next tick.

The `lastWindowFrame` and `windowMoving` state are reset on foreground window change. A `foregroundChanged` tick (including a filter exit) does not judge movement — it **re-seeds** `lastWindowFrame` with the current frame (a same-window filter exit such as the title-bar menu's 「최대화」 is not re-seeded by `UpdateForegroundProcessCache`, so the next tick compared against the pre-filter frame and saw a false move). While not in Window mode the frame is not tracked, so `WindowFrameStale` is set and the first Window-mode tick re-seeds without judging (switching to Window mode after moving the window — tray 「위치 기준」, reload, title-matched profile — flashed the badge off and on) (bug-hunt 2026-12-10). System input processes are excluded from this tracking (they have their own shared-HWND rect tracking block).

### Default position

Two nullable config fields store per-mode defaults for apps without a saved position. In both modes `DeltaX` / `DeltaY` are **logical pixels** (96 DPI baseline); the resolver multiplies by the target monitor's DPI scale (`DpiHelper.Scale` with `Math.Round`) before anchoring.

- **Fixed mode**: `config.default_indicator_position` (`DefaultPositionConfig` record) — `Corner` + `DeltaX` + `DeltaY` (logical px) resolved against the **foreground window's monitor work area** via `Overlay.ResolveAnchor(workArea, anchor, dpiScale)` (`dpiScale = DpiHelper.GetScale(hMonitor)`). Monitor from `MonitorFromWindow(..., MONITOR_DEFAULTTONEAREST)`.
- **Window mode**: `config.default_indicator_position_relative` (`RelativePositionConfig` record) — `Corner` + `DeltaX` + `DeltaY` (logical px) resolved against the **foreground window's DWM frame** via `Overlay.ResolveRelativePosition(frame, rel, dpiScale)`, then `ClampToVisibleArea` in `GetAppPositionWindow`

Null fallbacks (hardcoded, also logical px — scaled at apply time):
- Fixed: work-area center of the foreground monitor (indicator bbox centered). Override via `default_indicator_position` (Corner + logical-px delta) or per-app `indicator_positions`.
- Window: `DefaultConfig.DefaultRelativeCorner = BottomRight, X = -69, Y = -58` (inside bottom-right of window, scaled by target-monitor DPI before anchoring). `AppConfig.DefaultIndicatorPositionRelative` 의 init 디폴트는 본 3 const 를 직접 참조하는 `RelativePositionConfig` 객체 — 사용자가 명시적으로 `null` 을 저장한 경우에만 Overlay 폴백 경로가 동일 const 를 재참조 (두 경로 단일 진실원 일치)

Multi-monitor / resolution stability: offsets are stored relative to a `Corner` anchor, not as absolute pixel coordinates, and both Fixed-mode default-anchor and Window-mode relative deltas are DPI-normalized to 96 DPI logical pixels. The indicator's visual position relative to the anchor (work area corner for Fixed default, window frame corner for Window) is invariant across monitors of differing DPI scale. See "Window-relative position memory" above for the save/apply math — Fixed-mode default anchor follows the same pattern via `ComputeAnchorFromCurrentPosition` (divide by source monitor scale) and `ResolveAnchor` (multiply by target monitor scale).

`Overlay.ResolveAnchor`(work area 기준)와 `Overlay.ResolveRelativePosition`(창 프레임 기준)은 동일한 corner 분기(`TopLeft/BottomLeft → Left+dx` vs `Right+dx`, `TopLeft/TopRight → Top+dy` vs `Bottom+dy`)를 갖고 있어, 공통 헬퍼 `ResolveCornerPosition(RECT frame, Corner, dx, dy, dpiScale)` 한 곳으로 통합되고 두 메서드는 각자의 기준 RECT 만 넘기는 1줄 위임이다 (P4 중복 제거 — 두 분기의 부호·DPI 승산이 갈라지지 않도록 단일 진실원).

Tray menu:
- **"현재 위치로 설정"**: branches on the **effective** mode — `Tray.EffectivePositionMode(shown, hwndForeground)`, i.e. the badge owner app's per-app `position_mode` (bug-hunt 2026-11-05; the badge position has used the per-app mode since 2026-11-04 #25, but this menu still read the global one, so on a window-mode profile app it changed the fixed-mode default). The mode is resolved from the **menu snapshot** (`shown` = `_menuSnapshot`), not the current config (bug-hunt 2026-12-10) — which mode's default to touch is a "which value" question like the toggles; resolving it from the current config let a reload while the menu was open clear or overwrite the default of a mode the user never saw. Fixed calls `Overlay.ComputeAnchorFromCurrentPosition()` (work area corners), Window calls `Overlay.ComputeRelativeFromCurrentPosition(hwndForeground)` (window frame corners). Both use Manhattan distance to pick the nearest corner
- **"초기화"**: resets the effective mode's field to null (menu item grayed when already null — the gray state uses the same effective mode; the mode comes from the snapshot as above, 2026-12-10)

### Off-screen position clamp

`Program.ClampToVisibleArea(x, y)` wraps absolute coordinates before they are shown. Resolves the target monitor via `DpiHelper.GetMonitorFromPoint(x + w/2, y + h/2)` with `MONITOR_DEFAULTTONEAREST` semantics, so a coordinate whose original monitor has been disconnected re-routes to the nearest surviving monitor's work area.

Clamp bounds use `Math.Max(workArea.Left, workArea.Right - w)` as the upper limit so indicators larger than the work area collapse to `Left`/`Top` instead of flipping through `Math.Clamp`'s invalid-range exception.

**Read path — stored value is never rewritten.** `GetAppPositionFixed` clamps hwnd-dict and `config.IndicatorPositions` returns only; `_hwndPositions` / `config.IndicatorPositions` entries retain their original values. Reattaching the original monitor restores the original position on the next lookup. Defends monitor removal / resolution change / DPI change scenarios that would otherwise leave the indicator unreachable.

**Window read path** clamps both tiers: saved relative resolve (`ResolveRelativePosition` → clamp) and **default** relative (`GetDefaultRelativePosition` → clamp). Fixed Path 3 (default) is not clamped because `GetDefaultPosition` already computes against the live foreground monitor's work area (`MonitorFromWindow` + `MONITOR_DEFAULTTONEAREST`). System input processes bypass mode branching and route straight to `GetDefaultPosition`.

**Write path — Fixed clamps before persistence.** `HandleOverlayDragEnd` (Fixed mode branch) applies `ClampToVisibleArea` to the drag-end coordinate before writing to `_hwndPositions` and `config.IndicatorPositions`. Normal drag produces in-screen coordinates because the OS drag loop keeps the cursor on screen, so this is a no-op in the common case — the guard exists for edge conditions such as monitor unplug mid-drag or work-area reduction between drag start and drag end. Keeps `koenvue_config.json` free of off-screen coordinates even at these boundaries; does not mutate pre-existing entries (see read-path invariant above).

**Write path — Window stores relative unclamped; Show is clamped.** Relative offsets stay frame-relative (clamping before save would corrupt the offset). After the relative save, `HandleOverlayDragEnd` applies `ClampToVisibleArea` to the absolute `(x,y)` passed to `Overlay.Show` so the immediate post-drag frame stays on-screen (same guard Fixed already had via its pre-save clamp). System-input early-return (below) skips this Show clamp — intentional.

### System input process exception

`StartMenuExperienceHost` / `SearchHost` / `SearchApp` (`DefaultConfig.SystemInputProcesses`) are special. TOPMOST z-band cannot rise above these shell UI surfaces, so any saved position that ends up under them becomes unreachable.

- Drag save is skipped; early-return `Overlay.Show` does not call `ClampToVisibleArea` (intentional — position is ephemeral)
- `GetDefaultPosition` places the indicator just above the window's visual top-left corner: `(visibleLeft + DpiHelper.Scale(SystemInputEdgeInsetLogicalPx + SystemInputBadgeIndentLogicalPx, monitorDpiScale), frame.Top - labelH - DpiHelper.Scale(SystemInputGapLogicalPx, monitorDpiScale))`, clamped to `workArea.Top` — the gap constant is logical px (96 DPI baseline), multiplied by the target monitor's DPI scale so the visual spacing is invariant across monitors
- **가로는 실제로 보이는 창의 왼쪽 끝 (`SystemInputPanelProbe.ResolveVisibleLeft`, 2026-12-10)** — `frame.Left` 가 아니다. 사용자 실기: 검색 창에서는 배지가 창 왼쪽 끝인데 시작 메뉴에서는 안쪽에 놓였다. 실측(3440×1440·100%, 창을 연 지 1.5초 뒤 모니터 전체를 8px 격자로 `WindowFromPoint` 해 최상위 창별 범위를 구하는 스크래치 프로브 — 일반 창으로 한 양성 대조에서 DWM 프레임과 ±4px 일치, 시작·검색 각 2회 같은 값):

  | 열린 창 | 포그라운드 | 포그라운드 DWM 프레임 | 실제로 짚이는 창 | 종전 배지 x |
  |---|---|---|---|---|
  | 시작 메뉴 | `SearchHost` CoreWindow | x 1291~2149, y 502~1392 | `StartMenuExperienceHost` CoreWindow x 1156~2284, y 508~1388 (본체 + 오른쪽 보조 패널) | 1291 — 창 왼쪽 끝에서 135px 안쪽 |
  | 검색 창 | `SearchHost` CoreWindow | x 961~1819, y 502~1440 | 같은 창 x 964~1812, y 508~1436 | 961 — 창 왼쪽 끝 |

  이 빌드(26300)에서는 **시작 메뉴가 열려 있어도 포그라운드가 검색 프로세스**이고 그 프레임은 실제 시작 창보다 좁다(아래 「full-screen frame」 문단이 전제한 "포그라운드 = StartMenuExperienceHost, 프레임 = 화면 전체" 와 다른 상황 — 그 폴백은 그대로 둔다). 위쪽은 두 창이 같아(프레임 502) 세로는 `frame.Top` 그대로다. `ResolveVisibleLeft` 는 프레임 세로 가운데 높이의 가로선을 **모니터 왼쪽 끝부터 `frame.Left` 까지** 32px 걸음으로 짚어(마지막 표본은 `frame.Left` 자체), 셸 패널 — 최상위 창 클래스가 `DefaultConfig.ShellCoreWindowClass` **이면서** 프로세스가 `IsSystemInputProcess` — 이 잡히는 **가장 왼쪽** x 를 이분 탐색으로 좁혀 돌려준다(`FindLeftmostHit`, 다른 스레드에 메시지를 보내지 않음). 패널이 프레임 왼쪽 밖으로 나와 있지 않거나 잡히지 않으면 `frame.Left`(종전 기준) — 결과는 항상 `frame.Left` 이하다. (첫 구현 `e3d71f3` 은 "프레임 가운데 점에서 왼쪽으로 이어진 구간의 끝" 이었다 — 아래 리뷰 5회차에서 바꿨다.) **감지 스레드도 같은 값을 매 틱 구해** 프레임과 함께 추적한다(`DetectionState.LastSystemInputVisibleLeft`, `TrackSystemInputFrame`) — 시작 메뉴가 열리는 순간에는 창 전체가 잡혀 첫 계산이 프레임 기준(미확정)으로 나오고, 패널 모양이 잡히는 틱에 `WM_POSITION_UPDATED` 를 다시 보내 배지가 제자리로 간다(처음엔 「패널이 아직 잡히지 않아」 라고 추정해 적었으나 실측은 반대였다 — 아래 리뷰 5회차의 재측정). 테스트는 아래 리뷰 5회차 항목. **수정 후 실측 ✅** (첫 구현 `e3d71f3` 포터블 빌드, 같은 프로브): 시작 메뉴 — 배지 x 1291 → **1150**(격자로 잰 창 왼쪽 끝 1156±4, 화면에서 보이는 테두리 ≈1163), 검색 창 — 배지 x 961 그대로(창 왼쪽 끝 964±4, 보이는 테두리 ≈973). 보이는 테두리 기준으로 두 창 모두 배지가 12~13px 바깥에서 시작하고 y 는 둘 다 450 — 같은 자리다.
- **릴리즈 리뷰 5회차 (2026-12-10, `9e360fd..65cc9f5` 의 코드 변경 — 시작·검색 배지의 메뉴 차단 / 메뉴 라벨 「표시」 / 위 위치 수정)**: 16건 중 8건 확정(medium 1 · low 7), 전부 위치 수정(`e3d71f3`)과 그 주변. 메뉴 차단·라벨 반전에서는 기능상 놓친 곳이 없었다.
  - **(medium → 수정) 가로선 위에 다른 최상위 창이 뜨면 배지가 옆으로 밀렸다 돌아올 수 있음** — 첫 구현은 "프레임 가운데 점에서 왼쪽으로 **이어진** 구간의 끝" 을 봤다. 시작 메뉴가 띄우는 오른쪽 클릭 메뉴(UWP `MenuFlyout` 은 기본이 별도 최상위 창 — MS 문서 `ShouldConstrainToRootBounds`)·툴팁·이모지 패널(`TextInputHost`)이 그 선을 가로지르면 구간이 끊겨 값이 그 창의 오른쪽 끝(가운데 점을 덮으면 `frame.Left`)으로 바뀌고, 감지 루프가 그 틱에 재게시해 배지가 미끄러졌다가 창이 닫히면 돌아온다 — 재게시마다 표시 시간 타이머 재시작·흐려진 배지 재점등·좌클릭 일시 숨김 해제가 딸려 온다. 리뷰는 코드 경로와 창 구조(읽기 전용 열거)로 확정했고 **화면 재현은 하지 않았다**. → **"가장 왼쪽에서 잡히는 곳"** 으로 바꿨다(위). 선 중간이 가려져도 값이 같고, 가림이 패널의 왼쪽 끝 자체를 덮을 때만 달라지며 그때도 `frame.Left`(종전 자리)를 넘지 않는다. 검토하고 버린 안: ① 같은 프레임에서는 더 왼쪽 값만 받아들이는 래치 — 패널이 실제로 오른쪽으로 옮겨 가는 경우를 못 따라가고(시작 메뉴의 휴대폰 보조 패널을 접으면 본체가 다시 가운데로 올 것으로 추정 — 보조 패널이 있을 때의 창 x 1156~2284 와 프레임 1291~2149 가 모두 모니터 가운데 1720 기준 대칭, 미실측) 스레드 간 공유 상태가 생긴다 ② 2틱 연속 같은 값일 때만 재게시 — 밀림 자체는 못 막는다 ③ 창 영역(`GetWindowRgnBox`) — 열린 상태의 값을 재 본 적이 없다.
  - **(low → 수정) 패널 식별이 클래스 하나뿐** — 같은 클래스의 최상위 창이 `TextInputHost` ×4(전체 화면 크기, 3개는 시작·검색보다 위 밴드)·`ShellExperienceHost` ×4·`SystemSettings`·`RtkUWP`·`explorer` ×2·`ShellHost` 로 15개 있었다(리뷰의 읽기 전용 `FindWindowEx` 열거 — 평소엔 클로킹돼 `WindowFromPoint` 에 안 잡힌다). 프로세스까지 본다(`IsShellPanel`) — 조회는 클래스가 맞는 창에만 하고, 한 번의 탐색 안에서는 직전 결과를 기억한다.
  - **(low → 수정) 퇴화 경로가 `frame.Left` 가 아니라 프레임 가운데 x 를 돌려줌** — 탐색 도중 패널이 사라지거나 모니터 조회가 실패한 경우. 탐색 구간의 오른쪽 끝이 `frame.Left` 라 어떤 경우에도 그 값을 넘지 않는다.
  - **(low → 수정, P4) "좌표의 최상위 창" 세 줄이 세 번째 사본** — `WindowProcessInfo.GetRootWindowAt` 로 모아 `OverlaySuppressProbe.IsOverSuppressSurface`·`CursorOverlay.IsOverShellUi`·이 프로브가 함께 쓴다(동작 동일 — 기계적 추출).
  - **(low → 수정) 테스트 공백** — 「프레임이 같아도 왼쪽 끝이 다르면 재게시」 판정을 `DetectionService.SystemInputAnchorChanged` 로 떼어 고정. 옛 표현 주석 2곳(`I18n.cs`·`Program.OverlayDrag.cs`)과 `ShellCoreWindowClass` 주석의 틀린 전제(「최상위가 이 클래스면 셸 패널」) 정리.
  - **(low → 감수) 전체 화면 프레임 폴백 경로에서 두 스레드가 다른 프레임으로 짚는다** — 포그라운드가 `StartMenuExperienceHost` 자신(프레임 = 작업 영역 전체)인 경우 메인은 캐시한 검색 프레임으로, 감지 스레드는 원본 프레임으로 부른다(감지 쪽은 짚을 구간이 없어 값이 늘 `frame.Left`). 그 경로에서는 「패널이 잡히면 다시 알림」 이 동작하지 않는다. **이 경로는 이 PC 에서도 탄다** — 처음엔 「시작 메뉴가 열려 있을 때 포그라운드가 `SearchHost` 라 타지 않는다」 고 적었으나 틀렸다(아래 실측: 시작 메뉴 **안을 조작하면** 포그라운드가 `StartMenuExperienceHost` CoreWindow, 프레임 (0,0)-(3440,1392) 으로 바뀐다). 다만 그 시점엔 패널이 이미 다 열려 있어 메인의 계산이 곧바로 맞는 값을 얻는다(실측: 전환 뒤에도 배지 x 1150 유지) — 「다시 알림」 이 필요한 것은 열리는 순간뿐이고 그때의 포그라운드는 `SearchHost` 다. 증상이 없어 감수.
  - **(low → 감수) 「커서 헤일로 표시」 체크 방향의 단위 테스트 없음** — 같은 메뉴의 다른 체크 4곳과 같은 한 줄 삼항이라, 뽑아서 테스트하면 구현을 베낀 테스트가 된다. 사용자 실기(`65cc9f5`)로 확인된 상태.
  - 테스트 `SystemInputPanelProbeTests` 19개(아래 실측 뒤 20개) — 경계 7·가림 3·프레임 왼쪽 상한 2·도중 소실 1·빈 구간 2·음수 좌표 1·기준점 판정 3. 음성 대조 3종: 옛 "이어진 구간" 방식으로 되돌리면 가림 3개 포함 8개 실패 / 이분 탐색을 빼면 8개 실패 / 판정에서 왼쪽 끝 조건을 빼면 1개 실패. 383 통과.
  - **수정 빌드(`d5fcee9`) 실측 — 새 결함 1건 발견·수정** (스크래치 시계열 프로브: 시작·검색이 포그라운드인 동안 60ms 간격으로 포그라운드 프레임·배지 창 rect·가로선 위 최상위 창 목록을 바뀔 때마다 기록, 일반 창으로 한 양성 대조에서 창 목록이 화면과 일치):
    - **열리는 순간 배지가 화면 맨 왼쪽에서 날아왔다.** 열린 직후 표본(t=0)에서 `StartMenuExperienceHost` CoreWindow(창 rect = 작업 영역 전체 (0,0)-(3440,1392))가 가로선의 **x 0~2144 전부**에서 잡혔다 — 패널 모양만 남기는 창 영역이 아직 걸리기 전이다. 0.23초 뒤 표본에서는 1152~. 그 사이 KoEnVue 는 왼쪽 끝을 0 으로 계산해 배지를 (0,450) 에 띄웠고, 0.78초에 (1150,450) 으로 미끄러져 왔다(0.32초 550 → 0.42초 819 → 0.61초 1131). 첫 구현(`e3d71f3`)의 방식으로 같은 화면을 계산해도 0 이라 **첫 구현부터 있던 결함**이다 — 그때의 측정은 열린 지 3초 뒤 한 번만 재서 놓쳤다. → `FindLeftmostHit` 이 **모니터 왼쪽 끝에서 이미 잡히면 경계를 못 찾은 것으로 보고 `frame.Left`** 를 돌려준다(왼쪽으로 잘린 데가 없는 창은 아직 모양이 없다). 다음 틱에 진짜 끝이 잡히면 감지 루프가 다시 알려 1291 → 1150 으로 간다. 테스트 `모니터_왼쪽_끝부터_잡히면_경계를_못_찾은_것이다` — 조건을 빼면 2개 실패(음성 대조). 384 통과. 열리는 동안의 중간 상태(전체도 최종도 아닌 모양)는 아래 재측정(약 15ms 간격)에서 보이지 않았다.
    - **시작 메뉴 안을 조작하면 포그라운드가 바뀐다** — 세션 10.65초(사용자가 앱을 오른쪽 클릭한 무렵)에 포그라운드가 `SearchHost` (프레임 1291~2149)에서 `StartMenuExperienceHost` CoreWindow(프레임 (0,0)-(3440,1392))로 바뀌었다. 위 「full-screen frame guard」 경로가 실제로 쓰이는 순간이다. 배지는 (1150,450) 그대로.
    - **오른쪽 클릭 메뉴가 떠 있는 동안 배지는 움직이지 않았다** ✅ (둘째·셋째 줄 맨 왼쪽 앱, 세션이 끝날 때까지 배지 rect 변화 기록 없음). 다만 **그 메뉴가 KoEnVue 의 가로선을 실제로 가렸는지는 재지 못했다** ⊘ — 포그라운드가 바뀐 뒤 프로브는 새 프레임의 가운데 높이(y 696)를 봤고 KoEnVue 는 캐시 프레임의 가운데(y 947)를 본다. 그래서 「옛 방식이었다면 밀렸을 것」 도 이 측정으로는 확인되지 않았다. 수정 전 빌드에서의 재현도 기록이 없다(프로브가 대기한 동안 시작 메뉴가 열리지 않았다).
    - 프로브 자체 결함 2건: PowerShell 변수는 대소문자를 가리지 않아 `$sessions`(센 값)가 `$Sessions`(인자)를 덮어 첫 세션 뒤 끝났다 → 검색 창은 기록되지 않음 ⊘. 가로선 높이를 KoEnVue 와 다르게 잡음(위).
    - **사용자 실기 ✅** (`d5fcee9`): 바탕화면 오른쪽 클릭 메뉴 위에서 헤일로·배지가 숨고, 파일 탐색기 메뉴 위에서 헤일로가 숨는다 — 공용 헬퍼(`GetRootWindowAt`)로 옮긴 두 곳.
    - **재측정 ✅ (`d96bd77` 포터블 빌드, 2026-12-10)** — 프로브를 고쳐서(세션 수 변수 이름 충돌 제거, 가로선을 KoEnVue 와 같은 「유효 프레임」 높이로, 열린 뒤 1.2초는 쉬지 않고 약 15ms 간격 표본, 옛 방식(`e3d71f3`)과 현재 방식의 결과를 같은 화면에서 함께 계산 — 모의 실행으로 전체 경로 확인) 시작 메뉴 3회·검색 창 1회:
      - **열리는 순간**: 시작 3회 모두 처음엔 창 전체가 잡히고(가로선 x 0~2144) 0.16~0.18초에 최종 모양(1152~)으로 바뀐다. 그 사이 다른 모양은 없었다(두 상태뿐). 배지는 **(1291,450) 을 향했다가 패널이 잡히면 (1150,450) 으로** 간다 — 세 번 모두 배지 x 의 최솟값이 1150, 화면 왼쪽 끝을 거치지 않는다. 같은 화면에서 옛 방식의 계산값은 0.
      - **가로선이 실제로 가려진 상태**: 시작 메뉴의 오른쪽 클릭 메뉴는 `Xaml_WindowedPopupClass` 최상위 창(프로세스 `StartMenuExperienceHost`, **소유자 없음** — 소유자 사슬로는 패널과 묶을 수 없다)이고 세 번 모두 가로선(y 947)을 가로질렀다 — rect (1296,902)-(1531,1161) / (1226,752)-(1442,1040) / (1289,909)-(1524,1168). 그 화면에서 **옛 방식의 계산값은 1531 / 1442 / 1524**(배지가 292~381px 오른쪽으로 밀릴 값), **현재 방식은 1150**, 실제 배지 rect 는 세 번 모두 (1150,450)-(1209,498) 그대로. 리뷰의 medium 은 실재하는 결함이었다 — 단 「옛 빌드에서 배지가 밀리는 모습」 을 직접 본 것은 아니고, 옛 방식을 프로브에 다시 구현해 같은 화면에서 계산한 값이다.
      - **포그라운드 전환**: 시작 메뉴 안을 조작하면(2회) 포그라운드가 `StartMenuExperienceHost`(프레임 = 작업 영역 전체)로 바뀌고, 그 뒤 배지는 캐시 프레임 기준으로 1150 유지.
      - **검색 창**: 프레임 (983,502)-(1841,1440), 패널 왼쪽 끝 983 = `frame.Left`, 배지 (983,450)-(1042,498). (앞선 측정의 961 과 다른 것은 검색 창 자리가 작업 표시줄 단추 위치를 따라가기 때문 — 그때와 실행 중인 앱 수가 다르다.)
      - 사용자 눈 확인은 아직 ⊘ (위는 창 좌표와 캡처로 잰 것).
- **릴리즈 리뷰 6회차 (2026-12-10, `65cc9f5..aa532e2` 의 코드 변경 — 5회차 수정 `d5fcee9` 와 열리는 순간 수정 `d96bd77`)**: 16건 중 9건 확정, **전부 low** (루프 종료 조건). 동작을 바꾸는 수정은 하지 않았다 — 리뷰가 본 코드와 내보낼 코드를 같게 두기 위해서다. 주석·테스트·문서만 손봤다(패널 식별 판정을 문자열만 받는 함수로 떼어 낸 것 1건은 기계적 추출).
  - **(감수) 「모니터 왼쪽 끝에서 잡히면 미확정」 의 기준점이 모니터 rect 왼쪽의 한 점** — 작업 영역 왼쪽이 모니터 왼쪽과 다른 구성(화면 왼쪽에 붙은 앱바)이나 더 위 밴드의 창이 그 점을 덮은 경우에는 열리는 순간을 가려내지 못해 배지가 그 자리에서 미끄러져 올 수 있다. 리뷰는 함수 수준에서 확정했고(술어 `x >= 64`, minX 0 → 64), 그 구성에서 시작 창이 실제로 어디서부터 잡히는지는 미실측. 이 PC 는 작업 영역 왼쪽 = 모니터 왼쪽이라 해당 없음. 제안된 한 줄 수정(`minX` 를 작업 영역 왼쪽으로)은 이 PC 에서 값이 같아 효과를 확인할 수 없다 — 다음에 그 구성을 잴 수 있을 때 다시 본다.
  - **(실측으로 해소) 작업 표시줄 맞춤 = 왼쪽** — 리뷰는 「패널의 판정 영역이 모니터 왼쪽 끝에 닿으면 왼쪽 끝 보정이 꺼진다, 주석의 『차이가 없다』 는 재 본 적이 없다」 고 짚었다. 같은 날 사용자가 왼쪽 맞춤으로 바꿔 쟀다(아래 「배지를 보이는 테두리에」): 시작 메뉴의 프레임이 (0,502)-(858,1392) 이고 패널도 x 0 부터 잡혀 **프레임 왼쪽 = 패널 왼쪽 끝 = 0** — 보정할 것이 없다. 주석을 실측값으로 고쳤다.
  - **(감수) 가림 내성의 한계** — 가림이 패널 왼쪽 끝과 그 안쪽 첫 표본점 사이(걸음 격자에 따라 0~31px)에서 시작하면 그 조각을 놓쳐 값이 가림의 오른쪽 끝(최대 `frame.Left`)으로 바뀐다. 리뷰의 전수 스윕(L 1000~1280): 「값이 바뀐다 ⇔ 가림 시작이 (L, 첫 격자점] 안」. 이 PC 의 배치에서는 그 조각이 2px(끝 1150, 첫 표본 1152)이고 실측한 메뉴 3건(왼쪽 끝 1226~1296)은 영향 없음. 걸음을 줄이면 좁아지지만 틱당 호출이 늘어 두었다. 주석 3곳의 「가림이 왼쪽 끝 자체를 덮을 때만 달라진다」·「오차는 걸음 미만」·「왼쪽 끝이 실제로 움직일 때만 바뀐다」 를 실제 조건으로 정정하고, 현재 값을 테스트(`패널_왼쪽_끝_바로_안쪽에서_시작하는_가림은_놓친다`)로 적어 뒀다.
  - **(주석 정정) 「무엇이 잘못 잡혀도 최악이 종전 자리」 는 틀렸다** — 상한이 `frame.Left` 일 뿐, 패널이 아닌 것이 패널로 잘못 잡히면 더 왼쪽으로 간다(열리는 순간의 x=0 이 그 방향). 패널 식별(클래스 + 프로세스 이름)은 같은 세션의 다른 프로그램이 흉내 낼 수 있으나(리뷰가 일반 프로세스에서 같은 클래스 이름 등록을 재현) 영향은 배지 가로 위치뿐이라 감수.
  - **(주석 정정) 열리는 순간의 원인 서술** — 주석 4곳·문서 1곳이 여전히 「패널이 아직 잡히지 않아」 라고 적고 있었다. 실측은 「창 전체가 잡힌다」 이고, 첫 계산이 프레임 기준인 것은 미확정 규칙 덕이다.
  - **(테스트 보강)** ① `frame.Left` 상한 — 종전 표본(1400)은 다음 격자점(1312) 밖이라 「마지막 표본을 `frame.Left` 로 자르지 않는」 변형도 통과했다. 1292·1300 추가 → 그 변형에서 2개 실패(음성 대조). ② 패널 식별 규칙 — `IsShellPanel(className, processName)` 로 떼어 (같은 클래스·`TextInputHost` → 아님 / 같은 클래스·시스템 입력 프로세스 → 맞음 / 다른 클래스·`StartMenuExperienceHost` → 아님) 고정 → 프로세스 조건을 빼면 3개 실패(음성 대조). 397 통과. 탐색 안의 hwnd 기억(`knownPanel`/`knownOther`)은 실제 창이 있어야 해 여전히 테스트 밖 — 실기로 확인된 경로(패널 1150, 가림 3건)가 근거다.
  - **실측 ✅ (`123461d` 포터블 빌드 — 패널 식별을 함수로 떼어 낸 뒤의 실제 exe)**: 같은 시계열 프로브, 시작 1회·검색 1회. 시작 메뉴 — 열린 직후 창 전체 판정(배지는 1291 쪽) → 0.158초에 패널 잡힘 → 최종 (1150,450)-(1209,498), 배지 x 최솟값 1150. 검색 창 — (983,450)-(1042,498). 앞선 `d96bd77` 재측정과 같은 값이다.
- **배지를 눈에 보이는 테두리 기준으로, 12px 안쪽에 (2026-12-10, 사용자 제안 — 리뷰 6회차 뒤)**: 「작업 표시줄 맞춤을 왼쪽으로 하면 시작 창에서 배지가 모니터 왼쪽에 딱 붙어 보인다 — 시작·검색 창에서 배지를 지금보다 오른쪽으로」. 프레임(`DWMWA_EXTENDED_FRAME_BOUNDS`)과 포인터 판정이 알려 주는 왼쪽 끝은 **그림자 여백까지 포함한 값**이라, 거기에 둔 배지는 창 테두리보다 그만큼 바깥에 놓였다. 실측(3440×1440·100%, 프로브 캡처의 픽셀 값 — 테두리는 1px 의 어두운 선):

  | | 프레임/판정 왼쪽 끝 | 테두리 선 x | 차이 | 종전 배지 x | 지금 (테두리 + 12) |
  |---|---|---|---|---|---|
  | 시작 메뉴, 가운데 맞춤 | 1150 (프레임은 1291) | 1162 | 12 | 1150 | 1174 |
  | 검색 창, 가운데 맞춤 | 983 | 995 | 12 | 983 | 1007 |
  | 시작 메뉴, 왼쪽 맞춤 | 0 (프레임 (0,502)-(858,1392), 패널도 x 0 부터) | 12 | 12 | **0 — 화면 끝에 붙음** | 24 |
  | 검색 창, 왼쪽 맞춤 | 45 (프레임 (45,502)-(903,1440)) | 57 | 12 | 45 | 69 |

  위쪽도 같다 — 프레임 위 502, 테두리 선 y 514. 왼쪽 끝에 **그림자 여백** `Overlay.SystemInputEdgeInsetLogicalPx = 12`(측정값)와 **들여쓰기** `Overlay.SystemInputBadgeIndentLogicalPx = 12`(디자인 선택)를 더한다(`Overlay.SystemInputBadgeX`, 논리 px × 모니터 배율) — **배지는 테두리 선에서 12px 안쪽에서 시작한다**. 처음엔 테두리 선에 딱 맞춰(+12) 커밋했고(`7c881ea`), 사용자가 「24픽셀 오른쪽으로 — 모니터 왼쪽에서 좀 떨어져 있어야 여유가 있어 보인다」 고 해 +24 로 바꿨다(왼쪽 맞춤에서 배지 x 24; 테두리에 딱 맞추면 창의 둥근 모서리(반지름 8px) 바로 위에 걸리기도 한다). 세로는 그대로 둔다(배지 아래 끝 498, 테두리 514 — 16px 위). 배지는 여전히 프레임 위쪽(y < 502)이라 창과 겹치지 않는다. 다른 배율에서는 재지 않았다 — 그림자 여백이 논리 px 로 정해진다는 가정이다(⊘). 테스트 `SystemInputPanelProbeTests` 의 「배지의 가로 위치」 7 케이스(네 실측 좌표 + 배율 3종) — 들여쓰기를 빼면 7개 실패(음성 대조). 404 통과. **실측 ✅** (`b566c6e` 포터블 빌드, 작업 표시줄 맞춤 = 왼쪽, 같은 시계열 프로브 + 캡처 픽셀): 시작 메뉴 — 배지 (24,450)-(83,498), 검색 창 — (69,450)-(128,498). 계산값과 같다. 가운데 맞춤에서는 이 빌드를 재지 않았다 — 계산값 1174 / 1007 (⊘). **사용자 실기 ✅** (같은 빌드): 「메인 모니터, 보조 모니터 모두 시작, 검색 창 배지 위치 만족」 — 어느 맞춤에서 보았는지는 듣지 못했다(기록 시점의 작업 표시줄 맞춤은 왼쪽). **사용자 실기 ✅ 2차** (2026-12-12, v1.0.6.0 공식 exe — 해시가 릴리즈 sha256 과 같고 `b566c6e` 이후 코드 변경 없음): 작업 표시줄 **가운데 맞춤**에서 시작·검색 창 배지 자리와 **100% 가 아닌 배율**에서의 그림자 여백을 사용자가 눈으로 확인했다(앞의 두 ⊘ 해소). 좌표와 배율 값은 재지 않았다 — 가운데 맞춤 계산값 1174 / 1007 의 실측은 여전히 없다. 측정 때문에 왼쪽으로 바꿔 둔 작업 표시줄 맞춤은 사용자가 되돌렸다.
- The "visual" frame is obtained via `Dwmapi.TryGetVisibleFrame` → `DwmGetWindowAttribute(DWMWA_EXTENDED_FRAME_BOUNDS)` to exclude the invisible resize border
- **Full-screen DWM frame guard + cached frame reuse**: CoreWindow hosts (e.g., `StartMenuExperienceHost`) return DWM extended frame bounds covering the entire screen, not the visible panel. When the frame encloses the full work area (`Left ≤ workArea.Left && Top ≤ workArea.Top && Right ≥ workArea.Right && Bottom ≥ workArea.Bottom`), the static `_lastValidSystemInputFrame` cache is consulted — if a recent non-full-screen system input frame exists (typically from `SearchHost`, which always appears before `StartMenuExperienceHost` in the Win11 Start Menu opening sequence), that cached frame is used for positioning. Only when no cached frame is available does the code fall through to the general default position. **Invalidation (PR-26)**: `Overlay.ClearLastValidSystemInputFrame()` resets the cache; `HideOverlay` always calls it so a closed SearchHost/StartMenu rect cannot be reused on a later forced Show. SearchHost→StartMenu while still visible does not go through Hide, so the correction cache is preserved on that path.

### Shared-HWND system input rect tracking

Win11 reuses a single HWND (e.g., `SearchHost 0x30254`) for both Start Menu and Search modes, distinguishing them only by rect. `DetectionService` caches `lastSystemInputFrame` and treats any DWM frame change on the same HWND as a foreground change, re-posting `WM_POSITION_UPDATED`. `HandlePositionUpdated` has a `sysInput` branch that re-resolves position even when `hwndForeground == _lastForegroundHwnd`, so Start Menu ↔ Search transitions re-anchor the indicator.

### `PositionUpdated` diagnostic fields

The debug line carries `hwnd=0x…` and `class=…` next to the process name. One process can own several top-level windows (a file manager and its built-in viewer, an editor and its find dialog), so the process name alone cannot tell which window the indicator anchored to — position oscillating between two coordinates under a single process name is indistinguishable from a legitimate window switch. `GetClassName` is a P/Invoke, so the call site sits behind `Logger.IsEnabled(LogLevel.Debug)`; the same guard was applied to the `Filter HIDE deferred` line, which had been paying that lookup on every detection poll regardless of the configured level.

### System input ESC-dismissal detection

시스템 입력 프로세스(`StartMenuExperienceHost`, `SearchHost`, `SearchApp`)는 `SystemFilter` 블랙리스트에 의도적으로 포함되지 않으므로(인디케이터를 표시해야 하므로), 이들 UI가 ESC 등으로 닫힐 때 인디를 숨기는 별도 메커니즘이 `DetectionService`에 있다. 두 가지 닫힘 패턴이 경험적으로 확인됨:

**(A) HWND 유지 + DWM cloaked — `StartMenuExperienceHost`**
ESC 후 foreground HWND가 수 초간 유지되며 DWM cloaked 상태(`DWMWA_CLOAKED`)가 된다. `DetectionService`가 매 틱마다 `Dwmapi.IsCloaked(hwndForeground)`를 확인하여 cloaked이면 `WM_HIDE_INDICATOR`를 보내고 `continue`한다. 이후 OS가 foreground를 이전 앱으로 돌리면 다음 틱에서 정상 표시 경로를 탄다.

**(B) 즉시 foreground 전환 — `SearchHost` / `SearchApp`**
ESC 후 cloaked 없이 foreground가 즉시 다른 앱의 HWND로 변경된다. `leavingSystemInput` 플래그(HWND 변경 시 이전 프로세스명이 시스템 입력인지 확인)가 true이고, 새 foreground가 시스템 입력이 아닌 일반 앱이면 `WM_HIDE_INDICATOR` 후 `continue`한다. `lastHwndForeground`를 갱신하지 않으므로 다음 틱에서 foreground 변경이 재감지되어 새 앱에 인디가 표시된다. 단, 인디가 이미 (A)에 의해 숨겨진 경우에는 `continue`하지 않고 fall-through하여 새 앱에 즉시 표시한다.

시스템 입력 간 전환(시작 메뉴 → 검색)은 (B)에서 제외되어 정상 표시 흐름을 유지한다.

---

## Drag and snap

### Shift-drag axis constraint

While the `HTCAPTION` system drag loop is running, `HandleMoving` checks `GetAsyncKeyState(VK_SHIFT)` per `WM_MOVING` tick. When held, the dominant axis (larger `|dx|` vs `|dy|` relative to `_dragStart{X,Y}` captured in `BeginDrag`) is locked to the start coordinate by rewriting the RECT's Top/Bottom or Left/Right (width/height preserved).

`HandleMoving` returns `true` when modified; caller writes back via `Marshal.StructureToPtr` and returns `(IntPtr)1` from `WM_MOVING`. DPI check runs with the constrained coordinates so monitor-crossing along the unlocked axis still resizes the indicator correctly. Screen coordinates are absolute, so multi-monitor works without special handling.

Shift can be pressed/released mid-drag — axis flips if the user drags far enough in the opposite direction while holding Shift.

### Snap to windows during drag

`config.SnapToWindows` (default `true`) toggles magnetic edge snapping to nearby top-level windows and the current monitor's work area. Tray menu toggle: `IDM_SNAP_TO_WINDOWS = 4004`.

- **`BeginDrag(bool snapToWindows)`** captures `_dragHotPointX/Y` (cursor offset from window top-left via `GetCursorPos`) and, when enabled, enumerates candidates into `_snapRects` via `User32.EnumWindows` with a `[UnmanagedCallersOnly]` callback
- **Filter**: excludes the overlay itself, **every window of our own process** (bug-hunt 2026-11-05 — the cursor halo window is always `WS_VISIBLE` (hidden = alpha-0 blit) and by default a ~468 logical px square centred on the cursor, so the badge snapped to its invisible edges; dialogs and message boxes are excluded for the same reason), non-visible windows, iconic windows, DWM-cloaked windows (`Dwmapi.IsCloaked` wrapping `DWMWA_CLOAKED = 14`), and anything smaller than `MinWindowSizePx = 80`
- **Candidate rect source**: `Dwmapi.TryGetVisibleFrame` — snap aligns with the DWM visible frame, not `GetWindowRect`'s invisible resize border
- **`HandleMoving(ref RECT, style, snapToWindows, snapThresholdPx, snapGapPx)`** picks the smallest X and Y edge-pair distances within `snapThresholdPx = 10` (DPI-scaled) via the private `ApplySnap` helper. Window edge snaps apply a configurable gap (`snapGapPx`, default 10, DPI-scaled) to prevent the indicator from overlapping with the target window's border; screen (work area) edges snap flush with zero gap. Only applied to axes not already locked by Shift
- **Snap settings are fixed for the whole drag** (bug-hunt 2026-12-10): `WM_ENTERSIZEMOVE` copies `snap_to_windows` / `snap_gap_px` into `Program._dragSnapToWindows` / `_dragSnapGapPx`, and both `BeginDrag` and every `WM_MOVING` → `HandleMoving` use those copies. The candidate list is collected once with the start-time value, so passing the live value per tick meant a reload that turned snapping on mid-drag ran against an empty candidate list. A change made during a drag applies from the next drag
- **`EndDrag`** clears `_snapRects`

### EnumWindows / EnumChildWindows NativeAOT callbacks

Uses `delegate* unmanaged<IntPtr, IntPtr, int>` + `[UnmanagedCallersOnly]` instead of delegate marshaling — consistent with the rest of the project's `[LibraryImport]` style. Return type is `int` (not `bool`) because Win32 `BOOL` is 4 bytes.

`EnumWindows` is used in `LayeredOverlayBase.BeginDrag` for snap candidate collection. `EnumChildWindows` is used in `WindowProcessInfo.ResolveUwpProcessName` to find the actual UWP app process inside an `ApplicationFrameHost` window. The latter uses `[ThreadStatic]` bridge fields (not static fields) because `GetProcessName` is called from both the main thread and the detection thread.

**콜백 경계 예외 가드 (감사 High ②, 2026-06-01)**: `WindowSnapHelper.EnumWindowsCallback` 과 `WindowProcessInfo.EnumChildCallback` 의 본문 전체를 `try/catch (Exception ex)` 로 감싼다. 관리 예외가 `[UnmanagedCallersOnly]` 콜백을 빠져나가 unmanaged 열거 함수의 경계를 넘으면 NativeAOT 런타임이 예외를 전파할 수 없어 **프로세스를 종료**시키기 때문 — 평범한 콜스택이라면 호출자가 받았을 예외가 여기서는 곧 크래시다. 한 창(권한 상승 프로세스의 HWND, 전환 중인 UWP host 등)에서 발생한 예외로 전체 열거 + 앱이 죽는 대신, `LogProvider.Sink?.Debug("...skipped a window: ...")` 후 `return 1` (열거 계속) 로 그 창만 누락 — 스냅 후보 수집·UWP 이름 해석 모두 best-effort 라 정당. `GetProcessName` 내부의 `OpenProcess` 실패는 대부분 자체 흡수되지만 그 밖의 예외를 경계에서 한 번 더 방어하는 안전망. 본문이 P/Invoke + BCL 혼합이라 narrowing 이 불완전하지만 (Detection loop catch 와 동형) 목적이 "런타임 종료 회피" 라 wide catch 가 정당하며, "skipped" 단어로 Debug 레벨 "failed" 회피 ([conventions §11](conventions.md)).

### WM_MOVING drift re-sync

Non-idempotent modifications (like snap) inside `WM_MOVING` accumulate drift because the system uses the previous tick's modified rect as the base for the next tick's cursor delta (`new_rect = prev_modified + cursor_delta`). Without re-sync, a slow drag with snap active pulls the cursor further and further from the indicator.

**Fix**: `HandleMoving` first re-syncs `movingRect` to `(cursor - _dragHotPoint)` via `GetCursorPos()` every tick, making the modification chain idempotent. Shift-drag worked without this fix because it always rewrites to a fixed start coordinate (also idempotent by construction), but snap needed explicit re-sync. `HandleMoving` now always returns `true` since the rect is always overwritten.

### WM_MOVING drag DPI

`HandleMoving` → private `HandleDragDpiChange` detects monitor boundary crossing during drag, re-creates resources at new DPI, and calls `UpdateLayeredWindow` directly (bypassing `_isDragging` guard). The re-render uses the engine's `_lastPaintedStyle` (the per-app style actually on screen), falling back to the facade-supplied global style only if nothing was painted — see [Label DIB flip-flop prevention](#label-dib-flip-flop-prevention) (bug-hunt 2026-11-04 #34).

**Nested handlers judge DPI at the window, not at the passed point (bug-hunt 2026-12-10).** The sizemove loop still dispatches reload / IME / DPI handlers, and they pass pre-drag coordinates (the app's saved position, `_lastX/Y`) to `Show` / `HandleDpiChanged`. Re-deriving the engine DPI from those put the engine cache out of step with a badge already dragged onto a monitor of different scale — the next `WM_MOVING` DPI check then saw "same DPI" and skipped the re-render, leaving a bitmap of the wrong scale until the drop. `LayeredOverlayBase.DpiReferencePoint` returns the **current window's top-left** while dragging (the same reference `HandleDragDpiChange` uses) and the passed point otherwise.

---

## Animation

### 5-state machine

Hidden → FadingIn → Holding → FadingOut → Idle, plus highlight and slide sub-phases. All transitions driven by `WM_TIMER`.

**`SnapToTargetAlpha` Fade-track cleanup**: `TriggerShow` 의 `Holding` / `Idle` 분기는 `BeginFadeIn(...)` → `SnapToTargetAlpha()` 패턴으로 alpha 를 즉시 target 으로 끌어와 다음 프레임까지의 가시 깜박임을 억제한다. 단 `SnapToTargetAlpha` 는 set 만 수행하므로, 이 패턴이 `_phase == FadingIn` 상태에서 호출되면 Fade 타이머가 살아남아 다음 `AnimationFrameMs` 틱이 `_fadeStartAlpha` 부터의 보간 값으로 alpha 를 되돌려 사용자가 "한 번 떴다가 사라졌다가 다시 뜨는" 깜박임을 본다 (부팅 시 detection thread 가 `WM_POSITION_UPDATED + WM_IME_STATE_CHANGED + WM_FOCUS_CHANGED` 를 1ms 내 연쇄 post → `TriggerShow` 3회 호출 → 2~3번째가 FadingIn 재진입). 방어: `SnapToTargetAlpha` 자체가 `_phase == FadingIn` 일 때 Fade 타이머를 `KillTimer` 하고 `_phase` 를 `Holding` 으로 전이 + Hold 타이머를 재등록한다. 호출자 분기가 phase 일관성을 신경 쓰지 않아도 되고 Idle 분기에서도 페이드 인 애니메이션 skip + 즉시 target alpha 표시로 의도 부합. [dev-notes/2026-05-27-snap-fade-killtimer.md](dev-notes/2026-05-27-snap-fade-killtimer.md).

Timer IDs (injected via `AnimationTimerIds` record so Core stays ID-agnostic):

| Timer | Purpose | Source constant |
|-------|---------|-----------------|
| `Fade` | Fade-in / fade-out frame tick | `DefaultConfig.AnimationFrameMs = 15` (실배달 ~15.6ms≈64fps; `SetTimer` ~15.625ms 격자 — [dev-notes](dev-notes/2026-07-22-settimer-tick-quantization.md)) |
| `Hold` | Holding → next phase. OnEvent: FadingOut → Hidden via `BeginFadeOutToHidden` (immediate Hidden when `AnimationEnabled` is off — bug-hunt 2026-12-10). Always: FadeToIdle (→ IdleOpacity) | OnEvent: `config.EventDisplayDurationMs`, Always: `config.AlwaysIdleTimeoutMs` |
| `Highlight` | IME-change zoom (1.3× → 1.0×) | `config.HighlightDurationMs` — **fixed at pop start** (`_highlightDurationMs`, 2026-11-05; re-reading it every frame made the scale jump when a per-app profile switch or reload changed it mid-pop) |
| `Topmost` | Periodic `ForceTopmost` re-assert | `config.Advanced.ForceTopmostIntervalMs` (default 5000) |
| `Slide` | Ease-out cubic position interpolation | `config.SlideSpeedMs` |

### In-place refresh vs. show event (bug-hunt 2026-11-05)

`Program.RefreshVisibleIndicator` (config reload, system color/theme change, display change, DPI change, power resume) used to call `ShowIndicatorAtForeground` → `Animation.TriggerShow`, which **restarts the state machine**. A badge in its natural on_event fade-out (`_indicatorVisible` only drops when the fade completes) came back and its display time restarted; an Always-mode badge dimmed at idle brightened without any IME event — on every unrelated broadcast (wallpaper change, environment-variable change, taskbar move's `SPI_SETWORKAREA`). It now calls `Animation.Refresh(x, y, state, config)`: the facade redraws with the new style/position (`Overlay.Show`, current alpha) and `OverlayAnimator.Refresh` only retargets alpha — Holding → new active opacity, FadingIn → the in-flight fade ends at the new active opacity, Idle → new idle opacity (or, if Always was turned off, fades out to Hidden), FadingOut (self-initiated) → retargeted to the new end (idle opacity in Always, 0 otherwise). **While a highlight pop or a slide to the same destination continues** (release review 2026-11-05, rounds 1–2), the facade only repaints the DIB (`Overlay.Paint`) and leaves the blit to the track — a base-size blit mid-pop shrank the badge for a frame, and a destination blit mid-slide made it jump; the engine position is set (`TrackPosition`) only when the slide does not continue; an alpha change during a track is deferred to the track's end (`SetAlphaAfterTracks`/`FlushPendingAlpha` — flushed on natural completion, `CancelMotion`, and whenever `StopSlide`/`StopMotionTracks` ends the last track, e.g. a show to another monitor that starts no new slide; release review round 3). If the new position is on a monitor with a different DPI, the tracks are cancelled and the badge is redrawn with `Overlay.Show` (which syncs DPI) — the paint-only branch would have drawn an old-DPI DIB. Hold timers keep running; the next hold uses the new duration. A slide toward a now-stale destination is stopped. The return value (still in a visible phase) is assigned to `_indicatorVisible`, so there are now six assignment sites (see [배지 가시성 상태 기계](#배지-가시성-상태-기계-bug-hunt-2026-08-02-g4g14g19)). If the badge owner's profile became `enabled:false`, `RefreshVisibleIndicator` hides instead of redrawing with the global style.

**Motion-track cleanup**: slide and highlight are position/size tracks with their own timers, and several paths left them running — they are now stopped (`StopMotionTracks`/`StopSlide`) when a hide completes (on_event/forced fade end, `BeginFadeOutToHidden`), when the state machine is entered from Hidden, and when a show does **not** start a new slide (cross-monitor moves skip sliding — an old slide used to drag the freshly drawn badge back to the previous monitor for the whole display time, flickering across DPI boundaries). Drag start/end use `CancelMotion` ([Draggable floating window](#draggable-floating-window)).

### NonKoreanImeMode Dim

`OverlayAnimator.GetTargetAlpha` applies `DefaultConfig.DimOpacityFactor = 0.5` when the state machine is in the Dim branch. Since Stage 4 this lives inside `OverlayAnimator` and is driven by `OverlayAnimator.SetDimMode(bool)` — the `Animation` facade routes `config.NonKoreanImeMode == Dim && state == NonKorean` into it so Core never sees the enum.

### Slide animation

Ease-out cubic interpolation: `1 - (1 - t)^3` via `TIMER_ID_SLIDE`. All animation timers use `DefaultConfig.AnimationFrameMs = 15` (실배달 ~15.6ms≈64fps; 이전 16은 양자화로 ~31ms≈32fps — [dev-notes/2026-07-22-settimer-tick-quantization.md](dev-notes/2026-07-22-settimer-tick-quantization.md)).

**Slide + Highlight 합성 (종합 감사 ⑩)**: slide 트랙(위치만)과 highlight 트랙(위치 + stretch 크기)이 같은 레이어드 윈도우의 `UpdateLayeredWindow` 를 `AnimationFrameMs` 간격 last-writer-wins 로 번갈아 set 하면 base↔확대 크기 진동 + 위치 점프가 보였다. **중간 단계**에서는 `TryStartSlide(prevX, prevY, newX, newY, willHighlight)` 진입부 가드 `if (_highlightActive || willHighlight) return;` 로 강조가 진행/예정이면 슬라이드를 **보류**했으나, slide 를 생략하면 모니터 간 이동 등에서 인디가 출발 위치에 머무는 미관 문제가 있어 **합성(두 효과 동시 진행, blit 은 한 writer 가 전담)으로 재구현**했다. 핵심은 slide 진행 중(`_slideActive`)에는 slide 가 **위치만 추적**하고 highlight 가 **그리는 일을 전담**한다는 것:

- slide 보간 위치를 매 틱 `_slideCurX/_slideCurY` 에 저장. `_highlightActive` 면 `_onTrackPosition(x, y)` (→ [`LayeredOverlayBase.TrackPosition`](../Core/Windowing/LayeredOverlayBase.cs) 이 `_lastX/Y` 만 갱신, **blit 없음**) 호출, 아니면 종전대로 `_onPositionOffset(x, y)` 로 직접 blit (slide 단독).
- `HandleHighlightTimer` 의 확대 blit 은 `_slideActive ? (_slideCurX, _slideCurY) : (_lastX, _lastY)` 를 중심으로 계산 — slide 진행 중이면 slide 의 현재 위치를 따라가며 확대된 인디를 그린다. highlight 종료 시 원래 크기 복원도 같은 중심 기준.
- 위치를 `_lastX/Y` 에 동기화(TrackPosition)하므로, slide+highlight 합성 중 페이드/Hold/복원이 옛 출발 위치가 아닌 **현재 slide 위치** 기준으로 동작한다 (모니터 간 이동 시 출발점에서 사라지던 버그 방지).
- `willHighlight` 는 더 이상 slide 판정에 쓰지 않는다 (`_ = willHighlight;` — 시그니처는 호환 유지).

**모니터 간 slide 생략 (즉시 이동)**: `TryStartSlide` 는 prev/new 좌표가 같은 모니터일 때만 slide 한다 (`IsSameMonitor` = 두 점의 `User32.MonitorFromPoint(MONITOR_DEFAULTTONEAREST)` 핸들 비교). 모니터 간 이동은 DPI/확대비율 전환으로 인디 크기가 변동해 경계를 넘는 애니가 어색하므로, 다른 모니터면 slide 없이 즉시 이동한다 (파사드 `Show` 가 이미 목적지에 도착 모니터 DPI 로 정확히 그려둠).

회귀 가드: [tests/KoEnVue.Tests/Unit/OverlayAnimatorTests.cs](../tests/KoEnVue.Tests/Unit/OverlayAnimatorTests.cs) 3 테스트 (`Slide_DuringHighlight_TracksPositionWithoutBlit` / `Slide_WithoutHighlight_BlitsPosition` / `Highlight_RunsRegardlessOfSlide`).

### `animation_enabled` 마스터 게이팅 (PR-22)

트레이 "애니메이션 사용"(`animation_enabled` / [`AppConfig.AnimationEnabled`](../App/Models/AppConfig.cs)) 은 fade·highlight·slide **전체**를 끄는 마스터 스위치다. 게이팅 지점이 두 층으로 나뉜다:

- **fade** — [`OverlayAnimator`](../Core/Animation/OverlayAnimator.cs) 가 fade-in / fade-out / dim-idle 에서 `AnimationEnabled` 를 **직접** 본다 (`false` 면 `SnapToTargetAlpha` 로 즉시 표시/숨김). Core 자체 게이팅이라 PR-22 에서 불변. **빠져 있던 두 곳** (bug-hunt 2026-12-10): on_event 표시 시간 만료(`HandleHoldTimer`)는 `AnimationEnabled` 를 보지 않고 페이드를 시작해 `animation_enabled=false` 여도 `fade_out_ms` 동안 사라졌다 — 이제 그 값을 보는 `BeginFadeOutToHidden` 을 쓴다. 페이드아웃 도중 애니메이션이 꺼진 뒤 다시 표시하면 내려간 투명도에서 페이드인을 이어 갔다 — 이제 `SnapToTargetAlpha` 로 즉시 목표 투명도. 반대 방향도 하나 — 꺼진 상태의 즉시 숨김은 알파를 내리지 않고 창만 숨기므로, 애니메이션을 켠 뒤 첫 표시(Hidden → FadingIn)가 엔진에 남은 옛 투명도로 한 프레임 번쩍였다 — 진입 시 알파 0 블리트를 먼저 한다(파사드는 그 뒤에 창을 보인다).
- **highlight / slide (한/영 배지)** — 엔진은 `AnimationConfig.ChangeHighlight` / `SlideAnimation` 만 보고 `AnimationEnabled` 와 무관하게 동작한다. 마스터 의미는 App 파사드 [`Animation.BuildAnimationConfig`](../App/UI/Animation.cs) **1지점**이 합성한다 — `ChangeHighlight: config.AnimationEnabled && config.ChangeHighlight`, `SlideAnimation: config.AnimationEnabled && config.SlideAnimation` (AND). 마스터 OFF 면 두 값이 `false` 로 합성돼 엔진의 slide/highlight 분기가 진입조차 안 하고, 마스터 ON 이면 개별 토글(`change_highlight` / `slide_animation`) 값이 그대로 보존된다.
- **커서 헤일로 강조 팝** — 커서 헤일로는 별도 파사드([`CursorOverlay`](../App/UI/CursorOverlay.cs))라 `BuildAnimationConfig` 합성을 거치지 않는다. 초기 PR-22 는 이 경로를 놓쳐 마스터 OFF 시에도 커서 팝이 계속 떴다 — **후속 보강**으로 [`CursorOverlay.SetImeState`](../App/UI/CursorOverlay.cs) 의 팝 트리거를 `if (_config.AnimationEnabled && _config.CursorChangeHighlight) TriggerPop(); else _engine.Render(...)` 로 좁혀 한/영 배지 `AnimationEnabled && ChangeHighlight` (`Animation.BuildAnimationConfig`) 와 **평행한 AND 게이팅**을 줬다. 마스터 OFF 면 커서 팝도 정지(색만 즉시 갱신). 위 [IME 전환 스케일 팝 (PR-21)](#ime-전환-스케일-팝-pr-21) 의 `TriggerPop` 항목 참조.

이 분담의 이유: 엔진 내부 가드(이미 `AnimationEnabled` 를 보는 fade) 외에 highlight/slide 분기마다 `AnimationEnabled &&` 를 산개하는 대신, "최종 플래그"를 App 이 한 곳에서 만들어 엔진에 넘기면 **Core 상태머신 분기가 무변경**으로 남는다 (`e253f2f` slide+highlight 합성 로직과의 상호작용 회귀 표면 0). P4(마스터 단일 진실원) + P6(App 이 합성, Core 는 `AnimationConfig` 만 소비) 정합. 회귀 가드: [tests/KoEnVue.Tests/Unit/AnimationFacadeTests.cs](../tests/KoEnVue.Tests/Unit/AnimationFacadeTests.cs) 4 Fact (마스터 OFF→highlight·slide 게이팅 / 마스터 ON→개별 토글 보존 / 마스터 ON+개별 OFF→AND 로 OFF 유지 / `AnimationEnabled` 플래그 통과).

### Always mode default

`DisplayMode.Always` — indicator always visible (bright on events, dim at idle). `DisplayMode.OnEvent` available via config for fade-out-after-hold behavior.

Idle dimming is driven by `FadeToIdle()` inside `OverlayAnimator`: Hold timer fires after `AlwaysIdleTimeoutMs` → fade from current alpha to `IdleOpacity` over `FadeOutMs`. On the next event, `TriggerShow` fades back from `IdleOpacity` to `ActiveOpacity` over `FadeInMs`.

### HideOverlay `forceHidden`

System filter and tray toggle off both pass `forceHidden: true` to `Animation.TriggerHide` so Always mode collapses fully instead of sliding into dim-idle. "Hide" from these sources means "actually disappear", distinct from Always-mode idle dimming.

`HideOverlay` passes `ResolveCurrent()` (per-app resolved), not the global `_config` — the animator snapshots the config it is given, so the global one overwrote an app profile's fade-off and topmost interval until the next show (bug-hunt 2026-11-04 #11). `_lastForegroundHwnd` is still the app the badge was on, since the detection thread does not advance it during filtered ticks.

---

## Detection

감지 스레드 본문은 [`App/Detector/DetectionService`](../App/Detector/DetectionService.cs) (`RunLoop` / `ProcessDetectionTick`). Program 정적 상태는 [`DetectionHost`](../App/Detector/DetectionHost.cs) Func 콜백으로만 주입 — `Program.cs` 는 호스트 배선 + `new Thread(() => DetectionService.RunLoop(host))` 기동만.

### Message pipeline

```
Detection thread (80 ms poll):
  0. Every ~5 s (time-based, before the lock gate): CheckConfigFileChange → WM_CONFIG_CHANGED
  1. Every poll: ResolveForApp + SystemFilter.ShouldHide
     - Filter confirmed + indicator visible:       WM_HIDE_INDICATOR (level trigger on `_indicatorVisible`; `LastFiltered` for dedupe/`foregroundChanged` only — PR-26)
     - Filter exit or foreground change:          WM_POSITION_UPDATED(hwndForeground)
     - FG = our hidden main window (tray menu):   pointer over menu → WM_HIDE_INDICATOR; pointer left after hiding a visible badge → WM_RESTORE_INDICATOR (not while modal)
  2. IME state change → WM_IME_STATE_CHANGED(ImeState, sampleStamp)
  3. Focus change    → WM_FOCUS_CHANGED(hwndFocus)

Main thread:
  WM_POSITION_UPDATED  → If foreground changed OR previously hidden: resolve position + TriggerShow
  WM_IME_STATE_CHANGED → drop if wParam is not a defined ImeState; future sampleStamp → 0; drop if sampleStamp < last applied; Tray update + TriggerShow (not a show event → in-place refresh of an already visible badge, 2026-12-10)
  WM_FOCUS_CHANGED     → TriggerShow (skip if the detection loop holds this window suppressed — IsForegroundSuppressed, 2026-12-10)
  WM_HIDE_INDICATOR    → Animation.TriggerHide(forceHidden: true) — bypasses Always-mode dim
  WM_RESTORE_INDICATOR → HandleRestoreIndicator: re-show for the badge owner app without re-filtering (skip if exit / user-hidden / already visible / click-dismissed / locked / modal / FG ≠ main / config replaced since the menu opened)
  WM_MOVING            → Shift axis lock (HandleMoving) + drag-time DPI re-compute
  Forced show paths (UserHidden unhide / second-instance Activate) → `TryShowIndicatorIfForegroundAllowed` (live FG + IsForegroundSuppressed + ShouldHide; PR-26, 2026-12-10)```

### Detection loop resilience

`DetectionService.RunLoop`의 while 본문은 `catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or COMException or ArgumentException)` 로 래핑되어 단일 폴링 예외(예: `WindowProcessInfo.GetProcessName` 실패, UAC 전환 중 일시적 `COMException`)가 감지 스레드를 종료시키지 않는다. 로직 버그(`NullReferenceException` 등) 는 이 필터에 걸리지 않아 표면화된다. `Thread.Sleep`은 try 밖에 위치하여 예외 후에도 폴링 간격이 유지된다. `_stopping` 필드는 `volatile`로 선언되어 `OnProcessExit`에서의 쓰기가 감지 스레드(`host.IsStopping()`)에서 즉시 가시적이다. `ProcessDetectionTick` 은 config 스냅샷 직후 `host.GetHwndMain() == IntPtr.Zero` 면 그 틱을 건너뛴다 — 메인 창이 `OnProcessExit` 보다 먼저 파괴되는 경로(트레이 「관리자 권한」 토글의 `WM_CLOSE` → `WM_DESTROY` 가 필드를 Zero 로 내림)에서 Program 주석이 기대하던 "감지 스레드가 Zero 를 보고 멈춤" 가드가 실제로는 없어, `PostMessageW(NULL)` 이 감지 스레드 자신의 펌프되지 않는 큐로 쌓였다 (bug-hunt 2026-11-04 확정 #54). 값은 **한 번만** 읽어 `DetectionState.HwndMain` 에 두고 그 틱의 모든 post 가 쓴다 (bug-hunt 2026-11-05) — post 마다 volatile 필드를 다시 읽으면 가드 뒤에 `WM_DESTROY` 가 Zero 로 내린 경우 #54 와 같은 `PostMessageW(NULL)` 이 그대로 났다. 파괴된 HWND 로의 post 는 `ERROR_INVALID_WINDOW_HANDLE` 로 깨끗하게 실패한다.

**설정 파일 확인은 시간 기준** (bug-hunt 2026-11-05): 종전 "62번째 폴링마다" 는 80ms 폴링일 때만 5초였고 `poll_interval_ms` 500 이면 31초, 아래 백오프가 겹치면 2분을 넘겼으며 잠금 게이트 뒤라 잠긴 동안은 아예 멈췄다. 이제 `DetectionState.LastConfigCheckTick`(`Environment.TickCount64`) 기준 `DefaultConfig.ConfigCheckIntervalMs`(5000) 마다, 잠금 게이트 **앞**에서 확인한다(첫 확인은 부팅 로드 한 주기 뒤).

**메인 스레드 WndProc 도 대칭 catch**: 메인 윈도우 메시지 핸들러는 얇은 `[UnmanagedCallersOnly] WndProc` 래퍼 + 실제 디스패치 `WndProcCore` 로 분리되어 있다. 핸들러 예외가 unmanaged 경계(`DispatchMessageW`)를 넘으면 NativeAOT 가 예외를 전파하지 못해 **프로세스를 종료**시키므로 — 감지 스레드/`EnumWindows` 콜백([Snap callbacks](#enumwindows--enumchildwindows-nativeaot-callbacks))과 동일한 위험 — 래퍼가 `WndProcCore` 를 `try`로 감싸 예상 가능한 일시 예외(`Win32Exception`/`COMException`/`IOException`/`UnauthorizedAccessException`/`InvalidOperationException`/`ArgumentException`)만 잡아 `Logger.Error` 로그 후 `DefWindowProcW` 로 그 메시지만 스킵하고 메시지 루프를 유지한다. 로직 버그(`NullReferenceException` 등)는 필터 밖이라 그대로 전파돼 `AppDomain` 크래시 핸들러로 표면화된다 — 콜백 catch 정책과 대칭.

**지수 백오프 + 중복 로그 스팸 억제**: 예외가 반복되면 `Thread.Sleep(PollIntervalMs + backoffMs)` 의 `backoffMs` 를 매 실패마다 `DefaultConfig.DetectionBackoffStepMs = 200` 씩 누적 (`DetectionBackoffMaxMs = 2000` 상한). 드문 COM apartment 과도기 상황에서 초당 12건의 Warning 이 수십 초간 누적되어 로그 파일을 오염시키던 시나리오를 차단한다. 동일 예외 메시지가 연속 발생하면 첫 발생만 `Logger.Warning` 으로 기록하고 이후는 `Logger.Debug` 로 강등, 새 메시지는 다시 Warning 1회. 성공 tick 이 돌아오면 `backoffMs = 0` 리셋 + "Detection loop recovered after backoff (prev=Nms)" Info 로그. 백오프 상한이 2초로 캡핑되어 있어 최악 경우 `OnProcessExit` 의 `_stopping = true` 신호가 `PollIntervalMs 80ms + backoff 2000ms ≈ 2.08초` 이내 전파된다.

### Foreground change detection

`foregroundChanged` flag triggers focus event independently of `hwndFocus` comparison, fixing the return-to-same-window case after a desktop switch.

### Console host + UWP frame fallback

`ResolveFocusWindow` 는 먼저 `User32.GetGUIThreadInfo` 의 **반환값**으로 `hwndFocus` 를 결정한다 — `GetGUIThreadInfo(threadId, ref gti) ? gti.hwndFocus : IntPtr.Zero`. 실패 시 `gti` 가 부분만 채워질 수 있어 stale `hwndFocus` 가 새는 것을 막고 명시적으로 0(no-focus) 으로 떨어뜨려 아래 폴백/필터 분기가 일관되게 동작하도록 한다.

이어지는 `hwndFocus == 0` 폴백은 **두 윈도우 클래스**를 포그라운드 윈도우로 대체한다 — `Win32Constants.ConsoleWindowClass`(conhost) **및** `Win32Constants.ApplicationFrameWindowClass`("ApplicationFrameWindow", UWP 앱 프레임). 둘 다 GUITHREADINFO 의 `hwndFocus` 가 0 으로 떨어지는 동형 증상이라 같은 폴백을 공유한다.

- **conhost**: 콘솔 호스트는 포커스를 AccessibleObject 에 보고하지 않는다.
- **UWP 프레임**: 설정 앱(SystemSettings) 등 UWP 앱의 foreground 창은 `ApplicationFrameHost.exe` 가 소유하는 `ApplicationFrameWindow` 지만 실제 콘텐츠는 **별도 프로세스의 CoreWindow**(예: `SystemSettings.exe`)다. 콘텐츠 클릭 시 프레임 스레드 기준 `GetGUIThreadInfo` 의 `hwndFocus = 0` → `SystemFilter.ShouldHide` 조건 6(`hwndFocus == 0 && HideWhenNoFocus`) 이 발동하고 `FilteredStreak` 가 `HideHysteresisPolls`(=3) 에 도달하면 한/영 배지가 사라진다(스모킹건 로그: `Filter triggered HIDE: ... hwndFocus=0x0, fgClass=ApplicationFrameWindow, streak=3`). foreground 를 포커스 타깃으로 대체해 이 no-focus HIDE 오탐을 막는다.

**`Windows.UI.Core.CoreWindow` 제외**: 시작 메뉴/검색의 `CoreWindow`(역시 `hwndFocus = 0`)는 폴백에서 **의도적으로 제외** — 이들은 `SystemInputProcesses` 경로로 *정상* 숨김돼야 하므로 폴백 대상은 일반 UWP 앱 프레임인 `ApplicationFrameWindow` 로만 한정한다(시작메뉴 ESC 시 정상 소멸 회귀가드).

**IME 감지 무영향**: `ImeStatus.Detect(hwndFocus, threadId)` 의 `threadId` 는 `hwndForeground` 로 독립 결정되므로(`DetectionService` 폴링 경로), 본 폴백은 IME Tier 3(`GetKeyboardLayout`) 경로를 건드리지 않는다.

### Position update ordering

Detection loop sends `WM_POSITION_UPDATED` **before** `WM_IME_STATE_CHANGED` / `WM_FOCUS_CHANGED` to ensure `_lastForegroundHwnd` is current when those handlers run.

### Per-poll filter evaluation

`DetectionService` evaluates `ResolveForApp + SystemFilter.ShouldHide` every tick (not only on foreground change). After hysteresis confirms filtered, HIDE is posted whenever `_indicatorVisible` is true (**level trigger**, PR-26) — not only on `!LastFiltered → filtered` edges. `LastFiltered` still marks filtered state for duplicate-message bookkeeping and to force `foregroundChanged` on filter exit (PRD §7.2). Re-HIDE while already marked filtered logs at Debug. Fixes both the classic "desktop click → same app return" reappear path and the PR-26 case where an external path (UserHidden unhide) re-showed the indicator while the foreground remained filtered.

**확정 filtered 분기는 파생 캐시도 함께 갱신한다** (bug-hunt 2026-08-02 G13): `TryHandleFilter` 의 확정 HIDE 경로와 포인터 suppress 경로는 `state.LastHwndForeground` 를 직접 대입하는데, `UpdateForegroundProcessCache` 는 **그 필드 하나만 보고 조기 반환**한다(`hwndForeground == state.LastHwndForeground`). 두 분기가 hwnd 만 앞당겨 세우면 필터가 풀린 뒤에도 `LastForegroundProcessName` / `LastWindowFrame` 이 **영원히 이전 앱 값**으로 남아 per-app 프로필 매칭과 창 이동 추적이 엉뚱한 앱 기준으로 돈다 — 작업 표시줄을 거친 앱 전환이 매번 이 경로다. 그래서 두 분기 모두 hwnd 대입 **직전**에 `UpdateForegroundProcessCache(ref state, hwndForeground)` 를 부른다(같은 hwnd 면 즉시 반환하므로 추가 비용 0).

**틱 스냅샷**: `ProcessDetectionTick` 은 진입 시 `AppConfig cfg = _config` 를 한 번만 읽어 그 틱 내 모든 분기(잠금 가드, `TryHandleFilter` 의 `ResolveForApp(cfg, …)` 등)가 같은 인스턴스를 보도록 한다. 메인 스레드가 틱 도중 `_config` 를 `with` 로 통째 교체(레코드 — 참조 대입은 원자적)해도 한 틱 안의 일관성이 깨지지 않는다. 분할 헬퍼들은 이미 `appConfig`(per-app resolved) 스냅샷이나 `DefaultConfig` 상수를 쓰므로, 직접 `_config` 를 읽던 자리만 `cfg` 로 통일했다 — `ResolveCurrent()` 의 메인-스레드 재호출 모델(아래 [프로필 머지 파이프라인](#프로필-머지-파이프라인))과 같은 "다음 틱 자연 수렴" 정책의 연장.

#### HIDE 디바운스 (flip-flop 흡수)

`TryHandleFilter` 는 filtered 가 떴다고 곧바로 HIDE 를 보내지 않고, `DetectionState.FilteredStreak` 로 **연속 filtered 폴링 수**를 세어 `DefaultConfig.HideHysteresisPolls`(= 3, AppConfig 키 아닌 코드 레벨 const) 회 연속일 때만 HIDE 를 확정한다. 일부 창(파일 탐색기 `CabinetWClass` 등)은 포커스 전환 직후 `hwndFocus` 가 `0 ↔ 정상` 으로 진동(flip-flop)해 조건 6(`hwndFocus == 0 && HideWhenNoFocus`) 이 매 폴링 filtered ↔ non-filtered 로 뒤집히는데, 디바운스가 이 단발 진동을 흡수한다. 잠정(`streak < N`) 구간에서는 `Filter HIDE deferred` 로그만 남기고 **`lastFiltered`/`lastHwndForeground` 등 상태를 갱신하지 않은 채 return** — 현 인디 상태를 유지하므로, 다음 틱이 진동의 반대 위상이면 filter exit 경로의 `WM_POSITION_UPDATED` 가 자연 복원한다. 이 "잠정 구간 상태 미갱신" **비대칭** 이 핵심으로, [Deferred `lastHwndForeground`](#deferred-lasthwndforeground) 와 같은 결을 이루며 "첫 진입 Show 누락" 함정을 피하면서 진동만 걸러낸다. non-filtered 진입 시 `FilteredStreak = 0` 으로 리셋. 작업표시줄 등 실제 숨김 대상은 연속 filtered 라 약 `PollIntervalMs × (N − 1)` 만큼만 HIDE 가 지연될 뿐 정상 동작한다.

이 디바운스가 없던 시절, 애니메이션 ON 에서는 교대 post 된 HIDE(`forceHidden: true` → FadingOut 400ms) 와 Show 가 경합해 한/영 배지가 깜박이다 마지막 이벤트가 HIDE 면 `Hidden` 으로 박제됐다 — `OverlayAnimator` 의 FadingOut 재진입엔 `SnapToTargetAlpha` 가 없어 alpha 가 점진 0 으로 수렴하기 때문(C안 미해결 잔여). 애니메이션 OFF 는 즉시 토글이라 무증상이었다. 자세한 race 분석은 [docs/dev-notes/2026-06-02-explorer-hide-flipflop-debounce.md](dev-notes/2026-06-02-explorer-hide-flipflop-debounce.md).

### Modal dialog gate

`DetectionService` short-circuits when the foreground window belongs to our own process: `GetWindowThreadProcessId(hwndForeground, out fgPid); if (fgPid == (uint)Environment.ProcessId) { if (_indicatorVisible) post WM_HIDE_INDICATOR; LastFiltered=true; continue; }` (PR-26: same level trigger as `TryHandleFilter` — HIDE while visible regardless of `LastFiltered` edge).

**`ModalDialogLoop.IsActive` 조건은 2026-11-05 에 뺐다.** 종전 게이트는 `IsActive && fgPid == 자기 PID` 였는데, 플래그는 다이얼로그가 화면에 뜨고 포그라운드가 된 **뒤에** 서고 닫힐 때는 창이 파괴되기 **전에** 내려갔다 — 그 틈에 걸린 틱이 우리 설정 창을 일반 앱으로 보고 배지를 그 위에 띄운 뒤 `_lastForegroundHwnd` 를 다이얼로그로 박았다(그 뒤로 설정 창에서 한/영을 칠 때마다 배지가 깜빡였다). 메인·배지·헤일로 세 창은 앞의 self-HWND 가드에서 걸러지므로 여기 오는 자기 창은 다이얼로그·안내 박스뿐이고, 배지가 그 위에 붙을 이유가 없어 판정을 PID 하나로 단순화했다. 표식 쪽 틈도 함께 닫았다 — `DialogShell` 이 보이기 전 `MarkActive`, 파괴 뒤 `MarkInactive` ([Dialogs](#dialogs)). 강제 표시 경로(`TryShowIndicatorIfForegroundAllowed`)도 같은 기준으로 포그라운드 PID 가 자기 것이면 건너뛴다.

**포그라운드가 보이지 않는 메인 창일 때** (트레이 우클릭 메뉴가 `TrackPopupMenu` 앞에서 `SetForegroundWindow(hwndMain)` 을 부른 뒤, 사용자가 다른 창을 누를 때까지): 종전엔 self-HWND 가드로 그냥 돌아가 (1) 우리 메뉴 위에서는 Pointer 축(PR-32)이 평가되지 않아 다른 앱 메뉴와 달리 배지가 메뉴 위에 남았고, (2) `LastFiltered` 가 서지 않아 원래 앱의 같은 창을 다시 눌러도 포그라운드 변화로 보이지 않았다. 이제 `HandleOwnMainForeground` 가 Pointer 축을 평가해 숨기고 `LastFiltered` 래치를 세운다 (bug-hunt 2026-11-05). 메뉴가 닫혀도 포그라운드는 메인 창이라 다른 앱 메뉴처럼 "필터 통과 → 재표시" 로 돌아오지 못하므로, **숨길 때 배지가 보이고 있었으면** 표식(`OwnMenuHidVisibleBadge`)을 남기고 포인터가 메뉴를 벗어나면(메뉴가 닫힌 경우 포함) `WM_RESTORE_INDICATOR` 를 보낸다 — `Program.HandleRestoreIndicator` 가 배지 주인 앱 기준으로 필터 재판정 없이 되돌린다(직전까지 그 앱 위에 보이던 배지다; 「종료」(`Tray.ExitRequested`)·메뉴 명령으로 배지를 숨긴 경우(「한/영 배지 표시」 체크 해제)·잠금이면 건너뜀). 메뉴의 모달 루프가 설정 파일 변경을 디스패치해 메뉴를 연 뒤 설정이 바뀌었으면 그 근거가 없으므로 되돌리지 않고 `LastFiltered` 래치에 맡긴다 — 주인 앱이 새로 차단 목록에 들어갔을 수 있다 (bug-hunt 2026-12-10). 판정은 **설정 파일 변경 세대**(`Program._fileConfigGeneration` — 핫 리로드 `HandleConfigChangedCore` 와 `SaveAndSync` 의 병합 분기에서만 증가)를 메뉴를 열 때 기록한 값(`_fileConfigGenerationAtMenuOpen`, 재진입 우클릭은 기록하지 않음)과 비교한다. 처음엔 메뉴 스냅샷과 `_config` 의 참조를 비교했는데, 테마 「시스템」 이면 무관한 `WM_SETTINGCHANGE` 마다 `ThemePresets.Apply` 가 인스턴스를 바꿔 필터와 무관한 변경에도 복원이 취소됐다(릴리즈 리뷰 2026-12-10) — 메뉴 명령도 인스턴스를 바꾸므로 같은 이유로 세대에서 뺀다. **보내는 쪽과 받는 쪽 모두 모달·포그라운드를 다시 확인한다**(릴리즈 리뷰 2회차): 메뉴 명령이 다이얼로그·안내 박스를 여는 동안 보낸 복원이 그 모달 루프 안에서 처리돼 다이얼로그 위로 배지가 잠깐 떴으므로, 감지 쪽은 `ModalDialogLoop.IsActive` 면 보내지 않고 처리 쪽은 모달 중이거나 포그라운드가 메인 창이 아니면 버린다. 알려진 한계(감수): 메뉴 명령이 띄운 안내 박스(`MessageBoxW`, 소유자 `_hwndMain`)를 닫으면 OS 가 포그라운드를 보이지 않는 메인 창으로 돌려줘 자동 복원이 없다 — 사용자가 앱을 누르면 `LastFiltered` 래치로 돌아온다(릴리즈 리뷰 3회차, 이번 변경의 회귀 아님). 메뉴를 열기 전에 이미 숨어 있던 배지(작업 표시줄 클릭의 FG 필터 등)는 건드리지 않고 래치에 맡긴다. 처음 반영한 「메뉴 닫힘 뒤 강제 표시」(`WM_APP_TRAY_MENU_CLOSED` → `TryShowIndicatorIfForegroundAllowed` 를 배지 주인 앱으로 재지정)는 걷어냈다(릴리즈 리뷰 2026-11-05): 배경으로 밀려난 스레드의 `GetGUIThreadInfo.hwndFocus` 는 0 이라(실측) 기본값 `hide_when_no_focus` 에서 늘 필터에 걸렸고, 통과하는 조건(콘솔·UWP·옵션 끔)에서는 바탕화면에서 연 메뉴 뒤에 옛 `_lastForegroundHwnd` 자리로 배지를 띄웠다. The three dialogs (`CleanupDialog`, `ScaleInputDialog`, `SettingsDialog`) and `MessageBoxW` are separate top-level windows with distinct HWNDs, so the `_hwndMain`/`_hwndOverlay` self-skip doesn't cover them — without the gate, the detection thread would resolve the dialog HWND as a regular foreground app and emit `WM_POSITION_UPDATED`, making the indicator jump next to the dialog (Window mode) and causing `TriggerShow` renders that interfered with the dialog's focus (delayed ESC dismissal until after the first render settled). The gate unifies OK/Cancel/Esc exit behavior: indicator hides on self-process modal entry, and `LastFiltered=true` forces `foregroundChanged=true` on the first post-modal tick so the original foreground app naturally re-triggers the show. Applies uniformly across `PositionMode` (Fixed/Window) and `DragModifier` (None/Ctrl/Alt/CtrlAlt) combinations.

**Process-ID scoping**: the gate is restricted to *our* process's windows — with or without a modal flag (2026-11-05). If the user Alt+Tabs to another app while a dialog is up (Win32 dialogs are modal to the owner only, not system-wide), the foreground switches to an external process — the gate falls through and the indicator renders on that app as usual. `ModalDialogLoop.ActiveDialog` HWND comparison alone would miss `MessageBoxW` (its HWND is owned by `user32` and unknown to us), so PID comparison is the only robust way to cover custom dialogs + `MessageBoxW` while still allowing external-app rendering. `Environment.ProcessId` is a .NET BCL property — no P/Invoke needed. `GetWindowThreadProcessId` is hoisted above the gate so the following `GUITHREADINFO` path reuses the same `threadId` — one syscall per tick.

**External modals (`MessageBoxW`)**: `Tray` 의 두 경고 대화상자("이미 저장된 위치입니다", "저장된 위치 기록이 없습니다")는 `User32.MessageBoxW` 가 자체 메시지 루프를 돌리므로 `ModalDialogLoop.Run` 을 쓸 수 없다. 대신 `ModalDialogLoop.RunExternal(hwndSentinel, action)` 로 호출 구간만 감싸 `IsActive` 센티넬을 세팅/복원한다. `RunExternal` 은 메시지 펌프나 `EnableWindow` 은 건드리지 않고 표식만 세운다 — 이 표식은 재진입 가드(`RejectReentry` — 박스가 떠 있는 동안 트레이 메뉴 차단)와 강제 표시 경로가 쓴다. 감지 루프 쪽은 `MessageBoxW` 도 같은 프로세스 PID 라 위 게이트가 표식과 무관하게 발동해, 인디케이터가 박스 근처로 튀는 폴링 부작용이 억제된다. 기존 활성 모달이 있으면 이전 값을 보관 후 finally 에서 복원하여 중첩을 지원한다.

### `wasHidden` re-trigger

`HandlePositionUpdated` treats `!_indicatorVisible` as a signal to re-resolve position and show, even when `hwndForeground == _lastForegroundHwnd`. Complements per-poll filter re-eval: detection thread posts `WM_POSITION_UPDATED` after filter clears, main thread sees the same hwnd but knows the indicator needs to come back.

### Deferred `lastHwndForeground`

Detection loop only updates `lastHwndForeground` **after** `ShouldHide` passes. If filtered (transient condition), the next poll retries the foreground change.

### IME state detection

- `WM_IME_CONTROL` + `IMC_GETOPENSTATUS` / `IMC_GETCONVERSIONMODE`
- `GetKeyboardLayout` LANGID check (for non-Korean IME identification)
- `EVENT_OBJECT_IME_CHANGE` WinEvent hook as supplementary signal

#### Tier 1 pass-through on `openResult = 0`

`ImeStatus.TryTier1` 의 `IMC_GETOPENSTATUS` 결과가 `0` (IME 비활성) 일 때 `ImeState.English` 로 단정하지 않고 `null` 을 돌려 Tier 2 → Tier 3 체인으로 위임한다. 한국어 IME 환경에서는 "IME 비활성 = 영문 입력" 이 맞지만, 비-한국어 로케일(일본어/중국어) 에서도 동일한 `openResult = 0` 이 나오므로 Tier 1 에서 `English` 로 확정하면 Tier 3 의 `GetKeyboardLayout` → langId 기반 `NonKorean` 판별 기회를 완전히 잃는다. 대부분의 비-한국어 IME 연관 창은 `ImmGetContext = 0` 이라 Tier 2 도 null 로 패스-스루되어 Tier 3 가 `langId != LANGID_KOREAN` → `NonKorean` 을 반환한다. 한국어 사용자 경로는 Tier 2 의 `ImmGetConversionStatus` 가 `IME_CMODE_HANGUL = 0` 을 돌려 `English` 를 반환하거나, 연관 컨텍스트가 없는 창에서는 Tier 3 가 `LANGID_KOREAN` → `English` 를 반환해 최종 결과는 기존과 동일. explicit `DetectionMethod.ImeDefault` 경로는 `TryTier1(hwndFocus) ?? ImeState.English` 폴백으로 감싸져 있어 변경 영향 없음.

#### Tier 3 HKL IME device signature gate

`ImeStatus.TryTier3` 는 `langId != LANGID_KOREAN(0x0412)` 를 곧바로 `NonKorean` 으로 분류하지 않고, HKL 상위 니블 `0xE` (IME 디바이스 시그니처, `HKL_IME_DEVICE_MASK = 0xF0000000` / `HKL_IME_DEVICE_SIG = 0xE0000000`) 가 일치할 때만 `NonKorean` 을 반환한다. 콘솔 호스트(`conhost.exe`) 처럼 IME 가 아직 스레드에 붙지 않은 프로세스는 Tier 1 (`ImmGetDefaultIMEWnd`) / Tier 2 (`ImmGetContext`) 가 `null` 로 떨어지고 Tier 3 가 기본 키보드 레이아웃(예: en-US `0x0409_0409` — `langId=0x0409`, 상위 니블 `0x0`) 을 보게 되는데, 이를 `NonKorean` 으로 분류하면 `Animation.TriggerShow` 의 `NonKoreanImeMode.Hide` 가드(기본값) 가 `TriggerHide(forceHidden: true)` 로 인디를 강제 숨김해 "플래시 후 사라짐" 증상을 유발한다. IME 장착 HKL(한글 `0xE001_0412` · 일본어 `0xE001_0411` · 중국어 `0xE00E_0804`) 은 상위 니블이 `0xE` 로 시그니처를 가지므로 이 검사로 구분된다. "IME 미장착 스레드 = IME 미활성" 으로 간주해 `English` 로 폴백 — 한/영 토글 1회 시 한글 IME 가 스레드에 결합되면서 `langId == LANGID_KOREAN` 분기로 안착해 동일 결과에 수렴. 콘솔 호스트 외에도 Emacs/mintty 등 비-네이티브 Win32 창 전반에서 동일 증상 해소.

#### WinEvent hook honors `detection_method`

IME 감지 경로는 두 가지다 — (1) 디텍션 스레드 80ms 폴링 (`DetectionService.RunLoop`), (2) 메인 스레드 `EVENT_OBJECT_IME_CHANGE` WinEvent 훅 (`ImeStatus.OnImeChange`). 둘 다 사용자가 `koenvue_config.json` 의 `"detection_method"` 로 선택한 단일-tier 경로(`ime_default` / `ime_context` / `keyboard_layout`) 를 따라야 하지만, 훅은 `WINEVENT_OUTOFCONTEXT` 콜백이라 `AppConfig` 인스턴스에 직접 접근할 수 없다. 해결: `ImeStatus` 가 `volatile DetectionMethod _detectionMethod` 정적 필드를 보유하고, 메인 스레드가 `RegisterHook(hwndMain, config.DetectionMethod)` 로 초기값 주입 + `UpdateDetectionMethod(config.DetectionMethod)` 로 핫 리로드 갱신(설정 다이얼로그 저장 + `koenvue_config.json` 외부 편집 + 트레이 메뉴 전환 3경로). `OnImeChange` 가 `Detect(hwndFg, threadId, _detectionMethod)` 3-파라미터 오버로드를 호출해 폴링 경로와 동일한 분기. `volatile` 은 메인 스레드가 쓰고 동일 스레드의 콜백이 읽어 현재 구조에서는 불필요하지만 향후 스레드 변경 방어.

#### 두 게시자의 중복 제거 기준 공유 + 훅 경로의 포그라운드 확인 (bug-hunt 2026-11-04 확정 #14·#52)

- **기준 공유 (#14)** — 훅의 중복 제거 필드 `ImeStatus._lastState` 는 훅이 **자기가 마지막으로 보낸 값**만 기억했다. 감지 루프가 다른 값을 게시한 뒤(다른 앱으로 전환 등)엔 기준이 낡아, 그 앱에서 첫 한/영 전환을 "변화 없음" 으로 삼켜 다음 폴링(최대 80ms)까지 늦게 반영됐다. 이제 `Program.HandleImeStateChanged` 가 받아들인 상태를 `ImeStatus.NotePublishedState(newState)` 로 기준에 반영한다(둘 다 메인 스레드 — 동기화 불필요).
- **포그라운드 확인 (#52)** — 훅 경로는 필터 판정 없이 지금 포그라운드의 상태를 게시한다. 바탕화면·`enabled:false` 앱처럼 감지 루프가 위치를 알리지 않는 창이 앞에 있으면 `_lastForegroundHwnd` 는 **이전 앱**이라 그 자리에 배지가 한 번 깜빡였다. `HandleImeStateChanged` 는 `GetForegroundWindow() == _lastForegroundHwnd` 일 때만 표시한다 — 새로 앞에 온 앱이면 감지 루프의 `WM_POSITION_UPDATED` 가 곧 새 상태로 띄운다. 트레이 아이콘 갱신은 이 확인보다 앞이라 영향 없음.
- **같은 창이 그 자리에서 숨김 대상이 된 경우 (bug-hunt 2026-11-05)** — 위 확인은 "포그라운드가 배지 주인 앱과 같은가" 만 본다. F11 전체화면·리로드로 `enabled:false`·창 이동 중처럼 **같은 창이** 필터 대상이 되면 감지 루프는 `WM_POSITION_UPDATED` 를 보내지 않으므로 그대로 통과해, 한/영을 누를 때마다 숨겨 둔 배지가 강조 팝과 함께 떴다가 다음 틱에 사라졌다. 감지 루프가 숨김을 확정한 분기(필터 확정·모달 게이트·Pointer suppress·창 이동·시스템 입력 이탈)마다 **그 창의 숨김 판정을 기억하고**(`MarkSuppressed(hwnd)`), 그 창이 필터를 통과하면(이동 중이 아니면) 지운다(`MarkShowable`) — 히스테리시스 유예 구간은 바꾸지 않는다. 감지 스레드만 쓰는 copy-on-write 배열(`s_suppressedWindows`, 상한 `MaxSuppressedWindows` = 8)이라 읽기에 잠금이 없다. **최근에 판정한 창이 맨 뒤**다 — 다시 판정하면 맨 뒤로 옮기고(필터 확정은 그 창이 앞에 있는 동안 매 틱 다시 판정한다), 상한을 넘으면 가장 오래 다시 판정되지 않은 창부터 버리며, 넣을 때 파괴된 창을 정리한다. 모달 게이트의 우리 창(다이얼로그·안내 박스)은 배지 주인이 될 수 없어 기록하지 않는다(릴리즈 리뷰 3회차 — 처음 넣은 순서로만 버리던 때는 계속 유효한 전체화면 앱의 판정이 열 때마다 새로 생기는 다이얼로그 HWND 에 밀려났다). 훅 경로는 `DetectionService.IsForegroundSuppressed(_lastForegroundHwnd)` 가 true 면 표시하지 않고, 표시 판정은 `TryResolveCurrent`(끈 앱이면 false) 를 쓴다. **판정은 `WM_HIDE_INDICATOR` 보다 먼저 게시한다** (bug-hunt 2026-12-10) — 종전엔 모든 숨김 분기가 HIDE 를 먼저 post 하고 `MarkSuppressed` 를 나중에 해, 그 사이(목록 재구성·`IsWindow` 최대 8회)에 감지 스레드가 선점되면 HIDE 를 처리한 메인이 아직 빈 판정을 보고 그 틈에 누른 한/영이 방금 숨긴 배지를 다시 띄웠다(표시 쪽 `MarkShowable` → post 와 같은 순서가 됐다). 같은 판정을 `HandleFocusChanged` 와 강제 표시(`TryShowIndicatorIfForegroundAllowedCore`)도 본다 — 창이 움직이는 틱은 HIDE 와 함께 포커스 변경도 보내 이동 도중 좌표에 배지가 다시 떴고, 강제 표시의 라이브 재판정(`SystemFilter.ShouldHide`)에는 「창 이동 중」 조건이 없다. **창마다** 기억하는 이유: bool 하나였을 때는 바탕화면에서 세운 숨김이 다음 틱 전에 앱으로 돌아와 누른 한/영 표시까지 버렸고(릴리즈 리뷰 1회차), 창 하나만 기억하게 바꾸자 전체화면 앱의 판정이 중간에 바탕화면·우리 메뉴를 거치며 덮여 돌아오자마자 누른 한/영이 전체화면 위로 배지를 띄웠다(2회차).
- **두 생산자의 순서 (bug-hunt 2026-11-05)** — 두 경로가 각자 샘플링해 보내는데 순서 정보가 없어 "나중에 도착한 값" 이 이겼다. 감지 루프가 토글 직전 값을 읽고 post 전에 선점되면 그 사이 훅이 보낸 새 값을 옛 값이 덮어 배지·트레이가 한 폴링 동안 반대 상태로 돌아가고 훅 기준선까지 오염됐다. 이제 둘 다 조회 **시작** 시각(`Stopwatch.GetTimestamp`)을 lParam 에 싣고, `HandleImeStateChanged` 는 `_lastImeSampleStamp` 보다 이른 샘플을 버린다(0 = 시각 모름은 그대로 받음). **잘못 들어온 메시지 방어** (릴리즈 리뷰 2026-11-05): 메인 창은 소유자 없는 최상위 창이라 다른 앱이 WM_APP 범위를 잘못 브로드캐스트하면 이 메시지를 받는다. wParam 이 정의된 `ImeState` 가 아니면 버리고(`Enum.IsDefined`), 지금보다 미래의 시각은 0 으로 취급한다 — 엉뚱한 lParam 하나가 `_lastImeSampleStamp` 를 미래로 박으면 그 뒤 정상 샘플이 전부 "낡음" 으로 버려져 배지·트레이의 한/영 표시가 재시작 전까지 굳었다.

### System filter (8 conditions)

1. Secure desktop (no hwnd)
2. Invisible / minimized window
3. Other virtual desktop
4. Class name blacklist (`Progman`, `WorkerW`, `Shell_TrayWnd`, `Shell_SecondaryTrayWnd`, `XamlExplorerHostIslandWindow_WASDK`, `TopLevelWindowForOverflowXamlIsland`, `ControlCenterWindow` + user-specified) — last two cover the Win11 tray overflow flyout and Quick Settings (`Win+A` / volume / Wi-Fi / battery)
4-b. Owner chain blacklist — walks `GetWindow(GW_OWNER)` up to 5 levels; hides only when owner class is in hide list **and** dialog/owner share the same process. This catches desktop-initiated system dialogs (e.g. Recycle Bin empty confirm: `#32770` owned by `Progman`, both `explorer.exe`) while allowing app-initiated Common File Dialogs (e.g. Notepad Save As: `#32770` owned by `Progman` but process `Notepad` ≠ `explorer`)
5. Process name blacklist (`ShellExperienceHost` + user-specified) — hides taskbar/desktop right-click context menus on Win11 where the popup becomes the foreground window with a null owner chain
6. No focus (`hide_when_no_focus`)
7. Fullscreen exclusive (covers monitor + no `WS_CAPTION`)
8. App blacklist / whitelist (`app_filter_list` + `app_filter_mode`)

**Pointer suppress 축 (PR-32)**: FG `ShouldHide` 와 직교. 감지 틱마다 `OverlaySuppressProbe.IsPointerOverSuppressSurface` (`GetCursorPos` → `WindowFromPoint` → `GA_ROOT`) 가 `#32768`(`Win32Constants.PopupMenuClass`) ∪ `SystemHideClasses`/`SystemHideProcesses` 를 매칭하면 **히스테리시스 없이** 즉시 HIDE. 클래식 메뉴는 FG를 안 뺏는 경우가 많아 FG 축만으로는 한/영 배지가 남던 불일치를 해소. 커서 `IsOverShellUi` 도 동일 프로브(+ `IsSystemInputProcess`). Forced Show(`TryShowIndicatorIfForegroundAllowed`)도 Pointer면 스킵. WinUI/브라우저 커스텀 메뉴는 클래스 비표준이라 v1 비보장. **소유자 판정 (2026-12-10)**: 루트가 suppress 가 아니면 루트의 소유자 사슬(`GW_OWNER`, 최대 `SystemFilter.OwnerChainMaxDepth` = 5 — FG 조건 4-b 와 공유 상수)을 따라 올라가며, 소유자 클래스가 클래스 규칙에 맞고 **루트와 같은 프로세스**면 suppress(`MatchesSuppressOwner` — FG 축 4-b 와 같은 규칙이라 다른 앱 창이 셸 창을 소유자로 둔 공용 파일 대화상자 등은 숨기지 않음). 감지 틱·Forced Show(`IsOverSuppressSurface`)와 커서 헤일로(`CursorOverlay.IsOverShellUi` — 루트 캐시는 그쪽에 둠)가 진입점 `IsSuppressRootOrOwner` 하나를 쓴다. **처음 반영(`1a3a3d2`)은 감지 틱 쪽 진입점만 바꿔 헤일로는 그대로였다** — 헤일로가 루트 판정(`IsSuppressRoot`)을 직접 불렀고, 단위 테스트는 클래스 규칙만 고정해 그 호출 경로를 못 봤다(사용자 실기로 발견). 이제 `IsSuppressRoot` 는 private 이고, 실제 창(소유자 `Static` 을 사용자 숨김 목록에 넣고 그 창이 소유한 `Button` 팝업)으로 진입점을 고정하는 테스트가 소유자 사슬을 끄면 실패함을 확인했다(음성 대조). **셸의 WinUI 팝업 (2026-12-10, 3차)**: 2차 빌드 사용자 실기 — 바탕화면 새 메뉴 위 헤일로 숨음 ✅, **탐색기 창 안의 새 메뉴 위는 보임** ✗. 실측: 탐색기 새 메뉴도 루트가 explorer 의 `Microsoft.UI.Content.PopupWindowSiteBridge`(topmost 아님)인데 소유자가 탐색기 창 `CabinetWClass` 자체라(숨김 대상 아님, 포그라운드도 그대로) 소유자 판정으로 잡히지 않는다 — 배지도 이 메뉴 위에 남았다. 그래서 루트 판정에 **「explorer 프로세스의 WinUI 팝업」 = 컨텍스트 메뉴** 규칙을 더했다(`DefaultConfig.IsShellWinUiPopup` — 클래식 `#32768` 처럼 두 대상 공통 숨김, 고정 정책). 다른 앱의 WinUI 팝업은 대상이 아니다(위 Tier D 유지 — 사용자 결정: 「탐색기가 띄운 WinUI 팝업만」). 소유자 판정은 셸 표면이 띄운 비-WinUI 팝업용으로 남긴다. 규칙을 끄면 해당 테스트가 실패함을 확인했다(음성 대조). **사용자 실기 (3차 빌드 `e128cd0`)** ✅ — 탐색기 창 안의 새 메뉴·바탕화면 새 메뉴 위에서 헤일로·배지 모두 숨고, 닫으면 다시 보임. Win11 새 컨텍스트 메뉴(바탕화면·탐색기)는 WinUI 팝업 창에 그려져 루트가 `Microsoft.UI.Content.PopupWindowSiteBridge`(topmost, explorer)이고 그 소유자가 이미 목록에 있는 `XamlExplorerHostIslandWindow_WASDK` 다 — 실측(2026-12-10, 커서 아래 창을 0.15초 간격으로 기록하는 스크래치 프로브 + 사용자가 메뉴 위에 머묾). 클래식 메뉴(「추가 옵션 표시」)는 루트 `#32768`. 루트만 보던 동안 새 메뉴 위에서 커서 헤일로가 숨지 않았고(사용자 실기), 배지는 포그라운드가 소유자로 넘어가 FG 축으로 숨었다. PR-32 smoke(2026-07-24)의 「바탕 우클릭(Win11): 둘 다 숨김」 은 그 뒤 OS 쪽 메뉴 호스팅이 바뀐 것으로 보인다(같은 판정 코드는 바탕화면 예외와 무관하게 이 메뉴를 놓친다). 팝업 클래스를 목록에 넣지 않은 이유 — 그 클래스는 WinUI 앱 공용이라 다른 앱의 팝업까지 숨기고, `system_hide_classes` 기본값을 바꾸면 저장된 설정에는 반영되지 않는다. 소유자 판정은 셸 표면이 띄운 팝업만 그 표면과 같이 숨기고(작업 표시줄 소유 팝업은 작업 표시줄처럼 헤일로만), 바탕화면이 소유한 탐색기 대화상자(실측: 루트 `#32770`, 소유자 `Progman`)는 바탕화면 예외가 그대로 적용돼 숨기지 않는다. 소유자가 없는 일반 최상위 창은 `GetWindow(GW_OWNER)` 한 번으로 끝나고, 프로세스 조회는 소유자 클래스가 맞을 때만 한다. **화면 보호기 (2026-11-04)**: 루트 프로세스명이 `.scr` 로 끝나면(`DefaultConfig.IsScreenSaverProcess` — .NET `ProcessName` 은 `.exe` 만 떼므로 `scrnsave.scr` 로 남음) 두 대상 공통 suppress. 화면 보호기는 전 화면 `WS_EX_TOPMOST` 창이라 커서 헤일로가 `MaybeReassertTopmost` 주기 재-topmost 로 그 위에 올라오던 문제. 클래스명은 OS 언어별 현지화(한국어 Windows 의 빈 화면 보호기는 클래스명도 「빈 화면 보호기」)·제품별 상이 + 사용자 config 가 `system_hide_classes` 기본 목록을 덮어써 목록 방식은 부적합, 직접 실행(`scrnsave.scr /s`)은 `SPI_GETSCREENSAVERRUNNING`=0 이라 프로세스가 유일한 단서.

**대상별 차이 — `OverlaySuppressTarget` (2026-09-17)**: 감지 틱·Forced Show 게이트는 `Badge`, 커서 `IsOverShellUi` 는 `CursorHalo` 로 호출한다 (종전 `bool includeSystemInputProcesses` 대체). `CursorHalo` 만 `IsSystemInputProcess`(Start/Search) 를 포함하고, **`Badge` 는 바탕화면·작업 표시줄 클래스(`DefaultConfig.IsDesktopClass`/`IsTaskbarClass` — private 배열 `DesktopClasses` = `Progman`/`WorkerW`, `TaskbarClasses` = `Shell_TrayWnd`/`Shell_SecondaryTrayWnd`)를 클래스 매칭에서 제외** — 포인터가 그 위를 지나가기만 해도 한/영 배지가 사라지던 것을 막는다. 예외는 클래스 매칭만 건너뛰므로 ① FG 축은 불변 — 그 표면을 클릭해 포커스가 넘어가면 위 조건 4 가 히스테리시스를 거쳐 숨김 ② `system_hide_processes_user` 프로세스 규칙은 그대로 적용 ③ `#32768`·셸 팝업 클래스·`SystemHideProcesses` 위에서는 배지도 계속 숨김 ④ 예외 목록은 고정 정책이라 `system_hide_classes(_user)` 편집으로 끌 수 없음. `DefaultSystemHideClasses` 는 이 두 배열을 spread 로 포함해 기본값 내용·순서 불변.

**바탕화면은 두 대상 공통 예외 (2026-12-10 사용자 결정)**: `CursorHalo` 도 `IsDesktopClass` 클래스 매칭을 건너뛴다 — 헤일로를 셸 위에서 숨긴 목적은 작업 표시줄(활성화될 때마다 topmost 맨 위로)·시작/검색(immersive 밴드)이 topmost 헤일로를 덮기 때문인데, 바탕화면은 맨 아래 창이라 가려지지 않는데도 같은 숨김 목록을 공유해 함께 숨겨졌다. 작업 표시줄 위 헤일로는 계속 `system_hide_classes` 를 따라 숨김(대상별 차이가 생겨 공용 배열·판정 함수 하나를 `DesktopClasses`/`TaskbarClasses` 로 분리). 위 ②④ 는 헤일로에도 같다 — 프로세스 규칙은 바탕화면 위에서도 적용되고, `system_hide_classes(_user)` 에 바탕화면 클래스를 넣어도 포인터 축은 숨기지 않는다. 헤일로는 FG 축을 보지 않으므로 바탕화면을 클릭해도 계속 표시(배지는 ① 대로 숨김).

**Per-tick 프로세스명 메모이제이션**: `ShouldHide` 본문에 `string? hwndProcess = null; string ResolveHwndProcess() => hwndProcess ??= WindowProcessInfo.GetProcessName(hwnd);` 로컬 클로저를 둔다. 조건 4-b 의 owner 루프(루트까지 최대 5단계 상승)가 각 노드마다 동일 hwnd 의 프로세스명을 재조회하고, 조건 5 직접 비교 + 조건 8 blacklist 조회가 또 한 번 호출하던 중복을 제거 — `GetProcessName` 은 내부적으로 `OpenProcess` + `QueryFullProcessImageNameW` + `Path.GetFileNameWithoutExtension` 체인이라 호출당 NT 핸들 오픈 + 커널 모드 전환이 발생하는 무거운 경로이다. 감지 스레드 80ms 핫패스에서 1 tick 당 평균 3~5회의 P/Invoke 체인을 절감한다. cross-tick 캐시는 불필요 — `DetectionState.LastForegroundProcessName` 이 이미 foreground 전환 레벨의 cross-tick 캐시 역할을 담당하므로, `ResolveHwndProcess` 는 1 tick 내부 국소 최적화 한정이다.

### Lock screen hiding (WTS session notification)

`hide_on_lock_screen` (기본 `true`) 은 **WTS Session Notification** 으로 구현된다. `Program.MainImpl` 이 메인 윈도우 생성 직후 `Wtsapi32.WTSRegisterSessionNotification(_hwndMain, NOTIFY_FOR_THIS_SESSION)` 을 호출해 `WM_WTSSESSION_CHANGE` (0x02B1) 메시지를 받도록 등록하고, 창 파괴 **전에** `WTSUnRegisterSessionNotification` 으로 해제한다(wtsapi32 내부 핸들 매핑 누수 방지). 해제는 `UnregisterSessionNotification` 이 `_wtsRegistered` 표식으로 **한 번만** 한다 — `WM_CLOSE` 종료 경로(트레이 「관리자 권한」 토글)는 `WM_DESTROY` 안에서, `WM_QUIT` 경로는 `OnProcessExit` 1a 에서. 종전엔 `OnProcessExit` 에만 있었는데 `WM_DESTROY` 가 핸들 필드를 먼저 Zero 로 내려 1a 의 `_hwndMain != Zero` 가드에 걸려, `WM_CLOSE` 경로에서는 해제가 한 번도 불리지 않았다 (bug-hunt 2026-11-05).

메인 스레드의 `HandleSessionChange(uint wParam)` 가 `WTS_SESSION_LOCK` / `WTS_SESSION_UNLOCK` 두 이벤트만 처리:

- **LOCK**: `volatile bool _sessionLocked = true` 설정 + (HideOnLockScreen 활성 && 인디 표시 중이면) 즉시 `HideOverlay()`
- **UNLOCK**: `_sessionLocked = false` 해제. 별도 show 호출 없음 — 잠금 해제 직후 사용자가 창을 포커스하면 감지 스레드의 foreground-changed 경로가 자연스럽게 인디를 다시 켠다
- 로그오프 / 콘솔 접속 전환 등 그 외 이벤트는 무시

감지 스레드(`ProcessDetectionTick`) 는 진입 직후 `if (_sessionLocked && _config.HideOnLockScreen) { state.LastFiltered = true; return; }` 가드로 한 틱을 통째로 스킵한다. 이유: `SystemFilter` 의 기본 클래스 블랙리스트가 LogonUI 의 창 클래스(`CredentialDialogXamlHost` / `LockAppHost`) 를 포함하지 않아 잠금 화면 동안에도 필터가 뚫려 인디가 다시 표시될 수 있기 때문이다. WTS 이벤트는 LogonUI 보다 **먼저** 도착하므로 이 플래그가 감지 루프를 잠금 구간 동안 확실히 침묵시킨다. `LastFiltered = true` 는 잠금 해제 후 첫 정상 틱이 `foregroundChanged` 판정을 유도하도록 하는 sentinel. 단 **설정 파일 확인은 이 가드보다 앞**이다 (bug-hunt 2026-11-05) — 잠긴 동안 저장된 편집도 반영돼야 한다.

**잠긴 동안 `hide_on_lock_screen` 이 켜진 경우 (bug-hunt 2026-11-05)** — 잠금 숨김은 `WTS_SESSION_LOCK` 에서 한 번만 일어나는 edge 라, 그때 꺼져 있었다면 잠금 화면 위 배지를 아무도 숨기지 않았다. `ApplyConfigTransition` 이 끝에서 `IsHiddenByLock && _indicatorVisible` 이면 `HideOverlay` 한다.

**메인 스레드 표시 경로도 잠금을 본다 (bug-hunt 2026-11-04 확정 #13).** 위 게이트는 감지 틱 **시작**에만 있어, 잠금 직전 틱이 늦게 보낸 메시지나 잠금 화면 비밀번호 칸의 한/영 전환(WinEvent 훅 — 메인 스레드)이 `HideOverlay` 뒤에 배지를 다시 띄우면 잠금 내내 남았다. `Program.IsHiddenByLock` (= `_sessionLocked && _config.HideOnLockScreen`) 을 `ShowIndicatorAtForeground` 첫 줄과 `HandlePositionUpdated` 의 재표시 조건이 확인한다.

`Wtsapi32` P/Invoke 는 `Core/Native/Wtsapi32.cs` 에 `[LibraryImport]` 로 분리되어 있고 상수 4종 (`NOTIFY_FOR_THIS_SESSION = 0`, `WM_WTSSESSION_CHANGE = 0x02B1`, `WTS_SESSION_LOCK = 0x7`, `WTS_SESSION_UNLOCK = 0x8`) 은 `Core/Native/Win32Types.cs` 의 `Win32Constants` 블록에 있다(P3 매직 숫자 금지).

### DPI change handling (`Program.HandleDpiChanged`)

`WM_DPICHANGED` 는 브로드캐스트가 아니라 **배율이 다른 모니터로 넘어간 그 창**에 오는 메시지다. 세 창(메인·배지·커서 헤일로)이 같은 `WndProcCore` 를 쓰므로 **배지 창(`hwnd == _hwndOverlay`) 사본만** `HandleDpiChanged(uint newDpiX)` 로 디스패치한다 — 새 DPI 는 `wParam` LOWORD(`Win32Constants.LOWORD_MASK`). 커서 헤일로 창은 15ms 마다 커서를 따라 움직여 모니터 경계를 넘을 때마다 이 메시지를 받는데, 예전엔 그것까지 배지 처리로 보내 마우스만 옮겨도 숨어 가던 배지가 되살아났다(bug-hunt 2026-11-04 확정 #1). 헤일로 엔진은 `ShowAtCenter` 에서 DPI 를 스스로 다시 잡으므로 처리할 필요가 없다. `lParam`(RECT* 권장 크기)은 미사용 — 레이어드 창이라 크기는 DIB 가 정한다.

핸들러는 `Overlay.HandleWindowDpiChanged(newDpiX)` 가 true 일 때만 `RefreshVisibleIndicator()` 로 이어진다. 파사드는 엔진이 **이미 그 DPI**(`LayeredOverlayBase.IsAtDpi`)면 아무것도 하지 않고 false 를 돌려준다 — 숨긴 배지를 다른 배율 모니터에 처음 띄우면 `Overlay.Show` 가 새 DPI 로 그린 뒤 그 블리트(`UpdateLayeredWindow`) **안에서** 이 메시지가 동기로 중첩 도착한다. 예전엔 여기서 캐시를 지워 빈 DIB 로 바꿨고, 가시 플래그는 `TriggerShow` 반환 뒤에야 서서 아래 재렌더도 건너뛰어 배지가 표시 시간 내내 투명했다(확정 #37·#63). DPI 가 실제로 다르면(모니터 배율 설정 변경 등) `Overlay.HandleDpiChanged()` 와 같이 재생성하고 true. 재생성은 `RepaintLastPainted` 로 마지막 모양을 즉시 다시 채운다([Label DIB flip-flop prevention](#label-dib-flip-flop-prevention)).

**후속 렌더가 반드시 필요하다** — 엔진의 `HandleDpiChanged` 는 캐시를 무효화하고 새 DIB 섹션을 만들지만 **그리지는 않아서**, 그 상태에서 Render 없이 블리트만 하는 애니메이션 프레임(`UpdateAlpha`/`UpdatePosition`/`UpdateScaledSize`)이 먼저 돌면 전 픽셀 0 인 빈 DIB 가 `UpdateLayeredWindow` 로 올라가 배지가 통째로 사라진다. 형제 경로(`HandleDisplayChange`·`HandleSettingChange`·`HandleConfigChanged`)는 모두 직후 `RefreshVisibleIndicator` 를 부르는데 **이 경로와 전원 복귀(`HandlePowerResume`)만** 빠져 있었다 (bug-hunt 2026-08-02 G15). (2026-11-04 이후 파사드의 재생성이 `RepaintLastPainted` 로 빈 DIB 구간 자체를 없애지만, per-app 스타일·위치를 새 DPI 로 다시 계산하는 이 후속 렌더는 여전히 필요하다.) 페이로드는 IMP-6(2026-06-03)에서 dead param 으로 한때 제거됐다가 위 #37 가드를 위해 `newDpiX` 만 되살렸다(`lParam` 은 계속 미사용). `HandlePowerResume` 은 메시지 인자가 없어 종전대로 무조건 `Overlay.HandleDpiChanged()` 를 부른다. 위 `Program.HandleDpiChanged`(메인 윈도우 메시지 핸들러)는 [Label DIB flip-flop prevention](#label-dib-flip-flop-prevention) 에서 다룬 `LayeredOverlayBase.HandleDpiChanged`(엔진 캐시 무효화)와는 별개 메서드이다.

---

## CAPS LOCK detection

### Why main thread, not detection thread

`GetKeyState(VK_CAPITAL)` is documented to read the **calling thread's input state**, not the global keyboard state. It's unsafe from the 80 ms detection background thread because that thread doesn't have the right input state attached.

Polling lives on the **main thread** via `WM_TIMER` (`TIMER_ID_CAPS = 6`, 200 ms, `DefaultConfig.CapsLockPollMs`). `Program.HandleCapsLockTimer` diffs against `_lastCapsLockState`, calls `Overlay.SetCapsLock(bool)` on change.

### Hidden-state handling

Conditionally re-invokes `Animation.RefreshColor(_lastImeState, resolved)` only if `_indicatorVisible` (and `TryResolveCurrent` succeeds — a display path must not use the global fallback; toggling in the filter-hysteresis window right after the owner app was disabled drew a global-style badge over it, bug-hunt 2026-12-10) so hidden-state transitions update the field without touching GDI. `RefreshColor` calls `Overlay.UpdateColor` (render + blit at base size) normally, but only `Overlay.Paint` (no blit) while a highlight pop is running (`OverlayAnimator.IsHighlightActive`) — the next highlight frame blits at the enlarged size. Blitting at base size mid-pop made the badge shrink for one frame and grow back, visible since the CAPS LOCK border redraws on every toggle (bug-hunt 2026-11-04 #30).

### Startup initial state

Read twice on startup — once inside `Overlay.Initialize` (so the very first `PrepareResources` render is correct for a user who launched with CAPS LOCK already on) and once in `Program.MainImpl` (so the first timer tick sees the same value and does not spuriously re-render). The second read is step **9b-0, before `Tray.Initialize` (9b)** (bug-hunt 2026-12-10): a `WM_SETTINGCHANGE` (theme=system) sent during 9b's blocking `NIM_ADD` can create the cursor halo early, and it was handed the static default `false`; the real value read later was never passed to the halo and the poller saw no change, so launching with CAPS LOCK on left only the halo without its outer ring.

### Record struct value equality breaks flip-flop guard

`Overlay._capsLockOn` is a `private static bool` field read by `BuildStyle` and flowed to the engine via the field `OverlayStyle.CapsLockOn` (border color in the sibling `CapsLockHex` ← `config.CapsLockColor` and width in `CapsLockBorderWidthLogicalPx`, both also part of the explicit `Equals`/`GetHashCode`). Because `OverlayStyle` is a `record struct`, toggling the bit automatically breaks `newStyle == _lastStyle` equality and forces a re-render.

---

## Config hot reload

### Pipeline

`Settings.Load()` runs through `JsonSettingsManager<T>.Load` which invokes 5 hooks in fixed order:

1. **Deserialize** — reads and deserializes the JSON
2. **`ApplyNullSafetyNet`** (EnsureSubObjects) — guards against null `AppProfiles` / `Advanced` etc. from malformed config. **Element-level too** (bug-hunt 2026-11-05): `DropBlankEntries` removes null/blank strings from `system_hide_*` / `app_filter_list`, `DropShortEntries` removes null or too-short values from `indicator_positions` (< 2) / `indicator_positions_relative` (< 3), each with one Warning. Only the array-level null used to be patched, so `[null]` reached the detection thread / halo timer as `string[]{null}` and the `s.Equals(...)` NRE (outside every catch filter) killed the process on the first tick of every launch (measured `0xC0000409`); `"notepad": null` in the position map did the same on the main thread. `SystemFilter.MatchesAny` and the position lookups also use null-safe comparisons as a second line
3. **`PostDeserializeFixup(config, mergedJson, userJson)`** — `mergedJson` is the `MergeWithDefaults` result (default `AppConfig` serialized to JSON with user keys overlaid, done **before** step 1's deserialize — works around STJ source-gen init-default loss, see [conventions.md](conventions.md#net-10-compatibility-notes)); `userJson` is the raw user file text **this load already read**. `AppSettingsManager` uses it for the `indicator_positions` manual re-parse and the PR-31 `cursor_motion_dim_enabled` → `cursor_display_mode` migration (`CursorDisplayModeMigration.TryResolveFromUserJson`). Hooks that need "is this key present in the user file" must use `userJson` and **not reopen the file** — the old migration did, and an atomic-replace editor's delete→rename gap read as "fresh install", overwriting sharp/motion with Soft (bug-hunt 2026-11-04 #12)
4. **`Migrate`** — `JsonSettingsManager<T>` 의 pass-through virtual 훅. 현재 단독 사용자 단계라 `AppSettingsManager` 는 override 하지 않으며, 파일에 version 필드도 저장하지 않는다. 향후 공개 배포 전환 시 override 부활 예정
5. **`Validate`** — range clamping and normalization
6. **`ApplyTheme`** — theme preset overlay (if `theme != custom`). 프리셋 적용 시 기존 커스텀 색상을 `custom_backup_*` 필드에 백업하고, `custom` 복귀 시 복원 후 백업 소멸. `updateConfig` 콜백에서도 즉시 실행되어 상세 설정 변경이 앱 재시작 없이 반영됨

### Delete-safe hot reload

`JsonSettingsManager.CheckReload` (via `Settings.CheckConfigFileChange`) returns early via `File.Exists` **before** stamping, and also ignores `FileStamp.None`. For a missing file, `File.GetLastWriteTimeUtc` returns the sentinel `1601-01-01` without throwing, which differs from the cached mtime and would trigger a spurious `WM_CONFIG_CHANGED` → `Load()` → silent reset to defaults → next `Save()` overwrites the user's real config when it reappears.

**The stamp is mtime + length** (`JsonSettingsFile.GetStamp` → `FileStamp`, bug-hunt 2026-11-05). FAT32 (portable USB) has 2-second mtime resolution, so two saves in the same slot looked identical — the poller missed the edit and the 3-way merge guard skipped it, letting the next app save overwrite it. Length catches most of those; an edit with the same slot **and** the same length remains a known limit.

Locking the file to forbid deletion was rejected because atomic-replace editors (VSCode, Notepad++) rely on `delete → rename` during save.

### Atomic save (tmp + rename)

`JsonSettingsFile.WriteAllText` 는 단순 `File.WriteAllText(path, json)` 대신 `path + ".tmp"` 에 전체를 먼저 기록한 뒤(`WriteTemp`) `File.Move(tmpPath, path, overwrite: true)` 로 교체한다(`CommitTemp`). `Save` 는 두 단계를 직접 부르고 그 사이에서 **임시 파일의 표식을 찍는다** — rename 은 mtime 을 보존하므로 교체 뒤 대상의 값과 같고, 교체 **뒤에** 대상을 다시 조회하면 그 사이 편집기·동기화 클라이언트가 저장한 편집의 표식이 "우리 저장" 으로 박혀 폴러도 병합도 그 편집을 영영 못 봤다(3차 N 이 `TryLoad` 쪽에서 닫은 것과 같은 결함, bug-hunt 2026-11-05). 같은 자리에서 병합 판정 이후 디스크가 또 바뀌었으면 교체 전에 다시 병합한다(`MaxSaveMergeAttempts` = 3 — `_mtimeLock` 은 다른 프로세스를 막지 못하므로 창을 교체 직전의 µs 로 좁힐 뿐 완전히 닫지는 못한다). Windows 동일 볼륨에서 `MoveFileExW(MOVEFILE_REPLACE_EXISTING)` 는 원자적 rename 을 보장하므로 쓰기 도중 전원 차단/프로세스 강제 종료/크래시가 발생해도 원본 파일 또는 새 파일 중 하나는 항상 온전한 상태로 남는다 (truncate 된 반쪽 파일 불가능). `CheckConfigFileChange` 의 5 초 표식(mtime+길이) 폴링은 타겟 경로 한 곳만 관찰하므로 `.tmp` 파일이 핫 리로드를 유발하지 않으며, 프로세스가 `.tmp` 쓰기 직후·Move 직전에 죽어 잔여물이 남더라도 다음 정상 저장에서 같은 이름에 덮어쓰기 때문에 누적되지 않는다. 원자성은 **동일 볼륨** 에 한정된 보장 — config 파일이 exe 옆에 고정되어 있으므로(§ Config file location) 볼륨을 건너뛸 수 없다.

### Corrupted config spam prevention

`JsonSettingsManager.TryLoad`'s catch block sets the polling baseline `_lastStamp` even when the load throws. Without this, the 5-second poll sees `stamp ≠ cached value`, re-posts `WM_CONFIG_CHANGED`, the load fails with the same parse error, and the warning log spams forever.

The value is the **stamp taken before the failed read** (`mtimeBeforeRead`, a `FileStamp` declared outside the `try` so the catch can use it), never a fresh stat (bug-hunt 2026-11-04 #7). Re-statting in the catch let an editor finish writing good content between the failed read and the stat; that good version's mtime was then recorded as "already seen" and the fix never loaded. By failure kind (`LastLoadFailure` in parentheses — bug-hunt 2026-11-05):
- **Content failure** (JSON / unsupported type, or a literal `null` file — `LoadFailure.Content`): read-time stamp — spam stays blocked for the same broken file, and any later edit has a different stamp so the next poll reads it.
- **Transient lock** (`IOException` — editor's exclusive lock etc., `LoadFailure.Locked`): `FileStamp.None` — the content was never seen, so the next poll must re-read even if the mtime is unchanged after the lock releases. Retries happen only at the poll interval (5 s) and only for `MaxLockRetryLoads` (6, ≈30 s) consecutive failures; after that, and for `UnauthorizedAccessException` (an ACL is not "brief"), the pre-read stamp is used like a content failure (`LoadFailure.Content`) — otherwise a long-held lock re-tried and logged a Warning every 5 s forever (release-review 2026-11-04). `_consecutiveLockFailures` resets on a successful load.
- **Missing file** (`FileNotFoundException` mid atomic-replace, or the not-found branch — `LoadFailure.Missing`): transient, the next poll reads it.

Catch intentionally does NOT `Save()` — the user's broken file stays on disk so they can inspect and recover manually. **A later app save may still overwrite it** (any tray toggle writes the in-memory settings), so since 2026-11-05 `MergeOntoDiskIfChanged` first copies a file that fails `JsonDocument.Parse` to `{file}{BrokenFileBackupSuffix}` — `koenvue_config.json.broken` in this app (Core default null = no backup, since Core cannot reference the App constant — P6). The previous backup is overwritten: the most recently broken content is the one to recover. Only syntax-level breakage goes this way — a file that parses but fails to deserialize (e.g. `"font_weight": "Bold"`) still goes through the normal 3-way merge, which keeps the disk value of every field the app did not change.

### 저장은 디스크와 3-way 병합한다 (AUDIT-2026-07-30 §N-48, 2026-08-01)

`Save` 는 메모리 인스턴스를 통째로 직렬화해 파일을 덮으므로, 앱이 마지막으로 읽은 뒤 사용자가 `koenvue_config.json` 에 넣은 편집은 **앱이 손대지도 않은 필드까지** 사라졌다. 5초 폴링이 그 편집을 읽어가기 전에 트레이 토글 한 번이면 충분하다 — §B 는 "창이 열려 있는 동안" 만 닫았고 이건 그보다 넓다.

- **기준선** `_lastPersistedJson` — 앱이 마지막으로 디스크와 동기화된 시점의 설정을 **앱의 표현으로** 직렬화한 것(파일 원문이 아니다. 주석·포맷 차이가 diff 를 오염시킨다). `TryLoad` 성공과 `Save` 성공이 갱신한다.
- **트리거** — 저장 시 디스크 표식(mtime+길이)이 `_syncedStamp` 과 다르면 병합 경로. 같으면 파싱 비용 없이 그대로 쓴다(흔한 경로). **`_lastStamp` 을 보면 안 된다** — 그쪽은 감지 스레드가 "변경을 눈치챘다" 는 뜻으로 올리는 폴링 기준이라, 파일이 바뀐 것을 알았지만 읽지는 못한 상태에서도 같아져 가드가 무장 해제된다 (bug-hunt 2026-08-02 확정 #1·#14).
- **규칙** — *기준선 대비 이번에 값이 달라진 키는 앱이 이기고, 나머지는 디스크가 이긴다.* 기준선이 "앱이 디스크와 같다고 아는 상태" 이므로 그 대비 변경분이 앱의 의도이고, 그 외 디스크와의 차이는 사용자 편집이다. 중첩 객체는 재귀해야 그 안의 부분 편집이 살아남고, 디스크에만 있는 키(손으로 추가한 프로필·미래 키)는 그대로 보존한다.
- **기준선이 없을 때** — 부팅 로드가 실패해 기본값으로 시작한 경우다. **기본값(`new T()` 직렬화)을 기준선으로 쓴다** (bug-hunt 2026-11-05). 종전엔 여기서 곧장 앱 값(전 필드 기본값 + 방금 바꾼 값)을 써 사용자 파일이 트레이 클릭 한 번에 기본값으로 덮였다. 기본값 대비 바뀐 필드만 앱이 이기게 하면, 디스크가 JSON 으로 읽히는 한(일시 잠금이 풀린 뒤, 값 오류만 있는 파일 등) 사용자 값이 살아남는다.
- **병합 불가 시** — 파일 없음·디스크 읽기/파싱 실패·최상위 비객체면 앱 값을 그대로 쓴다. 저장 자체를 포기하면 사용자의 트레이 조작이 조용히 무시되므로 그쪽이 더 나쁘다. 단 파싱 실패(`JsonException`)면 덮기 전에 `.broken` 사본을 남긴다(위 Corrupted config 절).

- **되읽기 실패 시** — 병합 후 `TryLoad` 가 실패하면(백신·에디터·동기화 클라이언트의 순간 잠금) 디스크와 기준선에는 병합 결과가, 호출자가 받는 인메모리에는 병합 **전** 값이 남는다. 이 상태를 "동기화됨" 으로 두면 다음 저장이 두 번 배신한다 — 병합을 통째로 건너뛰거나(표식 일치), 병합하더라도 기준선이 병합 결과라 사용자 편집 필드를 "앱이 이번에 바꿨다" 로 오분류한다. 그래서 `_lastStamp`·`_syncedStamp`·`_lastPersistedJson` 세 표식을 함께 **물린다** — 기준선은 호출자가 실제로 들고 있는 값으로 되돌리고, self-bump 를 취소해 5초 폴러가 핫리로드로 따라잡게 한다(그 `TryLoad` 성공이 넷을 한 번에 정상화). 확정 #19, `SaveMergeTests` 3종이 대조군으로 고정.

값 비교는 `JsonElement.GetRawText()` 문자열 비교로 충분하다 — 기준선과 현재 값 모두 같은 직렬화기가 만든 것이라 공백·키 순서가 동일하고, 이 판정은 "앱이 이 필드를 건드렸나"만 답하면 된다.

### 병합으로 들어온 값도 핫리로드와 같게 적용한다 (bug-hunt 2026-08-02 G6)

3-way 병합이 일어났다는 것은 **디스크에서 앱이 모르던 설정이 들어왔다**는 뜻이고, 이는 핫리로드와 본질적으로 같은 사건이다. 그런데 `Save` 의 표식 self-bump 가 5초 폴러를 잠재우므로 `HandleConfigChanged` 는 돌지 않는다 — 저장 경로가 그 자리를 대신하지 않으면 **어디서도 처리되지 않는다.**

이전에는 `SaveAndSync` 가 프로필 캐시·I18n·감지 방식·오버레이 엔진 **4가지만** 다시 세웠고, 커서 헤일로·트레이·로거·표시 전이는 각 호출자가 자기 맥락으로 이미 적용한 뒤였다 — **병합 전 값으로**. 헬퍼 주석은 "각 호출자가 자기 전이 판정으로 이미 수행" 을 근거로 들었지만, 그 판정 자체가 병합 전 값 위에서 끝난 것이라 전제가 성립하지 않았다. 결과는 화면과 설정의 영구 불일치였다(자기치유 경로도 self-bump 로 막혀 있다). 확정 #28·#31·#47.

- `ApplyConfigTransition(prev, next)` 가 설정 교체 반영의 **단일 구현**이다 — 로거 레벨/재초기화·I18n·프로필 캐시·감지 방식·오버레이 엔진·커서 헤일로·`user_hidden` 전이·트레이·`overlay_class_name` 경고.
- 진입점은 둘뿐 — `HandleConfigChanged`(핫리로드)와 `SaveAndSync`(병합). [conventions.md](conventions.md) 의 P6 invariant grep 두 줄이 이 구조를 고정한다.
- 전이 판정이 전부 `prev`/`next` 비교라 **두 번 호출해도 안전하다.** 저장 호출자가 자기 변경을 먼저 적용한 뒤 병합이 겹쳐 들어오면, 두 번째 호출은 실제로 달라진 것만 처리한다.
- `SaveAndSync` 는 **반환값이 없고 `_config` 를 직접 갱신한다.** 이전 시그니처는 병합 결과를 반환했고 호출자가 대입을 빠뜨리면 조용히 손실됐다 — 릴리즈 리뷰 2026-08-01 확정 #1 의 정체가 정확히 그 미대입이다. 주석으로 경고하는 대신 함정 자체를 없앴다.
- `_config` 는 `ApplyConfigTransition` **호출 전에** 새 값이어야 한다 — `ApplyCursorConfigChange` 와 `ApplyTrayEnabledTransition` 이 파라미터가 아니라 필드를 직접 읽는다.
- **반대 방향 — 저장에 실패해 메모리에만 남은 변경** (bug-hunt 2026-11-05): `Save` 가 실패하면(NF-25 인메모리 유지) 그 변경은 디스크에 없다. 그 상태에서 디스크가 외부에서 바뀌면 핫리로드가 디스크 내용으로 통째 교체해 트레이 토글·드래그 위치를 실제로 되돌렸다 — 저장 쪽에는 병합이 있는데 리로드 쪽에는 없던 비대칭. 이제 `JsonSettingsManager.HasUnsavedChanges` 가 실패를 기억하고(다음 성공 저장이 지움), `ReloadConfigFromDisk` 는 그것이 서 있고 디스크가 JSON 으로 읽히면(`IsDiskContentParsable`) 리로드 대신 `SaveAndSync` 로 메모리 변경을 디스크 위에 병합한다. 깨진 파일 위에는 병합할 수 없으므로 일반 경로(실패 안내)로 간다. **병합 저장도 실패하면 일반 리로드로 넘어간다**(릴리즈 리뷰 2026-11-05) — 쓰기 권한이 없는 위치(Program Files 에 옮긴 기존 설정)나 읽기 전용 파일이면 실패가 영구적이라, 여기서 물러나면 그 뒤 모든 외부 편집이 같은 분기에서 버려져 핫리로드가 재시작 전까지 죽었다. 저장할 수 없는 메모리 변경은 포기하고 디스크 편집을 받아들인다(`TryLoad` 성공이 표식을 지운다). 실패한 저장의 `.tmp` 는 `JsonSettingsFile.TryDeleteTemp` 가 지운다.
- **진입 순서** — `ApplyConfigTransition` 은 세션 위치 캐시 무효화(`InvalidateSessionPositions`)를 **표시 갱신보다 먼저** 한다 (bug-hunt 2026-11-05). 두 표시 경로가 `GetAppPositionFixed` 를 거치는데 그것이 이 캐시를 1순위로 읽어, 뒤에 두면 곧 버려질 옛 드래그 좌표로 배지를 다시 그렸다(3차 Q 무력화).

### 커밋 베이스는 "지금 값" — 스냅샷이 아니다 (AUDIT-2026-07-30 §B, 2026-08-01)

트레이 메뉴와 상세 설정 다이얼로그는 둘 다 **자체 모달 루프 안에서 산다** — `TrackPopupMenu` 와 `ModalDialogLoop` 모두 메시지를 계속 디스패치하므로, 열려 있는 동안 감지 스레드가 post 한 `WM_CONFIG_CHANGED` 가 그대로 처리돼 `_config` 가 교체될 수 있다(감지 루프의 `Settings.CheckConfigFileChange` 는 `TryHandleModalGate` **앞**에 있어 모달 게이트의 보호를 받지 않는다). 그런데 커밋은 "열릴 때의 스냅샷" 위에 `with { … }` 를 얹었다 → 방금 반영된 외부 편집이 조용히 되돌아가고 뒤따르는 `Settings.Save` 가 디스크까지 덮었다.

- **다이얼로그** — `TryCommit` 의 베이스를 `_initialConfig` → `_currentConfigProvider?.Invoke()` 로 교체. 당시엔 "별도의 필드 diff 로직은 필요 없다 — 루프가 모든 필드를 컨트롤에서 다시 읽어 덮으므로 다이얼로그가 노출하지 않는 필드만 최신값이 살아남는다" 고 판단했는데, **그것이 절반의 해결이었다** (bug-hunt 2026-11-05). 다이얼로그가 노출하는 약 40개 필드는 건드리지 않았어도 "열 때 채운 값" 으로 커밋돼, 열려 있는 동안 리로드로 반영된 외부 편집이 확인 한 번에 조용히 되돌아갔다 — 리로드가 이미 동기화 기준을 맞춰 둔 뒤라 3-way 병합도 막지 못했다. 이제 **바꾼 칸만** 커밋한다: `FieldDef.IsDirty(initial, hwnd)` 가 컨트롤 값과 열 때 값을 비교하고, 바꾼 칸만 검증해 `(필드, 값을 담은 설정)` 쌍으로 `_pendingCommit` 에 담는다. 적용은 **적용 시점의** 현재 설정 위에 `FieldDef.Transfer` 로 값만 옮겨 다시 얹는다(`ComposeCommit`) — 커밋과 적용 사이에도 리로드가 끼어들 수 있어서다(리로드 실패 안내 박스는 소유자가 메인 창이라 설정 창을 막지 않는다 — 박스가 떠 있는 동안 「확인」 을 누르면 커밋은 박스의 중첩 루프 안에서 돌고, 박스를 닫을 때 보류된 리로드가 먼저 반영된다). 바꾼 칸이 없으면 저장하지 않는다.
- **트레이 메뉴** — `HandleMenuCommand` 초입의 `config = currentConfig();` 한 줄이 `config with { … }` 24곳을 한꺼번에 덮는다. 단 **토글의 목표값은 메뉴에 보였던 값의 반대**다 (bug-hunt 2026-11-05): 체크 표시·투명도 라벨은 메뉴를 그릴 때의 스냅샷(`_menuSnapshot`)으로 그려지는데, 토글까지 현재 값을 뒤집으면 메뉴가 열린 사이 리로드로 그 필드가 바뀐 경우 사용자가 본 체크와 반대로 적용됐다(「배지 숨김」 해제를 눌렀는데 숨겨지는 식). "어느 값으로" 는 스냅샷(`shown`), "어디에 얹을지" 는 현재 값 — 두 질문을 섞지 않는다. 투명도 프리셋도 라벨에 보였던 값을 쓴다.
- **"모달 중 이벤트 보류" 안은 채택하지 않았다** — 보류해도 커밋이 먼저 디스크를 덮은 뒤 보류분이 처리되므로 순서만 바뀔 뿐 lost update 가 남는다.

`_currentConfigProvider` 는 `Show` 의 에필로그에서 null 로 되돌리고, `TryCommit` 은 공급자가 없으면 `_initialConfig` 로 폴백한다(셸을 거치지 않는 직접 호출 방어).

### `Save` 의 쓰기와 mtime 갱신은 한 덩어리 (AUDIT-2026-07-30 §F, 2026-08-01)

`_mtimeLock` 의 원래 주석은 "I/O 는 lock 밖에서 수행, 필드 대입/비교만 보호" 였는데, 그 결과 `Save` 의 `WriteAllText` 와 `_lastMtime`(현 `_lastStamp`) 갱신 사이가 열려 있었다. 그 틈에 감지 스레드가 `CheckReload` 를 돌면 새 mtime ≠ 옛 값이라 **자기 저장을 외부 편집으로 오인**해 전체 리로드를 유발한다 — 배지 깜빡임과 메모리 전용 변경 소실도 문제지만, 그 리로드가 위 §B 의 재진입 트리거를 늘리는 것이 더 컸다.

이제 `Save` 의 쓰기+표식 조회와 `CheckReload` 의 표식 조회+비교가 모두 `_mtimeLock` 안에 있다(직렬화는 순수 계산이라 락 밖). 경합 비용은 무시할 수준 — `CheckReload` 는 5초에 1회, `Save` 는 사용자 조작 시에만 돈다. (2026-11-05 부터 표식은 mtime+길이 `FileStamp` 이고, `Save` 는 교체 전 임시 파일에서 찍는다 — 위 Atomic save 절.)

### 파싱 실패는 `TryLoad` 로 호출자에게 전달한다 (AUDIT-2026-07-30 §G, 2026-08-01)

`Load()` 는 성공이든 실패든 `T` 하나만 돌려주므로, 호출자는 받은 값이 **정상 로드분인지 실패분 디폴트인지 구분할 수 없었다.** 핫리로드 경로(`HandleConfigChanged`)가 그 디폴트를 `_config` 에 대입하면 이후 **어떤** 저장 경로(트레이 토글·드래그 종료)든 그것을 디스크에 확정해 사용자 설정이 전멸한다. 위 "Corrupted config spam prevention" 이 파일을 지켜도 **메모리 쪽에서 무너지는** 구멍이었다 — koenvue_config.json 은 편집 중 한순간만 파싱 불가여도 이 경로를 탄다.

- `JsonSettingsManager<T>.TryLoad(out T)` 가 성공 여부를 반환하고, `Load()` 는 그 위임이 되었다(부팅처럼 유지할 기존 인스턴스가 없는 경로는 계속 `Load()` 사용).
- 실패 시 `HandleConfigChanged` 는 **기존 `_config` 를 그대로 두고 물러난다.** 파일이 고쳐지는 순간 다음 표식 변화가 정상 리로드한다.
- 안내는 **내용 문제(`LoadFailure.Content`)일 때만** 띄운다 (bug-hunt 2026-11-05). 편집기·백신·동기화 클라이언트의 짧은 잠금(`Locked`)이나 원자 교체 중간의 "파일 없음"(`Missing`)은 다음 폴링이 저절로 읽는 일시 상태라, 예전엔 정상 저장에 「읽지 못했다」 거짓 경보가 났고 박스가 떠 있는 동안 정상 리로드까지 보류됐다. 재시도 한도를 넘긴 잠금·권한 거부는 `Content` 로 분류돼 알린다.
- 안내 박스는 **설정 갱신 트랜잭션 밖에서** 띄운다(`ReloadConfigFromDisk` 가 띄울지 돌려주고 `HandleConfigChangedCore` 가 `EndConfigTxn` 뒤에 띄움, 릴리즈 리뷰 2026-11-05) — 박스가 오래 열려 있는 동안 트랜잭션이 열려 있으면 시스템 색·다크 모드·작업 영역 변경이 전부 보류됐다.
- 안내는 `_configReloadFailed` 래치로 **연속 실패당 1회** — 5초 폴링이라 매번 띄우면 편집을 방해한다. 정상 로드 시 해제되므로 다시 깨뜨리면 한 번 더 알린다. **앱 저장이 디스크를 정상화해도 해제한다** (`SaveAndSync` 에서 `!HasUnsavedChanges` 면, bug-hunt 2026-11-05) — 깨진 파일 위에 앱이 저장하면 self-bump 라 리로드가 돌지 않아 래치가 고착되고, 그 뒤 다시 깨뜨린 편집이 안내 없이 무시됐다.
- **부팅 로드 실패** (bug-hunt 2026-11-05) — 부팅은 `Load()` 라 실패해도 기본값으로 계속 간다. 종전엔 로그 한 줄뿐이라 사용자가 모른 채 트레이를 누르면 그 파일이 기본값으로 덮였다. 이제 `MainImpl` 이 `Settings.LastLoadFailure` 를 보고 (a) 실패면(`!= None`) 그 실행에서 **되돌릴 수 없는 부팅 1회 부수효과** — 시작 프로그램 작업 동기화(`SyncStartupPathAsync`, 기본값 `admin_elevation=false` 로 `HighestAvailable` 작업을 `LeastPrivilege` 로 재등록하는 다운그레이드가 실제 경로였다)와 업데이트 확인(꺼 둔 확인을 기본값 켬으로 실행) — 을 **디스크와 정상 동기화될 때까지 미루고**(`_bootSideEffectsDeferred` → `RunDeferredBootSideEffectsIfSynced` → `RunBootSideEffects`. 기준은 마지막 로드 성공 + 미저장 변경 없음이고, 정상 리로드와 `SaveAndSync`(병합 되읽기) 양쪽에서 확인한다 — 첫 폴링 전에 트레이로 저장하면 self-bump 로 리로드가 돌지 않기 때문. 깨진 파일 위에 기본값을 덮은 저장은 되읽기를 하지 않아 해당하지 않는다. 리뷰 2026-11-05), (b) 내용 문제면(`Content`) 메시지 루프 진입 직전 `I18n.ConfigBootLoadFailed` 안내를 띄우며 `_configReloadFailed` 래치를 세운다(첫 핫리로드 실패가 같은 안내를 또 띄우지 않게). 파일을 고치면 핫리로드가 메모리를 바로잡는다.
- 문구(`I18n.ConfigReloadFailed`)는 "지금 앱에서 설정을 바꾸면 편집 중인 내용이 덮어써진다"까지 알린다 — `_config` 유지는 *디폴트 전멸*만 막을 뿐, 그 상태에서 저장하면 사용자가 편집 중이던 파일은 여전히 앱 값으로 덮인다(§N-48 read-modify-write 와 같은 뿌리).

**최상위 타입 가드** — 같은 작업의 회귀 테스트가 별건을 드러냈다. `MergeWithDefaults` 는 사용자 JSON 의 최상위를 객체로 가정하고 `TryGetProperty` 를 부르는데, `null`·배열·스칼라가 오면 `JsonElementWrongTypeException`(= `InvalidOperationException`)이 나고 이 타입은 `IsExpectedLoadException` 필터 **밖**이라 `Load` 를 뚫고 `WndProc` 최상위까지 전파됐다 — koenvue_config.json 에 `null` 한 줄만 남겨도 프로세스가 종료되던 경로다. 이제 병합 진입점이 최상위 `ValueKind` 를 검사해 객체가 아니면 `JsonException` 으로 바꿔 던지므로 정상 실패 경로를 탄다.

### Auto-create config on first run

`Settings.Load()` writes a freshly constructed default `AppConfig` to disk immediately when the file is missing, rather than deferring creation to the next `Save()`. Ensures the exe-only distribution UX matches expectations — drop the exe, launch, `koenvue_config.json` materializes next to it on the first run.

### Config file location

[`App/Config/PortablePath`](../App/Config/PortablePath.cs) resolves the active path with a write-probe (`File.Create` + `Delete`) cached for the process lifetime. Priority order: (1) if `BaseDirectory\koenvue_config.json` already exists, use it (v0.9.2.x → v0.9.3.x migration); (2) if BaseDirectory is writable, use `BaseDirectory\koenvue_config.json` (portable default); (3) otherwise fall back to `%LOCALAPPDATA%\KoEnVue\koenvue_config.json`. `koenvue.log` follows the same path resolution.

P5 (`app.manifest asInvoker`, PR-03, v0.9.3.0) intentionally drops the `requireAdministrator` guarantee — the BaseDirectory might be `Program Files` and unwritable. The fallback root is the user's `%LOCALAPPDATA%\KoEnVue\` (created if missing). Complete uninstall is now "delete the exe folder *and* `%LOCALAPPDATA%\KoEnVue\` if you used the fallback path".

`koenvue_config.json:log_file_path` is sanitized by [`PortablePath.SanitizeLogPath`](../App/Config/PortablePath.cs) — paths outside the two allowed roots (`BaseDirectory` / `%LOCALAPPDATA%\KoEnVue`) are rejected with a `Logger.Warning` and the default `koenvue.log` location is used. **admin_elevation hardening (감사 H1)**: 허용 루트 *안* 조상에 reparse(junction/symlink)가 있으면 `Kernel32.GetFileAttributesW` + `GetFinalPathNameByHandleW` 로 최종 경로를 구해 다시 허용 루트 접두를 검증 — 문자열 접두만으로는 junction 탈출을 막지 못함. 최종 경로 해석 실패·루트 밖이면 동일하게 기본 경로 폴백. This defends against koenvue_config.json mis-edits like `"log_file_path": "C:\\Windows\\evil.log"` even after Admin token surface is gone.

### Self-triggered reload prevention

`JsonSettingsManager.Save` sets `_lastStamp` (and `_syncedStamp`) to the stamp of what it just wrote, inside `_mtimeLock`, so `CheckReload` does not fire `WM_CONFIG_CHANGED` on our own writes ("self-bump"). Since 2026-11-05 that stamp is taken from the temp file **before** the replace — see Atomic save.

### STJ source-gen init default workaround

`MergeWithDefaults()` serializes a freshly constructed default `AppConfig` to JSON, overlays the user's loaded keys, then deserializes the result. Required because STJ source generation drops `init` defaults for properties absent from JSON under NativeAOT — if the user's `koenvue_config.json` omits `Opacity`, the deserialized object has `Opacity == 0.0` instead of `0.85`.

**재귀 머지 (P0 fix, 2026-06-01).** 초기 구현은 *최상위 키만* 순회해 사용자 JSON 에 있는 키는 객체째 통째 교체했다. 이 때문에 사용자가 중첩 객체를 **부분만** 지정하면 — 예: `"event_triggers":{"on_ime_change":false}` — 누락된 형제 필드 (`on_focus_change` true→false), `"advanced"` 부분지정 시 `force_topmost_interval_ms` 5000→0 — 가 STJ source-gen 의 init-default 드롭으로 `default(T)` 가 되어 사용자가 건드리지 않은 설정이 조용히 리셋됐다. 신규 `MergeObjects(writer, defaultObj, userObj)` 재귀 헬퍼가 **양쪽 모두 객체인 키만** 내려가 머지하므로 누락 형제는 기본 객체의 값을 유지한다. 배열·Dictionary 는 의도적으로 통째 교체한다 — 인덱스/키 단위 머지는 사용자가 리스트 (`system_hide_processes` 등) 나 dict (`app_profiles`/`indicator_positions`) 의 항목을 **줄이려는** 의도를 막기 때문. `default_indicator_position` (기본 `null`) 만은 머지 기준 객체가 없어 부분지정 보존이 불가능 — 본질적 한계이며 재귀화로 악화되지는 않는다.

**관용 파싱 (`UserJsonDocOptions`).** 사용자 JSON 파싱은 `JsonDocument.Parse(userJson, new JsonDocumentOptions{ CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })` 로 한다. 소스 생성 컨텍스트 (`AppConfigJsonContext`) 가 `ReadCommentHandling.Skip` + `AllowTrailingCommas` 를 켰음에도, 기본 `JsonDocumentOptions` 는 둘 다 **거부**하므로 주석/트레일링 콤마가 든 **정상** config 가 머지 전처리 단계에서 `JsonException` 으로 던져져 catch 블록의 "손상" 경로로 빠졌다 — 사용자 설정 전체가 디폴트로 묵음 무시되고 mtime 캐시까지 갱신돼 재시도 0. 기본 `AppConfig` 직렬화 산물 (`defaultJson`) 은 주석/콤마가 없으므로 기본 옵션으로 파싱한다.

`EnsureSubObjects()` remains as null safety net for nested records (`EventTriggers`, `Advanced`) whose default construction can also be lost — 완전 `null` 인 경우만 잡으므로 부분지정 형제 보존을 책임지는 `MergeObjects` 와 보완 관계다 (`MergeWithDefaults` 가시성 `internal` = [tests/KoEnVue.Tests/Unit/JsonSettingsMergeTests.cs](../tests/KoEnVue.Tests/Unit/JsonSettingsMergeTests.cs) 머지 매트릭스 노출).

### 프로필 머지 파이프라인

`Settings.MergeProfile` (감지 스레드 핫패스) 는 글로벌 `AppConfig` 를 JSON 으로 직렬화한 결과에 매칭된 프로필 객체의 키만 덮어쓰고 다시 역직렬화하는 JSON-level merge 다. 역직렬화 직후의 객체는 디스크 로드 파이프라인과 동일한 후처리를 거쳐야 한다 — 그렇지 않으면 `ThemePresets.Apply` 가 호출 안 돼 프리셋 색상이 머지된 인스턴스에 박히지 않고, `"poll_interval_ms":999999` 같은 범위 외 값이 clamp 안 된 채 통과하며, `Theme.Custom` 백업/복원 로직도 작동 안 한다.

`AppSettingsManager.ApplyMergedProfilePipeline(AppConfig)` 정적 헬퍼가 단일 진입점:

1. **`EnsureSubObjects`** — null 보정 (`AppProfiles` / `Advanced` 등)
2. **`Migrate`** — App 레벨 override 가 없는 identity. 추후 profile 단위 schema 진화가 필요해지면 여기에 instance 경유로 hookup
3. **`Validate`** (`Settings.Validate`) — 범위 클램핑 + enum 검증 + `advanced.overlay_class_name` 폴백
4. **`ApplyTheme`** (`ThemePresets.Apply`) — 프리셋 색상 오버레이 + Custom 백업/복원

순서는 디스크 로드 경로(`JsonSettingsManager.Load`) 와 동일. 차이점은 `PostDeserializeFixup` (indicator_positions Dictionary 수동 재조립) 이 빠진다는 것 — 프로필은 글로벌의 indicator_positions 를 그대로 상속하며 머지 전 globalJson 캐시가 글로벌 인스턴스 단위로 1회 직렬화된다(같은 글로벌 → 캐시 hit). LRU 캐시는 50엔트리 상한, 글로벌 인스턴스 교체 / `WM_SETTINGCHANGE` · `WM_THEMECHANGED` 수신 시 클리어.

**메인 스레드 — `ResolveCurrent()` 헬퍼로 렌더 경로까지 도달 (PR-13)**. 감지 스레드의 `resolved` AppConfig 는 처음에 `TryHandleFilter` / `TrackWindowMove` / `ImeStatus.Detect` 3개 분기에만 사용됐고 메인 스레드로 전달되는 메시지(`WM_FOCUS_CHANGED` / `WM_IME_STATE_CHANGED` / `WM_POSITION_UPDATED`) 는 `resolved` 를 페이로드로 싣지 않았다 — 시각 필드 override 가 렌더링까지 도달하지 않는 미배선 상태. PR-13 에서 메인 스레드에 `ResolveCurrent()` 정적 헬퍼를 도입해 같은 `Settings.ResolveForApp(_config, _lastForegroundHwnd)` 를 재호출하는 방식으로 해결 — LRU 캐시가 같은 프로세스명 키에서 즉시 hit 하므로 메인 스레드 핫패스 비용이 무시할 수 있다. `Animation.TriggerShow` / `Overlay.Show` / `Overlay.UpdateColor` 시그니처가 `AppConfig` 를 명시 인자로 받도록 확장되어, `HandleImeStateChanged` / `HandleFocusChanged` / `HandlePositionUpdated` / `HandleConfigChanged` / `HandleActivateRequest` / `HandleCapsLockTimer` / `HandleDisplayChange` / `HandleSettingChange` / `ApplyUserHiddenTransition` / `HandleMenuCommand` updateConfig lambda / `HandleOverlayDragEnd` 의 모든 렌더 호출(18개) 이 `ResolveCurrent()` 결과를 사용한다. 추가로 `HandleImeStateChanged` / `HandleFocusChanged` 의 `DisplayMode` + `EventTriggers` 평가도 `resolved` 기반으로 전환 — `display_mode` / `event_triggers` 의 per-app override 도 동시 활성. `Overlay._config` 필드는 렌더 경로에서 의존이 제거되었고 `HandleConfigChanged` 시점의 캐시 재빌드 + 드래그 경로(`HandleMoving`) + 기본 위치 계산(`GetDefaultPosition`) 의 글로벌-only 경로에만 잔존. 메시지 페이로드 마샬링 대신 메인 스레드 재호출을 택한 이유는 변경 표면 최소화 + race window 가 다음 틱에서 자연 수렴 + LRU 캐시 hit 비용 무시. 단점은 메인 스레드 `_lastForegroundHwnd` 와 감지 스레드 `state.LastHwndForeground` 가 일시적으로 다를 수 있다는 점이지만 80ms 폴링이 즉시 수렴시킨다.

**글로벌로 남아 있던 자리 정리 (bug-hunt 2026-11-04 확정 #11·#24·#25·#34)**: `GetAppPosition` 의 `position_mode` 분기가 per-app `PositionMode` 를 본다(2026-11-05 부터는 호출자가 크기 확정·렌더에 쓴 **같은 해석**을 `GetAppPosition(resolved)` 인자로 받는다 — 단계마다 `ResolveCurrent()` 를 다시 부르면 `app_profile_match=title` 에서 그 사이 창 제목이 바뀔 때 세 단계가 서로 다른 프로필을 썼다) — 감지 스레드 `TrackWindowMove` 는 이미 per-app 을 봐서, 프로필로 모드를 바꾼 앱에서 두 스레드가 다른 모드로 움직였다(#25). `HideOverlay` 의 `TriggerHide` 인자(#11, [HideOverlay `forceHidden`](#hideoverlay-forcehidden)), 표시 전 위치 계산이 읽는 DIB 크기(#24 — `Overlay.Paint` 선행), 드래그 중 DPI 경계 재렌더 스타일(#34)도 per-app 기준이 됐다. `Overlay._config` 의 잔존 용도는 위 셋(캐시 재빌드·`GetDefaultPosition`·그린 적 없을 때의 드래그 폴백)이다.

**표시 경로는 `TryResolveCurrent` (bug-hunt 2026-11-05)**: `ResolveCurrent()` 의 글로벌 폴백(`?? _config`)은 숨김 경로의 스냅샷용이라, 표시 경로가 그대로 쓰면 `enabled:false` 로 끈 앱 위에 글로벌 스타일 배지가 떴다(리로드로 현재 앱을 끄는 순간마다). `TryResolveCurrent(out resolved)` 는 프로필이 꺼져 있으면 false(값은 글로벌) — `HandleImeStateChanged`·`HandleFocusChanged`·`HandlePositionUpdated`·`RefreshVisibleIndicator`·드래그 종료가 쓰고, false 면 그리지 않거나 숨긴다. 2026-12-10 부터 드롭 뒤 다시 그리기(`ShowAfterDrop` — 종전엔 `ResolveCurrent`)와 CapsLock 타이머의 색 갱신도 쓴다.

### Window class name validation

`Settings.Validate.ValidateAdvanced` 가 `AppConfig.Advanced.OverlayClassName` 을 영문/숫자/언더스코어 + 길이 1-255 로 검증해 위반 시 `"KoEnVueOverlay"` 기본값으로 폴백한다. 이 문자열은 `Program.Bootstrap.RegisterWindowClasses` / `CreateOverlayWindow` 의 `RegisterClassExW` / `CreateWindowExW` 에 그대로 흘러가므로 비정상 값(빈 문자열·과도한 길이·제어문자·공백/슬래시 등 ASCII 외 문자) 이 들어오면 등록 자체가 실패해 부팅이 침묵 종료된다. 사용자가 `koenvue_config.json` 을 손으로 편집해도 부팅 경로가 끊기지 않도록 단일 폴백 경로로 흡수. 검증 실패 시 `Logger.Warning` 1회만 남기고 정상 부팅을 보장.

**문자 집합만으로는 부족했다 (bug-hunt 2026-11-05)** — 형식이 맞는 **다른 창의 클래스 이름**이 그대로 통과했다. 오버레이 클래스는 `Program.WndProc` 로 부팅 때 먼저 등록되므로, 나중에 같은 이름을 등록하는 쪽이 "이미 있음" 으로 그 클래스를 재사용해 엉뚱한 WndProc 을 받는다 — `KoEnVueSettingsDlg` 면 설정 창이 닫히지 않은 채 트레이가 영구히 막혔고, 스크롤 뷰포트 이름이면 메시지를 주고받다 스택 오버플로로 죽었다. `Button`·`Edit` 같은 시스템 컨트롤 이름이면 프로세스 안의 해당 컨트롤 생성이 전부 우리 클래스로 바뀌고, 셸 클래스 이름이면 다른 앱의 `FindWindow` 가 최상위인 배지를 잡는다. `DefaultConfig.IsReservedWindowClassName` 이 `KoEnVue` 접두(기본값 `KoEnVueOverlay` 제외)·시스템 컨트롤 클래스(`Button`·`ComboBox`·`ComboLBox`·`Edit`·`ListBox`·`MDIClient`·`ScrollBar`·`Static`·`Message`)·`DefaultSystemHideClasses` 를 대소문자 무관으로 거부한다.

---

## Tray

### NIF_SHOWTIP

`NOTIFYICON_VERSION_4` (set via `NIM_SETVERSION`) suppresses the standard `szTip` tooltip by default on Windows 7+. Both `NIM_ADD` and `NIM_MODIFY` calls must include `NIF_SHOWTIP` (0x00000080) alongside `NIF_TIP` in `uFlags`. Without `NIF_SHOWTIP`, `szTip` is correctly populated but the shell silently discards it and renders nothing on hover.

### NIM_ADD / NIM_SETVERSION return value check

`NotifyIconManager.Add`는 `Shell_NotifyIconW(NIM_ADD)` 반환값을 확인한다. **실패가 곧 "등록 안 됨" 은 아니다** (bug-hunt 2026-11-05) — `Shell_NotifyIconW` 는 explorer 로 가는 `SendMessageTimeout` 이라, explorer 가 바쁘면 시간 초과로 FALSE 를 돌려준 뒤 이미 전달된 요청을 처리해 아이콘을 실제로 등록한다. 그 상태를 미등록으로 확정하면 재시도 `NIM_ADD` 는 같은 GUID 가 있어 계속 실패하고, `NIM_SETVERSION` 이 불리지 않아 우클릭 메뉴(종료 포함)가 열리지 않으며, 종료 때 `NIM_DELETE` 도 건너뛰어 유령 아이콘이 남았다. 그래서 `NIM_ADD` 가 실패하면 같은 GUID 로 `NIM_MODIFY` 를 보내 성공하면 등록된 것으로 채택하고, 그것도 실패해야 `_added = false` 로 즉시 반환한다. 짝으로 `Remove` 는 `_added` 와 무관하게 **항상** `NIM_DELETE` 를 보낸다(NIF_GUID 라 멱등 — 등록한 적 없으면 실패를 성공으로 본다). `NIM_ADD` (또는 채택) 성공 후에만 `NIM_SETVERSION`을 호출하며, `NIM_SETVERSION` 실패는 `Logger.Warning`으로 기록하되 `_added = true`는 유지한다 (아이콘 자체는 등록된 상태이므로). 이 가드 덕분에 이후 `Modify` 호출이 등록되지 않은 아이콘에 대해 무한 실패하는 상황을 방지한다.

### WM_CONTEXTMENU (not WM_RBUTTONUP)

`NOTIFYICON_VERSION_4` requires `WM_CONTEXTMENU` for right-click menu — shell grants foreground activation on `WM_CONTEXTMENU`. Handling `WM_RBUTTONUP` instead would result in menu items failing to respond because the tray app doesn't have keyboard focus.

### Badge right-click menu (2026-12-10)

배지 창의 `WM_RBUTTONUP` 이 트레이와 **같은 메뉴**를 연다 (`Program.OpenMenuFromBadge` → 공용 진입점 `OpenTrayMenu` → `Tray.ShowMenu`). 위 트레이 절과 달리 여기서는 `WM_RBUTTONUP` 이 맞다 — 클릭은 우리 스레드의 배지 창이 받은 실제 입력이라 `ShowMenu` 의 `SetForegroundWindow(hwndMain)` 이 허용된다(마지막 입력을 받은 프로세스). `DefWindowProc` 에 넘기지 않으므로 `WM_CONTEXTMENU` 는 생기지 않는다. 왼쪽 버튼 추적 중(`_overlayDragPending` — 드래그·클릭 숨김 판정)이면 무시해 그 흐름과 섞지 않는다.

- **시작·검색 창 위의 배지에서는 열지 않는다** (`OpenMenuFromBadge` 의 `IsSystemInputProcess(_currentProcessName)` — 사용자 실기·결정 2026-12-10). 그 창들은 일반 topmost 보다 위 층(immersive 밴드)이라 우리 메뉴가 겹치는 부분이 그 뒤에 깔려 보이지 않았다 — 배지 위치를 그 창 옆 기본 자리로 고정하는 것과 같은 한계다. 그 창이 열려 있으면 작업 표시줄의 트레이 아이콘이 바로 옆에 있다. 3회차 리뷰의 medium(「메뉴를 열면 그 패널이 닫히며 클로킹된다」)은 실측 없는 전제였고 이 PC 에서는 패널이 남아 메뉴를 가렸다 — 그 전제로 넣은 「사라진 창이면 배지도 숨김」 은 최소화·닫힌 창에는 그대로 유효하다.
- **트레이 아이콘이 꺼져 있어도 연다** — `ShowMenu` 의 첫 가드를 `_initialized`(트레이 아이콘 등록 여부)에서 `hwndMain == Zero` 로 바꿨다. 메뉴 빌드·명령 처리는 아이콘 상태(`_notifyIcon`·`_currentIcon`)를 쓰지 않는다. `tray_enabled=false` 사용자에게는 이것이 유일한 메뉴 경로다.
- **닫힌 뒤 포커스를 원래 앱으로 돌려준다** — 메뉴는 보이지 않는 메인 창을 포그라운드로 삼아 열리므로, 그대로 두면 Esc 로 닫은 뒤 이어 친 글자가 어디에도 들어가지 않는다(배지는 타이핑하던 앱 위에 있다). 클릭 시점의 포그라운드(배지는 `WS_EX_NOACTIVATE` 라 그 앱이다)를 기억했다가, `TrackPopupMenu` 가 돌아온 뒤 큐에 `WM_COMMAND` 가 없으면(명령 없이 닫힘) 바로, 있으면 `HandleMenuCommand` 가 그 명령을 처리한 뒤 `RestoreForegroundAfterBadgeMenu` 로 돌려준다. 포그라운드가 아직 메인 창일 때만 — 사용자가 이미 다른 창으로 갔거나, 명령이 다이얼로그를 띄운 중(모달)이거나, 종료 중(`Tray.ExitRequested`)이면 건드리지 않는다. 모달 다이얼로그가 닫힌 뒤 OS 가 포그라운드를 메인 창에 돌려준 경우도 이 경로가 앱으로 돌려준다. 트레이에서 연 메뉴는 사용자가 이미 작업 표시줄을 눌렀으니 종전대로 둔다.
- 메뉴 위 포인터의 배지 숨김·복원(`HandleOwnMainForeground`)은 트레이 메뉴와 같은 경로를 탄다.
- **릴리즈 리뷰 (2026-12-10 2회차 — 리뷰 뒤 변경분 대상, 확정 5 = medium 1 · low 4)**:
  - **트레이 아이콘이 없으면 「한/영 배지 숨김」(지금의 「한/영 배지 표시」 — 아래 「라벨 뒤집기」) 은 회색**(`Tray.UserHiddenMenuFlags` — 지금의 `Tray.BadgeShownMenuFlags`, medium — 기준은 3회차에서 설정값이 아니라 실제 등록 여부로 바뀜) — 그때 메뉴는 배지 오른쪽 클릭으로만 열리는데, 여기서 배지를 숨기면 오른쪽 클릭할 배지가 없어지고 트레이 좌클릭·두 번째 실행(`user_hidden` 이면 표시를 건너뜀)으로도 되돌릴 수 없어 설정 파일을 고쳐야 했다. 배지가 보이는 동안에만 열리는 경로라 해제 쪽은 잃는 것이 없다.
  - **포커스를 돌려줄 창은 지금 보이는 창만** — 검색·시작 위 배지에서 메뉴를 열면 그 패널이 클로킹돼 닫히는데, 그 창에 돌려주면 보이지 않는 창이 키보드 포커스를 잡거나 패널이 다시 열렸다. `IsWindowVisible && !IsIconic && !Dwmapi.IsCloaked` 가 아니면 돌려주지 않는다. 클릭 시점 포그라운드가 비었거나(직전 복귀의 활성화가 앱 스레드에서 처리되기 전 — `GetForegroundWindow` 는 NULL 일 수 있다) 메인 창이면 배지 주인 앱(`_lastForegroundHwnd`)으로 대신한다.
  - 헤일로 그리기 실패 뒤 팝도 멈춘다(`CursorOverlay.OnRenderFailed`) — 팝 타이머는 가시 여부를 보지 않아, 다음 프레임 재생성이 성공하면 가시 플래그 false 인 채 그려져 셸 UI 위 숨김(가시일 때만 동작)이 무력화됐다.
  - 문서 주석 위치 정정(`RenderAtCursor`/`RenderVisible`).
  - **3회차 (2회차 수정분 `7666b79` 대상, 확정 4 = medium 1 · low 3 — 배지 메뉴에서 세 번째 연속)**:
    - (medium) 포커스를 돌려줄 창이 사라져 복귀를 건너뛰면 **그 창에 붙어 있던 배지도 숨긴다** — 포그라운드가 보이지 않는 메인 창에 머무는 동안 감지 루프는 메뉴 위 숨김·복원만 보고 배지 주인 창을 다시 판정하지 않아, 시작/검색 위 배지에서 메뉴를 열었다 닫으면 닫힌 패널 자리(또는 `WM_RESTORE_INDICATOR` 가 기본 위치로 다시 띄운 화면 가운데)에 배지가 남았다. `HandleRestoreIndicator` 도 배지 주인 창이 화면에 있을 때만 되돌린다(`Program.IsWindowOnScreen` — 존재·가시·최소화 아님·클로킹 아님, 두 경로 공용).
    - (low ×2) 회색 판정 기준을 설정값 `tray_enabled` 에서 **아이콘 등록에 성공했다고 아는 상태**(`Tray.IsIconRegistered` ← `NotifyIconManager.IsAdded`)로 — 켜져 있어도 등록 재시도를 포기했으면 아이콘이 없다. `UserHiddenMenuFlags(config, canUndoHide)` 는 이미 숨김인 상태(해제 방향)는 막지 않는다.
    - (low) 같은 기준을 **명령 적용 시점에 다시 본다** — `Tray.HandleMenuCommand(…, canUndoBadgeHide)`(호출자 `Program` 이 `() => Tray.IsIconRegistered` 주입, null 이면 확인 안 함 — 트레이 없이 명령만 시험하는 호출). 메뉴가 열린 사이 리로드로 트레이가 꺼지면 항목은 활성으로 남은 채 아이콘만 사라졌다.
    - 테스트: 회색 판정(되돌릴 경로 유무·해제 방향)과 명령 시점 재확인 — 가드를 끄면 실패(음성 대조).
  - **4회차 (3회차 수정분 `9e360fd` 대상, 확정 4 = 전부 low — 종료 조건 충족)**: ① `Tray.IsIconRegistered` 는 「등록에 성공했다고 **아는** 상태」 다 — 셸의 실제 상태를 다시 확인하지 않아, 등록에 성공한 뒤 탐색기가 죽은 구간에는 true 로 남는다(탐색기가 다시 뜨면 TaskbarCreated → Recreate 로 복구되므로 감수; 주석·문서의 「실제 등록」 표현만 정정 — 같은 내용 3건). ② 명령 시점 재확인에 걸린 숨김 명령은 Info 로그만 남기고 조용히 버려진다 — 메뉴가 열린 사이 트레이가 꺼지는 좁은 경우뿐이고 다음 메뉴에서 그 항목이 회색으로 보여 감수(안내 상자를 넣지 않음). 새 게이트가 정상 복원·정상 숨김을 막는 경로는 리뷰어가 추적해 찾지 못함.
  - **감수(범위 밖, 기존 결함)**: 관리자 권한(High IL)으로 실행 중일 때 메뉴 머리글(GitHub 링크)이 `ShellExecuteW` 로 URL 을 직접 열어, 실행 중인 브라우저가 없으면 브라우저가 High IL 로 뜰 수 있다(`OpenConfigFile` 은 상승 시 `explorer /select` 로 Medium IL 에 넘기지만 URL 경로엔 없다). 이번 변경이 만든 결함은 아니고 배지 메뉴로 진입점만 늘었다. 실제 영향은 브라우저의 자체 권한 낮춤 여부에 달려 있고 상승 상태에서만 검증할 수 있어 릴리즈 뒤 후속으로 둔다. **실측 → 감수 확정 (2026-12-12, v1.0.6.0 공식 exe, `admin_elevation: true` 로 High IL 실행 중, 기본 브라우저 Whale 5.41.429.8)**: Whale 을 모두 닫은 상태에서 메뉴 머리글 「KoEnVue v1.0.6.0 — GitHub」 를 눌렀다. 무결성 수준을 약 20ms 간격으로 잰 시계열 프로브(`OpenProcessToken` + `TokenIntegrityLevel`; 대조군 KoEnVue = High, 측정 셸 = Medium)로 보면, KoEnVue 로그 `Opened:` 와 같은 순간(14:52:24.802) whale.exe 두 개가 **High** 로 떴다가 0.4초·1.5초 안에 끝났다. 그사이 브라우저 본체가 **Medium** 으로 다시 떴고, 명령줄에 `--do-not-de-elevate` 가 붙어 있었다(Chromium 이 권한을 낮춰 다시 띄울 때 되풀이를 막으려고 붙이는 표시 — 런타임이 남긴 증거). 15초 뒤 whale 12개 = Medium 3 · Low 1 · Untrusted 8, **High 0**. 즉 Whale 은 스스로 일반 권한으로 내려오므로 고치지 않는다. Chrome·Edge 도 같은 Chromium 동작으로 알려져 있으나 재지 않았고, Chromium 계열이 아닌 브라우저(Firefox 등)는 확인하지 않았다(⊘).
- 테스트: `BadgeContextMenuTests` — `_hwndMain` 을 Zero 로 둬 실제 메뉴는 띄우지 않고, 메뉴 열기 경로가 남기는 「메뉴를 열 때의 설정 파일 변경 세대」 기록으로 라우팅(배지 창만 · 헤일로 창 아님 · 왼쪽 버튼 추적 중 아님)을 고정. 메뉴 열기 호출을 빼면 실패함을 확인(음성 대조). **사용자 실기 ✅** (2026-12-10, `1894e64` 포터블 빌드) — ① 배지 오른쪽 클릭으로 트레이와 같은 메뉴가 커서 위치에 뜸 ② Esc 로 닫은 뒤 바로 타이핑이 원래 앱에 들어감(포커스 복귀) ③ 체크 항목(「애니메이션 사용」) 명령 뒤에도 설정이 바뀌고 바로 타이핑됨 ④ 「상세 설정...」 창이 앞에 뜸 ⑤ 왼쪽 클릭 일시 숨김·드래그 이동 그대로. ⊘ `tray_enabled=false` 상태의 배지 메뉴는 따로 확인 안 함.
- **라벨 뒤집기 (2026-12-10, 사용자 요청 — 위 리뷰 4회차 뒤)**: 최상위 토글 2종을 「한/영 배지 숨김」·「커서 헤일로 숨김」(체크 = 지금 숨김)에서 **「한/영 배지 표시」·「커서 헤일로 표시」(체크 = 지금 보이는 중)** 로 바꿨다 — 「숨김」 에 체크가 붙는 이중 부정이 읽기 어려웠다. 기본 상태(둘 다 보임)에서는 두 항목 모두 체크돼 있다. 바뀐 것은 라벨과 체크 표시뿐이다 — 클릭은 종전처럼 메뉴에 보였던 값의 반대로 뒤집고, 설정 키(`user_hidden`·`cursor_indicator_enabled`)와 명령 ID 이름(`IDM_USER_HIDDEN`·`IDM_CURSOR_TOGGLE`)은 그대로다. 코드 이름: `I18nKey.MenuUserHidden` → `MenuShowBadge`, `MenuCursorIndicator` → `MenuShowCursorHalo`, `Tray.UserHiddenMenuFlags` → `Tray.BadgeShownMenuFlags(config, canUndoHide)`. 회색 규칙은 뜻이 같고 표현만 뒤집힌다 — 체크 = `!UserHidden`, 회색 = 되돌릴 경로가 없고 **아직 보이는 중**일 때. 즉 숨기는 방향(체크 해제)만 막고, 이미 숨김인 상태에서 다시 표시하는 방향은 막지 않는다(위 리뷰 기록의 「해제 방향」 = 지금의 「다시 표시하는 방향」). 테스트: `BadgeContextMenuTests` 의 `되돌릴_경로가_없으면_배지_표시_항목은_회색이다`(보이는 배지에서 연 메뉴는 체크돼 있음까지 고정)·`숨김_상태면_체크가_없고_다시_표시하는_방향은_막지_않는다`.
- **사용자 실기 ✅ 2차** (2026-12-10, `b293526` 포터블 빌드 — 라벨 뒤집기 **전** 빌드라 항목 이름은 「한/영 배지 숨김」, 체크 = 숨김) — ① 시작·검색 창 옆 배지를 오른쪽 클릭해도 메뉴가 열리지 않음 ② 일반 앱 위 배지 오른쪽 클릭 메뉴 + Esc 뒤 바로 타이핑 ③ 트레이에서 연 메뉴의 배지 숨김 토글 가능(회색 아님)·숨김 뒤 해제 ④ 배지에서 연 메뉴도 트레이 아이콘이 있으면 회색 아님 ⑤ 트레이 메뉴 위에서 숨은 배지가 포인터가 메뉴 밖으로 나가면 복원 ⑥ Win11 새 우클릭 메뉴(바탕화면·탐색기) 위 헤일로·배지 숨김. ⊘ `tray_enabled=false` 상태의 회색 처리, 최소화·닫힌 창의 배지 숨김 경로는 실기 확인 안 함. 라벨 뒤집기(「…표시」, 체크 = 보이는 중)는 이 빌드 뒤의 변경이라 이 실기에 들어 있지 않다 — **3차 ✅** (`e3d71f3` 포터블 빌드): ① 트레이·배지 오른쪽 클릭 메뉴 맨 위 두 항목이 「한/영 배지 표시」·「커서 헤일로 표시」 로 나오고 둘 다 체크 ② 「커서 헤일로 표시」 를 누르면 헤일로가 사라지고 다시 연 메뉴에서 체크가 풀림, 한 번 더 누르면 복귀 ③ 「한/영 배지 표시」 도 같은 동작(다시 켤 때는 트레이 메뉴). **4차 ✅ — `tray_enabled=false` 의 회색 처리** (`b566c6e` 포터블 빌드, 앞의 ⊘ 해소): `koenvue_config.json` 에서 `tray_enabled` 를 false 로 저장 → 트레이 아이콘이 바로 사라짐 → 일반 앱 위 배지를 오른쪽 클릭한 메뉴에서 「한/영 배지 표시」 가 체크된 채 회색, 「커서 헤일로 표시」 는 평소대로 → true 로 되돌리면 아이콘이 다시 나타나고 항목이 다시 눌러짐. 최소화·닫힌 창의 배지 숨김 경로는 여전히 ⊘. **5차 ✅ — 최소화·닫힌 창** (2026-12-12, v1.0.6.0 공식 exe): 배지 메뉴를 연 사이 그 창이 최소화되거나 닫히면 배지가 숨는 것을 사용자가 확인(앞의 ⊘ 해소).

### Menu handle lifetime (2단 중첩 이후)

2026-08-04 의 대분류 서브메뉴 도입으로 `ShowMenu` 의 중첩이 2단이 됐다. 매 호출마다 `CreatePopupMenu` **9회**(서브메뉴 8 + 최상위 1)이고 해제는 `DestroyMenu(hMenu)` **한 줄**뿐인데, 이는 `DestroyMenu` 가 `MF_POPUP` 으로 부착된 서브메뉴를 **재귀적으로** 파괴하기 때문이다. 성립 조건은 두 가지다.

1. **생성한 서브메뉴가 모두 부모에 부착될 것** — 부착 실패·누락 시 그 핸들은 고아가 된다. 현재 `MF_POPUP` 부착이 8회로 생성 수와 짝이 맞고, 부착은 전부 무조건 경로다(항목 추가만 조건부인 곳이 있어도 부착 자체는 분기 밖).
2. **생성 이후 이탈 경로가 없을 것** — 조기 `return` 3개(`hwndMain == Zero` — 2026-12-10 전엔 `_initialized` · `ModalDialogLoop.RejectReentry` · 메뉴 자신의 재진입 가드 `_menuInProgress`, bug-hunt 2026-12-10)는 첫 `CreatePopupMenu` **앞**에 있고 `throw` 도 없다. 재진입 가드는 `ShowMenu` 에 남고 생성 본문은 `ShowMenuCore` 로 옮겨 `try/finally` 로 감쌌다. 새 가드를 추가할 때 이 순서를 깨면 곧바로 누수가 된다.

**누수 확인법** — HMENU 는 커널 핸들이 아니라 **USER 오브젝트**라 `Process.HandleCount` 로는 안 잡힌다. `GetGuiResources(hProcess, GR_USEROBJECTS=1)` 로 센다.

```powershell
Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices;
  public class G { [DllImport("user32.dll")] public static extern uint GetGuiResources(IntPtr h, uint f); }'
$p = Get-Process KoEnVue
[G]::GetGuiResources($p.Handle, 1)   # USER objects
```

> **먼저 계측기 양성 대조를 세운다** — 메뉴를 여는 순간 값이 **+13** 튀는 것을 확인해야 「닫으면 안 늘어난다」는 관측이 의미를 갖는다. 튐이 안 잡히면 측정 실패다.
>
> **`admin_elevation: true` 면 측정할 수 없다.** 앱이 관리자 권한으로 self-relaunch 하면 일반 권한 셸에서 `Handle`/`Path` 가 **예외 없이 빈 값**으로 나온다. exe 를 빈 폴더에 복사해 실행하면 config 기본값(false)이라 일반 권한으로 뜬다 — 사용자 설정을 건드리지 않는 우회로.

**2026-08-04 실측**: 메뉴를 한 번도 안 연 상태 USER=31 → 41회 여닫은 뒤 34(유휴 40초 후 안정). 첫 열기에서 +2~3 이 붙지만 반복해도 그 자리라 누수가 아니다(Win32 팝업 인프라의 일회성 리소스로 추정). 누수라면 41 × 9 ≈ +370 이어야 한다.

### Tray callback routing

Handled in [Program.cs](../Program.cs) (not `Tray.cs`) because it needs `_indicatorVisible` access for the tray click-action toggle.

### Tray click actions (`tray_click_action`) and `UserHidden` persistence

`HandleTrayCallback` in [Program.cs](../Program.cs) routes `WM_LBUTTONUP` through a switch on `_config.TrayClickAction`:

- `Toggle` (default) → `HandleTrayToggle()` (see below).
- `Settings` → `Tray.OpenConfigFile()` — **일반 권한**: `notepad.exe` + quoted path (`UriLauncher`). Notepad is hard-coded instead of dispatching through the `.json` default handler because typical end-user machines have no `.json` association and the default path triggers Windows' "choose an app" dialog or silent no-op. Notepad ships on every Windows SKU, displays UTF-8 JSON correctly, and its save is picked up by the mtime poller so hot reload still applies after the user edits. **elevated (`AdminElevation.IsCurrentProcessElevated`)**: `explorer.exe /select,"{path}"` — Medium IL 탐색기에서 파일만 강조(선택). High IL notepad 가 후속 편집·자식 프로세스에 권한을 전파하던 PR-03 B5 잔여 표면을 닫음 (감사 M2).
- `None` — no-op.

`HandleTrayToggle` advances the visibility cycle via `Tray.ComputeLeftClickCycle(_config)` (pure — sets `UserHidden` + `CursorIndicatorEnabled` for the next of the four stages; see [Tray.LeftClick.cs](../App/UI/Tray.LeftClick.cs)), calls `Settings.Save(_config)` immediately (so the state survives restart), calls `ApplyCursorConfigChange()` **only when `CursorIndicatorEnabled` actually flipped** (the halo window lifecycle — a direct call is required because `Settings.Save`'s mtime self-bump suppresses `WM_CONFIG_CHANGED`), rebuilds the tray icon via `Tray.UpdateState` (so the drawn shapes match the new stage), and delegates the badge overlay transition to the shared `ApplyUserHiddenTransition(wasHidden, isHidden)` helper — which no-ops unless `UserHidden` itself changed:

- `UserHidden: false → true` — invokes `HideOverlay()` (`Animation.TriggerHide(forceHidden: true)` + sets `_indicatorVisible = false` + clears system-input frame cache).
- `UserHidden: true → false` — does **not** unconditionally Show. Calls `TryShowIndicatorIfForegroundAllowed` (PR-26): live `GetForegroundWindow` + `ResolveFocusWindow` + `ResolveForApp` + `SystemFilter.ShouldHide`; only then `ShowIndicatorAtForeground`. If the live foreground is filtered (desktop / tray / `enabled:false` profile / etc.), the show is skipped — the detection thread will Show on the next non-filtered tick via `WM_POSITION_UPDATED`. The same helper is used by `HandleActivateRequest` (second-instance Activate). **Two foreground special cases (bug-hunt 2026-11-05)**: (a) when the foreground is the invisible main window — the right-click menu's `SetForegroundWindow(hwndMain)` leaves it there until the user clicks elsewhere — the helper skips; the detection loop latches `LastFiltered` in that state (`HandleOwnMainForeground`), so the badge returns on the first tick after the user goes back to the app (previously it did not come back even then). Retargeting to `_lastForegroundHwnd` was tried and removed (release review 2026-11-05): a background thread reports `hwndFocus = 0`, so the default `hide_when_no_focus` always filtered it, and where it passed it could show the badge for a stale app behind the desktop. (b) when the foreground belongs to our own process (settings/cleanup/scale dialogs, message boxes — the helper also runs inside modal loops via second-instance Activate and reload-driven unhide), it skips, matching the detection loop's modal gate; previously it pinned `_lastForegroundHwnd` to the dialog.

Config hot-reload (`HandleConfigChanged`): when `prev.UserHidden == false` and the new config has `UserHidden == true` while the indicator is visible, `HideOverlay("config UserHidden")` runs immediately (previously a visible indicator could freeze in place after a hand-edit of `user_hidden`).

The menu path (`IDM_USER_HIDDEN` → `updateConfig(config with { UserHidden = !shown.UserHidden })` — `shown` = the menu-time snapshot, see [커밋 베이스](#커밋-베이스는-지금-값--스냅샷이-아니다-audit-2026-07-30-b-2026-08-01)) reaches the same helper: the `HandleMenuCommand` lambda in [Program.cs](../Program.cs) captures `wasHidden = _config.UserHidden` before applying `newConfig`, then calls `ApplyUserHiddenTransition` when the bit actually flipped (otherwise falls through to the existing `_indicatorVisible`-based config-changed branch). This ensures the right-click "한/영 배지 표시" toggle produces identical overlay/tray-icon behavior as the left-click toggle, even when `tray_click_action` has been set to `"settings"` or `"none"` (in which case the right-click menu is the only GUI path back from `user_hidden = true`).

Five event handlers gate on `_config.UserHidden` to prevent detection-thread events from re-showing a user-hidden indicator: `HandleImeStateChanged`, `HandleFocusChanged`, `HandlePositionUpdated`, `HandleConfigChanged` (skips the refresh/`TriggerShow` branch when still hidden — tray icon still rebuilds so a hot-edited `user_hidden` / `cursor_indicator_enabled` renders the right shapes; false→true hide is handled above), and `HandleActivateRequest`. The detection thread itself does **not** read `UserHidden` — `_indicatorVisible = false` is sufficient to suppress the `TriggerShow` path in main-thread handlers, and cost of the `_config.UserHidden` check is trivial compared to the `WindowProcessInfo.GetProcessName` P/Invoke chain in the detection tick.

Reset paths: (1) right-click tray → re-check the "한/영 배지 표시" menu toggle (flips the bit directly), (2) left-click tray when `tray_click_action = "toggle"` — reaches `false` by advancing the cycle, so it can take up to two clicks from a hidden stage (`CursorOnly` → `None` → `Both`), (3) delete `koenvue_config.json` (STJ's default unmapped-member handling reinstates `user_hidden = false`), (4) hand-edit the field — mtime polling reapplies the new config at the next detection event. Persisting the state in config deliberately makes it "sticky" — restart/resume preserves the user's explicit hide intent.

### Tray icon hidden-state rendering (`TrayIcon.PaintIcon`)

숨김 상태는 **보이는 도형만 그려서** 표현한다 — 취소선 오버레이가 아니다. `CreateIcon` 이 `Tray.GetVisibility(config)` 로 현재 단계를 읽어 `PaintIcon` 에 넘기면, `Tray.GetShapes(visibility)` 가 안개 고리(커서 헤일로)·배지(한/영 배지) 중 무엇을 그릴지 판정한다: 고리+배지 / 배지 / 고리 / (도형 없음, 배경색만). 고리는 2026-11-04 선명한 링+후광에서 `koenvue.ico` 와 같은 비율의 가우시안 안개 고리로 바뀌었다(치수는 [PRD §4.1](KoEnVue_PRD.md)). 32px 미만 작은 아이콘은 같은 날 「가는 선 겹치기」 대신 더 넓은 안개(반지름 0.33·σ 0.10·진하기 1.0)로 바뀌어 안개가 중심까지 살짝 번지므로, [`TrayIconPaintTests`](../tests/KoEnVue.Tests/Unit/TrayIconPaintTests.cs) 는 「고리 안쪽 비어 있음」을 정확히 배경색이 아니라 「고리 위치보다 밝기 100 이상 어두움」으로 판정한다. 좌클릭 순환 4단계와 1:1 이라 네 상태가 서로 다르게 보인다. 상태별 `fgHex` (`HangulFg` / `EnglishFg` / `NonKoreanFg`) 는 `ColorHelper.HexToColorRef` 로 `bgHex` 와 함께 해석돼 도형 색이 테마 작성자가 지정한 배경 대비를 그대로 상속한다.

취소선 방식(`DrawStrikeThrough` / `DrawDoubleStrikeThrough`, v0.9.2.x)을 폐기한 이유는 두 가지다 — (1) `user_hidden`(배지) 만 보고 그려서 헤일로만 숨긴 상태가 정상 상태와 구별되지 않았고, (2) 헤일로 도형+배지처럼 도형이 넓어지면 같은 Fg 색 줄은 도형에 묻히고 배경색으로 파내면 도형이 조각나 16 px 에서 읽기 어렵다. 폐기 시점까지의 취소선 두께·색상 튜닝 이력은 CHANGELOG 의 해당 릴리스 항목 참고.

### Startup task registration & path/delay auto-sync

Registration uses `schtasks /create /xml` with an embedded `<LogonTrigger><Delay>PT15S</Delay></LogonTrigger>` (constant `StartupTaskManager.StartupTaskDelay`). The 15-second logon delay avoids the "Shell_NotifyIconW NIM_ADD failed" race at boot where the task fires before `explorer.exe` has initialized the tray — the `NIM_ADD` retry timer still recovers if the delay is ever absent, but the delay prevents the warn log line from appearing on every boot. `RegisterStartupTaskWithXml` writes the XML to `%TEMP%\koenvue-task-{Guid:N}.xml` as UTF-16 LE with BOM (the encoding schtasks expects) and deletes it in `finally`.

`StartupTaskManager.SyncStartupPathAsync()` runs on a background thread from `RunBootSideEffects` at the end of `MainImpl` (together with the update check) — **deferred to the first successful hot reload when the boot config load failed** (`Settings.LastLoadFailure != None`, bug-hunt 2026-11-05: re-registering from defaults would downgrade an `admin_elevation=true` task to `LeastPrivilege`). It:

1. Invokes `schtasks.exe /query /tn ... /xml ONE`
2. Extracts the `<Command>`, `<Delay>` and `<RunLevel>` elements with plain string `IndexOf` (no `XmlDocument` — NativeAOT-friendly) via `ExtractTagFromXml`. Manually unescapes `&amp;` / `&quot;` / etc. for `Command` (Delay is raw ISO 8601 so no unescape).
3. Normalizes both paths via `Path.GetFullPath` + `OrdinalIgnoreCase`
4. Re-registers the task via XML if the stored path differs from `Environment.ProcessPath`, OR the stored `<Delay>` is missing/different from `PT15S` (this also migrates older `/tr`-registered tasks to the new XML form on the next launch), OR the stored `<RunLevel>` differs from the one `config.AdminElevation` implies (PR-15 — `HighestAvailable` when on, `LeastPrivilege` when off)

Handles the "user moved the exe" case: the first boot after a move still misses because Task Scheduler launches the old path, but on the next manual launch the sync runs and subsequent boots pick up the corrected path. `QueryRegisteredTask` wraps `Process.Start` in try/catch so schtasks being absent or non-zero exit is silently ignored.

All three schtasks invocations (`/query`, `/query /xml`, command) go through one helper, `RunSchtasksCapture` (bug-hunt 2026-11-05, P4). It reads stdout/stderr concurrently (pipe-buffer deadlock), kills a timed-out child, and **disposes both redirect readers** — once `StandardOutput`/`StandardError` has been accessed, `Process.Close()` treats the streams as caller-owned and leaves them open, so two pipe handles per call lingered until finalization (measured: 30 calls +100 handles without disposal, +5 with). The tray right-click runs a query every time, so it accumulated in a resident app; G12's fix had only added the Kill.

### Tray menu structure

```
KoEnVue v{cur} — GitHub                         ← always-visible header (MF_DEFAULT bold)
   or KoEnVue v{cur} → {newTag} — 다운로드      ← label flips when UpdateChecker finds update
───
☑ 한/영 배지 표시                                 ← 표시 토글 (접지 않음, 체크 = 지금 보이는 중)
☑ 커서 헤일로 표시
───
한/영 배지 ▸    투명도 ▸        진하게 / 보통 / 연하게
                크기 ▸          1배 / 2배 / 3배 / 4배 / 5배 / 직접 지정...
                ☑ 창에 자석처럼 붙이기
                ☑ 전환 강조
                기본 위치 ▸      현재 위치로 설정 / 초기화
                위치 기준 ▸      ○ 고정 위치 / ● 창 기준
                드래그 활성 키 ▸ ● 없음 / ○ Ctrl / ○ Alt / ○ Ctrl + Alt
                위치 기록 정리...
커서 헤일로 ▸   선명도 ▸        ● 흐릿하게 / ○ 선명하게 / ○ 이동 중 흐릿하게
                ☑ 전환 강조
───
☑ 애니메이션 사용                                 ← 공통 (배지·커서 마스터)
───
☑ 시작 프로그램 등록                               ← 앱
☐ 관리자 권한으로 실행
───
상세 설정...
───
종료
```

Menu IDs live in [Tray.cs](../App/UI/Tray.cs) as `private const int IDM_*`. The header uses `IDM_HOMEPAGE = 4010` with `MF_STRING | MF_DEFAULT` **plus** an explicit `User32.SetMenuDefaultItem(hMenu, (uint)IDM_HOMEPAGE, 0)` call right after `AppendMenuW` — the flag alone sets the internal default bit but does not reliably trigger bold rendering on Windows 11; `SetMenuDefaultItem` is the canonical Win32 API for this and MSDN explicitly recommends it (the `ModifyMenu` page directs callers to it, and the `SetMenuDefaultItem` page guarantees "displayed in bold type"). Only one item per popup can be the default — verified once via grep that no other `MF_DEFAULT` exists in the codebase. The `_pendingUpdate is not null` branch swaps the label, and the click handler dispatches to `OpenUpdatePage` or `OpenHomepage` accordingly. The `4008` slot is intentionally vacant (formerly `IDM_UPDATE_DOWNLOAD`, removed in v0.9.2.6 with the header unification). Position mode submenu uses `IDM_POSITION_FIXED = 3301` / `IDM_POSITION_WINDOW = 3302` with `CheckMenuRadioItem`. `IDM_USER_HIDDEN = 4009` (label "한/영 배지 표시") renders as `MF_CHECKED` when `config.UserHidden == false` — checked = visible now; flipped 2026-12-10 from "한/영 배지 숨김" + checked = hidden, the ID name is unchanged. The flags come from `Tray.BadgeShownMenuFlags(config, canUndoHide)`, which also grays the item while it is still visible and hiding could not be undone (see [Badge right-click menu](#badge-right-click-menu-2026-12-10)). Its handler calls `updateConfig(config with { UserHidden = !shown.UserHidden })` (every check toggle targets the opposite of what the menu showed — `_menuSnapshot`, bug-hunt 2026-11-05), and the `Program.HandleMenuCommand` lambda routes the resulting transition through `ApplyUserHiddenTransition` (shared with `HandleTrayToggle`).

### Quick opacity presets (`ApplyQuickOpacity`)

The three opacity presets (진하게/보통/연하게) apply mode-aware config changes via `Tray.ApplyQuickOpacity`. In Always mode, the preset value is written to `ActiveOpacity` and `IdleOpacity` is proportionally scaled (ratio preserved). In OnEvent mode, only `Opacity` is written. The radio check compares against `ActiveOpacity` in Always mode, `Opacity` in OnEvent mode.

### Three-toggle duplication with settings dialog

`SnapToWindows`, `AnimationEnabled`, and `ChangeHighlight` are toggleable from both the tray menu and `SettingsDialog`. The settings dialog drops these three rows to avoid duplication. `SlideAnimation` is deliberately **not** added to the tray because usage frequency is low and keeping the menu short is a UX goal.

The duplication is kept as vertical copy rather than extracted to a helper because `HandleMenuCommand`'s per-field `with`-expression getters/setters can't be mechanically abstracted without a delegate map or reflection (conflicts with NativeAOT + P1).

---

## Dialogs

All three dialogs (`CleanupDialog`, `ScaleInputDialog`, `SettingsDialog`) share the same modal infrastructure:

- **`DialogShell.Run(...)`** — 모달 라이프사이클 통합 진입점. reentry guard (`ModalDialogLoop.RejectReentry()` — **2차 방어**, 아래 항목 참조) → `GetCursorPos` → `MonitorFromPoint` → DPI/font/class 등록 → `CalculateDialogPosition` → `CreateWindowExW` outer dialog → `ModalDialogLoop.MarkActive` → `ShowWindow` → 선택적 `SetForegroundWindow` → `onAfterShow` → `ModalDialogLoop.Run(callerOwnsActiveFlag: true)` → `DestroyWindow` → `MarkInactive` (try/finally) 의 단계를 단일 메서드로 흡수. 모달 표식은 **보이기 전에 세우고 파괴한 뒤에 내린다** (bug-hunt 2026-11-05) — `Run` 이 진입·종료 때 세우고 내리면 `ShowWindow`(활성화 포함)·`SetForegroundWindow` 뒤에야 서고 `DestroyWindow` 앞에서 내려가, 그 틈의 감지 틱·강제 표시가 우리 다이얼로그를 일반 앱으로 보았다. `MarkInactive` 는 CAS 라 다른 다이얼로그의 표식은 건드리지 않는다. 각 다이얼로그는 `measureDlgHeight` 콜백 (DPI-스케일 다이얼로그 높이) + `useCursorAnchor` (Scale 만 true) + `bringToForeground` + `buildChildren` (자식 컨트롤 생성) + `onAfterShow` (Scale 의 SetFocus/EM_SETSEL) 만 책임지고, WndProc 와 다이얼로그-고유 정적 상태 (`_hwndDialog`, `_hwndViewport`, `_dlgResult`, `_dlgClosed` 등) 는 호출자가 소유. `DialogShellMetrics` (record struct: DPI/non-client/pad/dlgWidth) 와 `DialogShellContext` (sealed: + HwndDialog/HFont/DlgHeight + ClientW/ClientH 파생 + `Scale(int logical)` 메서드) 두 단계로 정보 전달. `HandleStandardCommands(wmCommandId, idOk, idCancel, ref result, ref closed, tryCommit?)` 헬퍼는 IDOK/IDCANCEL + 다이얼로그-고유 OK/Cancel ID 동시 수락 패턴을 흡수 — IsDialogMessageW 가 Enter→IDOK / ESC→IDCANCEL 변환해 보내는 경로와 사용자 클릭 경로 양쪽 동일 분기
- **`ModalDialogLoop.Run(hwndDialog, hwndOwner, ref isClosed)`** — DialogShell 의 내부 모달 루프. Core helper for the `EnableWindow(owner, false) + while(GetMessageW... IsDialogMessageW(...)) { Translate/Dispatch } + EnableWindow(owner, true)` boilerplate. The `ref bool isClosedFlag` lets each dialog's WndProc signal close from inside `WM_COMMAND`/`WM_CLOSE` without the loop helper knowing the close semantics. The loop also ends when the dialog window no longer exists (`while (!isClosedFlag && IsWindow(hwndDialog))`, bug-hunt 2026-11-05) — if the window is destroyed by another path (e.g. `DefWindowProc`'s `WM_CLOSE` → `DestroyWindow`) nobody sets the flag, and the loop used to spin forever with the owner disabled and the reentry guard held, so the tray menu (including Exit) never opened again. When the nested loop consumes `WM_QUIT` (e.g., tray Exit while a dialog is open), it re-posts `PostQuitMessage` so the outer message loop also terminates
- **`ModalDialogLoop.RunExternal(hwndSentinel, action)`** — `IsActive` 가드만 씌우는 경량 변형. `User32.MessageBoxW` 처럼 Win32 가 자체 메시지 루프를 돌려 `Run` 을 쓸 수 없는 외부 모달 구간에 사용한다 (현재 `Tray.ShowPositionError` / `Tray.CleanupPositions` 의 빈 목록 알림 / TryCommit 검증 실패 메시지박스). 메시지 펌프 · `EnableWindow` 는 건드리지 않고 `IsActive` 표식만 세운다 — 재진입 가드·강제 표시 경로가 이 표식을 본다(감지 루프의 모달 게이트는 2026-11-05 부터 포그라운드 PID 만으로 판정하므로 표식과 무관). 기존 활성 모달이 있으면 스택처럼 이전 값을 보관 후 `finally` 에서 복원
- **`ModalDialogLoop.RejectReentry()` — 재진입 판정 단일 진실원 (AUDIT-2026-07-30 §A, 2026-08-01)** — 활성 모달이 있으면 그 창을 포그라운드로 끌어내고 `true` 를 반환한다. 호출처는 **다이얼로그 3종의 `Show()` 첫 문장** + `Tray.ShowMenu` + `DialogShell.Run` 5곳.

  **왜 `DialogShell.Run` 안의 가드만으로는 부족했나** — 각 `Show()` 는 `Run` 을 부르기 **전에** 자기 정적 상태를 리셋하고(`CleanupDialog._items = items`, `SettingsDialog._workingConfig = config` + `_fields.Clear()`, `ScaleInputDialog._scaleDlgClosed = false`), `Run` 이 재진입으로 `false` 를 돌려줘도 그 뒤 에필로그가 그대로 실행돼 상태를 마무리로 무효화한다(`_items = null!`, `_hwndScaleEdit = 0`). 즉 **가드가 있었는데도 첫 다이얼로그의 상태가 두 번째 호출에 의해 파괴**됐고, 살아 있던 창에서 「확인」을 누르면 `CommitSelections` 의 `_items` 참조가 `NullReferenceException` → WndProc 이 `[UnmanagedCallersOnly]` 라 관리 예외가 `DispatchMessageW` 경계를 넘어 **NativeAOT 가 프로세스를 종료**했다. 따라서 판정은 **상태를 건드리기 전**이어야 하며, 이 위치 조건은 grep 으로 검증되지 않으므로 `ModalReentryGuardTests` 가 정적 필드 보존으로 고정한다(가드를 프롤로그 뒤로 옮기면 3케이스가 실패).

  **모달 중에 재진입이 성립한 이유** — `ModalDialogLoop.Run` 의 `EnableWindow(hwndOwner, false)` 는 마우스·키보드 입력만 막고, 중첩 루프의 `GetMessageW(out msg, IntPtr.Zero, 0, 0)` 는 필터가 없어 **스레드의 모든 창 메시지**를 받는다. 트레이 아이콘은 explorer 소유라 사용자 클릭이 계속 살아 있고, explorer 가 `hwndMain` 으로 post 한 `WM_TRAY_CALLBACK` 이 그대로 디스패치된다. 그래서 1차 방어를 `Tray.ShowMenu` 에 둔다 — 다이얼로그 3종의 진입 경로가 전부 이 메뉴이므로 여기서 막으면 재진입 자체가 없어지고, 모달 중 색상·투명도·종료 같은 다른 메뉴 명령이 실행되는 부수 위험도 함께 닫힌다.

  **센티넬 예외** — `RunExternal` 이 세우는 `ExternalModalSentinel`(-1) 은 실제 창이 아니므로 포커스 복원 대상에서 제외한다(외부 모달은 Win32 가 이미 포그라운드를 잡고 있다). 판정만 하고 복원은 건너뛰므로 `MessageBoxW` 표시 중에도 트레이 메뉴는 정상적으로 차단된다.

- **`Win32DialogHelper.CreateDialogFont(dpiY) → SafeFontHandle`** — 9 pt 맑은 고딕 with `SafeFontHandle` RAII. DialogShell 의 `using var hFont` 스코프가 모달 루프 + DestroyWindow 구간 전체를 덮어 HFONT 가 자식 컨트롤 살아있는 동안 해제되지 않음을 보장
- **`Win32DialogHelper.CalculateDialogPosition(hMonitor, w, h, anchor?)`** — `null` anchor = center in work area (Cleanup/Settings pattern); `POINT` anchor = top-left at that point (ScaleInput cursor-anchored pattern). DialogShell 의 `useCursorAnchor` bool 이 두 패턴을 선택. work area 는 `GetMonitorInfoW` 를 직접 호출하지 않고 `DpiHelper.GetWorkArea(hMonitor)` 를 재사용 (감사 High ③, 2026-06-01). 이유: 원래 코드는 `GetMonitorInfoW` 반환값을 무시한 채 `MONITORINFOEXW.rcWork` 를 그대로 썼는데, `hMonitor` 가 무효이거나 조회가 실패하면 `mi` 가 `default` 인 채 `rcWork` 가 `(0,0,0,0)` → 중앙 계산식이 음수 폭 절반을 내고 clamp 가 모두 0 으로 떨어져 **다이얼로그가 화면 좌상단 (0,0) 에 박히는** 결함. `GetWorkArea` 는 동일 실패 시 primary 모니터 work area 로 1회 폴백하는 로직을 이미 내장하므로, 폴백을 여기 또 작성하는 대신 그 단일 구현을 재사용 (P4). `Win32DialogHelper` 에 `using KoEnVue.Core.Dpi;` 추가 — 같은 Core 레이어 내 의존이라 P6 무관
- **`[UnmanagedCallersOnly]` WndProc function pointers** private to each file (no NativeAOT export name collision). DialogShell 의 `delegate* unmanaged<...>` 파라미터로 셸에 전달
- **a11y baseline (PR-07 H4-b)**: 모든 입력 컨트롤에 `WS_TABSTOP`, 섹션/그룹 시작 컨트롤에 `WS_GROUP` (화살표 키 그룹 경계). STATIC 라벨이 입력 컨트롤 직전 z-order 에 배치되어 UIA `LabeledBy` 자동 연결
- **Tab/Enter/ESC** routed through `IsDialogMessageW`
- **Detection-thread gate**: `DetectionService` checks `GetWindowThreadProcessId(hwndForeground) == Environment.ProcessId` — suppresses polling side effects whenever the foreground belongs to our own process (the `ModalDialogLoop.IsActive` half of the old `IsActive && same-PID` condition was dropped on 2026-11-05 because the flag lagged the window's real lifetime). External-app focus while a dialog is open (Alt+Tab) falls through so the indicator renders on that app. See [Detection → Modal dialog gate](#modal-dialog-gate)

### CleanupDialog

Position-mode-agnostic: regardless of the current `position_mode` setting, shows the union of `indicator_positions` (Fixed) and `indicator_positions_relative` (Window) keys. Deletion removes from both dicts simultaneously, so switching modes later won't resurrect deleted entries. Description text explains the union/delete-both rule. Each row is tagged `(고정)` / `(창)` / `(고정·창)` (EN: Fixed / Window); running processes append `, 실행 중` / `, running` inside the same parentheses. Full select/deselect toggle. "저장된 위치 기록이 없습니다" message when empty. When items exceed `DlgMaxVisibleItems` (15), a scrollable viewport child window with `WS_VSCROLL` + mouse wheel support is used — same pattern as `SettingsDialog.Scroll.cs`.

### ScaleInputDialog

Custom scale entry for values outside the 1.0–5.0 integer presets. Spawned at cursor position via `CalculateDialogPosition(POINT anchor)`. EDIT pre-filled via `initialValue.ToString("0.#")` (`"2"` for 2.0, `"2.3"` for 2.3).

Parsing uses `double.TryParse` + `CultureInfo.InvariantCulture`, so `"2.3"` works regardless of OS locale. Validation failure shows a MessageBox then refocuses EDIT with `EM_SETSEL(0, -1)` (select all) for easy re-entry.

`ScaleDlgProc` accepts both `IDC_SCALE_OK || IDOK` and `IDC_SCALE_CANCEL || IDCANCEL` because `IsDialogMessageW` synthesizes `IDOK`/`IDCANCEL` for Enter/ESC.

### SettingsDialog

14 sections of settings (PR-21 — 일반 / 한/영 배지 / 커서 헤일로 3 대분류 재배치, 정확한 필드 수는 [SettingsDialog.Fields.cs](../App/UI/Dialogs/SettingsDialog.Fields.cs) 의 `BuildRowDefs` 참조). Split across 4 partial class files:

- **`SettingsDialog.cs`** (modal state, `Show`, `BuildChildren`(+윈도우 생성 헬퍼 5종), `TryCommit`, dialog WndProc)
- **`SettingsDialog.Layout.cs`** (`SettingsLayout` 메트릭 record struct + `BuildLayout` 팩토리 — DPI 스케일·파생 좌표 순수 산술)
- **`SettingsDialog.Fields.cs`** (`FieldType` enum, `FieldDef`/`RowDef` records, `BuildRowDefs` section spec, 6 factory methods: `Bool`/`Int`/`Dbl`/`Str`/`ColorField`/`Combo`)
- **`SettingsDialog.Scroll.cs`** (scroll state, `SetupScrollbar`, `ScrollTo`, `ScrollFieldIntoView`, `ResolveVScrollPosition`, viewport WndProc)

`partial class` shares all static state at compile time. No call-site changes — `SettingsDialog.Show(hwndMain, config, updateConfig)` is the same public entry point.

**BuildChildren 분해 (IMP-2, 2026-06-02)**: 종전 `BuildChildren` 은 ~184줄 단일 메서드(메트릭 스케일 21변수 + 행 루프 3-way switch + 스크롤바 + 버튼)였다. 이를 (1) 레이아웃 계산 `BuildLayout(ctx)` → `internal readonly record struct SettingsLayout`(27필드 = 18 DPI-스케일 메트릭 + ClientW/H + 뷰포트 지오메트리 VpX/Y/W/H + 파생 LabelX/ControlX/SectionContentW) 와 (2) 그 메트릭으로 윈도우를 만드는 ~17줄 오케스트레이터 + 5종 헬퍼(`RegisterViewportClass`/`CreateDescriptionLabel`/`CreateViewport`/`LayoutRows`/`CreateButtons`)로 분리했다. **설계 결정**: ① `y` 좌표 누적이 행 루프를 관통해 스크롤바·버튼으로 흐르던 단일 결합점을 `LayoutRows` 가 콘텐츠 총높이(`y + ContentPadInner`)를 **반환값**으로 노출해 박제 — 호출자(BuildChildren)가 `_scrollMax`/`SetupScrollbar` 를 1지점에서 계산. ② cross-file static 부작용(`_lineHeight`/`_viewportClientH`/`_scrollMax`, 선언은 [SettingsDialog.Scroll.cs](../App/UI/Dialogs/SettingsDialog.Scroll.cs))의 대입을 BuildChildren 에 모아 한눈에 보이게 함 — 5 헬퍼는 값만 반환·대입 안 함 (단 `LayoutRows` 의 `_scrollChildren`/`_fieldInputs` 리스트 적재 부작용은 직접). ③ `LayoutRows` 내부(행 루프)는 분할하지 않음 — 누적 y 의 `ref` 전파가 늘어 회귀 위험이 오히려 커지므로 단일 메서드 유지. **동작·픽셀 100% 보존** (순수 extract-method + 변수→struct 필드 리네임, 좌표식 글자 그대로 — 새 매직넘버 0, `Math.Max(1,…)`·`pad*2`·`/2` 전부 원본에서 이동). 픽셀 회귀는 `SettingsLayoutTests` 가 파생식(LabelX/ControlX/ControlColW clamp 3케이스/SectionContentW/뷰포트 지오메트리/150% DPI 스케일)을 헤드리스로 부분 자동차단하고, 행 y 누적·실제 GDI 렌더는 수동 smoke 영역으로 남는다. 설계 기록: [dev-notes/2026-06-02-settings-buildchildren-decomposition.md](dev-notes/2026-06-02-settings-buildchildren-decomposition.md).

**Scroll implementation**: `ScrollTo` 는 스크롤 델타 `dy = _scrollPos - newPos` 를 계산한 뒤 `SetScrollInfo` 로 썸 위치를 갱신하고, `ScrollWindowEx(viewport, 0, dy, ..., SW_SCROLLCHILDREN | SW_INVALIDATE | SW_ERASE)` 한 번으로 모든 자식을 OS 가 BitBlt 로 이동시킨다. 노출된 띠 영역만 무효화 + 배경 지움 처리되므로, 기존 "N 개 자식에 대한 `SetWindowPos` 루프 + 전체 `InvalidateRect(viewport, null, true)`" 방식 대비 휠 틱당 작업량이 O(N) → O(1) 로 줄어 휠 스크롤 반응성이 크게 향상된다. 뷰포트는 `WS_CLIPCHILDREN` + `WS_EX_COMPOSITED` 조합으로 DWM off-screen 합성을 사용해 스크롤 중 플리커도 없다. 자식 윈도우 크기는 `ScrollWindowEx` 가 보존하므로 COMBOBOX 의 `rowH + ComboDropExtra = 220` 드롭다운 높이는 영향 없음.

`ScrollTo` / `ResolveVScrollPosition` / `CalculateWheelScrollPos` 3조합은 `CleanupDialog` 와 동일해 [Core/Windowing/ScrollableDialogHelper](../Core/Windowing/ScrollableDialogHelper.cs) 로 추출했다. 호출부는 expression-bodied 1-라이너로 축약되고 `WheelLineStep = 3` 상수도 헬퍼에서 소유 (P4 공통모듈 규칙).

**Validation failure handling**: `TryCommit` shows a MessageBox, calls `ScrollFieldIntoView` to bring the offending field into view, refocuses the control, and for EDITs selects all text via `EM_SETSEL`. Only **changed** fields are validated and committed (`FieldDef.IsDirty` / `Transfer`, `_pendingCommit`, applied onto the config current at apply time — bug-hunt 2026-11-05, see [커밋 베이스](#커밋-베이스는-지금-값--스냅샷이-아니다-audit-2026-07-30-b-2026-08-01)). If nothing changed, OK does not save.

**`controlColW` dynamic cap**: capped to `innerContentW - labelColW - colGap` so input boxes never encroach on the vertical scrollbar reserve area — a fixed `controlColW` would get clipped under the scrollbar at the default dialog width. The cap 결과는 `Math.Max(1, ...)` 로 한 번 더 감싸 최소 1px 을 보장한다 — 고배율 DPI + 매우 좁은 다이얼로그 조합에서 우변이 음수가 되면 컨트롤 생성 시 GDI 가 혼란 상태에 빠질 수 있기 때문이다.

**Excludes**: fields already toggleable from the tray menu (opacity, indicator_scale, default_indicator_position, snap_to_windows, animation_enabled, change_highlight, indicator_positions, tray_enabled) and "시작 프로그램 등록" (schtasks 기반 — config 필드 아님), complex collection fields (app_profiles, app_filter_list, system_hide_classes, system_hide_processes), and internal-only fields (overlay_class_name).

### Decimal indicator scale

`config.IndicatorScale` is a `double` in range `[1.0, 5.0]`, rounded to 1 decimal place in `Settings.Validate`. Applied as `(int)Math.Round(baseValue * scale)` to `LabelWidth`, `LabelHeight`, `FontSize`, `LabelBorderRadius`, `BorderWidth`, and `LABEL_PADDING_X` — *before* DPI scaling, so DPI and `IndicatorScale` compose multiplicatively.

Tray menu "크기 ▸" submenu lists 5 integer presets (1배~5배) plus a "직접 지정..." item that opens `ShowScaleInputDialog`. Radio check behavior: `IsIntegerScale(scale)` (tolerance 0.001) places the check on the matching integer preset; otherwise the check moves to "직접 지정..." and the label becomes `I18n.FormatCustomScaleLabel(scale)` (e.g., "직접 지정... (2.3배)") so the user always sees the current non-integer value in the menu.

---

## Update check

### Why WinHTTP over HttpClient

`Core/Native/WinHttp.cs` hosts 9 `[LibraryImport("winhttp.dll")]` bindings + `SafeWinHttpHandle : SafeHandleZeroOrMinusOneIsInvalid`. `Core/Http/HttpClientLite.cs` wraps them as a single synchronous `GetString` method.

- **WinHTTP path**: ~40 KB NativeAOT publish impact
- **`System.Net.Http.HttpClient` path**: ~2.5 MB (full `System.Net.Http.dll` + dependency chain + reflection-heavy handler pipeline)

For a tray app that makes one HTTP call per boot, the **60× size delta** is decisive.

### Fire-once-per-boot

`UpdateChecker.CheckInBackground` is called exactly once from `Program.MainImpl` after IME hook registration, gated by `config.UpdateCheckEnabled` (default `true`). No periodic polling, no retry on failure, no rate limiting. Re-check requires an app restart.

GitHub's unauthenticated API rate limit is 60/hour per IP, and users who leave the tray app running for days don't need stale notifications — they need a single check at the time they most recently *launched* the app.

### Silent failure

Network error, HTTP non-200, empty body, draft/prerelease skip, or `current >= latest` version compare — all funnel to `Logger.Debug` and nothing else. The user never sees a "couldn't reach GitHub" popup because that would be intrusive for a passive indicator app. **예외**: HTTP 200 응답을 받은 뒤 JSON 파싱에서 실패하는 경로 (`JsonException` / `NotSupportedException` / `ArgumentException`) 는 `Logger.Warning` 으로 승격 — 전송 자체는 성공했으므로 일시적 네트워크 이슈가 아닌 GitHub API 스키마 변동(응답 필드 rename, 새 릴리즈 포맷 도입 등) 가능성이 높고, Debug 로 묻히면 업데이트 체크가 사일런트하게 무력화된 상태를 사용자/개발자가 인지할 방법이 없다.

`HttpClientLite.GetString` returns `null` on any failure. `UpdateChecker.RunCheck`'s catch is narrowed to `JsonException or NotSupportedException or ArgumentException` so logic bugs in version comparison propagate; `HttpClientLite.GetString` keeps a wide `catch (Exception)` because WinHTTP marshalling edge cases can't all be enumerated (single P/Invoke-chain try body).

### Version comparison

`UpdateChecker.NormalizeVersion` strips optional `v`/`V` prefix and semver prerelease/build suffixes (`-beta.1`, `+build.42`) via `ReadOnlySpan<char>`, then `System.Version.TryParse` parses the `N.N.N[.N]` portion. `IsNewer(current, latest)` returns `latestV > currentV`.

Semver prerelease ordering (`1.0.0-alpha < 1.0.0`) is intentionally ignored — combined with the `release.Prerelease || release.Draft → skip` filter, prereleases never trigger notifications. This is the right behavior: users on stable releases should not be pinged to upgrade to a beta.

### Thread marshaling

`UpdateChecker.CheckInBackground` spawns a `new Thread { IsBackground = true, Name = "UpdateChecker" }` that calls into `HttpClientLite` (blocking sync I/O). On success, the background thread invokes the caller's `onUpdateFound(UpdateInfo)` callback, which lives in `Program.OnUpdateCheckResult`. That method writes to `Program._pendingUpdate` (a `private static volatile UpdateInfo?` field) and calls `User32.PostMessageW(hwndMain, AppMessages.WM_APP_UPDATE_FOUND, 0, 0)`.

The main thread's WndProc picks up the message and calls `HandleUpdateFound` → `Tray.OnUpdateFound(info)`. Reusing the existing `WM_APP + N` pattern keeps the cross-thread signal path consistent with the detection thread.

### Tray menu injection

`Tray.OnUpdateFound` stores the `UpdateInfo` in a `private static UpdateInfo? _pendingUpdate` field (non-volatile because main thread is the sole accessor after the `WM_APP_UPDATE_FOUND` message crossed the thread boundary).

`Tray.ShowMenu` always emits a header line at the very top (`IDM_HOMEPAGE = 4010`, `MF_STRING | MF_DEFAULT`, separator below). The label has two modes:

- **No update pending**: `KoEnVue v{DefaultConfig.AppVersion} — GitHub` — click opens the repo root via `OpenHomepage()` (URL composed from `DefaultConfig.UpdateRepoOwner` / `UpdateRepoName` compile-time constants, no prefix check needed).
- **Update pending** (`_pendingUpdate is not null`): `KoEnVue v{cur} → {newTag} — {I18n.MenuDownload}` — click opens the release page via `OpenUpdatePage()` (uses `info.HtmlUrl` from GitHub API, validated against `https://github.com/{owner}/{name}/` prefix to defend against scheme injection through MITM/account-compromise tampering).

`MF_DEFAULT` (only one allowed per popup) makes the system render this entry in bold, giving "menu header" structural emphasis without owner-draw. The separator below it visually separates the header from the rest of the menu. The `_pendingUpdate.Version` field carries the GitHub release `tag_name` directly (e.g., `"v1.0.1"`), so the label uses `→ {tag}` (not `→ v{tag}`) to avoid double-`v`.

Both `OpenHomepage` and `OpenUpdatePage` call `Shell32.ShellExecuteW(0, "open", url, null, null, SW_SHOWNORMAL)`. Return ≤ 32 is logged as `Logger.Warning` (per `ShellExecuteW` docs, ≤ 32 means launch failure).

### Why no balloon/toast/tooltip prefix

Three notification surfaces were considered:

1. **Balloon (`NIIF_INFO`)** — rejected as too intrusive for a passive indicator app
2. **Windows 10+ Toast** — requires a registered `AppUserModelID` and a shortcut in the Start menu, which conflicts with the portable single-exe distribution model
3. **Tooltip prefix** ("⚡ Update available — 한글 모드") — rejected as too subtle; clutters the hover hint without being discoverable

The tray menu item is discoverable (user sees it when they right-click to exit or change settings) without being intrusive.

### Config toggle

`AppConfig.UpdateCheckEnabled : bool = true` lives in the 「일반」 section next to `LogMaxSizeMb`. Not exposed in the tray menu (low-frequency toggle) — users who want to disable it use that section's 「부팅 시 업데이트 확인」 checkbox ([SettingsDialog.Fields.cs](../App/UI/Dialogs/SettingsDialog.Fields.cs)) or edit `koenvue_config.json` directly.

### End-to-end validation

Against v0.8.9.0 release (2026-04-14), both branches were exercised:

- **"no update"**: `AppVersion = 0.8.9.0` matches release tag, UpdateChecker fires on boot, HTTP 200 + JSON in 47 ms round-trip, `IsNewer` returns false, `Logger.Debug("UpdateChecker: current=0.8.9.0 latest=v0.8.9.0 (no update)")`, tray menu stays unchanged
- **"new version found"**: `AppVersion` temporarily patched to `0.8.8.0`, same run logs `Logger.Info("UpdateChecker: new version available — current=0.8.8.0 latest=v0.8.9.0")`, `_pendingUpdate` populated, `PostMessageW(WM_APP_UPDATE_FOUND)` dispatched, tray menu shows the update item, clicking opens the GitHub release page in the default browser via `ShellExecuteW`

Every link in the chain (`WinHttpSetTimeouts` inheritance, `SafeWinHttpHandle` RAII, JSON source gen, `NormalizeVersion` `v` prefix handling, 4-part `Version.TryParse`, volatile `_pendingUpdate` cross-thread hop, tray menu header label switch, `ShellExecuteW` browser launch) confirmed operational.

### Header label race window (acknowledged, unmitigated)

While the tray popup is showing, `TrackPopupMenu` runs an internal message pump — `WM_APP_UPDATE_FOUND` can arrive mid-display, flipping `_pendingUpdate` from null to non-null. The label is already drawn (won't change visually), but the click handler reads `_pendingUpdate` at click time and dispatches based on the *current* value. Result: user clicked the "GitHub" label expecting `OpenHomepage`, gets `OpenUpdatePage`. UpdateChecker fires only once at boot, so the window is sub-second on cold launch only — practical probability ~0. Capturing a snapshot at menu-build time (e.g., into `MENUITEMINFO.dwItemData`) would close it but adds GCHandle / pinned-string lifetime concerns under NativeAOT for a near-zero-probability outcome that still ends at a legitimate GitHub URL. Decision: accept.

---

## Multi-instance and tray recovery

### Mutex ordering — why acquire before cleanup

`Program.MainImpl` 초기화 순서에서 `TryAcquireMutex` 가 `CleanupPreviousTrayIcon` 보다 **먼저** 실행되어야 한다. 두 함수 모두 `DefaultConfig.AppGuid` 와 연관된 상태(Mutex 이름, 트레이 아이콘 GUID)에 작용하므로 순서가 역전되면 두 번째 인스턴스가 이미 실행 중인 정상 인스턴스의 트레이 아이콘을 `NIM_DELETE` 로 지워버린 뒤 Mutex 실패로 종료하는 부작용이 발생한다.

Mutex 획득 성공은 "이전 인스턴스가 존재하지 않는다" 는 보장이므로(크래시 시 OS 가 Mutex 를 자동 해제), 이 조건 하에서만 Cleanup 이 안전하게 "이전 크래시의 유령 아이콘을 정리" 한다는 의미를 가진다.

### Self-relaunch race blocking — KOENVUE_RELAUNCH_PARENT_PID + WaitForExit

PR-15 의 부팅 시점 self-elevation 경로는 "원본이 mutex 안 잡은 상태에서 자식 spawn → 자식이 깨끗하게 createdNew=true" 흐름이라 race 0. 하지만 **트레이 메뉴 "관리자 권한으로 실행" 토글 재시작 경로** ([`Tray.cs`](../App/UI/Tray.cs) `IDM_ADMIN_ELEVATION` YES 분기) 는 원본이 mutex + trayicon GUID + WTS notification + IME hook + log file lock 등 모든 리소스를 보유한 정상 실행 상태에서 자식을 spawn 한다. 원본의 `OnProcessExit` cleanup 시퀀스 (PR-19 step 0~7) 가 `_mutex?.Dispose()` 까지 수백 ms 소요되어 자식이 그 사이 mutex `createdNew=false` + 부가 리소스 race 에 빠진다 — `Logger.Initialize` 도달 전 종료라 `koenvue.log` 의 starting 라인이 없고 `koenvue_diagnostics.txt` 만 남는 진단 패턴. (~v1.0.0.0 에서는 이 파일이 `koenvue_crash.txt` 였다 — 크래시 전용이라는 오해를 없애려고 개명했다. 과거 세션 기록·dev-notes 의 옛 이름은 당시 실제 파일명이라 그대로 둔다.)

fix (PR-15 후속, 2026-05-28) — **자식이 mutex 시도 전 부모 종료를 명시 wait** 하는 환경변수 패턴:

- `KOENVUE_RELAUNCH_PARENT_PID=<PID>` — `ShellExecuteW` 의 환경변수 상속을 이용해 자식 (또는 손자) 에 부모 PID 전달. `KOENVUE_ELEVATED` 와 동일 명명 prefix
- [`Program.MainImpl`](../Program.cs) 의 step 0b-1 (`Settings.Load` 직후, `TryRelaunchAsAdmin` 직전) 에서 `AdminElevation.WaitForRelaunchParentIfAny()` 호출 — 환경변수에 PID 있으면 `Process.GetProcessById(N).WaitForExit(5000)` + 환경변수 클리어. 정상 부팅 (환경변수 없음) 에는 첫 줄에서 noop
- 호출 site 3 곳:
  - `Tray.HandleMenuCommand` `IDM_ADMIN_ELEVATION` YES 분기의 `ClearReentryGuard` 직후 + `UriLauncher.Open` 직전 → `AdminElevation.SetRelaunchParentPidForTrayRestart()`
  - `AdminElevation.TryRelaunchAsAdmin` 의 `ShellExecuteW("runas")` 직전 → 환경변수 재설정 (손자 generation 에도 정확한 부모 PID = 자식 PID 전달)
  - `Program.MainImpl` step 0b-1 → `WaitForRelaunchParentIfAny` consume

catch narrowing 4 타입 (`ArgumentException or InvalidOperationException or Win32Exception or SystemException`) — `Process.GetProcessById` / `WaitForExit` 의 가능 예외 흡수, 모두 "wait 불가, 진행" 동일 처리. PID 재사용 paranoid (부모 종료 후 OS 가 같은 PID 재할당 → `GetProcessById` 가 새 프로세스 wait) 와 부모 hang 두 케이스는 5초 timeout 으로 영구 hang 회피 — race window 0 에 매우 가깝지만 절대 0 보장은 timeout 무한 대기만 가능하므로 정직하게 timeout + Log 명시.

본 패턴이 차단하는 race 5종 (mutex / trayicon GUID NIM_ADD/DELETE / WTS notification / IME hook 중복 등록 / log file sharing violation) 은 모두 부모 프로세스 객체가 살아있는 한 OS 가 핸들/리소스 ownership 을 유지하기 때문에, **부모 종료 wait 한 메커니즘이 모두를 한 번에 해결**. Option A (원본 spawn 직전 명시 `_mutex?.Dispose()`) 는 mutex 외 race 미해결, Option C (Mutex Wait + Retry) 는 KoEnVue 의 단일 인스턴스 정책과 충돌 — Option B (본 패턴) 가 최적. 자세한 시계열 진단 + 가설 비교 + 검증 매트릭스: [dev-notes/2026-05-28-pr-15-relaunch-race.md](dev-notes/2026-05-28-pr-15-relaunch-race.md).

### Admin elevation toggle — 4-case 분기 매트릭스 (PR-15 후속 fix #2)

위 self-relaunch race 차단이 자식 spawn 자체의 race 를 차단한 다음 단계 — **`IDM_ADMIN_ELEVATION` 토글의 4 출발/도착 케이스가 각자 다른 동작** 을 가지며 그 중 한 케이스 (admin → 일반 권한 down-grade) 는 Windows token 모델 한계로 자동 spawn 자체가 불가하다. [`Shell32.ShellExecuteW("open")`](../App/UI/Tray.cs) 가 부모 토큰을 상속하므로 admin 부모는 일반 권한 자식을 spawn 할 수 없음 — 권한 강등은 사용자 동의 없이 발생할 수 없다는 OS 보안 정책 (UAC 는 반대 방향 medium → high 전용).

[`Tray.HandleMenuCommand`](../App/UI/Tray.cs) 의 `IDM_ADMIN_ELEVATION` 핸들러는 `updateConfig(newAdminConfig)` + `StartupTaskManager.ReregisterIfAdminChanged(newAdminConfig)` 직후 4-case 분기:

| # | 출발 | 도착 | `newAdminConfig.AdminElevation` | `AdminElevation.IsCurrentProcessElevated()` | `isDowngrade` | 동작 |
|---|------|------|---|---|---|------|
| 1 | 일반 | admin | `true` | `false` | `false` | YESNO → YES 시 spawn → 자식이 PR-15 self-check 로 UAC 1회 (기존 흐름) |
| 2 | 일반 | 일반 | `false` | `false` | `false` | YESNO → YES 시 spawn → 자식이 일반 권한 (기존 흐름, 일반 부모 토큰 상속) |
| 3 | admin | admin | `true` | `true` | `false` | YESNO → YES 시 spawn → 자식이 admin 토큰 상속 (기존 흐름, 의도 일치) |
| 4 | admin | 일반 | `false` | `true` | **`true`** | **MB_OK 안내만 + 자동 spawn 안 함** (신규) — 사용자 트레이 "종료" + 수동 재실행 필요 |

case 4 만 신규 분기 (`isDowngrade = !newAdminConfig.AdminElevation && AdminElevation.IsCurrentProcessElevated()` → `true` 면 `User32.MessageBoxW(I18n.AdminElevationDowngradeNotice, Win32Constants.MB_OK) + break`). case 1/2/3 의 기존 자동 spawn 흐름 (`ClearReentryGuard` → `SetRelaunchParentPidForTrayRestart` → `UriLauncher.Open` → `PostMessageW(WM_CLOSE)`) 은 한 줄도 변경 안 됨.

**보완 동작**: 분기 직전 이미 `updateConfig` + `StartupTaskManager.ReregisterIfAdminChanged` 가 실행됨 — koenvue_config.json 의 `admin_elevation: false` 즉시 저장 + schtasks `<RunLevel>LeastPrivilege</RunLevel>` 재등록. case 4 의 사용자 수동 종료/재실행은 **"지금 즉시 적용" 만의 비용** — 다음 부팅부터는 schtasks 가 무조건 일반 권한으로 자동 시작.

**메시지 액션 단어 일관성**: `I18n.AdminElevationDowngradeNotice` 의 한국어 '종료' / 영어 'Exit' 단어가 `I18n.MenuExit` 라벨과 정확 일치해야 한다 — 사용자가 안내 메시지의 "트레이 메뉴의 '종료'" 를 읽고 트레이 메뉴를 열었을 때 정확히 동일 단어를 찾을 수 있게. 메시지 안 액션 단어 ↔ 메뉴 라벨 일관성은 silent fail 정책 정신과 정합 (UI 마찰 silent 회피).

우회 후보 (Option A `SaferCreateLevel` + `CreateProcessAsUserW` / Option B explorer.exe COM 위임) 는 변경면 +200 LOC + 회귀 표면 다층이라 거부. 미래 진입 조건 + 4-case 매트릭스 + Option A/B/C 비교 + Windows token 모델 분석: [dev-notes/2026-05-28-pr-15-admin-downgrade.md](dev-notes/2026-05-28-pr-15-admin-downgrade.md) + [improvement-plan/PR-15-admin-elevation.md §7.2](improvement-plan/PR-15-admin-elevation.md).

### Admin elevation toggle — 4 case 통일 흐름 (PR-15 후속 fix #3, 2026-05-29)

위 fix #2 의 4-case 비대칭 (case 1/2/3 자동 spawn + case 4 안내 + `MB_YESNO`) 이 사용자 mental model 충돌 (메시지박스 표시 **전** 에 `updateConfig` + `ReregisterIfAdminChanged` 이미 disk 반영 완료 — Yes/No 컨벤션의 "취소" 직관과 불일치) + 한/영 배지 잔존 회귀 (MB_OK + `break` 흐름의 자연 결과 — `WM_CLOSE` 미발화 → `OnProcessExit` 미진입 → `Overlay.Dispose` 미실행) 동시 보고를 사용자 직접 제안 (4 case 단일 메시지 + `MB_OK` 단일 버튼 + 자동 종료) 으로 통합 해결.

[`Tray.HandleMenuCommand`](../App/UI/Tray.cs) 의 `IDM_ADMIN_ELEVATION` 핸들러는 fix #3 부터 **4 단계 단일 흐름** (~14 LOC):

```csharp
case IDM_ADMIN_ELEVATION:
{
    AppConfig newAdminConfig = config with { AdminElevation = !config.AdminElevation };
    updateConfig(newAdminConfig);                                  // ① config 즉시 저장 (mtime self-bump)
    ExitRequested = true;                                          // ①' 종료 표식 — ②③ 의 모달 대기 앞 (bug-hunt 2026-12-10)
    StartupTaskManager.ReregisterIfAdminChanged(newAdminConfig);   // ② schtasks RunLevel 즉시 재등록 (등록 안 됐으면 noop)
    ShowMessage(I18n.AdminElevationChangeNotice);                  // ③ 통일 안내 (단일 메시지 + 단일 OK 버튼)
    User32.PostMessageW(hwndMain, Win32Constants.WM_CLOSE,         // ④ 자동 종료 → OnProcessExit → Overlay.Dispose
        IntPtr.Zero, IntPtr.Zero);
}
break;
```

③ 의 안내는 fix #3 시점엔 `User32.MessageBoxW(hwndMain, …, "KoEnVue", MB_OK)` 직접 호출이었으나, 2026-06-03 (감사 DUP-6 합류) 에 같은 파일의 `ShowMessage(body)` 헬퍼 (`ModalDialogLoop.RunExternal(IntPtr.Zero, () => User32.MessageBoxW(_hwndMain, body, DefaultConfig.AppName, uType: MB_OK))`) 위임으로 교체 — 트레이 안내 MessageBox 의 나머지 3 경로 (`ShowPositionError`/`CleanupPositions` empty/위치 기록 empty) 와 **단일 경로로 통합**. 동작 불변 (같은 owner `_hwndMain`·타이틀 `DefaultConfig.AppName`·MB_OK 단일 버튼) — 유일한 델타인 `RunExternal` 가드는 박스 표시 중 감지 인디 jitter 억제일 뿐, 박스 닫힌 뒤 ④ 의 `WM_CLOSE` 자동 종료라 무해.

**첫 인자는 반드시 `IntPtr.Zero`(→ 센티넬 치환)다** — 2026-08-02 까지 `_hwndMain` 을 넘겼는데, 그러면 `RejectReentry` 가 그것을 진짜 다이얼로그로 오인해 **보이지 않는 0×0 메시지 창으로 포커스를 옮긴다**(센티넬이 존재하는 이유가 통째로 우회됨). `MessageBoxW` 자체의 owner 는 그대로 `_hwndMain` — 그건 모달 소유자 지정이라 별개다 (bug-hunt 2026-08-02 G10, invariant grep `RunExternal(_hwndMain` = 0). ④ 의 `WM_CLOSE` 는 `DefWindowProcW` 가 곧바로 `DestroyWindow` 를 수행하는 경로라 `OnProcessExit` **보다 먼저** `WM_DESTROY` 가 오고, 거기서 hwnd 필드를 Zero 로 내린다 (G5).

**①' 종료 표식은 ③ 의 안내 상자 앞이다 (bug-hunt 2026-12-10).** 종료는 ① 에서 이미 정해졌는데 표식이 없던 동안, 안내 상자(또는 ② 의 schtasks 대기)가 떠 있는 사이 안내대로 다시 실행하면 두 번째 인스턴스의 `WM_APP_ACTIVATE` 가 그 모달 루프에서 처리돼 「살아 있음」 을 받은 새 인스턴스가 끝났고, 이어 상자를 닫으면 이쪽도 끝나 **실행 중인 KoEnVue 가 0개**가 됐다. 이제 `WM_APP_ACTIVATE` 는 `Tray.ExitRequested` 면 0 을 돌려줘 새 인스턴스가 뮤텍스를 이어받는다([Second-instance activation signal](#second-instance-activation-signal)). 이어받기 대기는 `MutexHandoverTimeoutMs`(10초) 상한이라, 다시 실행한 뒤 안내 상자를 그보다 오래 띄워 두면 새 인스턴스는 기다리다 끝나고 상자를 닫으면 이쪽도 끝난다. 관리자 권한을 **끄는** 방향은 옛 인스턴스가 상승 권한이라 일반 권한 새 인스턴스가 뮤텍스를 열지 못해(`UnauthorizedAccessException`) 상자를 언제 닫든 새 인스턴스가 바로 끝난다(릴리즈 리뷰 2026-12-10). **감수** — 두 경계 모두 「상자를 닫기 전에 다시 실행」 해야 생기고, 안내 문구가 그 순서를 분명히 한다(「확인을 누르면 KoEnVue가 종료됩니다. 종료된 뒤 KoEnVue를 다시 실행해 주세요.」 — 2026-12-10 에 「종료합니다. 다시 실행해 주세요」 에서 바꿨다). 구조로 막으려면 옛 프로세스 종료까지 기다리거나 상자 전에 뮤텍스를 놓아야 하는데, 앞쪽은 권한 수준이 다른 프로세스 핸들 대기, 뒤쪽은 상자가 떠 있는 동안 두 인스턴스 공존을 들여온다.

자동 spawn 안 함 — Windows token 모델의 admin→일반 down-grade 한계를 사용자 수동 재실행으로 자연 회피. 사용자가 일반 권한 재실행 시 `config.AdminElevation=true` → [`AdminElevation.TryRelaunchAsAdmin`](../App/Bootstrap/AdminElevation.cs) 가 UAC 1회로 admin 자동 진입, `false` → 일반 권한 그대로. admin 환경 재실행은 토큰 상속 (KoEnVue 통제 외 — fix #2 §7.2 의 down-grade 한계 그대로 보존).

**책임 분담 명료화**:

| 메커니즘 | 책임 | 시점 | 비고 |
|---------|------|------|------|
| 트레이 토글 | **옵션 변경** (config 디스크 저장 + schtasks 재등록 + 종료) | 사용자가 트레이 메뉴 클릭 시 | fix #3 의 4 단계 단순 흐름 |
| 부팅 self-elevation ([`TryRelaunchAsAdmin`](../App/Bootstrap/AdminElevation.cs)) | **옵션 효력 발생** (`config.AdminElevation=true` + 일반 권한 부모 → UAC 1회 + admin 자식) | 사용자 일반 권한 재실행 시 mutex 획득 전 (step 0c) | PR-15 UIPI 우회 가치 자체 |

둘은 별개 책임 — 부팅 self-elevation 제거 시 PR-15 UIPI 우회 가치 (관리자 콘솔 한/영 표시) 자체 소멸. 트레이 토글 자동 spawn 제거 시 `TryRelaunchAsAdmin` 무가치 추론은 **부적절**.

**자연 제거된 메서드** (사용처 0):

- [`AdminElevation.ClearReentryGuard()`](../App/Bootstrap/AdminElevation.cs) — fix #2 의 트레이 YES 분기 직전 호출 site 였으나 fix #3 의 자동 spawn 폐기로 사용처 0
- [`AdminElevation.SetRelaunchParentPidForTrayRestart()`](../App/Bootstrap/AdminElevation.cs) — 동일 (fix #1 의 race 차단 패턴이 트레이 자동 spawn 흐름 한정 → fix #3 에서 흐름 자체 제거)

**유지 (인프라 가치)**:

- [`TryRelaunchAsAdmin`](../App/Bootstrap/AdminElevation.cs) — 부팅 시점 self-elevation (옵션 효력 발생)
- [`WaitForRelaunchParentIfAny`](../App/Bootstrap/AdminElevation.cs) — `TryRelaunchAsAdmin` 의 손자 generation 부모 wait (UAC 다이얼로그 통과 후 손자가 자식 종료를 명시 wait — race 차단)
- 환경변수 2종 (`KOENVUE_ELEVATED` 재진입 가드 + `KOENVUE_RELAUNCH_PARENT_PID` 부모 PID 전파) — 부팅 self-elevation 의 손자 generation race 차단 인프라

**I18n 키 정리**:

| 키 | 변경 | 비고 |
|---|------|------|
| `AdminElevationRestartPrompt` | **제거** (fix #3) | `MB_YESNO` "다음 실행부터 적용됩니다. 지금 재시작하시겠습니까?" — Yes/No mental model 충돌 |
| `AdminElevationDowngradeNotice` | **제거** (fix #3) | fix #2 의 case 4 안내 — 통일 흐름으로 흡수 |
| `AdminElevationChangeNotice` | **신규** (fix #3) / **단순화** (fix #4) / **순서 명시** (2026-12-10) | ko "관리자 권한 옵션이 변경되었습니다. 확인을 누르면 KoEnVue가 종료됩니다. 종료된 뒤 KoEnVue를 다시 실행해 주세요." / en "The admin elevation option has been changed. KoEnVue will exit when you click OK. Please launch KoEnVue again after it closes." (2026-12-10 전: "…변경되어 KoEnVue를 종료합니다. KoEnVue를 다시 실행해 주세요." — 상자를 닫기 전에 다시 실행하는 경로가 남아 순서를 문구에 밝혔다, [4 case 통일 흐름](#admin-elevation-toggle--4-case-통일-흐름-pr-15-후속-fix-3-2026-05-29) ①') (fix #3 시점 원본은 "관리자 권한 옵션은 다음 실행부터 적용됩니다." / "the change will apply from the next launch." — 사용자 종료 → 수동 재실행 흐름에서 "다음 실행" 시점 자명, redundant 제거) |

**트레이드오프 정직**: 일반→admin 케이스 (가장 흔한 use case) 의 자동 UAC spawn UX 가 약간 후퇴 — 기존 fix #2 까지는 `MB_YESNO` → YES → 자동 spawn → 자식이 UAC 1회 → 즉시 admin 인스턴스 시작. fix #3 부터는 사용자가 안내 OK → 자동 종료 → 사용자 수동 재실행 → UAC 1회. 단계 +1 의 마찰 비용. 분담 명료화 ("트레이 토글 = 옵션 변경" / "부팅 self-elevation = 옵션 효력 발생") 로 보상.

자세한 시계열 + 사용자 직접 제안 채택 근거 + 트레이드오프 정직 + 분담 명료화: [dev-notes/2026-05-29-pr-15-tray-toggle-unified.md](dev-notes/2026-05-29-pr-15-tray-toggle-unified.md) + [improvement-plan/PR-15-admin-elevation.md §7.3](improvement-plan/PR-15-admin-elevation.md).

### Admin elevation tray menu check — OR logic (PR-15 후속 fix #4, 2026-05-29)

위 fix #3 의 4 case 통일 흐름 박은 직후, 사용자 ultrathink 질문 — "관리자 권한으로 실행된 Total Commander 등에서 KoEnVue 를 실행할 경우, `admin_elevation` 옵션 값과 상관없이 '관리자 권한으로 실행' 항목에 체크가 되어 있어야 하지 않을까?" 가 fix #3 까지의 메뉴 체크 분기 (`config.AdminElevation ? MF_CHECKED : MF_UNCHECKED`) 에서 **case 2** (`config=false` + `IsCurrentProcessElevated()=true`) 의 시각 충돌을 정확히 식별. admin 환경 외부 spawn (admin Total Commander 가 KoEnVue.exe 실행 → admin 토큰 상속) 케이스에서 메뉴 체크는 OFF 인데 실 권한은 admin 인 상태.

[`Tray.Menu.ShowMenu`](../App/UI/Tray.Menu.cs) 의 `IDM_ADMIN_ELEVATION` 항목 체크 표시는 fix #4 부터 **OR 로직**:

```csharp
// 체크 표시 = config.AdminElevation OR IsCurrentProcessElevated() (PR-15 후속 fix #4, 2026-05-29).
bool isAdminEffective = config.AdminElevation || AdminElevation.IsCurrentProcessElevated();
uint adminElevationFlags = isAdminEffective ? Win32Constants.MF_CHECKED : Win32Constants.MF_UNCHECKED;
```

**4-case 매트릭스 (메뉴 체크)**:

| # | `config.AdminElevation` | `IsCurrentProcessElevated()` | fix #3 체크 | fix #4 체크 (OR) | 의미 |
|---|---|---|---|---|------|
| 1 | `false` | `false` | OFF | OFF | 일반 권한 + 옵션 OFF |
| 2 | **`false`** | **`true`** | **OFF (충돌)** | **ON ✓** | **admin 환경 외부 spawn — case 2 해결** |
| 3 | `true` | `false` | ON | ON | 일반 권한 + 옵션 ON (다음 실행 self-elevate) |
| 4 | `true` | `true` | ON | ON | admin 권한 + 옵션 ON |

case 2 만 fix #4 의 OR 로 동작 변경 — 다른 3 case 는 fix #3 와 동일. "현재 권한 OR 다음 실행 시 권한" 으로 정직한 시각 노출.

**토글 클릭 의미는 보존** — `IDM_ADMIN_ELEVATION` 분기 (fix #3 의 4 단계 단일 흐름) 는 한 줄도 변경 안 됨. 토글 클릭 = config 만 변경 (`updateConfig(config with { AdminElevation = !config.AdminElevation })`) + schtasks 재등록 + 안내 + `WM_CLOSE`. Windows token 모델 한계로 실 권한은 다음 부팅까지 영향 없음 — 클릭이 "지금 실 권한" 을 바꾸지 못함을 `MessageBoxW` 안내가 사용자 가이드.

**왜 다른 메뉴 항목은 OR 안 함**: Snap / Animation / Cursor halo 등 다른 메뉴 항목은 모두 `config.*` 직접 반영 — 외부 환경 영향 받는 항목이 0. admin 항목만 **부모 셸 토큰 상속** 이라는 외부 환경 영향을 받는 유일한 케이스라 OR 정당. fix #4 는 메뉴 빌더 한 곳만 OR — 다른 메뉴 빌더에 OR 패턴 확산하지 않음.

**호출처 변화**: `AdminElevation.IsCurrentProcessElevated()` 는 본 fix 이전까지 `Program.cs` (부팅 시점 분기) 단일 호출처. fix #4 부터 `App/UI/Tray.Menu.cs` (메뉴 빌더) 추가 — 2 호출처. fix #3 가 `Tray.cs` 에서 제거했던 `using KoEnVue.App.Bootstrap;` import 가 fix #4 에서 같은 partial class 의 다른 파일 `Tray.Menu.cs` 에 재추가.

**AOT 페이지 흡수**: AOT publish 사이즈 4,864,512 → 4,864,512 bytes (**±0 bytes**). 신규 호출 (`AdminElevation.IsCurrentProcessElevated` 메서드 호출 site 1) + doc comment 추가 IL 분량이 AOT 의 4 KB 페이지 경계 안에 흡수. 65/65 PASS, SHA256 `e7dfc79d93836d052d1e8f72aece1397998fd3771d55509b90275418f79a3dc1`.

자세한 시계열 + 토글 의미 보존 검증 + Windows token 모델 한계 정합 + AOT 페이지 흡수: [dev-notes/2026-05-29-pr-15-tray-menu-or-logic.md](dev-notes/2026-05-29-pr-15-tray-menu-or-logic.md) + [improvement-plan/PR-15-admin-elevation.md §7.4](improvement-plan/PR-15-admin-elevation.md).

### Admin elevation tray menu label — case 2 `Config = User` hint suffix (PR-15 후속 fix #5, 2026-05-29)

위 fix #4 의 OR 로직 박은 **직후** 사용자 추가 질문 — "관리자 권한 total commander 등에서 KoEnVue 실행 시 **설정값도 같이 알 수 있으면 제일 좋을 것 같아**". fix #4 의 OR 로 case 2 의 실 권한 시각 노출은 해결됐지만, 같은 case 의 **`config.AdminElevation` 값** (사용자 의도 = User) 은 여전히 invisible — 사용자가 admin Total Commander 에서 KoEnVue 실행 후 메뉴 체크가 ON 인 것만 보고 "옵션이 ON 인지 외부 환경 영향인지" 구분 불가.

[`Tray.Menu.ShowMenu`](../App/UI/Tray.Menu.cs) 의 `IDM_ADMIN_ELEVATION` 항목 라벨은 fix #5 부터 **case 2 한정 동적 분기**:

```csharp
// 라벨 hint (PR-15 후속 fix #5, 2026-05-29) — case 2 (config=false + IsElevated=true,
// admin 환경 외부 spawn) 전용 "(Config = User)" suffix 노출. fix #4 OR 의 visible 정합 +
// case 2 의 config 값 명시 = 사용자가 두 신호 (실 권한 + config 값) 모두 인지. case 1/3/4
// 는 기본 라벨 — case 1 일관 OFF / case 3 사용자 명시 토글 결과 / case 4 일관 ON.
bool isCurrentlyElevated = AdminElevation.IsCurrentProcessElevated();
bool isAdminEffective = config.AdminElevation || isCurrentlyElevated;
bool isExternalElevation = !config.AdminElevation && isCurrentlyElevated;  // case 2
string adminElevationLabel = isExternalElevation
    ? I18n.MenuAdminElevationExternal
    : I18n.MenuAdminElevation;
uint adminElevationFlags = isAdminEffective ? Win32Constants.MF_CHECKED : Win32Constants.MF_UNCHECKED;
```

**4-case 매트릭스 (fix #4 → fix #5 변화)**:

| # | `config.AdminElevation` | `IsCurrentProcessElevated()` | 체크 (fix #4 OR) | **라벨 (fix #5)** | 의미 |
|---|---|---|---|------|------|
| 1 | `false` | `false` | OFF | "관리자 권한으로 실행" | 일관 OFF |
| **2** | **`false`** | **`true`** | **ON ✓ (OR)** | **"관리자 권한으로 실행, Config = User"** | **외부 환경 영향 — 두 신호 모두 visible** |
| 3 | `true` | `false` | ON | "관리자 권한으로 실행" | 사용자 명시 토글 결과 |
| 4 | `true` | `true` | ON | "관리자 권한으로 실행" | 일관 ON |

case 2 만 라벨 분기 — case 1/3/4 = 기본 라벨 (사용자 명시 의도 케이스, noise 회피).

**자동 동기화 거절 (ultrathink)**: 옵션 A — case 2 진입 시 `config.AdminElevation` 자동 true 저장 — 시각 충돌 자동 해결 + disk 동기화. 시나리오 2/3 부작용으로 거절: (a) 일회성 admin 환경 사용자 시나리오 — `config` 자동 저장 → `StartupTaskManager.ReregisterIfAdminChanged` → schtasks `<RunLevel>HighestAvailable</RunLevel>` 재등록 → 다음 부팅마다 admin 자동 시작 = 사용자 명시 의도 0 의 부팅 환경 영구화, (b) 사용자 명시 토글 직후 외부 spawn 시나리오 — 직전 사용자 명시 의도 (`User`) 가 case 2 진입 한 번에 reset (`Admin`) = 의도 무시. 채택: 옵션 B (사용자 직접 제안) — 라벨 hint suffix 노출, 자동 동기화 0, 사용자 명시 의도 100% 존중.

**ko/en 영문 mix 정당성 (P2 정합)**:

- 메인 동사구 한국어 유지 ("관리자 권한으로 실행") — P2 정합
- suffix 영문 mix ("Config = User") 정당화: (a) IT 통용어 (Windows 표준 어휘 — 한국어 "설정값" / "사용자" 보다 짧음 + 변수명/값 직관 명시), (b) KoEnVue 의 주 사용자 (admin 콘솔 사용자) 친화 — 개발자/IT 사용자가 즉시 파악 가능, (c) 직설성 — "변수명 = 값" 형식 코드 직관, (d) 길이 trade-off 균형 — 한 줄 메뉴 라벨 부담 감소
- 사용자 직접 표현 ("관리자 권한으로 실행, Config = User") + 정정 (괄호 → 쉼표) 100% 존중

**fix #4 OR 로직 보존**: `isAdminEffective` 한 줄 변경 0 — 체크 표시는 두 신호 OR 그대로, 라벨만 case 2 hint 단독. `isCurrentlyElevated` 변수 분리로 한 우클릭 안에서 `IsCurrentProcessElevated()` 1회 호출 (두 분기 공유).

**AOT 페이지 경계 초과**: AOT publish 사이즈 4,864,512 → 4,865,024 bytes (**+512 bytes**, 페이지 흡수 없음). 신규 i18n 키 ko/en 문자열 (UTF-16 ~104 bytes) + enum + `_table` + public surface property + `Tray.Menu.cs` 분기 로직 (~30 bytes IL) 합이 AOT 4 KB 페이지 경계 초과 → +512 bytes 누적. fix #4 의 ±0 (페이지 흡수) → fix #5 의 +512 (페이지 경계 초과) 정직 보고. 65/65 PASS, SHA256 `417A877C66560F6861D6AA1408BD0CE1D2FC29B3F0B0D42FB1F509DB295C024F`.

자세한 시계열 (사용자 질문 → 자동 동기화 ultrathink 거절 → 사용자 직접 제안 → 라벨 표기 정정) + 시나리오 2/3 자동 동기화 부작용 정밀 박제 + ko/en 영문 mix 정당성 + 4-case 매트릭스 fix #4 → fix #5 변화 + 라벨 표기 정정 시계열: [dev-notes/2026-05-29-pr-15-tray-menu-config-hint.md](dev-notes/2026-05-29-pr-15-tray-menu-config-hint.md) + [improvement-plan/PR-15-admin-elevation.md §7.5](improvement-plan/PR-15-admin-elevation.md).

### Admin elevation MessageBoxW cleanup 트레일 (PR-15 후속 fix #2 cleanup, 2026-05-29)

[fix #2](#admin-elevation-toggle--4-case-분기-매트릭스-pr-15-후속-fix-2) (2026-05-28) 이 [`Win32Constants.MB_OK = 0x00000000`](../Core/Native/Win32Types.cs) const 도입 후 [`Tray.cs`](../App/UI/Tray.cs) 의 down-grade 안내 + [`AdminElevation.cs:ShowDeniedMessage`](../App/Bootstrap/AdminElevation.cs) 2 곳만 정리하고 App/UI 의 나머지 5 spot 이 positional `0` 인 채로 잔존하던 P3 부분 일관성을 **100% 회복**.

**변경 5 spot** (의미 변화 0, 마지막 positional `0` → `uType: Win32Constants.MB_OK`):

| # | 파일 | 호출 site | 분기 |
|---|------|---------|------|
| 1 | [`App/UI/Tray.cs:543`](../App/UI/Tray.cs) | `ShowPositionError` | `TrayPositionUnavailable` 안내 박스 |
| 2 | [`App/UI/Tray.cs:599`](../App/UI/Tray.cs) | `CleanupPositions` empty 분기 | `TrayPositionHistoryEmpty` 안내 박스 |
| 3 | [`App/UI/Dialogs/SettingsDialog.cs:337`](../App/UI/Dialogs/SettingsDialog.cs) | 필드 commit 에러 | 사용자 입력 invalid 안내 |
| 4 | [`App/UI/Dialogs/ScaleInputDialog.cs:177`](../App/UI/Dialogs/ScaleInputDialog.cs) | invalid input | 숫자 파싱 실패 박스 |
| 5 | [`App/UI/Dialogs/ScaleInputDialog.cs:187`](../App/UI/Dialogs/ScaleInputDialog.cs) | out of range | Min/Max 범위 초과 박스 |

`KoEnVue.Core.Native` import 이미 모든 파일에 있어 import 변경 0. 시리즈 카운트: fix #2 시점 2 (Tray.cs + AdminElevation.cs) → [fix #3](#admin-elevation-toggle--4-case-통일-흐름-pr-15-후속-fix-3-2026-05-29) 의 `AdminElevationChangeNotice` 1건 누적 6 → cleanup 5건 추가로 **7 통일** (Tray.cs ×3 + ScaleInputDialog.cs ×2 + SettingsDialog.cs ×1 + AdminElevation.cs ×1). App/UI 의 `MessageBoxW` 단일 OK 버튼 호출 site 100% named `Win32Constants.MB_OK` 패턴.

**신규 invariant grep** ([conventions.md](conventions.md) L73 추가) — 기존 `uType:\s*0\b` 가드는 named argument 만 잡기 때문에 positional 형태는 별도 가드:

```bash
git grep --untracked -nE "User32\.MessageBoxW\([^)]*,\s*0\s*\)" App/   # 0 매치 — positional uType=0 금지
```

dev-note 신규 불요 (5 LOC cleanup), [PR-15 design doc §7](improvement-plan/PR-15-admin-elevation.md) 도 변경 불요 — 본 단락이 단일 박제처. fix #1~#5 시계열은 그대로 보존 (역사 박제 무손실).

### Second-instance activation signal

`TryAcquireMutex` 실패 시 `NotifyExistingInstance` 가 호출된다. 메인 윈도우 클래스명(`"KoEnVueMain"`)으로 `User32.FindWindowW` 호출 → 기존 인스턴스의 HWND 를 얻고 `SendMessageTimeoutW(hwnd, WM_APP_ACTIVATE, …, SMTO_ABORTIFHUNG, 2000ms)`. 기존 인스턴스가 `AppMessages.ActivateAck`(1) 로 응답하면 두 번째 인스턴스는 종료한다.

**기존 인스턴스가 종료 중이면 이어받는다 (bug-hunt 2026-11-05).** 종전엔 `PostMessageW` 하고 무조건 종료했는데, Post 는 펌프하지 않는 창에도 성공한다. 옛 인스턴스가 끝나는 중이면(트레이 「관리자 권한」 토글은 사용자에게 재실행을 요구하는 경로라 재실행이 옛 인스턴스의 정리와 겹치기 쉽다) **실행 중인 인스턴스가 0개**가 됐다. 이제 (a) 창을 찾지 못했거나(WM_CLOSE 종료 경로는 메인 창이 먼저 파괴된다) (b) 응답이 없거나(시간 초과) (c) 0 이 돌아오면 — `RunMessageLoop` 가 끝나는 즉시 `_stopping = true` 가 서고 `WM_APP_ACTIVATE` 분기는 그때 0 을 돌려준다(STA 대기 중 sent 메시지가 디스패치되므로 `OnProcessExit` 보다 앞에서 세운다). 종료가 결정됐지만 루프가 아직 도는 구간 — `Tray.ExitRequested`(「종료」 메뉴, 「관리자 권한」 토글의 안내 상자 대기) — 도 0 이다 (bug-hunt 2026-12-10) — `WaitForMutexHandover` 가 뮤텍스를 최대 10초(`MutexHandoverTimeoutMs`) 기다렸다 이어받아 계속 기동한다(`AbandonedMutexException` 도 이어받음, `UnauthorizedAccessException` 이면 종료). 옛 인스턴스는 트레이 아이콘을 지운 뒤에야 뮤텍스를 놓으므로 아이콘이 겹치지 않는다.

**IL mismatch mutex (감사 M1)**: High IL 1st 인스턴스가 mutex 를 보유한 채 Medium 2nd 가 `Mutex` 생성자에 접근하면 `UnauthorizedAccessException` 이 난다 (`createdNew=false` 가 아니라 예외). [`Program.Bootstrap.TryAcquireMutex`](../Program.Bootstrap.cs) 가 이를 catch 해 `false` 반환 → 호출부가 동일하게 `NotifyExistingInstance()` 로 이어지게 한다 (소유권은 못 얻지만 기존 인스턴스 활성화 신호는 보냄).

기존 인스턴스의 WndProc 는 `WM_APP_ACTIVATE` (`WM_APP + 7`) 를 수신해 `HandleActivateRequest` 로 분기한다. 여기서 현재 포그라운드 앱 기준 좌표로 `Animation.TriggerShow` 를 호출해 인디케이터를 즉시 표시 — `DisplayMode` 와 `EventTriggers` 설정을 **무시**하고 강제 표시하는 이유는 사용자의 명시적인 재실행 행위에 대한 응답이기 때문.

메시지 전용 윈도우(HWND_MESSAGE parent) 가 아니라 일반 최상위 윈도우(데스크톱 parent + 화면 미표시)로 생성되므로 `FindWindowW` 가 정상 매칭한다. 탐색 실패(기존 창이 막 파괴 중이거나 클래스명이 달라진 경우)는 위 이어받기 경로로 간다(종전엔 조용히 무시하고 종료).

기존(1st) 인스턴스가 admin(High IL) 으로 떠 있고 2nd 인스턴스가 Medium IL 로 남는 경로(① `admin_elevation` self-relaunch 의 UAC 취소 → 일반 권한 계속 ② admin 환경 외부 spawn 인데 `config.AdminElevation=false` ③ 설정 변경 과도기)에서는, 2nd 의 `WM_APP_ACTIVATE` (당시 `PostMessageW`, 현 `SendMessageTimeoutW`) 가 UIPI(Medium → High) 로 차단돼 "이미 실행 중" 인디 즉시 표시 피드백이 소실된다. 이를 막기 위해 `Program.MainImpl` 은 메인 윈도우 생성 직후(8a-2) `User32.ChangeWindowMessageFilterEx(_hwndMain, AppMessages.WM_APP_ACTIVATE, MSGFLT_ALLOW, ...)` 로 이 메시지를 UIPI 화이트리스트에 등록한다(바로 아래 TaskbarCreated 와 동일 메커니즘). `WM_APP_ACTIVATE` 는 정적 상수라 `RegisterWindowMessageW` 불요. 동일 IL(일반 사용자) 끼리는 애초에 UIPI 차단이 없어 무해한 no-op (감사 ⑫, 2026-06-02).

### TaskbarCreated — shell restart recovery

셸(`explorer.exe`) 재시작 시 이전에 등록된 모든 트레이 아이콘 정보는 소실된다. Windows 는 이를 보완하기 위해 `"TaskbarCreated"` 라는 이름의 **등록된 윈도우 메시지**를 모든 최상위 창에 브로드캐스트한다. 셸 업데이트, 크래시, 수동 재시작(`taskkill /im explorer.exe` 등) 시나리오에서 모두 발생.

`Program.MainImpl` 은 메인 윈도우 생성 직후(8a) `User32.RegisterWindowMessageW("TaskbarCreated")` 로 메시지 ID 를 받아 `_taskbarCreatedMsgId` 필드에 저장하고, 곧바로 `User32.ChangeWindowMessageFilterEx(_hwndMain, _taskbarCreatedMsgId, MSGFLT_ALLOW, ...)` 로 이 메시지를 UIPI 화이트리스트에 등록한다 — `requireAdministrator`/self-elevation 으로 High IL 인 경우 Medium IL 인 explorer 의 `TaskbarCreated` 브로드캐스트가 UIPI 로 차단되므로, 필터 없이는 셸 재시작 복구 자체가 무력화된다(위 `WM_APP_ACTIVATE` 화이트리스트와 동일 메커니즘). 동적 ID 이므로 WndProc 의 `switch` 에 넣을 수 없어 switch 앞단의 if 분기로 비교한다:

```csharp
if (msg != 0 && msg == _taskbarCreatedMsgId && hwnd == _hwndMain)
{
    HandleTaskbarCreated();
    return IntPtr.Zero;
}
```

`hwnd == _hwndMain` 체크는 오버레이 창도 최상위라 같은 브로드캐스트를 받는 문제를 피하기 위함 — 메인 창에서만 한 번 처리한다.

**같은 필터를 모든 시스템 브로드캐스트에 적용한다 (bug-hunt 2026-11-04 확정 #2).** 세 창(메인·배지·커서 헤일로)이 `WndProcCore` 하나를 공유하고 셋 다 최상위 창이라, 시스템 브로드캐스트는 **창마다 한 번씩** 온다. 위 필터가 `TaskbarCreated` 에만 있어 `WM_SETTINGCHANGE` / `WM_THEMECHANGED` / `WM_DWMCOLORIZATIONCOLORCHANGED` 1회에 `HandleSettingChange` 가 3번(트레이 HICON 재생성·배지 재표시·헤일로 재적용 ×3) 돌았다. 이제 이 셋과 `WM_DISPLAYCHANGE`(`HandleDisplayChange`), `WM_POWERBROADCAST`(`PBT_APMRESUMESUSPEND` → `HandlePowerResume`) 도 `hwnd == _hwndMain` 일 때만 처리한다. **예외 둘**: `WM_DPICHANGED` 는 브로드캐스트가 아니라 모니터를 넘은 창에 오는 메시지라 **배지 창 사본만** 처리한다([DPI change handling](#dpi-change-handling-programhandledpichanged), 확정 #1). `WM_WTSSESSION_CHANGE` 는 `WTSRegisterSessionNotification(_hwndMain)` 으로 메인 창에만 등록돼 필터가 필요 없다.

**`WM_CLOSE` — 배지·헤일로 창은 무시 (확정 #4·#5).** 두 창은 앱이 직접 파괴한다(`OnProcessExit` · `DisableCursorOverlay`). 외부 도구가 보낸 `WM_CLOSE` 를 `DefWindowProcW` 에 넘기면 창만 죽고 엔진은 죽은 HWND·DC·DIB 를 쥔 채 남아 배지가 재시작 전까지 사라지고 GDI 가 샜다. `WndProcCore` 의 `WM_CLOSE` case 는 두 창이면 `IntPtr.Zero` 를 돌려주고, 메인 창이면 종전대로 `DefWindowProcW`(→ `DestroyWindow` → `WM_DESTROY` → `PostQuitMessage`) — 트레이 「관리자 권한」 토글의 종료 경로다.

`HandleTaskbarCreated` 는 `config.TrayEnabled` 확인 후 `Tray.Recreate(_lastImeState, _config)` 를 호출한다. `Recreate` 는 `Remove(TrayRemoveReason.Recreate)` (내부 상태 초기화, `NIM_DELETE` 는 셸 측 등록이 없으므로 실패해도 무해) → `Initialize` (`NotifyIconManager` 재생성 + `NIM_ADD` + `NIM_SETVERSION`) 순서로 아이콘을 복구한다. 셸 호출 구간 안에서 도착한 `TaskbarCreated` 는 즉시 실행하지 않고 보류한다 — 아래 [트레이 셸 호출 프로토콜](#트레이-셸-호출-프로토콜--단일-진입점-bug-hunt-3차-ab) 계약 4.

`Remove` 는 **종료 · 재생성 · `tray_enabled` 해제** 세 경로가 공유하므로 호출자가 `TrayRemoveReason` 으로 맥락을 명시한다(기본값 없음 — 새 호출부가 종료 문구를 조용히 물려받지 않도록). 로그가 이 값으로 갈린다: 문구는 `Tray icon removed (shutdown|recreate|tray disabled)`, `NIM_DELETE` 실패 심각도는 재생성만 `Logger.Debug` 이고 나머지 둘은 `Logger.Warning` 이다 — 위 "실패해도 무해" 가 바로 재생성 경로를 낮추는 근거다. 종전에는 셋이 종료 문구 하나를 공유해 **탐색기를 재시작할 때마다 `Failed to remove tray icon on shutdown` 이 찍혀 앱이 종료에 실패한 것처럼 읽혔다** (2026-08-03 B-2 후속).

`RegisterWindowMessageW` 등록 실패(매우 드묾) 시에는 `Logger.Warning` 만 남기고 복구 기능만 비활성화된다 — 앱 자체 동작엔 영향 없음.

---

## Misc

### Delegate GC prevention

Static field retention for P/Invoke callbacks (e.g., `_imeChangeCallback` in [ImeStatus.cs](../App/Detector/ImeStatus.cs)). Without the static reference, the GC would collect the delegate mid-flight and the Win32 call would `AccessViolation`.

### COM init ordering

`Main` 에 `[STAThread]` 를 붙여 CLR 이 메인 스레드를 STA 로 초기화하도록 위임한다 (NativeAOT 도 이 속성을 존중한다). CLR 이 `Main` 진입 전 `CoInitializeEx(COINIT_APARTMENTTHREADED)` 를 부르고 프로세스 종료 시 짝을 맞춰 `CoUninitialize` 도 수행하므로, 앱 코드에서는 별도의 명시적 초기화/해제 호출이 없다.

이전 구조는 `Ole32.CoInitializeEx` 를 앱이 직접 불렀는데, CLR 기본 설정(MTA)과 충돌해 `RPC_E_CHANGED_MODE`(0x80010106) 로 실패하고 VDM / WinEventHook 이 사일런트하게 degrade 되는 버그가 있었다. `[STAThread]` 로 CLR 이 먼저 STA 를 잡아주게 하면 이 경로 전체가 사라진다. 또한 `ProcessExit` 가 finalizer 스레드에서 돌아 `CoUninitialize` 를 메인 스레드 apartment 와 매칭되지 않은 곳에서 부르던 잠재 결함도 함께 제거됐다.

메인 스레드 STA 초기화가 보장된 직후 `SystemFilter.ShouldHide` 를 1회 호출해 static constructor 를 강제 실행하고 `IVirtualDesktopManager` COM 객체를 생성해둔다 — 이후 메인·감지 스레드 양쪽에서 안전하게 사용 가능.

### Overlay window class

Separately registered (shared WndProc with main window). `WM_DESTROY` guard checks `hwnd == _hwndMain` so app exit doesn't trigger when the overlay is destroyed.

### DWMWA constants location

`DWMWA_EXTENDED_FRAME_BOUNDS` and `DWMWA_CLOAKED` live in [Core/Native/Win32Types.cs](../Core/Native/Win32Types.cs) under the `Win32Constants` class rather than inside `Core/Native/Dwmapi.cs`. P4 mandates that all Win32 structs and constants are centralized in `Win32Types.cs` regardless of which DLL they belong to.

### `volatile` + `Action<AppConfig>` callback

`_config` is a `volatile` field, and `ref` cannot be used with volatile, so config updates use an `Action<AppConfig>` callback pattern instead of `ref AppConfig`.

cross-thread 접근하는 `Program.cs` 의 hwnd 3종 (`_hwndMain` / `_hwndOverlay` / `_hwndCursorOverlay`) 도 PR-18 5/5 부터 `volatile` 마킹 — 메인 스레드의 `CreateWindowExW` write 와 감지 스레드의 `PostMessageW` / `IsKoenvueWindow` read 사이의 비대칭 회복. x64 의 TSO (Total Store Order) + 단일 init-then-read 패턴 덕에 회귀 0 이지만, ARM64 weak memory model + NativeAOT codegen 조합의 silent no-op 회귀 (감지 스레드가 첫 폴링 tick 에서 stale `IntPtr.Zero` 읽고 `PostMessageW(0, ...)` silent fail) 방어. cost 0 (keyword 6 글자 × 3), evidence 부재의 방어적 패치 — 자세한 근거: [dev-notes/2026-05-28-pr-18-core-windowing.md](dev-notes/2026-05-28-pr-18-core-windowing.md).

### `OnProcessExit` cleanup sequence

`Program.Bootstrap.OnProcessExit`는 다음 순서로 리소스를 정리한다 (번호는 코드의 단계 주석과 같다):

- `_stopping = true` — 감지 스레드 종료 신호 (volatile). 번호 없는 첫 줄이며, 바로 뒤에 스레드 친화성 계측 로그가 붙는다(아래 「종료 시퀀스의 스레드 친화성」). 정상 종료에서는 `RunMessageLoop` 가 루프를 빠져나오는 즉시 이미 세운다(bug-hunt 2026-11-05) — 이후 대기 구간에서 두 번째 인스턴스의 `WM_APP_ACTIVATE` 에 "살아 있음" 으로 답하지 않도록([Second-instance activation signal](#second-instance-activation-signal)).
0. 감지 스레드 합류 (`Join(DetectionJoinTimeoutMs)`)
1. IME 훅 해제 (`ImeStatus.UnregisterHook`) — 멱등. `WM_CLOSE` 종료 경로는 `WM_DESTROY`(메인 창) 안에서 이미 풀었다: 훅 콜백은 `RegisterHook` 때 복사한 메인 창 핸들로 post 하는데 그 사본은 Zero 로 내려가지 않아, `WM_QUIT` 까지 남은 디스패치·단계 0 의 Join 펌프 동안 발화한 IME 이벤트가 파괴된(또는 재발급된) HWND 로 `WM_APP` 범위 메시지를 보냈다 — G5 의 필드 정리가 막는 것과 같은 결함 (bug-hunt 2026-12-10)
1a. 세션 알림 해제 (`UnregisterSessionNotification` → `WTSUnRegisterSessionNotification`) — `DestroyWindow` 전이어야 wtsapi32 내부 매핑이 정리된다. `_wtsRegistered` 표식으로 한 번만 — `WM_CLOSE` 종료 경로는 `WM_DESTROY` 안에서 이미 풀었다 (bug-hunt 2026-11-05, [Lock screen hiding](#lock-screen-hiding-wts-session-notification))
2. CAPS LOCK 폴링 타이머 명시적 해제 (`KillTimer`)
2a. 커서 헤일로 모션 폴링 타이머 해제 (활성 중일 때만 등록되어 있음)
3. 트레이 아이콘 제거 (`NIM_DELETE`) — **창 파괴보다 앞**이다. `Tray.Remove` 내부의 `StopAddRetryTimer` 가 `KillTimer(_hwndMain, …)` 를 부르므로 죽은 hwnd 에 Win32 호출이 나가면 안 된다
4. 애니메이션 + 렌더링 리소스 해제 (윈도우 파괴 전)
5. 오버레이 + 커서 헤일로 + 메인 윈도우 명시적 파괴 (`DestroyWindow`) + 핸들 필드 Zero
6. Mutex 해제 (`Dispose` only — `ReleaseMutex`는 소유 스레드에서만 가능)
7. 종료 로그 기록 + 로거 종료 (`Logger.Info` → `Logger.Shutdown`)

`_stopping = true` 와 단계 5 의 `DestroyWindow(_hwndMain)` 사이에는 **단계 0 — 감지 스레드 합류** 가 끼어 race window 를 좁힌다 (PR-19). `Program.cs` 의 `_detectionThread` field (`StartDetectionThread` 가 로컬 변수 대신 field 에 보관) 를 `_detectionThread?.Join(500)` 으로 합류시켜, `_stopping=true` 신호 후 한 폴링 주기 (50ms) 안에 자발 종료하는 감지 스레드가 step 5 이전에 끝나도록 강제한다. 감지 스레드는 `IsBackground = true` 라 OS 가 프로세스 종료 시 강제 회수하지만, 그 사이 `DestroyWindow(_hwndMain)` 과 감지 스레드의 `PostMessageW(_hwndMain, WM_UPDATE_INDICATOR, ...)` 가 겹치면 `GetLastWin32Error = 1400 (ERROR_INVALID_WINDOW_HANDLE)` marshal race 가 발생할 수 있다. 500 ms 타임아웃은 stuck 스레드가 메인 종료를 영구 블록하지 않게 하는 상한 — IsBackground 안전망과 명시 합류의 절충.

COM 해제는 `[STAThread]` 기반으로 CLR 이 메인 스레드 종료 시 자동 수행하므로 `ProcessExit` 에서는 건드리지 않는다. **결론은 그대로지만 근거는 바뀌었다** — 종전 주석은 "`ProcessExit` 는 finalizer 스레드에서 돌아 메인 스레드 apartment 와 매칭되지 않는다" 를 이유로 들었는데, 그 전제가 2026-08-02 실측으로 **반증됐다**(핸들러는 메인 스레드에서 돈다). 부르지 않는 이유는 "매칭이 안 되니 소용없다" 가 아니라 **CLR 이 이미 하므로 불필요**하다는 것이다. 아래 **「종료 시퀀스의 스레드 친화성 — 확정」** 절 참조 (bug-hunt 2026-08-02 G18).

**단계 5 는 hwnd 필드의 유일한 리셋 지점이 아니다** — `Program.WndProcCore` 의 `WM_DESTROY` 도 파괴된 창을 판별해 해당 필드만 Zero 로 내린다(세 창이 같은 WndProc 을 공유한다). 트레이 「관리자 권한」 토글의 `PostMessageW(hwndMain, WM_CLOSE)` 처럼 창이 `OnProcessExit` 보다 **먼저** 죽는 정상 경로가 있기 때문이다. 이 단계에 도달했을 때 이미 Zero 면 `DestroyWindowLogged` 가 건너뛰므로 이중 파괴도 함께 막힌다 (bug-hunt 2026-08-02 G5).

`Logger.Shutdown`은 반드시 마지막에 호출하여 이전 단계의 로그가 모두 기록되도록 보장한다. 타이머 해제와 윈도우 파괴는 리소스 해제(5단계) 이후에 수행하여 타이머 콜백이 해제된 리소스를 참조하는 것을 방지한다.

`ProcessExit` 미발화 경로 (FailFast / Access Violation Exception 등 비정상 종료) 에서는 `Program.cs` 의 `AppDomain.CurrentDomain.UnhandledException` 핸들러가 `Logger.Shutdown` 전에 `CleanupPreviousTrayIcon()` 을 best-effort 호출해 트레이 좀비 아이콘을 줄인다 (PR-19). `Logger.Shutdown` **뒤에 한 번 더** 부른다 (bug-hunt 2026-11-05) — Shutdown 이 최대 수 초 블록하는 동안 메인 스레드는 메시지를 처리하므로 그 사이 TaskbarCreated 재등록·NIM_ADD 재시도·`tray_enabled` 리로드가 아이콘을 다시 등록할 수 있다(NIF_GUID 라 두 번 불러도 무해). 핸들러가 실패해도 다음 부팅의 `CleanupPreviousTrayIcon` 자기치유 (mutex 획득 직후 step 2) 가 안전망 — 즉시 재실행 시 셸 알림 영역의 좀비 잔류 시간만 좁히는 보조 차단.

### Logger 재초기화 — 세대 토큰 + writer 락 (AUDIT-2026-07-30 §C, 2026-08-01)

`Logger.Initialize` 는 로그 설정(`log_to_file` / `log_file_path` / `log_max_size_mb`)이 바뀔 때마다 drain 스레드를 껐다 켠다. 이전 구조의 종료 신호는 `volatile bool _shutdownRequested` 였는데, 여기에 **되살아나는 경로**가 있었다.

1. `StopDrainThread` 의 `Join(3000)` 이 타임아웃해도 그대로 진행한다 — 회전 구간의 `File.Move`/`File.Delete` 가 AV 스캔·네트워크 경로·tail 뷰어에 막히면 3초를 넘긴다.
2. 이어지는 `Initialize` 가 `_shutdownRequested = false` 로 되돌리면, 살아남은 좀비의 `while (!_shutdownRequested)` 가 **다시 참**이 되어 영구 부활하고 두 번째 drain 스레드가 더해진다.
3. 두 스레드가 같은 `StreamWriter` 를 동시에 쓰고, 메인의 `FlushQueue` + `Dispose` 와도 겹친다. `StreamWriter` 는 스레드 안전하지 않으며 `ObjectDisposedException` 은 `catch (IOException or UnauthorizedAccessException)` **필터 밖**이라 백그라운드 스레드를 뚫고 나가 **프로세스를 종료**한다.
4. `_filePath` 와 `_fileWriter` 가 한 쌍으로 갱신되지 않아 "옛 writer + 새 `_filePath`" 조합이 성립하고, 그 상태의 회전이 **방금 만든 새 로그를 `.old` 로 밀어버린다**(torn pair).

수정은 두 가지다.

- **세대 토큰** — `_shutdownRequested` 를 `int _generation` 으로 대체. `StopDrainThread` 가 `Interlocked.Increment` 하고, 각 drain 스레드는 시작 시 받은 세대가 현재 값과 같은 동안만 돈다. **단조 증가라 좀비가 되살릴 수단이 없다**는 것이 핵심 — 플래그를 어떻게 되돌려도 지나간 세대는 돌아오지 않는다.
- **`_writerLock`** — `_fileWriter`·`_filePath`·`_maxSizeBytes` 를 한 묶음으로 보호하고, 쓰기·회전·Dispose 를 모두 이 락 아래로 넣어 torn pair 와 동시 Dispose 를 동시에 닫는다. `FlushQueue(generation)` 가 락 안에서 세대를 확인하므로 좀비는 진입 즉시 되돌아간다.

`StopDrainThread` 는 Join 타임아웃 후 `Monitor.TryEnter(_writerLock, 1000ms)` 로 상한을 두고, **획득하지 못하면 Dispose 를 포기하고 참조만 끊는다.** 여기서 강제로 Dispose 하면 좀비의 다음 `WriteLine` 이 위 3번 경로를 그대로 재현하기 때문이다 — 남은 핸들은 `SafeHandle` 파이널라이저가 회수한다. 회귀 가드는 `LoggerReinitTests`(세대 단조성 + 재초기화 라운드트립이 옳은 파일에 기록되는지). Join 타임아웃 자체는 3초 이상 걸리는 파일 잠금이 필요해 단위 테스트로 만들 수 없으므로, 테스트는 부활을 **구조적으로 불가능하게 만든 세대의 단조성**을 고정하는 방식이다.

### Logger 라우팅 상태 + lifecycle 락 (bug-hunt 2026-08-02 G1·G2·G3)

위 세대 토큰 수정이 닫지 않은 축이 셋 더 있었다. 전부 `_drainThread` 필드 하나에 **역할이 두 개** 얹혀 있던 데서 나왔다 — Join 대상 참조이면서 동시에 로그 라우팅 스위치였다.

**G1 — 파일 로깅 OFF 가 "드롭" 이 아니라 "무한 보류"였다.** `EnqueueToFile` 의 `_drainThread is null` 은 서로 다른 세 상황을 뭉친다: (a) 아직 `Initialize` 전, (b) 사용자가 `log_to_file` 을 껐다, (c) 초기화에 실패했다(writer 락 타임아웃 · `StreamWriter` 생성 실패). 버퍼링이 맞는 건 (a) 뿐인데 셋 다 `_preInitBuffer` 로 흘렀고, 그 버퍼를 비우는 곳은 `Initialize` 성공 끝의 `FlushPreInitBuffer` 하나다. 결과적으로 파일 로깅을 끄면 프로세스 수명 내내 최대 1만 개 문자열이 상주하고, 상한 도달 후에는 로그 호출마다 축출 루프가 도는 트레드밀이 됐다 — 감지 루프가 80ms 주기라 `log_level: debug` 조합에서 수십 초면 닿는다. 다시 켜는 순간에는 몇 시간 묵은 줄이 한꺼번에 쏟아져 파일 타임스탬프가 거꾸로 뛰었다.

→ 라우팅을 `FileLogRoute { PreInit, Queue, Drop }` enum 으로 명시하고 `_drainThread` 에서 그 역할을 떼어냈다. (b)(c) 는 `Drop` 이라 큐에 넣지 않는다 — `Trace` 출력은 그대로 나가므로 디버거에서는 여전히 보인다.

**G2 — 라우팅 필드가 non-volatile 이었다.** 모든 스레드가 로그 호출마다 읽고 메인이 락 밖에서 쓰는 필드인데, 같은 파일의 `_generation` 은 이미 `Interlocked`/`Volatile` 로 다루면서 이것만 평범한 참조였다. 새 `_route` 는 `volatile` 이고, `EnqueueToFile` 은 **한 번만 읽어 로컬에 담는다** — 판정과 동작이 서로 다른 상태를 보면 안 되기 때문이다. `_drainThread` 자체도 `Volatile.Write` / `Interlocked.Exchange` 로만 접근한다(후자는 `StopDrainThread` 의 read-then-clear 를 원자화해, 두 경로가 겹쳐도 Join 대상을 정확히 한 번만 집게 한다).

**G3 — 크래시 핸들러가 임의 스레드에서 `Shutdown` 을 부른다.** `AppDomain.UnhandledException` 은 **예외를 던진 스레드 위에서** 실행되므로 감지 / LogDrain / UpdateChecker / StartupPathSync 어느 쪽이든 될 수 있다. 세 갈래 결함이 있었다.

- **자기-Join** — 예외가 LogDrain 스레드에서 났으면 `thread == Thread.CurrentThread` 라 `Join(3000)` 이 3초를 통째로 버리고 반드시 실패한다. → 같으면 Join 을 건너뛰고 흔적만 남긴다.
- **락 재진입** — 그 스레드가 `_writerLock` 을 쥔 채 죽었다면 `Monitor` 는 재진입 가능이라 `TryEnter` 가 즉시 성공하고, **방금 예외를 던진 `FlushQueueLocked` 를 그대로 다시 실행한다.** 같은 예외가 재발하면 잔여 flush 도 breadcrumb 도 남지 않는다 — "`_writerLock` 은 메인 Dispose 와 절대 안 겹친다" 는 보장이 동일 스레드 크래시 경로에서는 성립하지 않는다. → `Monitor.IsEntered` 로 감지해 flush 를 건너뛴다.
- **`Initialize` 와의 경합** — 메인이 새 스레드를 대입한 직후 `Start` 하기 전에 크래시 핸들러가 끼어들면 세대가 먼저 올라가, 방금 뜬 스레드가 자기 세대 검사에 걸려 한 줄도 쓰지 못하고 끝난다. → `_lifecycleLock` 으로 `Initialize` 와 `Shutdown` 을 직렬화. `_writerLock` 과 역할이 다르며(이쪽은 필드 **전이**를 보호), 획득 순서는 항상 `_lifecycleLock` → `_writerLock` 이다. drain 스레드는 `_writerLock` 만 쓰므로 역순 경로가 없어 데드락이 성립하지 않는다. 크래시 핸들러가 무한정 막히지 않도록 양쪽 다 `TryEnter` + 1초 상한이다.

회귀 가드는 `LoggerReinitTests` 3종(꺼진 동안의 로그가 파일에 새지 않는가 · 꺼진 동안 버퍼가 자라지 않는가 · 초기화 실패 시에도 자라지 않는가). **G2·G3 는 스레드 타이밍 의존이라 결정적 단위 테스트를 만들 수 없다** — 크래시 핸들러를 drain 스레드 위에서 재현하려면 그 스레드가 락을 쥔 채 예외를 던지도록 만들어야 한다. 대신 [conventions.md](conventions.md) 의 invariant grep 이 라우팅 판정이 스레드 필드로 되돌아가는 회귀를 잡는다.

**판정과 적재 사이의 전이 (bug-hunt 2026-11-05).** G2 의 "한 번만 읽어 로컬에 담는다" 는 판정의 일관성만 지킨다 — 판정과 적재는 여전히 원자적이지 않고, 전이 쪽도 "`_route` 대입 → 옛 버퍼 배수" 두 단계다. 그 사이에 선점된 스레드의 줄이 **이미 비운** 버퍼에 들어가 소비자 없이 갇혔고, 다음 재초기화·종료 때 옛 타임스탬프로 로그 끝에 순서가 뒤바뀐 채 쓰이거나 파일 로깅을 끈 뒤에도 종료 때 파일에 쓰였다. 이제 `EnqueueToFile` 은 적재 **뒤** `_route` 를 다시 읽어 바뀌었으면 `ReconcileAfterRouteChange` 로 넘긴다 — Queue 면 pre-Init 버퍼를 큐로 배수, Drop 이면 두 버퍼를 비움, PreInit(재초기화 중)이면 뒤이은 `Initialize` 에 맡김. 전이가 "대입 뒤 배수" 순서라, 여기서 대입을 보지 못했다면 그 배수가 이 줄을 담는다. 배수가 멈춘 뒤 남은 줄을 세는 정리 단계도 `_preInitBuffer` 뿐 아니라 `_logQueue` 까지 비운다.

### 창 lifecycle / 모달 계약 (bug-hunt 2026-08-02 G5·G10·G16·G17)

네 결함의 공통 성질은 **예외 상황이 아니라 정상 조작이 타는 경로에 가드가 없었다**는 것이다.

**보이지 않는 소유자에게 포커스를 주면 안 된다 (G10).** `_hwndMain` 은 `CreateWindowExW(0, MainClassName, …, 0, 0,0,0,0)` 로 만든 **0×0 · 스타일 0 · 비가시** 메시지 전용 창이다. `SetForegroundWindow` 는 그런 창에도 성공하는데(트레이 메뉴가 의존하는 Q135788 트릭과 같다), 그 결과 포그라운드가 자기 프로세스의 보이지 않는 창이 된다. 그러면 `DetectionService.ProcessDetectionTick` 의 self-HWND 가드(`hwndForeground == host.GetHwndMain() → return` — 2026-11-05 부터는 `HandleOwnMainForeground` 가 Pointer 축과 `LastFiltered` 래치만 처리하고 돌아간다)에 **매 틱** 걸려 표시 경로로는 아무것도 post 하지 않고, 모달 게이트가 이미 배지를 숨겨 둔 상태(`LastFiltered = true`)라 사용자가 다른 창을 직접 클릭할 때까지 배지가 돌아오지 않는다. 그래서 `ModalDialogLoop` 의 두 복원 지점(`Run` 의 finally, `RejectReentry`)에 `IsWindowVisible` 가드를 둔다 — 가시 소유자면 종전대로 복원한다(그쪽이 모달의 정석이고 Core 는 재사용 컴포넌트다).

같은 뿌리의 두 번째 경로가 `Tray.ShowMessage` 였다. `ExternalModalSentinel` 은 "외부 모달(`MessageBoxW`)은 진짜 창이 없으니 포커스 복원 대상에서 뺀다" 는 계약을 위해 존재하는데, `RunExternal(_hwndMain, …)` 로 실제 핸들을 넘기면 그 배제 조건이 통째로 우회된다. 이제 `IntPtr.Zero` 를 넘겨 센티넬로 치환시킨다 — `MessageBoxW` **자체의 소유자**는 그대로 `_hwndMain` 이다(그건 모달 소유자 지정이라 별개다).

**소유자 하나만 막는 것으로는 부족하다 (G16).** `EnableWindow(owner, false)` 는 소유자를 갖지 않는 별도 최상위 창에 미치지 않는다. 배지(`WS_EX_TOPMOST`, `hWndParent = NULL`)가 그런 창이라 다이얼로그가 떠 있는 동안에도 드래그되고, `WM_NCLBUTTONDOWN`/`HTCAPTION` 승격이 `DefWindowProc` 의 sizemove 루프를 다이얼로그 루프 안에 **3중 중첩**시킨다. 드래그 종료(`HandleOverlayDragEnd`)는 `Settings.Save` 까지 수행하므로 **열려 있는 다이얼로그 뒤에서 설정이 갈아치워지고**, 그 뒤 「확인」 이 커밋 베이스로 그것을 되돌린다. `ModalDialogLoop.ExtraModalWindows` 공급자로 App 이 배지를 넘기고, `Run` 이 진입 시 조회해 함께 비활성화한 뒤 finally 에서 같은 목록을 되살린다 — Core 는 App 의 창을 알 수 없으므로(P6) 공급자 형태여야 한다. 커서 헤일로는 `WS_EX_TRANSPARENT` 로 입력을 아예 받지 않아 대상이 아니다.

**창은 `OnProcessExit` 보다 먼저 죽을 수 있다 (G5).** §N-42 는 "파괴 직후 핸들 필드를 즉시 Zero" 를 세웠지만 구현이 `OnProcessExit` 한 곳에만 있었다. 메인 창의 `WM_CLOSE` 는 `DefWindowProcW` 로 넘어가 곧바로 `DestroyWindow(_hwndMain)` 을 수행하고(당시엔 `WM_CLOSE` case 자체가 없었다 — 2026-11-04 부터 배지·헤일로 창 사본만 무시하는 case 가 있다, [TaskbarCreated](#taskbarcreated--shell-restart-recovery) 절), 뒤따르는 `WM_DESTROY` 는 `PostQuitMessage` 만 했다 — **트레이 「관리자 권한」 토글이 `PostMessageW(hwndMain, WM_CLOSE)` 로 이 경로를 정상 동작으로 탄다.** 메시지 큐가 `WM_QUIT` 까지 배수되고 `MainImpl` 이 반환할 때까지(감지 루프 sleep 한 틱 이상) 세 volatile 필드가 죽은 값을 들고 있어, 감지 스레드가 `!= IntPtr.Zero` 가드를 통과해 계속 post 한다. 커널이 그 HWND 값을 재발급하면 무관한 창에 `WM_APP` 범위 메시지가 배달된다(§L 과 같은 재활용 문제). 이제 `WM_DESTROY` 가 파괴된 창을 판별해 해당 필드만 내린다(세 창이 같은 WndProc 을 공유한다). `OnProcessExit` 의 `DestroyWindow` 는 이미 Zero 를 보고 건너뛰므로 이중 파괴도 함께 막힌다.

**모달 안에서 핫리로드가 재진입한다 (G17).** 리로드 실패 안내는 `MessageBoxW` 라 Win32 자체 모달 루프가 `_hwndMain` 앞으로 post 된 메시지를 계속 디스패치하고, 감지 스레드의 `CheckConfigFileChange` 는 모달 게이트보다 **앞**에 있어 억제되지 않는다. 사용자가 박스를 띄워 둔 채 파일을 고쳐 저장하면 안내 박스 **안에서** `HandleConfigChanged` 가 재진입하고, 그것이 성공하면 `_configReloadFailed` 래치가 풀려 "연속 실패당 1회"(§G)가 깨진다. 가드는 두 필드다 — `_configChangeInProgress` 로 재진입을 막고, `_configChangePending` 으로 그 변경을 **보류**한 뒤 바깥 프레임의 `do/while` 이 소비한다. 조용히 거부하면 "파일을 고쳤는데 반영이 안 된다" 가 되므로 버리지 않는 쪽을 택했다.

회귀 가드는 `WindowLifecycleTests`(G5 세 창 × 필드 리셋 + 다른 필드 보존, G17 보류 표식)와 invariant grep 2줄(`RunExternal(_hwndMain` = 0, `IsWindowVisible(hwndOwner)` = 1). **G10·G16 은 실제 창과 메시지 루프가 필요해 단위 테스트가 불가능하다.** G17 의 대조군도 가드 전체가 아니라 보류 표식만 되돌려 확인했다 — 가드를 통째로 빼면 파일 I/O 와 안내 박스가 실제로 실행되기 때문이다.

### 배지 가시성 상태 기계 (bug-hunt 2026-08-02 G4·G14·G19)

세 결함의 축이 같다 — **배지가 숨겨졌는데 되돌아올 경로가 없다.** 막히는 지점만 다르다.

**`_indicatorVisible` 은 요청이 아니라 결과다 (G4).** 이 플래그는 감지 스레드가 `DetectionHost.IsIndicatorVisible` 로 읽는 **유일한 가시성 계약**이라, 화면과 어긋나면 두 방향으로 손해다 — 거짓 true 는 감지 루프의 레벨 트리거가 매 틱 불필요한 `WM_HIDE_INDICATOR` 를 쏘게 하고, `HandlePositionUpdated` 의 `wasHidden = !_indicatorVisible` 재표시 판정을 무력화한다.

종전에는 `ShowIndicatorAtForeground` 가 `TriggerShow` **전에** true 로 선-대입했다. 그런데 `Animation.TriggerShow` 는 `state == NonKorean && config.NonKoreanIme == Hide`(기본값)면 렌더 없이 `TriggerHide(forceHidden: true)` 로 빠지고, `OverlayAnimator.TriggerHide` 의 첫 줄이 `if (_phase == AnimPhase.Hidden) return;` 이라 **`_onHide()` 가 호출되지 않는다** — 그러면 `Animation.Initialize` 가 배선한 `onHidden` 훅(§N-34 가 놓은 안전망)도 발화하지 않아 플래그를 되돌릴 기회가 사라진다. `_phase` 초기값이 `Hidden` 이므로 **부팅 후 첫 NonKorean 알림에서 바로** 성립했다.

수정은 `Animation.TriggerShow` 가 `bool`(실제로 표시했는지)을 반환하고 호출자가 그 결과를 대입하는 것이다. 회귀 가드는 invariant grep — `_indicatorVisible = true` 가 **0 매치**여야 한다. 대입 지점은 여섯뿐이다(`= Animation.TriggerShow(...)` 둘, `= Animation.Refresh(...)` 하나 — `RefreshVisibleIndicator` 의 제자리 갱신, 2026-11-05, `= false` 셋 — `HideOverlay`·드래그 종료 보류 숨김·애니메이션 `onHidden` 훅).

**tick 간 래치는 config 교체를 인지해야 한다 (G14).** `DetectionService.TrackWindowMove` 의 `state.WindowMoving` 은 창 이동을 감지하면 서고 이동이 멎으면 풀리는데, **푸는 쪽이 `PositionMode == Window` 가드 뒤**에 있었다. 「숨김」과 「복구」 사이에 `position_mode` 가 `window → fixed` 로 바뀌면 매 틱 조기 return 하면서 래치가 영구 true 로 굳고 복구 경로 자체가 사라진다. 그 틱들에서 `foregroundChanged` 는 false(같은 hwnd·미필터)라 `EmitStateChanges` 도 아무것도 post 하지 않고, 메인 쪽 자기치유(`RefreshVisibleIndicator`)는 `_indicatorVisible` 이 false 라 no-op 이다.

가드를 둘로 쪼개 모드 검사에서 래치를 풀고 나간다. **나머지 가드 조건은 영구적이지 않다** — 시스템 입력 프로세스·`foregroundChanged`·프레임 조회 실패는 모두 다음 틱에 정상 경로로 돌아와 래치를 푼다. 모드 전환만 복구 경로를 없앤다.

**전이 처리는 세 경로가 같아야 한다 (G19).** `user_hidden` 을 되돌리는 경로는 셋이다 — 트레이 좌클릭, 메뉴 토글, config 리로드. 앞의 둘은 `ApplyUserHiddenTransition` → `TryShowIndicatorIfForegroundAllowed` 로 정상 복원하는데, 리로드만 `RefreshVisibleIndicator` 로 떨어졌다. 그 헬퍼는 `if (_indicatorVisible && _lastForegroundHwnd != Zero)` 가드가 있어 **숨김 상태에서 항상 no-op** 이고, true→false 전이의 출발점이 정확히 그 상태다. 감지 스레드도 구제하지 못한다 — `WM_POSITION_UPDATED` 는 `foregroundChanged` 일 때만 post 되는데 편집기에 포커스를 둔 채 저장하면 포그라운드가 바뀌지 않는다. 리로드도 같은 헬퍼를 쓰게 하고(P4), 전이가 없을 때만 `RefreshVisibleIndicator` 로 스타일을 갱신한다.

**같은 모양의 비대칭이 표시 정책에도 있었다 (bug-hunt 2026-11-05).** `display_mode` on_event→always, `non_korean_ime` hide→show/dim 처럼 숨김 상태에서 "보여야 하는" 정책으로 바뀌는 리로드도 `RefreshVisibleIndicator` 는 보이는 배지만 다루므로 no-op 이었고, 편집기에 머문 채 저장하면 감지 루프도 아무것도 보내지 않아 「항상 표시」 가 다음 이벤트까지 지켜지지 않았다. `ApplyConfigTransition` 은 이제 `ShowPolicyBecameVisible(prev, next)`(배지 주인 앱 기준 per-app 해석, 프로필이 꺼졌다 켜진 경우는 감지 루프의 필터 래치에 맡김)가 true 이고 숨김·클릭 일시 숨김이 아니면 `TryShowIndicatorIfForegroundAllowed` 로 표시한다.

회귀 가드는 `IndicatorVisibilityTests`(G14 3케이스 — 래치 해제 + 반대 방향 가드 둘)와 위 invariant grep. **G14 의 모드 가드 경로는 `Dwmapi.TryGetVisibleFrame` 보다 앞이라 Win32 에 닿지 않아** 실제 창 없이 결정적으로 검증된다. G4 의 애니메이터 상태 조합과 G19 의 `ApplyConfigTransition` 은 실제 창을 요구해 단위 테스트가 불가능하다.

### 트레이 아이콘 lifecycle — 무효 HICON + 블로킹 IPC 재진입 (bug-hunt 2026-08-02 G7·G8)

`TrayIcon.CreateIcon` 은 GDI 실패 시 `new SafeIconHandle(IntPtr.Zero, ownsHandle: false)` 를 돌려준다. `UpdateState` 는 이를 `IsInvalid` 로 걸러 이전 아이콘을 유지하는 우아한 열화가 있었는데(`LayeredOverlayBase` 의 "이전 DIB 유지" 와 같은 패턴), **최초 등록 경로만 그 정책에서 빠져 있었다** — `Initialize` 가 무효 핸들을 `NIF_ICON` 과 함께 셸에 등록하면 빈 칸이 박히고, `HandleAddRetryTimer` 는 `_currentIcon is null` 만 확인해 **같은 무효 핸들로 30회를 반복**했다. 부팅 자동 시작(schtasks LogonTrigger)은 explorer 초기화 전이라 NIM_ADD 실패 구간과 GDI 압박 구간이 겹친다. 이제 무효면 등록을 건너뛰고, 재시도가 **매 회차 아이콘부터 다시 만든다** — 압박이 풀리는 시점이 곧 재시도가 의미를 갖는 시점이다.

`Shell_NotifyIconW` 는 explorer 로 가는 **블로킹 크로스프로세스 SendMessage** 다. 호출 스레드는 그 동안 이 스레드로 들어온 *sent* 메시지를 계속 디스패치하고, `WM_SETTINGCHANGE`/`WM_THEMECHANGED` 는 시스템·다른 프로세스가 `SendMessageTimeout(HWND_BROADCAST, …)` 로 **보내는** 메시지라 정확히 그 구간에 배달된다 → `WndProcCore` → `HandleSettingChange` → `Tray.UpdateState` 재진입. `_currentIcon` 을 「셸에 넘기고 → 해제하고 → 재대입」 하는 세 걸음이 그 창에 뒤엉키면 **바깥 프레임이 셸이 지금 그리고 있는 HICON 을 파괴**한다.

`_shellCallInProgress` 가드 + 보류 표식으로 닫는다. **재진입을 버리지 않는 이유**는 안쪽 호출이 더 **새로운** 상태(방금 바뀐 테마 색)를 들고 오기 때문이다 — 표시만 남기고 바깥 프레임이 끝날 때 그 값으로 한 번 더 갱신한다. `HandleAddRetryTimer` 도 같은 가드를 공유한다(NIM_ADD 역시 블로킹 IPC이고, WM_TIMER 는 posted 라 중첩 펌프에서 디스패치된다).

### 트레이 셸 호출 프로토콜 — 단일 진입점 (bug-hunt 3차 A·B)

`Shell_NotifyIconW` 는 explorer 로 가는 블로킹 크로스프로세스 SendMessage 라 그 구간에 *sent* 메시지가 계속 디스패치된다(위 G8 절). 그 재진입을 다루는 장치는 **두 조각**이다 — `_shellCallInProgress` 가드와 보류 표식(`_updatePending`/`_pendingUpdateState`/`_pendingUpdateConfig`). **그 둘이 한 쌍인데 흩어져 있던 것이 3차 A·B 의 뿌리다.** 가드를 세우는 곳은 둘(`UpdateState`·`HandleAddRetryTimer`)인데 소비·정리하는 곳은 `UpdateState` 하나뿐이었고, 같은 블로킹 호출을 하는 `Initialize`·`Remove` 는 가드 자체가 없었다.

이제 셸 호출 구간은 전부 `Tray.RunShellCall(Action call, bool drainPending)` 을 지나간다 (P4). 계약 넷:

1. **최외곽 프레임만 가드를 되돌린다** — `bool outermost = !_shellCallInProgress` 로 판정한다. 중첩 호출의 `finally` 가 바깥 구간의 가드를 먼저 내리면 그 구간의 재진입이 다시 열린다(`ModalDialogLoop.RunExternal` 의 스택형 복원과 같은 이유).
2. **`Remove` 만 `drainPending: false`, 그러나 표식은 지우지 않는다** — 제거 중에 보류분을 재생하면 방금 지운 아이콘을 되살리고 그 시점 `_currentIcon`·`_notifyIcon` 은 정리된 뒤다. 그렇다고 버리면 `Recreate`(= `Remove` → `Initialize`) 의 제거 구간에 들어온 더 새로운 상태가 유실된다 — 그것은 뒤따르는 `Initialize` 의 드레인이 소비해야 한다. 종료 경로에서 남는 표식은 `_initialized == false` 라 아무도 읽지 않는다. **실제로는 그 표식이 남지 않았다** (bug-hunt 2026-11-05) — 계약 3 대로 `Remove` 가 블로킹 `NIM_DELETE` **전에** `_initialized` 를 내리므로, 그 대기 중 sent 로 들어온 `UpdateState` 는 첫 줄 `!_initialized` 에서 흔적 없이 돌아갔다. 이제 `Recreate` 가 `Remove` 를 부르는 동안만 `_removingForRecreate` 를 세우고, 그 구간의 `UpdateState` 는 보류 표식을 남긴다(종료·`tray_enabled` 해제 제거 중이면 여전히 버린다). `Recreate` 는 보류분이 있으면 진입 시점 인자 대신 그 상태·설정으로 `Initialize` 한다.
3. **`_initialized` 전이는 셸 호출 밖에 둔다** — `Initialize` 는 NIM_ADD **전**에 true 로(그래야 그 구간의 재진입이 `_initialized` 가드에서 조용히 사라지지 않고 보류로 남는다), `Remove` 는 NIM_DELETE **전**에 false 로(그래야 재진입이 첫 줄에서 돌아가 방금 셸에 넘긴 HICON 을 만지지 않는다).
4. **재등록(`Recreate`)도 셸 호출 구간 안에서는 보류한다** (bug-hunt 2026-11-04 확정 #16) — `TaskbarCreated` 브로드캐스트도 블로킹 호출 중에 배달된다. `Recreate` 는 `Remove`(`_currentIcon`·`_notifyIcon` 정리) + `Initialize` 라, 중첩 실행이 바깥 프레임이 쥔 아이콘을 치우면 바깥 프레임이 돌아와 해제된 핸들·새 아이콘을 덮어썼다. `_shellCallInProgress` 면 `_recreatePending`/`_pendingRecreateState`/`_pendingRecreateConfig` 에 적어 두고, 최외곽 `RunShellCall` 이 가드를 푼 **뒤** 대신 실행한다. `Remove` 구간에서 보류됐다면 `_initialized` 가 이미 false 라 `Recreate` 첫 줄에서 무시된다(종료·재등록 중 — 둘 다 옳다). 보류분은 호출자의 후처리보다 먼저 실행되므로, `Initialize`·`HandleAddRetryTimer` 는 셸 호출 전후 `_recreateGeneration` 이 바뀌었으면 자기 `added` 결과를 낡은 것으로 보고 후처리(재시도 타이머)를 건너뛴다(리뷰 2026-11-04). 재등록이 보류된 사이 들어온 `UpdateState` 는 보류 스냅샷(`_pendingRecreateState/Config`)도 최신 값으로 덮는다 — 안 그러면 드레인 뒤에 도는 Recreate 가 테마 변경 전 config 로 아이콘을 새로 등록했다(release-review 2026-11-04).

회귀 가드는 `WindowLifecycleTests` 2건(중첩 프레임이 바깥 가드를 풀지 않는가 · 제거 구간의 표식이 남는가). 둘 다 `_notifyIcon = null` + `_hwndMain = Zero` 로 셸·GDI 미접촉이다. **재시도 프레임이 보류를 실제로 소비하는지는 단위 테스트로 고정할 수 없다** — `UpdateStateCore` 가 GDI 에 닿는다. 구조가 단일 경로라는 사실로만 담보된다.

### 설정 전이 적용자 — 진입점 셋 (bug-hunt 3차 C)

`ApplyConfigTransition(prev, next)` 의 진입점은 **셋**이다: ① koenvue_config.json 핫리로드 ② 저장 중 3-way 병합 ③ **트레이/상세 설정의 `updateConfig` 람다**. ③ 이 3차에서 추가됐다.

종전에 ③ 은 적용자를 자체 나열했고 — 프로필 캐시·I18n·감지 방식·오버레이·커서 헤일로·UserHidden·트레이 전이 — **그 목록에서 로거만 빠져 있었다.** `Settings.Save` 의 mtime self-bump 가 핫리로드를 막고, `SaveAndSync` 는 병합이 실제로 일어난 경우에만 ② 로 들어가므로, 상세 설정에서 바꾼 `log_level`/`log_to_file` 은 **어느 경로로도 적용되지 않았다**(재시작까지).

G6 이 "개별 호출자를 고치는 대신 진입점을 하나로 모은다" 고 적은 함정이 이 자리에서 그대로 터진 것이라, 나열을 걷어내고 ③ 도 같은 함수를 쓰게 했다. 두 경로의 유일한 실질 차이였던 「포그라운드 hwnd 를 모를 때 색만 갱신」은 `RefreshVisibleIndicator` 에 흡수했다 — 이제 DPI 변경·설정 변경·메뉴 조작이 모두 같은 헬퍼를 지난다.

invariant 2줄로 고정한다([conventions.md](conventions.md)): `ApplyConfigTransition(` = **4**(정의 1 + 호출 3), `Logger.(SetLevel|Initialize)(` in `Program.cs` = **4**(부팅 2 + 전이 함수 2). 후자가 핵심이다 — 호출자가 자체 나열로 되돌아가도 앞 카운트는 그대로이므로, 로거 적용이 전이 함수 **안에만** 있다는 사실을 따로 못 박아야 한다.

### 설정 갱신 트랜잭션 — STA 대기 중 sent 메시지 재진입 (bug-hunt 2026-11-05)

**STA 메인 스레드의 블로킹 대기는 sent 메시지를 디스패치한다.** 경합한 `lock`(`Monitor`)·`Thread.Join`·`Process.WaitForExit`·COM 호출 대기는 CoWaitForMultipleHandles 를 거치므로, 대기 중에 **sent** 메시지가 처리되고 posted 메시지·타이머는 대기 뒤로 밀린다(2026-11-05 실측, NativeAOT 동일). 종전 `StartupTaskManager` 주석의 "`Monitor` 는 메시지를 펌프하지 않는다" 는 posted 쪽에만 맞는 말이었다. `WM_SETTINGCHANGE`/`WM_THEMECHANGED` 류 브로드캐스트는 `SendMessageTimeout` 으로 오므로 정확히 이 대기 안으로 들어온다.

그 결과 `SaveAndSync` 의 `before = _config → Save(대기) → _config = saved` 사이에 `HandleSettingChange` 가 끼어 새 시스템 색으로 바꾼 `_config` 를 바깥 프레임이 옛 값으로 덮었다. 같은 모양이 핫리로드(`Logger.Initialize` 의 Join)·전이 적용·강제 표시(VDM COM 호출)·`HandleSettingChange` 자신(트레이 HICON 갱신의 블로킹 셸 호출)에 있었다.

`Program._configTxnDepth` + `_settingChangePending` 으로 닫는다. `SaveAndSync`·`HandleConfigChangedCore`·`ApplyConfigTransition`·`TryShowIndicatorIfForegroundAllowed`·`HandleMenuCommand` 의 `updateConfig` 람다·`HandleSettingChange` 가 `BeginConfigTxn`/`EndConfigTxn` 으로 감싸고, 깊이가 0 보다 크면 `HandleSettingChange` 는 보류 표식만 남긴다. 최외곽 `EndConfigTxn` 이 트랜잭션이 확정한 `_config` 위에 보류된 시스템 설정 변경을 한 번 처리한다(그 안에서 같은 브로드캐스트가 다시 오면 끝에 한 번으로 합쳐진다). 같은 계열의 부팅 경로 결함 하나 — 9b 의 블로킹 `NIM_ADD` 대기 중 sent 로 끼어든 `WM_SETTINGCHANGE`(theme=system)가 `ApplyCursorConfigChange` 로 커서 헤일로 창을 먼저 만들면 9e 가 두 번째 창을 만들어 첫 창이 고아(항상 `WS_VISIBLE`·알파 0)로 남았다 — 는 `EnableCursorOverlay` 의 "이미 있으면 만들지 않는다" 가드로 막았다. `HandleSettingChange` 는 또 테마가 시스템을 따르지 않으면 트레이 아이콘을 다시 만들지 않는다(무관한 브로드캐스트마다 블로킹 셸 호출을 하지 않도록).

### 활성화 없는 표시 · 숨김 판정 게시 순서 · 드래그 중 중첩 처리기 (bug-hunt 2026-12-10)

수정 19묶음. 대부분은 각 주제 절에 그 자리의 규칙으로 적었고(아래 「묶음 위치」), 이 절은 **근거 실측 · 회귀 테스트 · 감수 판단 · 검증 상태**를 모은다. 코드 주석에는 `bug-hunt 2026-12-10` 으로 표시돼 있다.

**`SW_SHOW` 와 `WS_VISIBLE` 생성은 `WS_EX_NOACTIVATE` 창도 활성화한다 (2026-12-10 실측).** 스크래치 스크립트로, 같은 스레드의 기준 창을 활성으로 둔 상태 — 활성화가 일어나면 관측되는 양성 대조 조건 — 에서 `WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW` 창을 보였다. `SW_SHOW` 와 `WS_VISIBLE` 생성은 둘 다 그 창을 활성화했고, `SW_SHOWNA`·`SW_SHOWNOACTIVATE` 는 활성화하지 않았다. 이 성질에 걸린 경로가 둘이다.

- **배지 복원** — `Animation.TriggerShow` 의 `wasHidden` 분기가 `SW_SHOW` 로 되돌렸다. 우리 스레드가 포그라운드인 동안(트레이 메뉴가 열린 동안이 바로 그렇다) 배지 창이 활성·포그라운드가 돼 **열린 메뉴가 닫혔고**, 감지 루프는 포그라운드가 배지 창이라 틱을 건너뛰어 메뉴 위 숨김·복원([Modal dialog gate](#modal-dialog-gate))이 멈췄다. 이제 `SW_SHOWNA` + `Overlay.ForceTopmost()` — `SW_SHOW` 가 활성화와 함께 하던 「맨 위로」 를 활성화 없는 `HWND_TOPMOST` 재적용으로 대신한다(빠지면 숨어 있는 동안 다른 topmost 창이 위로 왔을 때 워치독 주기, 기본 5초까지 그 아래 깔린다).
- **커서 헤일로 창 생성** — `CreateCursorOverlayWindow` 가 `WS_VISIBLE` 로 만들어, 탐색기에서 실행한 직후나 트레이 메뉴 명령 직후처럼 우리 스레드가 포그라운드 권한을 가진 때 만들면 **보이지 않는 헤일로 창이 포그라운드**가 됐다. 감지 루프는 그 창을 자기 창으로 보고 틱을 건너뛰어, 사용자가 다른 창을 누를 때까지 배지가 뜨지 않았다. 이제 `WS_VISIBLE` 없이 만들고 생성 직후 `SW_SHOWNA` 한 번 — 그 뒤 `ShowWindow` 를 부르지 않는다는 계약은 그대로다([표시 호출](#표시-호출--생성-직후-sw_showna-1회--alpha-디폴트-255)).

**묶음 위치** — 각 절에 적은 것:

- **감지 루프** — 숨김 판정(`MarkSuppressed`)을 `WM_HIDE_INDICATOR` 보다 먼저 게시 · `HandleFocusChanged`·강제 표시도 그 판정을 따름 → [두 게시자의 중복 제거 기준 공유](#두-게시자의-중복-제거-기준-공유--훅-경로의-포그라운드-확인-bug-hunt-2026-11-04-확정-1452). 창 이동 숨김을 레벨 트리거로(3차 J 의 이동당 1회 래치 `HideSentForMove` 삭제) · 기준 프레임 재시드(`WindowFrameStale`, `foregroundChanged` 틱) → [Window movement tracking](#window-movement-tracking-window-mode)
- **드래그** — `EndDrag` 환산 기본 크기 = 마지막 실제 블리트(`_blitBaseWidth/Height`) · 드롭 뒤 다시 그리기가 드래그 중 시작된 숨김을 존중 → [Draggable floating window](#draggable-floating-window). 중첩 처리기의 DPI 기준점(`DpiReferencePoint`) → [WM_MOVING drag DPI](#wm_moving-drag-dpi). 스냅 설정을 시작 값으로 고정 → [Snap to windows during drag](#snap-to-windows-during-drag)
- **애니메이터** — on_event 표시 시간 만료 · 페이드아웃 중 재표시 · Hidden→FadingIn 진입의 `AnimationEnabled` 처리 → [`animation_enabled` 마스터 게이팅](#animation_enabled-마스터-게이팅-pr-22)
- **커서 헤일로** — `LayeredCursorBase.Render → bool`, DIB 재생성 실패 시 투명 블리트 → [정지 검출 FSM + 항상 표시 모드](#정지-검출-fsm--항상-표시-모드) 의 확정 #6 문단
- **트레이 메뉴** — `ShowMenu` 재진입 가드(`_menuInProgress`, 본문 `ShowMenuCore`) → [Menu handle lifetime](#menu-handle-lifetime-2단-중첩-이후). 기본 위치 = 메뉴 스냅샷의 위치 모드 → [Default position](#default-position). 메뉴 위 숨김 복원의 설정 파일 변경 세대 확인(`_fileConfigGeneration`) → [Modal dialog gate](#modal-dialog-gate). 관리자 권한 토글의 종료 표식 + `WM_APP_ACTIVATE` 0 응답 → [4 case 통일 흐름](#admin-elevation-toggle--4-case-통일-흐름-pr-15-후속-fix-3-2026-05-29) · [Second-instance activation signal](#second-instance-activation-signal)
- **부팅·종료** — CapsLock 초기값을 9b-0 으로 → [Startup initial state](#startup-initial-state). 메인 창 `WM_DESTROY` 의 IME 훅 해제 → [`OnProcessExit` cleanup sequence](#onprocessexit-cleanup-sequence)
- **표시 경로** — `HandleImeStateChanged` 의 비표시 분기(on_event + `on_ime_change=false`)가 이미 보이는 배지를 `RefreshVisibleIndicator` 로 새 상태로 다시 그린다(종전엔 트레이·헤일로만 바뀌고 포커스 변경으로 떠 있던 배지는 표시 시간이 끝날 때까지 옛 라벨·색으로 남았다 — 비한국어 숨김이면 숨어야 할 배지가 남았다). 드롭 뒤 다시 그리기·CapsLock 타이머의 `TryResolveCurrent` → [프로필 머지 파이프라인](#프로필-머지-파이프라인)
- **동시성** — `Logger._logLevel` 을 `volatile` 로(메인 스레드가 쓰고 감지·워커 스레드가 매 로그 호출에서 읽는다 — PR-18 hwnd 필드와 같은 ARM64 기준). `Settings._cachedGlobalForJson` 주석 정정 — 「감지 스레드 전용」 이 아니라 두 스레드가 `_profileCacheLock` 아래서 읽고 쓴다(동작 변경 없음)

**릴리즈 리뷰 후속 (2026-12-10, 확정 8건 = 4묶음, 전부 low — 모두 위 수정의 잔여)**:

- `HandlePositionUpdated` 에도 `IsForegroundSuppressed` 게이트 — 창이 움직이는 도중 같은 창의 필터 구간이 풀린 틱은 재시드 분기가 `WindowMoving` 을 남긴 채 숨김 판정과 위치 메시지를 함께 내보내, 이동 중 좌표에 배지를 띄웠다가 다음 이동 틱의 레벨 트리거가 지웠다(한 번 깜빡임). 이로써 메인 스레드의 표시 경로(위치·포커스·훅·강제 표시)가 모두 감지 루프의 숨김 판정을 따른다.
- 헤일로 `Render` 의 false 반환을 버리던 호출처 4곳(설정 변경의 커서 좌표 실패 분기 · IME 색 갱신 · CapsLock · 강조 팝 프레임)을 `CursorOverlay.RenderVisible` 로 모아, 그리지 못하면 가시로 치지 않는다.
- 메뉴 위 숨김 복원의 「설정이 바뀌었나」 판정을 참조 비교에서 **설정 파일 변경 세대**로 — 테마 「시스템」 색 재적용·메뉴 명령의 인스턴스 교체가 거짓 양성이었다([Modal dialog gate](#modal-dialog-gate)).
- 관리자 권한 재실행 잔여 경계(10초 상한 · 끄는 방향의 권한 수준 불일치)는 감수하고 안내 문구에 순서를 밝혔다([4 case 통일 흐름](#admin-elevation-toggle--4-case-통일-흐름-pr-15-후속-fix-3-2026-05-29) ①').

**회귀 테스트** — `tests/KoEnVue.Tests/Unit/BugHunt20261210Tests.cs` 5개, 클래스 셋. `…AnimatorTests` 3(애니메이션 꺼짐 + 표시 시간 만료 = 즉시 숨김 · 페이드아웃 중 꺼진 뒤 다시 표시 = 즉시 목표 투명도 · 즉시 숨김 뒤 애니메이션을 켠 첫 표시는 투명도 0 부터), `…EngineTests` 1(드래그 중 블리트 없이 바뀐 크기를 드롭 좌표 환산에 쓰지 않는다 — 화면 밖의 숨은 레이어드 창, `UpdateLayeredWindow` 는 숨은 창의 위치·크기도 바꾼다), `…TrayTests` 1(기본 위치 초기화는 메뉴에 보였던 모드의 값을 지운다 — 트레이 정적 상태를 쓰므로 `SettingsDialogStaticsCollection` 으로 직렬 실행). **음성 대조**: 5개 모두 고치기 전 코드에서 실패함을 확인했다(세 파일을 HEAD 로 되돌려 실행 — 실패 5). 메뉴 위 숨김 복원의 설정 파일 변경 세대 판정은 `Program` 정적 상태와 메시지 루프에 걸려 단위로 고정하지 않았다(처음 넣은 참조 비교 테스트는 그 API 와 함께 걷어냈다 — 릴리즈 리뷰 2026-12-10). 메시지 루프·다른 스레드·실제 포그라운드가 필요한 묶음(숨김 판정 게시 순서, 창 이동 숨김의 레벨 트리거, 메뉴 루프 안 `SW_SHOW` 활성화 등)은 단위 테스트로 고정할 수 없어 코드 리뷰와 위 실측으로 갈음했다.

**감수 (미수정)**:

- 표시 경로가 `_profileCacheLock` 을 기다리는 동안 시스템 색 변경이 재진입하면(경합한 `lock` 대기는 sent 메시지를 디스패치한다 — [설정 갱신 트랜잭션](#설정-갱신-트랜잭션--sta-대기-중-sent-메시지-재진입-bug-hunt-2026-11-05)) 옛 색으로 그린다 — 심각도 낮음, 다음 표시 이벤트에 자가치유.
- `NIM_ADD` 시간 초과 뒤 옛 HICON 을 `DestroyIcon` 하는 경로 — explorer 가 늦을 때만. 다음 아이콘 갱신에 자가치유.
- 제목 매칭 프로필(`app_profile_match=title`)이 같은 hwnd 에서 바뀌면 위치 메시지가 나가지 않는다 — 설계 한계(위치 메시지는 포그라운드 변경·필터 해제 같은 계기에서만 나간다, [Message pipeline](#message-pipeline)).
- 외부 프로세스가 보낸 가짜 `WM_DESTROY` — 악의적 입력이라 범위 밖.
- USER 객체가 고갈돼 메뉴 생성이 실패할 때의 메뉴 핸들 누수.
- 배지 엔진 DIB 재생성 실패의 나머지 증상 — 드롭 좌표 어긋남은 `_blitBase*` 로 해결했고, 그 밖의 증상은 남긴다.

**검증 상태** — 검증한 것만 적는다.

- ✅ 근거 실측 — `SW_SHOW`·`WS_VISIBLE` 생성은 `WS_EX_NOACTIVATE` 창을 활성화, `SW_SHOWNA`·`SW_SHOWNOACTIVATE` 는 활성화하지 않음(양성 대조 포함, 2026-12-10 스크래치 스크립트).
- ✅ 회귀 테스트 5개 — 고치기 전 코드에서 5개 모두 실패(음성 대조), 수정 후 코드에서 통과(2026-12-10).
- ✅ 실제 exe A/B (2026-12-10, 빈 스크래치 폴더·`admin_elevation=false` 설정 사본, 부팅 3초 뒤 `GetGUIThreadInfo(메인 스레드).hwndActive` — 포그라운드를 건드리지 않고 스레드 안 활성화를 본다): 수정 전 exe(4425862 빌드)는 활성·포커스 창이 **배지 창**(KoEnVueOverlay, 비투명)이었고, 수정본은 **없음**(배지·헤일로 모두 visible=True 인 상태). 같은 수정본으로 실행 중 재실행(두 번째 인스턴스 종료 코드 0 · 첫 인스턴스 유지 · 「Activation request from second instance received」) · 종료 중 재실행(메인 창에 `WM_CLOSE` 직후 실행 → 첫 인스턴스 종료, 새 인스턴스가 뮤텍스를 이어받아 메인 창과 함께 실행 중 — `WM_DESTROY` 안의 IME 훅 해제가 트레이 제거보다 먼저 로그에 남음) 확인. 로그에 경고·오류 없음.
- ✅ 사용자 실기 (2026-12-10, `e128cd0` 포터블 빌드) — 트레이 메뉴를 연 채 메뉴 위에서 숨은 배지가 포인터를 메뉴 밖으로 옮겨 돌아와도 **메뉴가 열린 채 유지**(위 A/B 가 본 활성화 차단의 실제 효과). 창 기준 모드에서 창을 끌어 옮기는 동안 배지가 숨고(레벨 트리거 숨김), 놓은 뒤 새 자리에 다시 나타남. 실행 직후(체크리스트: 탐색기에서 실행) 다른 창을 누르지 않아도 배지가 뜸 — 헤일로 창 `WS_VISIBLE` 생성이 포커스를 가져가던 경로.
- ✅ 사용자 실기 (같은 날, 포터블 빌드) — 배율이 다른 모니터로 끌어 놓은 배지가 놓은 자리에 남음.
- ⊘ 사용자 조작이 필요한 나머지 시나리오 — 관리자 권한 안내 중 재실행, 테마 「시스템」 + CapsLock 켠 채 시작한 헤일로의 바깥 원(부팅 중 브로드캐스트가 겹쳐야 한다) — 실제 셸 조작으로는 확인하지 않았다.

### `TryLoad` 와 `Load` 의 책임 분리 (bug-hunt 3차 E)

AUDIT-2026-07-30 §G 는 "파싱 실패 시 전 필드 디폴트를 디스크에 확정 → 사용자 설정 전멸" 을 `TryLoad` 의 **false 반환**으로 닫았다. 그런데 **파일 부재 분기는 그 가드 밖에 있었다** — `new T()` 를 만들어 `Save` 로 디스크에 쓰고 `true` 를 돌려준다. 호출자에겐 정상 로드로 보이므로 §G 가드가 발동하지 않는다.

진입점이 둘이었다. ① `Save` 가 병합 후 되읽는 순간 파일이 사라져 있으면(백신 격리·동기화 클라이언트) 디폴트가 호출자에게 반환되고, `SaveAndSync` 가 그것을 `_config` 에 실은 뒤 `ApplyConfigTransition` 까지 돌려 **앱 전역에 적용**한다. ② 핫리로드의 `Settings.TryLoad` 도 같은 true 를 받는다.

**생성 책임은 `Load` 에 있다.** 파일 부재 시 디폴트를 만드는 것은 "비교할 기존 인스턴스가 없는" 부팅 경로에서만 옳다. `TryLoad` 는 파일이 없으면 **false + 디스크 미변경**이고, 런타임 호출자는 들고 있던 인스턴스를 유지한다.

### 3-way 병합 — 열린 딕셔너리의 키 삭제 (bug-hunt 3차 F)

「디스크에만 있는 키는 보존한다」 는 규칙(스키마 밖 항목·사용자 메모 보호)은 릴리즈 리뷰 #12 의 스칼라 단위 재귀 이후 **열린 딕셔너리 안쪽까지** 내려갔다. `indicator_positions` · `indicator_positions_relative` · `app_profiles` 는 `Dictionary<…>` 라 JSON 상 Object 이고, **사용자와 앱이 함께 키를 늘리고 줄이는** 곳이다. 무조건 보존하면 앱의 삭제가 전파되지 않아 지운 항목이 다음 로드로 되살아난다.

판정 기준은 **기준선**이다 — `base` 에 있었는데 `next` 에 없으면 앱이 이번에 지운 것이므로 되살리지 않고, `base` 에도 없으면 사용자가 파일에 직접 넣고 앱이 아직 읽지 않은 것이므로 보존한다. 스키마 필드는 `nextObj` 에 항상 존재해 이 루프에 도달하지 않으므로 영향은 열린 딕셔너리에 한정된다. 회귀 가드는 `SaveMergeTests` 2건 — **삭제 전파와 그 반대편을 함께** 고정한다(구분이 무너지면 둘 중 하나가 반드시 깨진다).

### 종료 시퀀스의 스레드 친화성 — 확정 (bug-hunt 2026-08-02 G18)

`OnProcessExit` 안에 **양립 불가능한 두 전제**가 있었다.

- 단계 5 는 `DestroyWindow(_hwndOverlay/_hwndCursorOverlay/_hwndMain)` 를 수행한다 — Win32 는 **다른 스레드가 만든 창의 파괴를 거부**하므로, 이 코드가 의미를 가지려면 메인 스레드에서 돌아야 한다.
- 단계 7 의 주석은 "ProcessExit 는 finalizer 스레드에서 돌아 메인 스레드의 apartment 와 매칭되지도 않는다" 고 **단언**했다. 이것이 참이면 위 `DestroyWindow` 3회가 전부 조용히 실패하고, §N-42 가 넣은 "파괴 직후 필드를 Zero" 라인은 살아 있는 창의 핸들을 지우는 셈이 된다. 단계 2·2a 의 `KillTimer` 도 같은 가정 위에 있다.

어느 쪽이든 한쪽이 결함이었으므로 — 그리고 이 프로젝트에서 "그럴 것이다" 로 고쳐 새 결함을 만든 전례가 반복됐으므로 — 수정 대신 계측을 넣었고, **2026-08-02 실측으로 확정했다.**

**계측** — `ProcessExit` 등록 시점의 `Environment.CurrentManagedThreadId` 를 `_mainThreadId` 에 기록하고, 핸들러 진입 시 현재 스레드와 비교해 `sameThread=` 로 Debug 로그. `DestroyWindowLogged` 는 **세 갈래(`skipped` / `ok` / `failed`)를 모두** 남긴다 — 실패만 찍으면 무로그가 "성공" 과 "조기 반환(이미 Zero)" 중 어느 쪽인지 구분되지 않아 실측이 성립하지 않는다.

**실측** — `log_level: debug` 로 두 종료 경로를 각각 1회 실행(설정·로그를 실사용 폴더와 분리한 사본에서):

| 종료 경로 | 관측 |
|---|---|
| 트레이 「종료」 (`WM_COMMAND`/`IDM_EXIT` → `PostQuitMessage`) | `sameThread=True` · `DestroyWindow(_hwndOverlay/_hwndCursorOverlay/_hwndMain) ok` **3회** |
| 트레이 「관리자 권한」 토글 (`WM_CLOSE`) | `sameThread=True` · 오버레이 둘은 `ok`, `_hwndMain` 만 `skipped: already reset by WM_DESTROY` |

**결론 — 단계 7 주석이 틀렸다.** `ProcessExit` 는 **메인 스레드에서 돈다**(`threadId=1 == mainThreadId=1`, 정상 `Main` 반환 종료의 CoreCLR 동작). 따라서 단계 2·2a 의 `KillTimer` 와 단계 5 의 `DestroyWindow` 는 유효하고, §N-42 의 "파괴 직후 필드를 Zero" 도 실제로 파괴된 창을 지운다. COM 해제를 부르지 않는 결론 자체는 유지되지만 근거는 `[STAThread]` 로 CLR 이 이미 수행한다는 것이다.

**부수 확인 — G5 가 실기에서 재현됐다.** `WM_CLOSE` 경로에서 `_hwndMain` 만 `skipped` 이고 오버레이 둘은 `ok` 였다. 즉 `WM_DESTROY` 핸들러가 **파괴된 창을 판별해 그 필드만** 내린다는 설계가 그대로 관측됐다(`WM_CLOSE` 는 메인 창에만 갔으므로 오버레이가 살아 있는 것이 맞다). 단위 테스트가 불가능하다고 적어 둔 경로의 실기 증거다.

계측은 제거하지 않는다 — 종료 경로가 바뀌면(예: 새 종료 트리거 추가) 같은 판정을 다시 해야 하고, 비용은 종료 시 Debug 4줄뿐이다(기본 `log_level: INFO` 에서는 나오지 않는다).

> **주의 — 이 계측을 손볼 때**: 세 핸들 필드는 감지 스레드가 읽는 `volatile` 이다. 헬퍼에 `ref IntPtr` 로 넘기면 **CS0420** 대로 volatile 보장이 사라져 §N-42 의 "다른 스레드가 즉시 Zero 를 관측한다" 는 전제가 깨진다(실제로 이 계측을 넣다가 한 번 걸렸고 컴파일러 경고가 잡았다). 헬퍼는 파괴·로그만 맡고 **필드 대입은 호출자가 직접** 한다.

### `InvariantGlobalization`

Enabled in [KoEnVue.csproj](../KoEnVue.csproj) — strips ICU from the NativeAOT publish. Means no `CultureInfo` usage except for `CultureInfo.InvariantCulture`. IME language detection uses `GetUserDefaultUILanguage` P/Invoke instead of `CultureInfo.CurrentUICulture`.

### `theme:system` 데이터 소스 및 시그널

[App/Config/ThemePresets.cs:ApplySystemTheme](../App/Config/ThemePresets.cs) 는 사용자가 `theme:system` 을 선택했을 때 시스템 강조색을 인디케이터 한글 배경에 직접 적용하고 영문 배경은 보색으로 계산한다. PR-14 이후 데이터 소스는 두 경로의 2단 분기:

1. **`Dwmapi.DwmGetColorizationColor(out uint argb, out bool opaqueBlend)`** — Win11 personalization accent 의 source-of-truth. "제목 표시줄과 창 테두리에 강조색 표시" 옵션 ON/OFF 와 무관하게 항상 최신 accent 를 반환한다. 반환값은 0xAARRGGBB ARGB DWORD — `Dwmapi.TryGetColorizationRgb` 헬퍼가 R/G/B 3 채널로 분리 (alpha 무시). HRESULT 비-0 이면 false.
2. **`User32.GetSysColor(Win32Constants.COLOR_HIGHLIGHT)`** 폴백 — DWM composition 비활성 / 안전 모드 등 예외 경로용. Win11 에서 위 옵션이 OFF 면 personalization accent 변경이 `COLOR_HIGHLIGHT` 에 즉시 반영되지 않는 known limitation 이 있어 일반 환경에선 1번 경로가 절대 우선.

**전경색은 사용자 커스텀 백업에서 (bug-hunt 2026-11-05)**: 이 분기는 `WM_SETTINGCHANGE` 마다 이미 파생된 config 위에 다시 적용되는데, 고대비 분기만 전경색(`HangulFg`/`EnglishFg`)을 덮고 이 분기는 그대로 두어 고대비를 껐다 켜면 고대비 글자색(#000000/#FFFFFF)이 남았다 — 그 값이 저장되면 재시작해도 복구되지 않았다. 이제 `custom_backup_*_fg`(없으면 현재 값)로 되돌린다. 백업은 `Apply` 가 `EnsureBackup` 으로 보장한다.

**ARGB byte 순서 주의**: DWM 의 0xAARRGGBB (R 이 high byte) 와 `GetSysColor` 의 COLORREF 0x00BBGGRR (B 가 high byte) 는 R/B 순서가 반대다. 두 경로가 같은 `ColorHelper` 헬퍼를 공유하지 않고 각자 분리한다 — `ColorHelper.ColorRefToRgb` 는 COLORREF 전용이라 ARGB 에 그대로 쓰면 색이 뒤집힌다.

**메시지 시그널** (모두 같은 `HandleSettingChange` 핸들러로 라우팅, **메인 창 사본만** — 세 창이 각자 받으므로 [TaskbarCreated](#taskbarcreated--shell-restart-recovery) 절의 `hwnd == _hwndMain` 필터, bug-hunt 2026-11-04 확정 #2 — `ThemePresets.Apply`(theme=system 일 때) → `Settings.ClearProfileCache` → `Overlay.HandleConfigChanged` + `ApplyCursorConfigChange`(둘 다 theme=system 일 때) → `RefreshVisibleIndicator`(→ `Animation.Refresh` — 제자리 갱신, 2026-11-05 전엔 `TriggerShow`) → `Tray.UpdateState`(2026-11-05 부터 theme=system 일 때만) 를 순서대로 트리거. 설정 갱신 트랜잭션 안에 도착하면 보류했다가 끝에서 처리 — [설정 갱신 트랜잭션](#설정-갱신-트랜잭션--sta-대기-중-sent-메시지-재진입-bug-hunt-2026-11-05)):

> **트레이 아이콘도 같이 갱신해야 한다** — `TrayIcon.CreateIcon` 이 배경/도형에 쓰는 색은 `ThemePresets.Apply` 가 재계산하는 Bg/Fg 6쌍과 같은 값이고, 셸은 `NIM_MODIFY` 를 받기 전까지 이전 HICON 을 계속 들고 있다. 마지막 `Tray.UpdateState` 가 빠지면 배지·헤일로만 새 색으로 바뀌고 **트레이 아이콘만 옛 색으로 남아** 다음 IME 전환까지 유지된다(v1.0.0.0 에서 수정). `HandleConfigChanged` 의 동일 갱신과 대칭을 맞춰야 하는 자리다.

> **커서 헤일로도 같이 갱신해야 한다** — `CursorOverlay.BuildStyle` 이 동심원 색을 같은 `HangulBg`/`EnglishBg`/`NonKoreanBg` 에서 뽑는데, `CursorOverlay` 는 **자체 `_config` 스냅샷**을 들고 있고 갱신 진입점이 `ApplyCursorConfigChange` 하나뿐이다. 이 경로에서 부르지 않으면 인스턴스가 바뀌지 않아 **영구히** 옛 테마 색으로 그린다(자가치유 없음) — 배지와 트레이만 새 색이 되고 헤일로만 남는 상태가 다음 config 리로드나 트레이 토글까지 지속됐다 (bug-hunt 2026-08-02 G9). 위 트레이 항목과 **같은 부류의 누락**이라 한 자리에 둔다.

- `WM_SETTINGCHANGE` (0x001A) — 시스템 색 / 시각 설정 전반의 광역 브로드캐스트
- `WM_THEMECHANGED` (0x031A) — 비주얼 스타일 / 다크 모드 토글 시 별도 브로드캐스트 (PR-01 에서 추가)
- `WM_DWMCOLORIZATIONCOLORCHANGED` (0x0320) — DWM colorization color 변경 시 정확히 발화. Win11 에서 "제목 표시줄 강조색 표시" OFF 인 경우 `WM_THEMECHANGED` 가 발화하지 않을 수 있어 본 시그널이 누락 없는 안전망 (PR-14 에서 추가)

### `app.manifest` 구성

[app.manifest](../app.manifest) 는 다음 4가지 선언을 합쳐 한 리소스로 임베드한다:

1. **`asInvoker` (`trustInfo`)** — P5 (PR-03, v0.9.3.0). 사용자 권한으로 충분(IME 감지·WinEventHook·인디케이터 렌더링·`WTSRegisterSessionNotification`·schtasks `LeastPrivilege`·user-writable koenvue_config.json 모두 elevation 불요). v0.9.x 의 `requireAdministrator` 가 만들던 보안 표면(B1 write-anywhere log path, B2 schtasks symlink TOCTOU, B5 Admin-elevated notepad on config 편집) 이 자연 해소된다. exe 가 user-non-writable 위치(Program Files 등)에 있을 때는 [`App/Config/PortablePath`](../App/Config/PortablePath.cs) 가 `%LOCALAPPDATA%\KoEnVue\` 로 config/log 를 자동 fallback. 사용자별 격리 + Admin 토큰 불요. Tray.cs 의 `OpenUpdatePage` URL prefix 화이트리스트는 asInvoker 후에도 유지(외부 응답을 그대로 ShellExecute 에 넘기면 사용자 컨텍스트 임의 핸들러 실행으로 번질 수 있음).
2. **`supportedOS` (`compatibility.v1`)** — Win10/11 단일 GUID `{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}`. 이 블록이 없으면 Windows 가 `GetVersionEx`/`RtlGetVersion` 등 일부 API 에 legacy compatibility shim 을 적용해 Win8 로 자기 신원을 위장한다. 본 앱은 `DwmGetColorizationColor` / personalization accent / Win11 Snap Layout 인지 등 Win10 1607+ API 만 사용하므로 더 오래된 OS 는 명시적으로 unsupported.
3. **`dpiAwareness` (`SMI/2016/WindowsSettings`) + `dpiAware` (`SMI/2005/WindowsSettings`) 페어** — `PerMonitorV2` 우선, fallback `true/pm`. Windows 10 1703 이전에선 `dpiAwareness` 가 무시되고 `dpiAware` 의 `true/pm` 이 PerMonitor V1 으로 동작. 모든 GDI / `GetSystemMetricsForDpi` / `AdjustWindowRectExForDpi` 호출은 `Core/Dpi/DpiHelper` 를 통해 per-monitor DPI 를 받는다.
4. **`longPathAware` (`SMI/2016/WindowsSettings`)** — `windowsSettings` 블록 내에 위치. 사용자가 `koenvue_config.json` / `koenvue.log` 를 매우 깊은 디렉토리(>260 chars) 에 두는 시나리오 방어. **실제 활성 조건**: 시스템 레지스트리 `HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\LongPathsEnabled = 1` 이 별도 필요. manifest 의 `longPathAware` 는 "이 프로세스는 long path 를 받아도 안전" 이라는 *수용성* 선언일 뿐이고, 시스템 차원의 OFF 면 여전히 MAX_PATH 가 적용된다. 따라서 만 명시했다 해서 코드 측 path 처리가 변경되어야 하는 건 아니다 — `Path.Combine` + `AppContext.BaseDirectory` 기반 portable 정책은 그대로 유효.

**의도적 미선언**: `gdiScaling` (`SMI/2017/WindowsSettings`). 본 앱은 PerMonitorV2 인지 + 자체 DPI 스케일링 핸들링이라 GDI auto-scaling 은 무의미하며, `gdiScaling=true` 는 legacy unaware/system-aware 프로세스용 옵션이다. 혼선 회피 목적으로 manifest 에서 명시적으로 빼둔다.

PE 임베드 검증: PowerShell + Win32 `FindResource(hMod, MAKEINTRESOURCE(1), RT_MANIFEST=24)` 로 publish exe 의 manifest 리소스를 추출하면 위 4 선언이 그대로 들어 있어야 한다. 빌드 시점에 manifest XML 이 malformed 이면 `ResourceUpdate` 가 실패해 build error 로 즉시 노출 (실패-가시화 경로).
