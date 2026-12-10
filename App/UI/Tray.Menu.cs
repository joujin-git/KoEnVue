using KoEnVue.App.Bootstrap;
using KoEnVue.App.Config;
using KoEnVue.App.Localization;
using KoEnVue.App.Models;
using KoEnVue.App.Startup;
using KoEnVue.App.UI.Dialogs;
using KoEnVue.Core.Native;
using KoEnVue.Core.Windowing;

namespace KoEnVue.App.UI;

/// <summary>
/// 트레이 팝업 메뉴 빌더. <see cref="Tray"/> 의 partial 분할 (PR-04 god class 분해 후속) —
/// 메뉴 항목 생성 + 라디오/체크 상태 결정만 담당하며, 라이프사이클 / 디스패치 / helpers 는 본 파일이 아니다.
/// </summary>
internal static partial class Tray
{
    /// <summary>
    /// 메뉴를 그릴 때 쓴 설정 — 체크 표시·투명도 라벨이 이 값으로 그려진다. 토글 명령은 **이 값의 반대**를 목표로 삼는다
    /// (<see cref="HandleMenuCommand"/>). 메뉴가 열려 있는 동안(TrackPopupMenu 의 모달 루프) 리로드가 끼면 현재 값이 화면과
    /// 달라지는데, 현재 값을 뒤집으면 사용자가 본 체크와 반대 방향으로 적용됐다 (bug-hunt 2026-11-05). 메인 스레드 전용.
    /// </summary>
    private static AppConfig? _menuSnapshot;

    /// <summary>
    /// 메뉴를 만드는 중이거나 열려 있다 — <see cref="ShowMenu"/> 재진입 가드 (bug-hunt 2026-12-10). 메인 스레드 전용.
    /// </summary>
    private static bool _menuInProgress;

    /// <summary>메뉴를 만드는 중이거나 열려 있는가 — 이때 들어온 우클릭은 <see cref="ShowMenu"/> 가 거절한다.</summary>
    internal static bool IsMenuInProgress => _menuInProgress;

    /// <summary>
    /// 트레이 아이콘 <b>등록에 성공했다고 아는 상태</b>인가 — 배지를 숨긴 뒤 화면에서 되돌릴 경로(트레이 좌클릭·트레이 메뉴)가 있는지의
    /// 기준. 설정값(<c>tray_enabled</c>)이 아니라 등록 결과를 본다: 켜져 있어도 등록이 실패했거나 재시도를 포기했으면 false 다
    /// (릴리즈 리뷰 2026-12-10 3회차). 꺼져 있거나 재등록 중이면 <c>_notifyIcon</c> 이 null 이라 함께 false 다.
    /// <para>
    /// 셸의 실제 상태를 다시 확인하지는 않는다(4회차) — 등록에 성공한 <b>뒤</b> 탐색기가 죽은 구간에는 true 로 남는다. 그 경우는
    /// 탐색기가 다시 뜨며 TaskbarCreated → <see cref="Recreate"/> 가 아이콘을 되살려 되돌릴 경로가 돌아오므로 감수한다. 판정
    /// 시점에 셸에 물어 확인하는 방법은 메뉴 열기·명령 적용 경로에 블로킹 IPC 를 넣게 돼 쓰지 않는다.
    /// </para>
    /// </summary>
    internal static bool IsIconRegistered => _notifyIcon is { IsAdded: true };

    /// <summary>
    /// 「한/영 배지 표시」 항목의 플래그 — <b>체크 = 지금 보이는 중</b>(<c>user_hidden</c> 의 반대, 2026-12-10 라벨을 「숨김」 에서
    /// 「표시」 로 바꾸며 뒤집었다). <b>숨긴 뒤 되돌릴 경로가 없으면 회색</b>이다 (릴리즈 리뷰 2026-12-10).
    /// 트레이 아이콘이 없으면 이 메뉴는 배지 오른쪽 클릭으로만 열리는데, 여기서 배지를 숨기면 오른쪽 클릭할 배지가 없어지고 트레이
    /// 좌클릭·두 번째 실행(<c>user_hidden</c> 이면 표시를 건너뛴다)으로도 되돌릴 수 없어 설정 파일을 직접 고쳐야 했다. 이미 숨김인
    /// 상태(다시 표시하는 방향)는 막지 않는다. 같은 기준을 명령 적용 시점에도 다시 본다(<see cref="HandleMenuCommand"/>) — 메뉴가
    /// 열린 사이 아이콘이 사라질 수 있다.
    /// </summary>
    internal static uint BadgeShownMenuFlags(AppConfig config, bool canUndoHide) =>
        (config.UserHidden ? Win32Constants.MF_UNCHECKED : Win32Constants.MF_CHECKED)
        | (canUndoHide || config.UserHidden ? 0u : Win32Constants.MF_GRAYED);

    /// <summary>
    /// 기본 위치 메뉴가 다루는 위치 모드 — 배지 주인 앱의 per-app 해석. 배지 위치는 앱별 position_mode 로 계산되는데
    /// (2026-11-04 #25), 이 메뉴만 전역 값을 봐서 창 기준 프로필 앱 위에서 「현재 위치로 설정」 을 누르면 고정 모드용 기본
    /// 위치가 바뀌었다 (bug-hunt 2026-11-05).
    /// </summary>
    internal static PositionMode EffectivePositionMode(AppConfig config, IntPtr hwndForeground) =>
        hwndForeground != IntPtr.Zero
            ? Settings.ResolveForApp(config, hwndForeground)?.PositionMode ?? config.PositionMode
            : config.PositionMode;

    /// <summary>
    /// 트레이 우클릭 팝업 메뉴 표시.
    /// </summary>
    /// <param name="hwndForeground">배지 주인 앱 — 기본 위치 메뉴의 위치 모드 판정용.</param>
    internal static void ShowMenu(IntPtr hwndMain, AppConfig config, IntPtr hwndForeground)
    {
        // 트레이 아이콘 등록 여부(_initialized)가 아니라 메인 창만 본다 — 메뉴는 아이콘 상태를 쓰지 않고, 배지 오른쪽 클릭
        // (2026-12-10)은 tray_enabled=false 여도 메뉴를 연다. 아이콘을 끈 사용자에게는 이것이 유일한 메뉴 경로다.
        if (hwndMain == IntPtr.Zero) return;

        // 모달 중에는 메뉴 자체를 열지 않는다 (1차 방어). EnableWindow(owner, false) 는 마우스·키보드만
        // 막을 뿐 explorer 가 post 하는 WM_TRAY_CALLBACK 은 중첩 루프가 그대로 디스패치하므로,
        // 다이얼로그 3종의 진입 경로인 이 메뉴를 여기서 닫아 재진입 자체를 없앤다. 부수적으로 모달 중
        // 색상·투명도·종료 같은 다른 메뉴 명령이 실행되는 위험도 함께 막힌다 (AUDIT-2026-07-30 §A).
        if (ModalDialogLoop.RejectReentry()) return;

        // 메뉴 자신의 재진입도 막는다 (bug-hunt 2026-12-10). 메뉴는 모달 표식을 세우지 않아 위 가드를 통과한다. 만드는 도중의
        // schtasks 대기(최대 3초)나 열린 메뉴의 모달 루프 안에서 두 번째 우클릭이 디스패치되면 이 함수가 중첩 실행돼, 화면의 메뉴가
        // schtasks 를 다시 기다리는 동안 굳고, 스냅샷이 바뀌어 토글이 사용자가 본 체크와 반대로 적용될 수 있었다.
        if (_menuInProgress) return;
        _menuInProgress = true;
        try
        {
            ShowMenuCore(hwndMain, config, hwndForeground);
        }
        finally
        {
            _menuInProgress = false;
        }
    }

    private static void ShowMenuCore(IntPtr hwndMain, AppConfig config, IntPtr hwndForeground)
    {
        // --- 서브메뉴: 투명도 ---
        IntPtr hOpacityMenu = User32.CreatePopupMenu();
        double[] presets = config.TrayQuickOpacityPresets;
        if (presets.Length >= 3)
        {
            User32.AppendMenuW(hOpacityMenu, Win32Constants.MF_STRING, (nuint)IDM_OPACITY_HIGH,
                $"{I18n.OpacityHigh} {presets[0]}");
            User32.AppendMenuW(hOpacityMenu, Win32Constants.MF_STRING, (nuint)IDM_OPACITY_NORMAL,
                $"{I18n.OpacityNormal} {presets[1]}");
            User32.AppendMenuW(hOpacityMenu, Win32Constants.MF_STRING, (nuint)IDM_OPACITY_LOW,
                $"{I18n.OpacityLow} {presets[2]}");

            // Always 모드는 ActiveOpacity 가 실제 적용 값이라 이를 기준으로 라디오 매칭.
            double effectiveOpacity = config.DisplayMode == DisplayMode.Always
                ? config.ActiveOpacity
                : config.Opacity;
            uint opacityCheckId = 0;
            if (Math.Abs(effectiveOpacity - presets[0]) < OpacityTolerance) opacityCheckId = (uint)IDM_OPACITY_HIGH;
            else if (Math.Abs(effectiveOpacity - presets[1]) < OpacityTolerance) opacityCheckId = (uint)IDM_OPACITY_NORMAL;
            else if (Math.Abs(effectiveOpacity - presets[2]) < OpacityTolerance) opacityCheckId = (uint)IDM_OPACITY_LOW;

            if (opacityCheckId != 0)
                User32.CheckMenuRadioItem(hOpacityMenu, (uint)IDM_OPACITY_HIGH, (uint)IDM_OPACITY_LOW,
                    opacityCheckId, Win32Constants.MF_BYCOMMAND);
        }

        // --- 서브메뉴: 크기 배율 (정수 프리셋 5개 + "직접 지정" 다이얼로그) ---
        IntPtr hSizeMenu = User32.CreatePopupMenu();
        for (int n = ScaleIntegerMin; n <= ScaleIntegerMax; n++)
        {
            User32.AppendMenuW(hSizeMenu, Win32Constants.MF_STRING,
                (nuint)(IDM_SIZE_BASE + n - ScaleIntegerMin), I18n.GetSizeLabel(n));
        }

        double currentScale = Math.Clamp(config.IndicatorScale,
            ScaleInputDialog.ScaleMinValue, ScaleInputDialog.ScaleMaxValue);
        bool isIntegerScale = ScaleInputDialog.IsIntegerScale(currentScale);
        // 비정수 배율이면 "직접 지정 (2.3배)" 형태로 값을 라벨에 노출.
        string customLabel = isIntegerScale
            ? I18n.MenuSizeCustom
            : I18n.FormatCustomScaleLabel(currentScale);
        User32.AppendMenuW(hSizeMenu, Win32Constants.MF_STRING,
            (nuint)IDM_SIZE_CUSTOM, customLabel);

        uint sizeCheckId;
        if (isIntegerScale)
        {
            int intScale = Math.Clamp((int)Math.Round(currentScale), ScaleIntegerMin, ScaleIntegerMax);
            sizeCheckId = (uint)(IDM_SIZE_BASE + intScale - ScaleIntegerMin);
        }
        else
        {
            sizeCheckId = (uint)IDM_SIZE_CUSTOM;
        }
        User32.CheckMenuRadioItem(hSizeMenu,
            (uint)IDM_SIZE_BASE,
            (uint)IDM_SIZE_CUSTOM,
            sizeCheckId,
            Win32Constants.MF_BYCOMMAND);

        // --- 서브메뉴: 기본 위치 ---
        IntPtr hDefaultPosMenu = User32.CreatePopupMenu();
        User32.AppendMenuW(hDefaultPosMenu, Win32Constants.MF_STRING,
            (nuint)IDM_DEFAULT_POS_SET_CURRENT, I18n.MenuDefaultPosSetCurrent);
        bool hasDefault = EffectivePositionMode(config, hwndForeground) == PositionMode.Window
            ? config.DefaultIndicatorPositionRelative is not null
            : config.DefaultIndicatorPosition is not null;
        uint resetFlags = Win32Constants.MF_STRING
            | (hasDefault ? 0u : Win32Constants.MF_GRAYED);
        User32.AppendMenuW(hDefaultPosMenu, resetFlags,
            (nuint)IDM_DEFAULT_POS_RESET, I18n.MenuDefaultPosReset);

        // --- 서브메뉴: 위치 모드 ---
        IntPtr hPositionModeMenu = User32.CreatePopupMenu();
        User32.AppendMenuW(hPositionModeMenu, Win32Constants.MF_STRING,
            (nuint)IDM_POSITION_FIXED, I18n.MenuPositionFixed);
        User32.AppendMenuW(hPositionModeMenu, Win32Constants.MF_STRING,
            (nuint)IDM_POSITION_WINDOW, I18n.MenuPositionWindow);
        uint positionModeCheckId = config.PositionMode == PositionMode.Fixed
            ? (uint)IDM_POSITION_FIXED : (uint)IDM_POSITION_WINDOW;
        User32.CheckMenuRadioItem(hPositionModeMenu, (uint)IDM_POSITION_FIXED,
            (uint)IDM_POSITION_WINDOW, positionModeCheckId, Win32Constants.MF_BYCOMMAND);

        // --- 서브메뉴: 드래그 활성 키 ---
        IntPtr hDragModMenu = User32.CreatePopupMenu();
        User32.AppendMenuW(hDragModMenu, Win32Constants.MF_STRING,
            (nuint)IDM_DRAG_MOD_NONE, I18n.MenuDragModifierNone);
        User32.AppendMenuW(hDragModMenu, Win32Constants.MF_STRING,
            (nuint)IDM_DRAG_MOD_CTRL, I18n.MenuDragModifierCtrl);
        User32.AppendMenuW(hDragModMenu, Win32Constants.MF_STRING,
            (nuint)IDM_DRAG_MOD_ALT, I18n.MenuDragModifierAlt);
        User32.AppendMenuW(hDragModMenu, Win32Constants.MF_STRING,
            (nuint)IDM_DRAG_MOD_CTRL_ALT, I18n.MenuDragModifierCtrlAlt);
        uint dragModCheckId = config.DragModifier switch
        {
            DragModifier.Ctrl    => (uint)IDM_DRAG_MOD_CTRL,
            DragModifier.Alt     => (uint)IDM_DRAG_MOD_ALT,
            DragModifier.CtrlAlt => (uint)IDM_DRAG_MOD_CTRL_ALT,
            _                    => (uint)IDM_DRAG_MOD_NONE,
        };
        User32.CheckMenuRadioItem(hDragModMenu, (uint)IDM_DRAG_MOD_NONE,
            (uint)IDM_DRAG_MOD_CTRL_ALT, dragModCheckId, Win32Constants.MF_BYCOMMAND);

        // --- 서브메뉴: 커서 선명도 ---
        IntPtr hCursorDisplayMenu = User32.CreatePopupMenu();
        User32.AppendMenuW(hCursorDisplayMenu, Win32Constants.MF_STRING,
            (nuint)IDM_CURSOR_DISPLAY_SOFT, I18n.MenuCursorDisplaySoft);
        User32.AppendMenuW(hCursorDisplayMenu, Win32Constants.MF_STRING,
            (nuint)IDM_CURSOR_DISPLAY_SHARP, I18n.MenuCursorDisplaySharp);
        User32.AppendMenuW(hCursorDisplayMenu, Win32Constants.MF_STRING,
            (nuint)IDM_CURSOR_DISPLAY_MOTION, I18n.MenuCursorDisplayMotion);
        uint cursorDisplayCheckId = config.CursorDisplayMode switch
        {
            CursorDisplayMode.Sharp => (uint)IDM_CURSOR_DISPLAY_SHARP,
            CursorDisplayMode.Motion => (uint)IDM_CURSOR_DISPLAY_MOTION,
            _ => (uint)IDM_CURSOR_DISPLAY_SOFT,
        };
        User32.CheckMenuRadioItem(hCursorDisplayMenu,
            (uint)IDM_CURSOR_DISPLAY_SOFT, (uint)IDM_CURSOR_DISPLAY_MOTION,
            cursorDisplayCheckId, Win32Constants.MF_BYCOMMAND);

        // --- 대분류 서브메뉴: 한/영 배지 ---
        // 부모가 대상을 밝히므로 자식 라벨에는 "한/영 배지" 접두를 두지 않는다.
        IntPtr hBadgeMenu = User32.CreatePopupMenu();
        User32.AppendMenuW(hBadgeMenu, Win32Constants.MF_POPUP,
            (nuint)(nint)hOpacityMenu, I18n.MenuOpacity);
        User32.AppendMenuW(hBadgeMenu, Win32Constants.MF_POPUP,
            (nuint)(nint)hSizeMenu, I18n.MenuSize);
        uint snapFlags = config.SnapToWindows ? Win32Constants.MF_CHECKED : Win32Constants.MF_UNCHECKED;
        User32.AppendMenuW(hBadgeMenu, snapFlags, (nuint)IDM_SNAP_TO_WINDOWS, I18n.MenuSnapToWindows);
        uint highlightFlags = config.ChangeHighlight ? Win32Constants.MF_CHECKED : Win32Constants.MF_UNCHECKED;
        User32.AppendMenuW(hBadgeMenu, highlightFlags, (nuint)IDM_CHANGE_HIGHLIGHT, I18n.MenuChangeHighlight);
        User32.AppendMenuW(hBadgeMenu, Win32Constants.MF_POPUP,
            (nuint)(nint)hDefaultPosMenu, I18n.MenuDefaultPosition);
        User32.AppendMenuW(hBadgeMenu, Win32Constants.MF_POPUP,
            (nuint)(nint)hPositionModeMenu, I18n.MenuPositionMode);
        User32.AppendMenuW(hBadgeMenu, Win32Constants.MF_POPUP,
            (nuint)(nint)hDragModMenu, I18n.MenuDragModifier);
        User32.AppendMenuW(hBadgeMenu, Win32Constants.MF_STRING, (nuint)IDM_CLEANUP, I18n.MenuCleanup);

        // --- 대분류 서브메뉴: 커서 헤일로 ---
        IntPtr hCursorMenu = User32.CreatePopupMenu();
        User32.AppendMenuW(hCursorMenu, Win32Constants.MF_POPUP,
            (nuint)(nint)hCursorDisplayMenu, I18n.MenuCursorDisplay);
        uint cursorHighlightFlags = config.CursorChangeHighlight ? Win32Constants.MF_CHECKED : Win32Constants.MF_UNCHECKED;
        User32.AppendMenuW(hCursorMenu, cursorHighlightFlags, (nuint)IDM_CURSOR_HIGHLIGHT, I18n.MenuCursorHighlight);

        // --- 메인 메뉴 ---
        IntPtr hMenu = User32.CreatePopupMenu();

        // 헤더 라인 — 메뉴 최상단 단일 진입점. _pendingUpdate 따라 "v{ver} — GitHub" 또는
        // "v{cur} → {newTag} — 다운로드". 볼드 렌더 위해 MF_DEFAULT 플래그 + SetMenuDefaultItem
        // 둘 다 적용 (Win11 일부 환경에서 플래그만으로 시각 적용 안 되는 케이스 보강).
        // _pendingUpdate.Version 은 release tag (v1.0.1) 라 prefix 가 이미 포함됨.
        string headerLabel = _pendingUpdate is not null
            ? $"KoEnVue v{DefaultConfig.AppVersion} → {_pendingUpdate.Version} — {I18n.MenuDownload}"
            : $"KoEnVue v{DefaultConfig.AppVersion} — GitHub";
        User32.AppendMenuW(hMenu,
            Win32Constants.MF_STRING | Win32Constants.MF_DEFAULT,
            (nuint)IDM_HOMEPAGE, headerLabel);
        User32.SetMenuDefaultItem(hMenu, (uint)IDM_HOMEPAGE, 0); // 0 = by command ID (not position)
        User32.AppendMenuW(hMenu, Win32Constants.MF_SEPARATOR, 0, null);

        // 블록 순서: 표시 토글 2종 → 대분류 2종 → 공통(애니메이션) → 앱(시작/관리자) → 상세설정 → 종료.
        // 설정 항목은 대상별 서브메뉴로 접어 최상위를 짧게 유지하되, 표시 토글만은 접지 않고 맨 위에
        // 남긴다 — 가장 자주 쓰는 항목이고, 좌클릭 순환을 끈 환경에서는 유일한 숨김 해제 경로다.
        // AnimationEnabled 는 배지 fade/highlight/slide + 커서 팝의 마스터 스위치 — 두 대분류 직후에 둔다.

        // --- 표시 토글 (MF_CHECKED = 지금 보이는 중) ---
        // 라벨이 "표시" 이므로 체크 = "지금 보임" (2026-12-10 — 「숨김」 라벨 + 체크=숨김 에서 뒤집음). 커서는
        // CursorIndicatorEnabled 가 그대로 "보임" 이고, 배지는 UserHidden 이 숨김 여부라 부정이 붙는다 — 클릭 시 각각 반전.
        User32.AppendMenuW(hMenu, BadgeShownMenuFlags(config, IsIconRegistered), (nuint)IDM_USER_HIDDEN, I18n.MenuShowBadge);
        uint cursorToggleFlags = config.CursorIndicatorEnabled ? Win32Constants.MF_CHECKED : Win32Constants.MF_UNCHECKED;
        User32.AppendMenuW(hMenu, cursorToggleFlags, (nuint)IDM_CURSOR_TOGGLE, I18n.MenuShowCursorHalo);
        User32.AppendMenuW(hMenu, Win32Constants.MF_SEPARATOR, 0, null);

        // --- 대분류 (설정 항목은 여기로 접힌다) ---
        User32.AppendMenuW(hMenu, Win32Constants.MF_POPUP,
            (nuint)(nint)hBadgeMenu, I18n.MenuBadgeGroup);
        User32.AppendMenuW(hMenu, Win32Constants.MF_POPUP,
            (nuint)(nint)hCursorMenu, I18n.MenuCursorGroup);
        User32.AppendMenuW(hMenu, Win32Constants.MF_SEPARATOR, 0, null);

        // --- 공통 (배지·커서 애니메이션 마스터) ---
        uint animationFlags = config.AnimationEnabled ? Win32Constants.MF_CHECKED : Win32Constants.MF_UNCHECKED;
        User32.AppendMenuW(hMenu, animationFlags, (nuint)IDM_ANIMATION_ENABLED, I18n.MenuAnimation);
        User32.AppendMenuW(hMenu, Win32Constants.MF_SEPARATOR, 0, null);

        // --- 앱 (시작 등록·관리자) ---
        bool isStartup = StartupTaskManager.IsStartupRegistered();
        User32.AppendMenuW(hMenu, isStartup ? Win32Constants.MF_CHECKED : Win32Constants.MF_UNCHECKED,
            (nuint)IDM_STARTUP, I18n.MenuStartup);
        // PR-15: 관리자 권한 토글 — UIPI 우회 (admin 콘솔의 한/영 표시). 시작 프로그램 등록 바로 옆에 배치.
        // 체크 표시 = config.AdminElevation OR IsCurrentProcessElevated() (PR-15 후속 fix #4, 2026-05-29).
        // OR 의 이유 — admin 환경 외부 spawn (예: admin Total Commander 가 KoEnVue.exe 실행 시 admin
        // 토큰 상속) 경우, config 가 false 여도 실 권한이 admin 이면 사용자에게 명시적으로 시각 노출.
        // 다른 메뉴 항목 (Snap/Animation 등) 은 config 직접 반영 — admin 항목만 외부 환경 영향 받는
        // 유일한 케이스라 OR 정당. 토글 클릭은 여전히 config 만 변경 (Windows token 모델 한계 — 실
        // 권한은 다음 부팅까지 영향 없음, MessageBoxW 안내가 사용자 가이드).
        //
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
        User32.AppendMenuW(hMenu, adminElevationFlags, (nuint)IDM_ADMIN_ELEVATION, adminElevationLabel);
        User32.AppendMenuW(hMenu, Win32Constants.MF_SEPARATOR, 0, null);
        User32.AppendMenuW(hMenu, Win32Constants.MF_STRING, (nuint)IDM_SETTINGS, I18n.MenuSettings);
        User32.AppendMenuW(hMenu, Win32Constants.MF_SEPARATOR, 0, null);
        User32.AppendMenuW(hMenu, Win32Constants.MF_STRING, (nuint)IDM_EXIT, I18n.MenuExit);

        // --- 표시 (워크어라운드 적용) ---
        _menuSnapshot = config;
        User32.GetCursorPos(out POINT pt);
        User32.SetForegroundWindow(hwndMain);
        User32.TrackPopupMenu(hMenu, Win32Constants.TPM_RIGHTBUTTON,
            pt.X, pt.Y, 0, hwndMain, IntPtr.Zero);
        User32.PostMessageW(hwndMain, Win32Constants.WM_NULL, IntPtr.Zero, IntPtr.Zero);

        // DestroyMenu 는 MF_POPUP 로 부착된 서브메뉴를 **재귀적으로** 파괴한다 — 대분류 도입으로
        // 중첩이 2단(hMenu → hBadgeMenu → hOpacityMenu 등)이 됐지만 해제는 이 한 줄로 끝난다.
        // AppendMenuW(MF_POPUP) 가 모두 성공한 전제이고 P/Invoke 는 BOOL 만 반환해 중단 경로가 없다.
        User32.DestroyMenu(hMenu);
    }
}
