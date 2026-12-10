using KoEnVue.App.Config;
using KoEnVue.App.Models;
using KoEnVue.App.UI;
using KoEnVue.Core.Logging;
using KoEnVue.Core.Native;

namespace KoEnVue;

/// <summary>
/// 한/영 배지 좌클릭 일시 숨김 · 드래그 승격 · 위치 저장.
/// </summary>
internal static partial class Program
{
    /// <summary>
    /// 오버레이 좌버튼 다운 — 캡처 + 원점 기록. 이후 MOVE 에서 드래그 승격, UP 에서 클릭 숨김.
    /// </summary>
    private static void BeginOverlayPointerTrack()
    {
        User32.SetCapture(_hwndOverlay);
        User32.GetCursorPos(out POINT pt);
        _overlayDragOriginX = pt.X;
        _overlayDragOriginY = pt.Y;
        _overlayDragPending = true;
        _overlayDragPromoted = false;
    }

    /// <summary>
    /// 캡처 중 마우스 이동이 시스템 드래그 임계를 넘고 drag_modifier 가 맞으면
    /// 네이티브 HTCAPTION 드래그로 승격한다.
    /// </summary>
    private static void TryPromoteOverlayDrag(IntPtr hwnd)
    {
        if (!User32.GetCursorPos(out POINT pt)) return;

        int cxDrag = User32.GetSystemMetrics(Win32Constants.SM_CXDRAG);
        int cyDrag = User32.GetSystemMetrics(Win32Constants.SM_CYDRAG);
        int dx = Math.Abs(pt.X - _overlayDragOriginX);
        int dy = Math.Abs(pt.Y - _overlayDragOriginY);
        if (dx < cxDrag && dy < cyDrag) return;
        if (!IsDragModifierPressed(_config.DragModifier)) return;

        _overlayDragPromoted = true;
        _overlayDragPending = false; // 네이티브 sizemove 로 이관 — LBUTTONUP 재진입 방지
        User32.ReleaseCapture();
        // 화면 좌표를 lParam 에 담아 기존 ENTERSIZEMOVE / MOVING / EXITSIZEMOVE 경로 재사용.
        // 멀티모니터 음수 좌표도 LOWORD/HIWORD 로 올바르게 패킹 (부호 확장 방지).
        int packed = (pt.X & (int)Win32Constants.LOWORD_MASK)
            | ((pt.Y & (int)Win32Constants.LOWORD_MASK) << 16);
        User32.SendMessageW(hwnd, Win32Constants.WM_NCLBUTTONDOWN,
            (IntPtr)Win32Constants.HTCAPTION, (IntPtr)packed);
    }

    /// <summary>
    /// 좌버튼 업 — 승격되지 않은 짧은 클릭이면 일시 숨김(클릭 자리 마우스 통과).
    /// </summary>
    private static void EndOverlayPointerTrack(bool dismissIfClick)
    {
        _overlayDragPending = false;
        if (User32.GetCapture() == _hwndOverlay)
            User32.ReleaseCapture();

        if (!dismissIfClick || _overlayDragPromoted) return;
        if (_config.UserHidden || !_indicatorVisible) return;

        _clickDismissed = true;
        HideOverlay("click dismiss");
    }

    /// <summary>
    /// 현재 드래그 활성 키 설정에 해당하는 모디파이어가 눌려 있는지 확인.
    /// None 모드는 항상 true — 임계 초과 시 드래그 승격 가능.
    /// WM_MOUSEMOVE 메인 스레드에서 호출 — GetAsyncKeyState 스레드 제약 없음.
    /// </summary>
    private static bool IsDragModifierPressed(DragModifier mode)
    {
        if (mode == DragModifier.None) return true;

        bool ctrl = (User32.GetAsyncKeyState(Win32Constants.VK_CONTROL) & Win32Constants.KEY_PRESSED) != 0;
        bool alt  = (User32.GetAsyncKeyState(Win32Constants.VK_MENU) & Win32Constants.KEY_PRESSED) != 0;
        return mode switch
        {
            DragModifier.Ctrl    => ctrl && !alt,
            DragModifier.Alt     => alt && !ctrl,
            DragModifier.CtrlAlt => ctrl && alt,
            _                    => true,
        };
    }

    /// <summary>
    /// 오버레이 드래그 종료 → 새 위치를 현재 앱에 저장.
    /// 시스템 입력 프로세스(시작 메뉴, 검색 창)는 z-band 한계로 창 위에 띄울 수 없어
    /// 사용자가 드래그해 옮긴 위치가 가려지면 다시 잡을 수 없게 된다.
    /// 저장하지 않고 항상 기본 위치를 사용한다.
    /// </summary>
    private static void HandleOverlayDragEnd()
    {
        var (x, y, hiddenOnDragEnd) = Overlay.EndDrag();

        // 드래그 중(sizemove 루프 안)에 시작된 슬라이드·강조 팝을 끝내고 애니메이터 기준 좌표를 놓은 자리로 맞춘다 —
        // 남은 프레임이 드래그 전 좌표로 블리트해 배지가 놓은 자리에서 옛 자리로 튀었다 (bug-hunt 2026-11-05).
        Animation.CancelMotion(x, y);

        // 드래그 중 보류됐던 숨김이 여기서 적용됐다면 가시 플래그도 내려야 한다 — 이 경로의 Hide 는
        // 애니메이션의 onHide 래퍼를 거치지 않아 §N-34 의 onHidden 훅이 발화하지 않는다.
        // 놓치면 창은 숨겨졌는데 메인·감지 로직은 "보이는 중" 으로 오판한 채 남는다 (확정 #13).
        if (hiddenOnDragEnd)
            _indicatorVisible = false;

        // 저장 대상은 드래그를 **시작한** 앱이다(확정 #18 — 필드 주석 참조). ENTERSIZEMOVE 를 거치지 않은
        // 종료(대상 미기록)면 현재 값으로 폴백.
        IntPtr targetHwnd = _dragTargetHwnd != IntPtr.Zero ? _dragTargetHwnd : _lastForegroundHwnd;
        string targetProcess = _dragTargetHwnd != IntPtr.Zero ? _dragTargetProcess : _currentProcessName;
        _dragTargetHwnd = IntPtr.Zero;
        _dragTargetProcess = "";
        if (targetHwnd != _lastForegroundHwnd)
            Logger.Debug($"Foreground changed during drag; saving for drag target {targetProcess}");

        if (DefaultConfig.IsSystemInputProcess(targetProcess))
        {
            Logger.Debug($"Skip saving indicator position for system input process: {targetProcess}");
            ShowAfterDrop(x, y, targetHwnd, hiddenOnDragEnd);
            return;
        }

        AppConfig targetConfig = targetHwnd != IntPtr.Zero
            ? Settings.ResolveForApp(_config, targetHwnd) ?? _config
            : _config;
        if (targetConfig.PositionMode == PositionMode.Window)
        {
            // 창 기준 모드: 절대좌표 → 창 기준 상대 오프셋으로 변환 후 저장.
            // 상대값은 창 프레임 기준이므로 저장 전 work-area 클램프를 하지 않는다
            // (클램프하면 오프셋이 오염됨). 표시용 절대좌표만 Show 직전에 클램프.
            if (targetProcess.Length > 0)
            {
                RelativePositionConfig? rel =
                    Overlay.ComputeRelativeFromCurrentPosition(targetHwnd);
                if (rel is not null)
                {
                    var positions = new Dictionary<string, int[]>(
                        _config.IndicatorPositionsRelative)
                    {
                        [targetProcess] = [(int)rel.Corner, rel.DeltaX, rel.DeltaY]
                    };
                    _config = _config with { IndicatorPositionsRelative = positions };
                    // 저장 + 병합 시 전이 재적용까지 (확정 #1·#15·#28). 드래그 경로는 자체 전이
                    // 적용자가 없으므로, 병합으로 들어온 값은 전적으로 헬퍼에 의존한다.
                    SaveAndSync();
                    Logger.Debug($"Saved relative position for {targetProcess}: "
                        + $"corner={rel.Corner}, delta=({rel.DeltaX}, {rel.DeltaY}) logical px");
                }
            }
        }
        else
        {
            // 고정 모드: 저장 전 work area 로 클램프 — koenvue_config.json 에 off-screen 좌표가
            // 영구 기록되지 않도록 방어. 읽기 경로(GetAppPositionFixed)도 클램프하지만
            // 저장 시점에 정제해 두면 설정 파일 값 품질이 보장된다.
            (x, y) = ClampToVisibleArea(x, y);

            if (targetHwnd != IntPtr.Zero)
            {
                // 프로세스명을 함께 담아야 HWND 재활용을 조회 시점에 걸러낼 수 있다 (§L).
                PruneHwndPositions();
                _hwndPositions[targetHwnd] = (x, y, targetProcess);
            }
            if (targetProcess.Length > 0)
            {
                var positions = new Dictionary<string, int[]>(_config.IndicatorPositions)
                {
                    [targetProcess] = [x, y]
                };
                _config = _config with { IndicatorPositions = positions };
                // 저장 + 병합 시 전이 재적용까지 (확정 #1·#15·#28). 드래그 경로는 자체 전이
                // 적용자가 없으므로, 병합으로 들어온 값은 전적으로 헬퍼에 의존한다.
                SaveAndSync();
                Logger.Debug($"Saved indicator position for {targetProcess}: ({x}, {y})");
            }
        }
        // Window 모드: 상대 저장은 드래그 원좌표 기준 유지, Show 만 화면 안으로.
        // Fixed 모드는 위에서 이미 클램프됨(idempotent).
        (x, y) = ClampToVisibleArea(x, y);
        ShowAfterDrop(x, y, targetHwnd, hiddenOnDragEnd);
    }

    /// <summary>
    /// 드롭 뒤 화면 정리. 드래그 중 보류된 숨김이 적용됐으면 다시 그리지 않는다.
    ///
    /// <para>
    /// <b>드래그 중 다른 앱이 앞으로 왔으면</b>(Alt+Tab·알림 창) 지금 앞의 앱 기준으로 다시 배치한다 (bug-hunt 2026-11-05).
    /// 놓은 자리는 끌기 시작한 앱 기준으로 저장되지만(확정 #18), 종전엔 그 자리에 <b>새 앱의 색·배율</b>로 그린 채 끝나
    /// 새 앱의 다음 IME·포커스 이벤트까지 엉뚱한 자리에 남았다 — 감지 루프는 이미 새 앱의 위치 메시지를 보냈으므로 다시
    /// 보내지 않는다.
    /// </para>
    /// </summary>
    private static void ShowAfterDrop(int x, int y, IntPtr dragTargetHwnd, bool hiddenOnDragEnd)
    {
        if (hiddenOnDragEnd) return;
        // 드래그 중(sizemove 루프 안)에 숨김이 시작됐으면 다시 그리지 않는다 (bug-hunt 2026-12-10). 리로드로 켜진 배지 숨김(user_hidden)·잠금·
        // 주인 앱 끄기·비한국어 숨김은 페이드아웃을 시작하고 가시 플래그를 내리는데, 숨김 자체는 페이드가 끝나야 걸려 놓는 시점엔
        // 보류분이 없다. 종전엔 그 상태로 다시 띄워 user_hidden 이 켜진 채 배지가 굳거나, 끈 앱 위에 글로벌 스타일로 다시 그렸다.
        // 남은 페이드는 놓은 자리에서 끝난다(EndDrag 가 좌표를 맞췄다).
        if (!_indicatorVisible || _config.UserHidden || IsHiddenByLock) return;

        if (dragTargetHwnd != IntPtr.Zero && dragTargetHwnd != _lastForegroundHwnd && _lastForegroundHwnd != IntPtr.Zero)
        {
            if (TryResolveCurrent(out AppConfig fgResolved))
                ShowIndicatorAtForeground(_lastImeState, fgResolved, imeChanged: false);
            else
                HideOverlay("drag ended while a disabled app is in front");
            return;
        }

        // 새 위치의 모니터 DPI로 리소스 재생성 — 표시 경로라 글로벌 폴백(ResolveCurrent)을 쓰지 않는다 (TryResolveCurrent 주석).
        if (TryResolveCurrent(out AppConfig resolved))
            Overlay.Show(x, y, _lastImeState, resolved);
        else
            HideOverlay("drag ended over a disabled app");
    }
}
