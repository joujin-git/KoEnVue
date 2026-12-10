using System.Runtime.InteropServices;
using KoEnVue.App.Config;
using KoEnVue.App.Detector;
using KoEnVue.App.Models;
using KoEnVue.Core.Color;
using KoEnVue.Core.Dpi;
using KoEnVue.Core.Native;
using KoEnVue.Core.Windowing;

namespace KoEnVue.App.UI;

/// <summary>
/// 정적 파사드 — LayeredOverlayBase 엔진에 AppConfig + ImeState를 합성해 위임.
/// 모든 호출은 메인 스레드에서만 수행. Program.cs / Animation.cs / Tray.cs의 기존 호출
/// 표현식(<c>Overlay.X(...)</c>)은 변경되지 않는다.
/// <para>
/// 파사드에 남는 상태는 <c>_config</c>(AppConfig 캐시) + <c>_engine</c>(LayeredOverlayBase
/// 인스턴스) 단 2개 필드. 리소스 생명주기·드래그·DPI 처리·premultiplied alpha·블리트는 전부
/// 엔진이 소유하며, 파사드는 ImeState + AppConfig → OverlayStyle 변환과 실제 GDI 그리기
/// 콜백(<see cref="OnRenderToDib"/>)만 담당한다.
/// </para>
/// </summary>
internal static class Overlay
{
    // ================================================================
    // 상태 (Stage 4-A: 2개 필드만 유지)
    // ================================================================

    private static LayeredOverlayBase _engine = null!;

    // Stage 3-A: 현재 AppConfig 캐시. Initialize/HandleConfigChanged 시점에 주입.
    // PR-13 이후로 렌더 경로(<see cref="Show"/>, <see cref="UpdateColor"/>) 는 호출자가
    // per-app resolved AppConfig 를 명시 인자로 전달하므로 이 필드를 직접 읽지 않는다.
    // 잔존 사용처: <see cref="HandleDpiChanged"/> 의 캐시 재빌드 (글로벌 기준), 드래그
    // 경로(<see cref="HandleMoving"/>), 기본 위치 계산(<see cref="GetDefaultPosition"/>) 등
    // per-app 으로 갈래야 갈 길 없는 글로벌-only 경로.
    private static AppConfig _config = null!;

    // CAPS LOCK 토글 상태. Program.cs의 메인 스레드 WM_TIMER 폴러가 SetCapsLock으로 주입한다.
    // BuildStyle이 매 렌더마다 읽어 OverlayStyle.CapsLockOn 필드에 반영 — record 값 동등성
    // 비교를 통해 상태 전환 시 DIB 재렌더가 자동으로 일어난다.
    private static bool _capsLockOn;

    // ================================================================
    // 초기화 / 해제
    // ================================================================

    public static void Initialize(IntPtr hwndOverlay, AppConfig config)
    {
        _config = config;
        // 사용자가 CAPS LOCK을 이미 켠 상태로 앱을 시작해도 첫 렌더가 정확하도록 초기값 주입.
        // Program.cs의 WM_TIMER 폴러도 같은 초기값을 읽어 첫 틱에서 중복 WM_TIMER 콜백이
        // Overlay.UpdateColor를 발생시키지 않는다.
        _capsLockOn = (User32.GetKeyState(Win32Constants.VK_CAPITAL) & 1) != 0;
        _engine = new LayeredOverlayBase(hwndOverlay, OnRenderToDib);
        // DIB/HFONT 사전 생성 — 첫 Show 이전에 호출되는 GetDefaultPosition 경로가
        // _currentHeight > 0을 가정하므로 초기화 시점에 리소스를 warming한다. 그리기는 생략.
        _engine.PrepareResources(BuildStyle(config, ImeState.Hangul));
    }

    public static void Dispose()
    {
        _engine?.Dispose();
    }

    // ================================================================
    // Public API (Program.cs / Animation.cs / Tray.cs에서 호출)
    // ================================================================

    /// <summary>
    /// 지정 좌표에 한/영 배지 렌더 + UpdateLayeredWindow.
    /// 좌표가 속한 모니터 DPI로 리소스 갱신.
    /// PR-13 이후 <paramref name="config"/> 는 호출자가 per-app resolved AppConfig 를
    /// 전달한다 (글로벌 _config 대신) — `app_profiles` 의 시각 필드 override 가 본 렌더까지 도달.
    /// </summary>
    public static void Show(int x, int y, ImeState state, AppConfig config)
    {
        _engine.Show(x, y);
        _engine.Render(BuildStyle(config, state));
    }

    /// <summary>
    /// 즉시 색상 변경 (비트맵 갱신 + premultiply).
    /// PR-13 이후 <paramref name="config"/> 인자 명시 — per-app resolved 가 렌더까지 도달.
    /// </summary>
    public static void UpdateColor(ImeState state, AppConfig config)
    {
        _engine.Render(BuildStyle(config, state));
    }

    /// <summary>
    /// 블리트 없이 DIB 만 <paramref name="state"/>/<paramref name="config"/> 모양으로 다시 그린다 — 다음 애니메이션
    /// 프레임이 올린다. 강조 팝 중 색 갱신, 위치 계산 전 크기 확정에 쓴다(<see cref="LayeredOverlayBase.Paint"/>).
    /// </summary>
    public static void Paint(ImeState state, AppConfig config)
    {
        _engine.Paint(BuildStyle(config, state));
    }

    /// <summary>페이드 프레임: SourceConstantAlpha만 변경.</summary>
    public static void UpdateAlpha(byte alpha)
    {
        _engine.UpdateAlpha(alpha);
    }

    /// <summary>슬라이드 프레임: 위치만 변경 (비트맵 불변).</summary>
    public static void UpdatePosition(int x, int y)
    {
        _engine.UpdatePosition(x, y);
    }

    /// <summary>슬라이드+강조 합성 중 위치 추적 (blit 없이).</summary>
    public static void TrackPosition(int x, int y)
    {
        _engine.TrackPosition(x, y);
    }

    /// <summary>강조 프레임: 중심 기준 확대.</summary>
    public static void UpdateScaledSize(int x, int y, int w, int h, byte alpha)
    {
        _engine.UpdateScaledSize(x, y, w, h, alpha);
    }

    /// <summary>ShowWindow(SW_HIDE) + 상태 리셋.</summary>
    public static void Hide()
    {
        _engine.Hide();
    }

    /// <summary>DPI 변경 시 HFONT/DIB 재생성.</summary>
    public static void HandleDpiChanged()
    {
        _engine.HandleDpiChanged();
        RebuildResources();
    }

    /// <summary>
    /// 배지 창이 받은 WM_DPICHANGED. 엔진이 이미 그 DPI 면 할 일이 없어 false — Show 가 새 모니터 DPI 로 맞춘 뒤
    /// 블리트(UpdateLayeredWindow) 안에서 **중첩 도착**한 사본이다(확정 #37). 다르면(모니터 배율 설정 변경 등)
    /// <see cref="HandleDpiChanged()"/> 와 같이 재생성하고 true — 호출자가 가시 배지를 다시 그린다.
    /// </summary>
    public static bool HandleWindowDpiChanged(uint newDpiX)
    {
        if (_engine.IsAtDpi(newDpiX)) return false;
        HandleDpiChanged();
        return true;
    }

    /// <summary>설정 변경 시 전체 리소스 리빌드.</summary>
    public static void HandleConfigChanged(AppConfig config)
    {
        _config = config;
        _engine.HandleDpiChanged();  // 캐시 무효화 (DPI뿐 아니라 폰트/라벨 모두)
        RebuildResources();
    }

    /// <summary>
    /// 캐시 무효화 직후 리소스 재생성 — 이후 UpdateAlpha/Show 가 유효한 _currentWidth/Height 를 기대한다.
    /// 그린 적이 있으면 **그 모양으로 다시 그린다**: 재생성된 DIB 는 픽셀이 0 이라, 가시 플래그가 이미 내려간
    /// 페이드아웃 구간(RefreshVisibleIndicator 가 건너뜀)에 남은 페이드 프레임이 빈 DIB 를 블리트해 배지가
    /// 뚝 사라졌다(bug-hunt 2026-11-04 확정 #10). 그린 적이 없으면(부팅 직후) 글로벌 기준 크기만 잡는다 —
    /// 상태 필드는 DIB 치수에 영향이 없으므로 임의 상태 OK.
    /// </summary>
    private static void RebuildResources()
    {
        if (!_engine.RepaintLastPainted())
            _engine.PrepareResources(BuildStyle(_config, ImeState.Hangul));
    }

    /// <summary>
    /// 드래그 시작 (WM_ENTERSIZEMOVE). Stage 3-A: config 레코드 대신 primitive bool.
    /// </summary>
    public static void BeginDrag(bool snapToWindows)
    {
        _engine.BeginDrag(snapToWindows);
    }

    /// <summary>
    /// WM_MOVING 핸들러. Stage 3-A: config 레코드 대신 primitive 두 개.
    /// 드래그 중 DPI 전환 시 리렌더용 OverlayStyle을 매 틱 합성해 엔진에 전달.
    /// </summary>
    public static bool HandleMoving(ref RECT movingRect, ImeState state, bool snapToWindows, int snapThresholdPx, int snapGapPx)
    {
        return _engine.HandleMoving(ref movingRect, BuildStyle(_config, state), snapToWindows, snapThresholdPx, snapGapPx);
    }

    /// <summary>
    /// 드래그 종료 (WM_EXITSIZEMOVE). <c>Hidden</c> 이면 드래그 중 보류됐던 숨김이 여기서 적용된 것으로,
    /// 이 경로는 애니메이션의 <c>onHide</c> 래퍼를 거치지 않으므로 <b>호출자가 가시 플래그를 직접
    /// 내려야 한다</b> (릴리즈 리뷰 2026-08-01 확정 #13).
    /// </summary>
    public static (int x, int y, bool Hidden) EndDrag()
    {
        return _engine.EndDrag();
    }

    /// <summary>SetWindowPos HWND_TOPMOST 재적용.</summary>
    public static void ForceTopmost()
    {
        _engine.ForceTopmost();
    }

    /// <summary>강조 스케일 계산용.</summary>
    public static (int w, int h) GetBaseSize() => _engine.GetBaseSize();

    /// <summary>강조 중심점 계산용.</summary>
    public static (int x, int y) GetLastPosition() => _engine.GetLastPosition();

    /// <summary>그 좌표의 모니터 DPI 가 지금 리소스와 같은가 (블리트 없음).</summary>
    public static bool IsAtDpiForPoint(int x, int y) => _engine.IsAtDpiForPoint(x, y);

    /// <summary>현재 가시성.</summary>
    public static bool IsVisible => _engine.IsVisible;

    /// <summary>
    /// CAPS LOCK 토글 상태 주입. Program.cs의 메인 스레드 WM_TIMER 폴러가 호출.
    /// 실제 재렌더는 호출자가 이후 <see cref="UpdateColor"/>로 트리거한다 — 이 메서드는
    /// 필드 갱신만 담당하므로 인디가 숨겨진 상태에서도 다음 표시 시점에 정확히 반영된다.
    /// </summary>
    public static void SetCapsLock(bool capsLockOn)
    {
        _capsLockOn = capsLockOn;
    }

    // ================================================================
    // GetDefaultPosition + ComputeAnchorFromCurrentPosition (system input 특수 로직 포함)
    // ================================================================

    /// <summary>시스템 입력 프로세스 기본 위치의 창 상단 여백 (DPI 스케일링 전 px).</summary>
    private const int SystemInputGapLogicalPx = 4;

    /// <summary>
    /// 시스템 입력 창(시작 메뉴·검색 창)의 <b>그림자 바깥 끝</b>에서 <b>눈에 보이는 테두리 선</b>까지의 가로 거리 (DPI 스케일링 전 px).
    /// 프레임·포인터 판정이 알려 주는 왼쪽 끝은 그림자 여백까지 포함한 값이라, 거기에 배지를 두면 배지가 창 테두리보다 이만큼
    /// 바깥에 놓인다 — 작업 표시줄 맞춤이 왼쪽이면 그 끝이 화면 끝과 겹쳐 배지가 모니터 왼쪽에 딱 붙어 보였다(사용자 실기
    /// 2026-12-10). 실측(3440×1440·100%, 캡처의 픽셀 값): 시작 메뉴 — 판정 왼쪽 끝 1150, 테두리 선 1162 / 검색 창 — 프레임 왼쪽 983,
    /// 테두리 선 995. 둘 다 12px. 다른 배율에서는 재지 않았다 — Win11 플라이아웃 여백이 논리 px 로 정해진다고 보고 배율을 곱한다.
    /// </summary>
    internal const int SystemInputEdgeInsetLogicalPx = 12;

    /// <summary>
    /// 배지를 창의 보이는 테두리 선에서 다시 안쪽으로 들이는 거리 (DPI 스케일링 전 px) — 측정값이 아니라 디자인 선택이다(사용자 결정 2026-12-10:
    /// 「24픽셀 오른쪽으로 — 모니터 왼쪽에서 좀 떨어져 있어야 여유가 있어 보인다」). 그림자 여백 12 + 이 값 12 = 24. 테두리 선에 딱 맞추면
    /// 작업 표시줄 맞춤이 왼쪽일 때 배지가 화면 끝에서 12px 밖에 안 떨어지고, 창의 둥근 모서리(반지름 8px) 바로 위에 걸린다.
    /// </summary>
    internal const int SystemInputBadgeIndentLogicalPx = 12;

    /// <summary>
    /// 직전 시스템 입력 프로세스에서 관찰된 유효(비전체화면) DWM 프레임.
    /// StartMenuExperienceHost처럼 CoreWindow가 화면 전체를 덮는 경우,
    /// 직전 SearchHost 등이 남긴 실제 패널 프레임을 재사용해 위치를 보정한다.
    /// 메인 스레드에서만 접근하므로 동기화 불필요.
    /// </summary>
    private static RECT _lastValidSystemInputFrame;

    /// <summary>
    /// 시스템 입력 패널 프레임 캐시를 비운다 (PR-26). 메인 스레드 전용.
    /// HideOverlay 등에서 호출 — 닫힌 SearchHost/StartMenu 좌표에 그리는 stale 경로 차단.
    /// SearchHost→StartMenu 가시 전환은 Hide 를 타지 않으므로 보정 캐시는 그 경로에서 유지된다.
    /// </summary>
    public static void ClearLastValidSystemInputFrame()
        => _lastValidSystemInputFrame = default;

    /// <summary>
    /// CAPS LOCK 테두리 두께 — IndicatorScale 1 당 logical px (DPI 스케일링 전). 배지 둘레에 CapsLock 색(기본 보라)으로
    /// 그린다 — 예전 좌우 흰 막대는 글자 옆에 붙어 눈에 덜 띄었고, 막대를 보라로 바꾸면 파란 배지 위에서 묻혔다
    /// (2026-11-04 시안 비교로 테두리 선택, 두께는 기본 배율 2.0 실기 확인으로 2→3→4 = 배율당 2).
    /// 다른 배지 치수처럼 IndicatorScale 을 곱한다 — 고정 4px 이면 배율 1·높이 12 배지에서 안쪽이 4px 만 남아
    /// 글자에 닿았다(release-review 2026-11-04). 켜져 있으면 사용자 보더(BorderWidth) 자리를 대신한다.
    /// </summary>
    private const double CapsLockBorderWidthPerScale = 2.0;

    /// <summary>
    /// CAPS LOCK 배지 테두리에 섞는 흰색 비율 — 테두리는 CapsLock 색(기본 #9333EA)의 연한 버전(기본 → #C48FF3).
    /// 진한 보라는 배지에서 너무 강했다(2026-11-04 사용자 요청, 흰색 30/45/60% 시안 중 45% 선택). 설정 색 자체를
    /// 연하게 바꾸지 않는 이유: 커서 헤일로는 안개에 흰색을 77% 섞어 그려 연보라면 보라 띠가 흰색에 묻힌다(렌더 비교).
    /// </summary>
    private const double CapsLockBorderWhiteMix = 0.45;

    /// <summary>
    /// 시스템 입력 창에서 배지의 가로 위치 — 창의 왼쪽 끝(그림자 바깥, <see cref="SystemInputPanelProbe.ResolveVisibleLeft"/>)에
    /// 그림자 여백(→ 보이는 테두리 선)과 들여쓰기를 더한 자리. 계산만 떼어 테스트로 고정한다.
    /// </summary>
    internal static int SystemInputBadgeX(int panelLeft, double monitorDpiScale) =>
        panelLeft + DpiHelper.Scale(SystemInputEdgeInsetLogicalPx + SystemInputBadgeIndentLogicalPx, monitorDpiScale);

    /// <summary>
    /// 앱별 저장 위치가 없을 때 기본 위치.
    /// - 시스템 입력 프로세스(시작 메뉴, 검색 창): 포그라운드 창의 시각적 왼쪽 위 모서리 바로 위쪽.
    ///   창 rect는 DWM extended frame bounds로 받아 invisible resize border를 배제한다.
    ///   config.DefaultIndicatorPosition은 이 분기에 적용되지 않음.
    /// - 일반 프로세스: config.DefaultIndicatorPosition이 있으면 해당 모서리 anchor + delta로 계산,
    ///   없으면 포그라운드 모니터 작업 영역 정중앙 (배지 bbox 중심 정렬).
    /// </summary>
    public static (int x, int y) GetDefaultPosition(IntPtr hwndForeground, string processName)
    {
        IntPtr hMonitor = (hwndForeground != IntPtr.Zero)
            ? User32.MonitorFromWindow(hwndForeground, Win32Constants.MONITOR_DEFAULTTONEAREST)
            : User32.MonitorFromWindow(_engine.Hwnd, Win32Constants.MONITOR_DEFAULTTONEAREST);
        RECT workArea = DpiHelper.GetWorkArea(hMonitor);

        if (DefaultConfig.IsSystemInputProcess(processName)
            && hwndForeground != IntPtr.Zero
            && Dwmapi.TryGetVisibleFrame(hwndForeground, out RECT frame))
        {
            // CoreWindow 계열(StartMenuExperienceHost 등)은 DWM extended frame bounds가
            // 화면 전체를 덮어 시각적 패널 위치를 반영하지 않는다.
            // 직전 SearchHost 등이 남긴 유효 프레임이 있으면 재사용하고,
            // 없으면 일반 기본 위치로 폴스루한다.
            bool isFullScreen = frame.Left <= workArea.Left
                && frame.Top <= workArea.Top
                && frame.Right >= workArea.Right
                && frame.Bottom >= workArea.Bottom;

            if (!isFullScreen)
            {
                _lastValidSystemInputFrame = frame;
            }
            else if (_lastValidSystemInputFrame.Right > _lastValidSystemInputFrame.Left)
            {
                // 캐시된 유효 프레임으로 대체 (SearchHost → StartMenuExperienceHost 전환)
                frame = _lastValidSystemInputFrame;
                isFullScreen = false;
            }

            if (!isFullScreen)
            {
                double monitorDpiScale = DpiHelper.GetScale(hMonitor);
                (int _, int labelH) = _engine.GetBaseSize();
                if (labelH <= 0)
                {
                    // 폴백: IndicatorScale 적용 logical 높이를 현재 DPI로 스케일링.
                    double scale = _config.IndicatorScale;
                    labelH = DpiHelper.Scale(
                        (int)Math.Round(_config.LabelHeight * scale),
                        monitorDpiScale);
                }
                // 가로는 **실제로 보이는 창**의 왼쪽 끝 (2026-12-10). 시작 메뉴가 열려 있을 때의 포그라운드는 검색 프로세스이고 그
                // 프레임은 실제 시작 창보다 좁아, frame.Left 를 그대로 쓰면 검색 창에서는 창 왼쪽 끝인 배지가 시작 메뉴에서는
                // 135px 안쪽에 놓였다(실측 — SystemInputPanelProbe). 세로는 두 창의 프레임 위쪽이 같아 그대로 쓴다.
                // 거기에 그림자 여백(→ 눈에 보이는 테두리 선)과 들여쓰기를 더한다 — 배지는 테두리에서 12px 안쪽에서 시작한다(SystemInputBadgeX).
                int x = SystemInputBadgeX(SystemInputPanelProbe.ResolveVisibleLeft(frame), monitorDpiScale);
                int y = frame.Top - labelH
                    - DpiHelper.Scale(SystemInputGapLogicalPx, monitorDpiScale);
                if (y < workArea.Top) y = workArea.Top;
                return (x, y);
            }
            // 캐시도 없는 경우 → 일반 기본 위치로 폴스루
        }

        // anchor.DeltaX/Y: 논리 px (96 DPI 기준) → 타겟 모니터 DPI 로 물리 px 복원.
        double dpiScale = DpiHelper.GetScale(hMonitor);
        if (_config.DefaultIndicatorPosition is { } anchor)
            return ResolveAnchor(workArea, anchor, dpiScale);

        return ResolveWorkAreaCenter(workArea, dpiScale);
    }

    /// <summary>
    /// 작업 영역 정중앙에 배지 bbox 를 맞춘 좌상단 좌표.
    /// 엔진 미초기화 시 LabelWidth/Height × IndicatorScale 논리 크기를 DPI 스케일해 폴백.
    /// </summary>
    private static (int x, int y) ResolveWorkAreaCenter(RECT workArea, double dpiScale)
    {
        (int w, int h) = _engine.GetBaseSize();
        if (w <= 0 || h <= 0)
        {
            double scale = _config.IndicatorScale;
            w = DpiHelper.Scale((int)Math.Round(_config.LabelWidth * scale), dpiScale);
            h = DpiHelper.Scale((int)Math.Round(_config.LabelHeight * scale), dpiScale);
        }

        int x = workArea.Left + (workArea.Right - workArea.Left - w) / 2;
        int y = workArea.Top + (workArea.Bottom - workArea.Top - h) / 2;
        return (x, y);
    }

    /// <summary>
    /// Corner anchor + 논리 px delta 를 타겟 모니터 DPI 스케일로 승산해 기준 RECT(work area 또는 창
    /// 프레임) 모서리 기준 물리 px 절대 좌표로 변환. <see cref="ResolveAnchor"/>(work area 기준) 과
    /// <see cref="ResolveRelativePosition"/>(창 프레임 기준) 의 동일한 corner 분기 로직을 단일화.
    /// </summary>
    private static (int x, int y) ResolveCornerPosition(RECT frame, Corner corner, int deltaX, int deltaY, double dpiScale)
    {
        int physicalDx = DpiHelper.Scale(deltaX, dpiScale);
        int physicalDy = DpiHelper.Scale(deltaY, dpiScale);
        int x = corner is Corner.TopLeft or Corner.BottomLeft
            ? frame.Left + physicalDx
            : frame.Right + physicalDx;
        int y = corner is Corner.TopLeft or Corner.TopRight
            ? frame.Top + physicalDy
            : frame.Bottom + physicalDy;
        return (x, y);
    }

    /// <summary>work area 기준 Corner anchor → 절대 좌표 (<see cref="ResolveCornerPosition"/> 위임).</summary>
    private static (int x, int y) ResolveAnchor(RECT workArea, DefaultPositionConfig anchor, double dpiScale)
        => ResolveCornerPosition(workArea, anchor.Corner, anchor.DeltaX, anchor.DeltaY, dpiScale);

    /// <summary>
    /// 주어진 frame RECT 의 4 모서리 중 (lastX, lastY) 와 맨해튼 거리가 가장 가까운 모서리를
    /// 찾아 반환한다. delta 는 lastX/Y 와 모서리의 절대 좌표 차이 (물리 px) 그대로다.
    /// <para>
    /// 작업 영역 기준(<see cref="ComputeAnchorFromCurrentPosition"/>) 과 창 프레임 기준
    /// (<see cref="ComputeRelativeFromCurrentPosition"/>) 이 같은 알고리즘을 공유하던 것을
    /// 단일 헬퍼로 통합. 호출자는 RECT 결정 + DPI 정규화 + 결과 타입 래핑만 책임진다.
    /// </para>
    /// </summary>
    private static (Corner corner, int physicalDx, int physicalDy) ComputeCornerAnchor(
        RECT frame, int lastX, int lastY)
    {
        (Corner corner, int dx, int dy) best = (Corner.TopRight, 0, 0);
        long bestDist = long.MaxValue;

        void Consider(Corner c, int ax, int ay)
        {
            int cdx = lastX - ax;
            int cdy = lastY - ay;
            long dist = Math.Abs((long)cdx) + Math.Abs((long)cdy);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = (c, cdx, cdy);
            }
        }

        Consider(Corner.TopLeft, frame.Left, frame.Top);
        Consider(Corner.TopRight, frame.Right, frame.Top);
        Consider(Corner.BottomLeft, frame.Left, frame.Bottom);
        Consider(Corner.BottomRight, frame.Right, frame.Bottom);

        return best;
    }

    /// <summary>
    /// 현재 배지 위치(`_lastX, _lastY`)에서 가장 가까운 모서리를 찾아
    /// DefaultPositionConfig로 환산. 트레이 "기본 위치 → 현재 위치로 설정"에서 호출.
    /// 모니터는 현재 위치 기준으로 판정하므로 사용자가 멀티모니터 중 어느 화면에
    /// 인디를 뒀든 해당 화면의 work area가 anchor 기준이 된다.
    /// <para>
    /// Delta 는 <b>논리 픽셀</b>(96 DPI 기준) 로 저장된다. 서로 다른 DPI 모니터 간 이동 시에도
    /// 모서리 대비 시각적 상대 위치가 보존되도록, 저장 시점 모니터의 DPI 스케일로 나눠 정규화한다.
    /// </para>
    /// 인디가 한 번도 표시된 적이 없어 좌표가 (0,0)이면 null.
    /// </summary>
    public static DefaultPositionConfig? ComputeAnchorFromCurrentPosition()
    {
        (int lastX, int lastY) = _engine.GetLastPosition();
        if (lastX == 0 && lastY == 0)
            return null;

        POINT pt = new(lastX, lastY);
        IntPtr hMonitor = User32.MonitorFromPoint(pt, Win32Constants.MONITOR_DEFAULTTONEAREST);
        RECT workArea = DpiHelper.GetWorkArea(hMonitor);

        var best = ComputeCornerAnchor(workArea, lastX, lastY);

        // 물리 delta 를 저장 시점 모니터 DPI 스케일로 나눠 논리 px 로 정규화해 저장.
        double dpiScale = DpiHelper.GetScale(hMonitor);
        return new DefaultPositionConfig
        {
            Corner = best.corner,
            DeltaX = (int)Math.Round(best.physicalDx / dpiScale),
            DeltaY = (int)Math.Round(best.physicalDy / dpiScale),
        };
    }

    /// <summary>
    /// 현재 배지 위치에서 포그라운드 창의 가장 가까운 모서리를 찾아
    /// RelativePositionConfig로 환산. 트레이 "기본 위치 → 현재 위치로 설정"(창 기준 모드)에서 호출.
    /// <para>
    /// Delta 는 <b>논리 픽셀</b>(96 DPI 기준) 로 저장된다. 서로 다른 DPI 모니터 간 이동 시에도
    /// 창 모서리 대비 시각적 상대 위치가 보존되도록, 저장 시점 모니터의 DPI 스케일로 나눠 정규화한다.
    /// </para>
    /// 인디가 한 번도 표시된 적이 없거나 창 rect를 얻을 수 없으면 null.
    /// </summary>
    public static RelativePositionConfig? ComputeRelativeFromCurrentPosition(IntPtr hwndForeground)
    {
        (int lastX, int lastY) = _engine.GetLastPosition();
        if (lastX == 0 && lastY == 0) return null;
        if (hwndForeground == IntPtr.Zero) return null;
        if (!Dwmapi.TryGetVisibleFrame(hwndForeground, out RECT frame)) return null;

        var best = ComputeCornerAnchor(frame, lastX, lastY);

        // 물리 px → 논리 px 변환. 창이 걸친 모니터의 DPI 스케일로 나눈다.
        // GetScale 이 실패해도 1.0 을 반환하므로 안전.
        double dpiScale = DpiHelper.GetScale(
            User32.MonitorFromWindow(hwndForeground, Win32Constants.MONITOR_DEFAULTTONEAREST));
        return new RelativePositionConfig
        {
            Corner = best.corner,
            DeltaX = (int)Math.Round(best.physicalDx / dpiScale),
            DeltaY = (int)Math.Round(best.physicalDy / dpiScale),
        };
    }

    /// <summary>
    /// RelativePositionConfig + 창 RECT → 절대 화면 좌표로 변환.
    /// ResolveAnchor의 창 기준 버전.
    /// <para>
    /// <paramref name="rel"/>.DeltaX/Y 는 논리 px 로 해석되며, 타겟 창의 모니터 DPI 스케일로
    /// 승산해 물리 px 로 변환 후 창 프레임 모서리에 가산한다. 이를 통해 서로 다른 DPI 모니터에서도
    /// 창 모서리 대비 시각적 상대 위치가 일정하게 유지된다.
    /// </para>
    /// </summary>
    public static (int x, int y) ResolveRelativePosition(RECT windowFrame, RelativePositionConfig rel, double dpiScale)
        => ResolveCornerPosition(windowFrame, rel.Corner, rel.DeltaX, rel.DeltaY, dpiScale);

    /// <summary>
    /// 창 기준 모드의 기본 위치. 저장 위치 없는 앱에 사용.
    /// 시스템 입력 프로세스는 기존 GetDefaultPosition으로 위임.
    /// </summary>
    public static (int x, int y) GetDefaultRelativePosition(
        IntPtr hwndForeground, string processName,
        RelativePositionConfig? configDefault)
    {
        if (DefaultConfig.IsSystemInputProcess(processName))
            return GetDefaultPosition(hwndForeground, processName);

        if (hwndForeground == IntPtr.Zero
            || !Dwmapi.TryGetVisibleFrame(hwndForeground, out RECT frame))
            return GetDefaultPosition(hwndForeground, processName);

        RelativePositionConfig anchor = configDefault ?? new RelativePositionConfig
        {
            Corner = DefaultConfig.DefaultRelativeCorner,
            DeltaX = DefaultConfig.DefaultRelativeOffsetX,
            DeltaY = DefaultConfig.DefaultRelativeOffsetY,
        };
        double dpiScale = DpiHelper.GetScale(
            User32.MonitorFromWindow(hwndForeground, Win32Constants.MONITOR_DEFAULTTONEAREST));
        return ResolveRelativePosition(frame, anchor, dpiScale);
    }

    // ================================================================
    // BuildStyle — ImeState + AppConfig → OverlayStyle
    //
    // ImeState 누출 금지 조건 충족: 이 메서드는 파사드 내부 유일한 state→string 변환 지점이며
    // Core 레이어(LayeredOverlayBase / OverlayStyle)는 ImeState를 전혀 참조하지 않는다.
    // ================================================================

    private static OverlayStyle BuildStyle(AppConfig config, ImeState state)
    {
        double scale = config.IndicatorScale;

        // 상태-라우팅된 색상/텍스트 합성
        (string bgHex, string fgHex, string labelText) = state switch
        {
            ImeState.Hangul => (config.HangulBg, config.HangulFg, config.HangulLabel),
            ImeState.English => (config.EnglishBg, config.EnglishFg, config.EnglishLabel),
            _ => (config.NonKoreanBg, config.NonKoreanFg, config.NonKoreanLabel),
        };

        // IndicatorScale 사전 곱셈 (DPI 미적용 logical px) — DPI는 엔진이 MulDiv로 곱함
        int labelWidthPx = (int)Math.Round(config.LabelWidth * scale);
        int labelHeightPx = (int)Math.Round(config.LabelHeight * scale);
        int borderRadiusPx = (int)Math.Round(config.LabelBorderRadius * scale);
        int borderWidthPx = (int)Math.Round(config.BorderWidth * scale);
        int capsBorderWidthPx = Math.Max(1, (int)Math.Round(CapsLockBorderWidthPerScale * scale));
        int paddingXPx = (int)Math.Round(DefaultConfig.LABEL_PADDING_X * scale);
        int fontSizePx = (int)Math.Round(config.FontSize * scale);

        return new OverlayStyle(
            FontFamily: config.FontFamily,
            FontSizeLogicalPx: fontSizePx,
            IsBold: config.FontWeight == FontWeight.Bold,
            LabelWidthLogicalPx: labelWidthPx,
            LabelHeightLogicalPx: labelHeightPx,
            BorderRadiusLogicalPx: borderRadiusPx,
            BorderWidthLogicalPx: borderWidthPx,
            PaddingXLogicalPx: paddingXPx,
            BgHex: bgHex,
            FgHex: fgHex,
            BorderHex: config.BorderColor,
            LabelText: labelText,
            CapsLockOn: _capsLockOn,
            CapsLockHex: ColorHelper.MixWithWhite(config.CapsLockColor, CapsLockBorderWhiteMix),
            CapsLockBorderWidthLogicalPx: capsBorderWidthPx,
            MeasureLabels: [config.HangulLabel, config.EnglishLabel, config.NonKoreanLabel]
        );
    }

    // ================================================================
    // OnRenderToDib — 실제 GDI 그리기 (LayeredOverlayBase 콜백)
    //
    // 엔진이 DIB 픽셀을 0-클리어하고 _currentFont를 HDC에 SelectObject한 상태로 호출한다.
    // 콜백은 배경 RoundRect → (옵션) 보더 RoundRect → DrawTextW 순서로 그리면 된다.
    // Premultiplied alpha 후처리와 UpdateLayeredWindow는 콜백 반환 후 엔진이 수행.
    // ================================================================

    private static (int w, int h) OnRenderToDib(IntPtr hdc, OverlayStyle style, OverlayMetrics metrics)
    {
        int w = metrics.ScaledWidth;
        int h = metrics.ScaledHeight;

        // 1. NULL_PEN 선택 (RoundRect 1px 검은색 테두리 제거)
        IntPtr oldPen = Gdi32.SelectObject(hdc, Gdi32.GetStockObject(Win32Constants.NULL_PEN));

        // 2. 배경 RoundRect — hBrush 는 try/finally 로 예외 경로에서도 DeleteObject 보장.
        //    색은 HexToLayeredColorRef — 순수 검정은 레이어드 DIB 에서 투명 구멍이 되므로 거의 검정으로.
        uint bgColor = ColorHelper.HexToLayeredColorRef(style.BgHex);
        IntPtr hBrush = Gdi32.CreateSolidBrush(bgColor);
        try
        {
            int radius = metrics.ScaledBorderRadius;
            // 원래 브러시는 **진입 시 한 번** 저장한다. CapsLock 분기가 첫 SelectObject(CapsLock 브러시)의 반환값을
            // 원래 값으로 쓰던 시절엔 그 브러시 생성이 실패(GDI 압박)하면 0 이 저장돼 배경 브러시가 DC 에 선택된 채
            // 남고, 아래 finally 의 DeleteObject 가 '선택된 객체 삭제'로 거부돼 렌더마다 샜다(bug-hunt 2026-11-04 #57).
            IntPtr oldBrush = Gdi32.SelectObject(hdc, hBrush);
            if (style.CapsLockOn && oldBrush != IntPtr.Zero)
            {
                // 2'. CAPS LOCK 테두리 — 배지 전체를 CapsLock 색으로 채우고 안쪽을 배경색으로 다시 채운다.
                //     펜 RoundRect(반폭 인셋)는 모서리에서 테두리 바깥에 배경색이 비집고 나왔다(release-review
                //     2026-11-04, 300% 에서 대각선 ≈2.5px). 채우기는 바깥 윤곽이 배경과 같은 호출이라 어긋남 0
                //     (100~300% GDI 실측). 안쪽 모서리 = 바깥 반지름 − 두께 (동심원).
                int capsW = Math.Max(1, DpiHelper.Scale(style.CapsLockBorderWidthLogicalPx, metrics.DpiScale));
                IntPtr hCapsBrush = Gdi32.CreateSolidBrush(ColorHelper.HexToLayeredColorRef(style.CapsLockHex));
                try
                {
                    if (hCapsBrush != IntPtr.Zero)
                    {
                        Gdi32.SelectObject(hdc, hCapsBrush);
                        Gdi32.RoundRect(hdc, 0, 0, w, h, radius, radius);
                        Gdi32.SelectObject(hdc, hBrush);  // 안쪽은 배경 브러시 — CapsLock 브러시는 여기서 선택 해제
                        int innerRadius = Math.Max(0, radius - 2 * capsW);
                        Gdi32.RoundRect(hdc, capsW, capsW, w - capsW, h - capsW, innerRadius, innerRadius);
                    }
                    else
                    {
                        Gdi32.RoundRect(hdc, 0, 0, w, h, radius, radius);  // 테두리 없이 배경만
                    }
                }
                finally
                {
                    if (hCapsBrush != IntPtr.Zero)
                        Gdi32.DeleteObject(hCapsBrush);
                }
            }
            else
            {
                Gdi32.RoundRect(hdc, 0, 0, w, h, radius, radius);
            }
            if (oldBrush != IntPtr.Zero)
                Gdi32.SelectObject(hdc, oldBrush);

            // 3. 보더 (borderWidth > 0) — hBorderPen 도 중첩 try/finally 로 보호.
            //    CAPS LOCK 테두리가 켜져 있으면 그것이 보더 자리를 대신한다(두 테두리가 겹쳐 그려지지 않게).
            int borderW = metrics.ScaledBorderWidth;
            if (borderW > 0 && !style.CapsLockOn)
            {
                uint borderColor = ColorHelper.HexToLayeredColorRef(style.BorderHex);
                IntPtr hBorderPen = Gdi32.CreatePen(Win32Constants.PS_SOLID, borderW, borderColor);
                try
                {
                    IntPtr hNullBrush = Gdi32.GetStockObject(Win32Constants.NULL_BRUSH);
                    IntPtr oldBorderPen = Gdi32.SelectObject(hdc, hBorderPen);
                    IntPtr oldBorderBrush = Gdi32.SelectObject(hdc, hNullBrush);

                    int halfBorder = borderW / 2;
                    Gdi32.RoundRect(hdc, halfBorder, halfBorder, w - halfBorder, h - halfBorder, radius, radius);

                    Gdi32.SelectObject(hdc, oldBorderBrush);
                    Gdi32.SelectObject(hdc, oldBorderPen);
                }
                finally
                {
                    Gdi32.DeleteObject(hBorderPen);
                }
            }

            // 4. 텍스트 (폰트는 엔진이 사전 SelectObject)
            int oldBkMode = Gdi32.SetBkMode(hdc, Win32Constants.TRANSPARENT);
            uint fgColor = ColorHelper.HexToLayeredColorRef(style.FgHex);
            uint oldTextColor = Gdi32.SetTextColor(hdc, fgColor);

            // textRect를 위로 vOffset만큼 이동 (Top/Bottom 동시) — 높이는 보존되므로
            // DT_VCENTER가 사각형 안에서 셀을 정상 중앙 정렬하고, 사각형 자체가 위로 이동한 만큼
            // 글리프 시각 중심이 DIB 중앙에 정확히 맞춰진다. vOffset의 산출은 LayeredOverlayBase.EnsureFont
            // 의 GetTextMetricsW 분기 참조 ((tmInternalLeading - tmDescent) / 2).
            int vOffset = metrics.TextVCenterOffsetPx;
            var textRect = new RECT { Left = 0, Top = -vOffset, Right = w, Bottom = h - vOffset };
            User32.DrawTextW(hdc, style.LabelText, style.LabelText.Length, ref textRect,
                Win32Constants.DT_CENTER | Win32Constants.DT_VCENTER | Win32Constants.DT_SINGLELINE);

            Gdi32.SetTextColor(hdc, oldTextColor);
            Gdi32.SetBkMode(hdc, oldBkMode);

        }
        finally
        {
            Gdi32.DeleteObject(hBrush);
            Gdi32.SelectObject(hdc, oldPen);
        }

        return (w, h);
    }
}
