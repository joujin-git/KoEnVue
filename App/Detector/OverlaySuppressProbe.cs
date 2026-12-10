using KoEnVue.App.Config;
using KoEnVue.App.Models;
using KoEnVue.Core.Native;
using KoEnVue.Core.Windowing;

namespace KoEnVue.App.Detector;

/// <summary>
/// 포인터 suppress 판정을 받는 오버레이. 같은 표면이라도 대상마다 숨김 정책이 달라 이 값으로 가른다.
/// </summary>
internal enum OverlaySuppressTarget
{
    /// <summary>
    /// 한/영 배지. 메뉴(<c>#32768</c>)·셸 팝업·<c>SystemHideProcesses</c> 위에서는 숨기지만,
    /// Start/Search(메인 표시 정책)와 바탕화면(<see cref="DefaultConfig.IsDesktopClass"/>)·작업 표시줄
    /// (<see cref="DefaultConfig.IsTaskbarClass"/>) 위에서는 표시 — 포인터가 지나가기만 해서 배지가 사라지지 않게 한다.
    /// </summary>
    Badge,
    /// <summary>
    /// 커서 헤일로. 바탕화면을 뺀 모든 suppress 표면(작업 표시줄 포함) + Start/Search 위에서 숨김 — 셸 표면은
    /// topmost 헤일로를 덮는다(작업 표시줄은 활성화될 때마다 topmost 맨 위로, 시작/검색은 그 위 immersive 밴드).
    /// 바탕화면은 맨 아래 창이라 가려지지 않아 표시(2026-12-10).
    /// 화면 보호기(<c>*.scr</c>) 위는 두 대상 공통 숨김.
    /// </summary>
    CursorHalo,
}

/// <summary>
/// 포인터 아래 창이 셸·컨텍스트 메뉴 suppress 표면인지 판정 (PR-32).
/// 한/영 배지는 FG <see cref="SystemFilter"/> 와 직교하는 WFP 축으로 쓰고,
/// 커서 헤일로는 기존 셸 UI 숨김을 이 헬퍼로 단일화한다 (P4).
/// 대상별 차이는 <see cref="OverlaySuppressTarget"/> 참조.
/// </summary>
internal static class OverlaySuppressProbe
{
    /// <summary>
    /// 클래스/프로세스 문자열만으로 suppress 여부 판정 (단위테스트·캐시 경로용).
    /// </summary>
    internal static bool MatchesSuppressRoot(
        string className,
        string processName,
        AppConfig config,
        OverlaySuppressTarget target)
    {
        if (MatchesSuppressClass(className, config, target))
            return true;

        if (string.IsNullOrEmpty(processName))
            return false;

        // 화면 보호기는 전 화면 topmost 창이라 커서 헤일로가 주기 재-topmost 로 그 위에 올라온다
        // (빈 화면 보호기로 모니터가 꺼진 듯한 상태에서 헤일로만 보이던 문제). 배지·헤일로 모두 숨김.
        if (DefaultConfig.IsScreenSaverProcess(processName))
            return true;

        // 셸의 WinUI 팝업 = Win11 새 컨텍스트 메뉴 — 클래식 메뉴(#32768)처럼 배지·헤일로 공통 숨김 (2026-12-10). 탐색기 창 안의
        // 새 메뉴는 소유자가 탐색기 창이라 소유자 판정(IsSuppressRootOrOwner)으로도 잡히지 않는다.
        if (DefaultConfig.IsShellWinUiPopup(className, processName))
            return true;

        if (target == OverlaySuppressTarget.CursorHalo && DefaultConfig.IsSystemInputProcess(processName))
            return true;

        return SystemFilter.MatchesAny(
            processName, config.SystemHideProcesses, config.SystemHideProcessesUser);
    }

    /// <summary>
    /// 루트 hwnd 에 대해 클래스·프로세스 조회 후 <see cref="MatchesSuppressRoot"/>. <b>private</b> 이다 — 바깥 호출자는 소유자
    /// 사슬까지 보는 <see cref="IsSuppressRootOrOwner"/> 만 쓴다. 커서 헤일로가 이 함수를 직접 불러 소유자 판정을 건너뛴 채
    /// Win11 새 컨텍스트 메뉴 위에 남았다(사용자 실기 2026-12-10) — 접근 수준으로 그 우회를 막는다.
    /// </summary>
    private static bool IsSuppressRoot(IntPtr root, AppConfig config, OverlaySuppressTarget target)
    {
        if (root == IntPtr.Zero) return false;

        string className = WindowProcessInfo.GetClassName(root);
        // 클래스만으로 단락 가능하면 GetProcessName(OpenProcess) 생략.
        if (MatchesSuppressClass(className, config, target))
            return true;

        string processName = WindowProcessInfo.GetProcessName(root);
        return MatchesSuppressRoot(className, processName, config, target);
    }

    /// <summary>
    /// 루트의 <b>소유자</b> 창 하나가 suppress 표면인지 — 클래스 규칙(<see cref="MatchesSuppressClass"/>)에 맞고 <b>루트와 같은
    /// 프로세스</b>일 때 (2026-12-10). 같은 프로세스 조건은 FG 축의 소유자 규칙(<see cref="SystemFilter"/> 조건 4-b)과 같다 — 다른
    /// 앱 창이 셸 창을 소유자로 둔 경우(공용 파일 대화상자 등)는 숨기지 않는다.
    /// </summary>
    internal static bool MatchesSuppressOwner(
        string ownerClassName, string ownerProcessName, string rootProcessName,
        AppConfig config, OverlaySuppressTarget target)
        => MatchesSuppressClass(ownerClassName, config, target)
           && !string.IsNullOrEmpty(ownerProcessName)
           && string.Equals(ownerProcessName, rootProcessName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 루트 창, 이어 그 소유자 사슬(<c>GW_OWNER</c>, 최대 <see cref="SystemFilter.OwnerChainMaxDepth"/>)로 suppress 판정 — 포인터 축의
    /// 단일 진입점. 감지 틱·Forced Show(<see cref="IsOverSuppressSurface"/>)와 커서 헤일로(루트 캐시를 둔 <c>CursorOverlay.IsOverShellUi</c>)가
    /// 공유한다 (P4).
    /// <para>
    /// <b>소유자를 보는 이유 (2026-12-10)</b>: Win11 새 컨텍스트 메뉴(바탕화면)는 WinUI 팝업 창
    /// (<c>Microsoft.UI.Content.PopupWindowSiteBridge</c>, explorer)에 그려지고, 그 소유자가 이미 숨김 목록에 있는
    /// <c>XamlExplorerHostIslandWindow_WASDK</c> 다(실측). 루트만 보던 동안 이 메뉴 위에서 커서 헤일로가 숨지 않았다 — 배지는
    /// 포그라운드가 그 소유자로 넘어가 FG 축으로 숨었다. 팝업 클래스를 목록에 넣지 않고 소유자로 판정하므로 다른 WinUI 앱의 팝업
    /// (소유자 = 그 앱 창)은 영향이 없고, 셸 표면이 띄운 팝업만 그 표면과 같이 숨는다. 클래스 규칙의 바탕화면·작업 표시줄(배지) 예외도
    /// 그대로라 바탕화면이 소유한 탐색기 대화상자 위에서는 숨지 않는다.
    /// </para>
    /// <para>
    /// 소유자가 없는 일반 최상위 창은 <c>GetWindow</c> 한 번으로 끝나고, 프로세스 조회는 소유자 클래스가 맞을 때만 한다.
    /// </para>
    /// </summary>
    internal static bool IsSuppressRootOrOwner(IntPtr root, AppConfig config, OverlaySuppressTarget target)
    {
        if (root == IntPtr.Zero) return false;
        if (IsSuppressRoot(root, config, target)) return true;

        string? rootProcess = null;
        IntPtr owner = User32.GetWindow(root, Win32Constants.GW_OWNER);
        for (int depth = 0; owner != IntPtr.Zero && depth < SystemFilter.OwnerChainMaxDepth; depth++)
        {
            string ownerClass = WindowProcessInfo.GetClassName(owner);
            if (MatchesSuppressClass(ownerClass, config, target)
                && MatchesSuppressOwner(ownerClass, WindowProcessInfo.GetProcessName(owner),
                    rootProcess ??= WindowProcessInfo.GetProcessName(root), config, target))
                return true;
            owner = User32.GetWindow(owner, Win32Constants.GW_OWNER);
        }
        return false;
    }

    /// <summary>
    /// 커서 좌표 → <see cref="User32.WindowFromPoint"/> → <c>GA_ROOT</c> → <see cref="IsSuppressRootOrOwner"/>.
    /// WS_EX_TRANSPARENT 커서 헤일로는 통과되어 자기 감지 없음.
    /// </summary>
    internal static bool IsOverSuppressSurface(
        POINT cursor, AppConfig config, OverlaySuppressTarget target)
    {
        IntPtr hwnd = User32.WindowFromPoint(cursor);
        if (hwnd == IntPtr.Zero) return false;

        IntPtr root = User32.GetAncestor(hwnd, Win32Constants.GA_ROOT);
        if (root == IntPtr.Zero) root = hwnd;

        return IsSuppressRootOrOwner(root, config, target);
    }

    /// <summary>현재 커서 위치 기준. 메인 감지 틱·Forced Show 게이트용.</summary>
    internal static bool IsPointerOverSuppressSurface(
        AppConfig config, OverlaySuppressTarget target)
    {
        if (!User32.GetCursorPos(out POINT cursor))
            return false;
        return IsOverSuppressSurface(cursor, config, target);
    }

    /// <summary>클래스명만으로 suppress 인지. <see cref="IsSuppressRoot"/> 의 프로세스 조회 단락에도 쓴다.</summary>
    private static bool MatchesSuppressClass(string className, AppConfig config, OverlaySuppressTarget target)
    {
        if (string.IsNullOrEmpty(className))
            return false;

        if (className.Equals(Win32Constants.PopupMenuClass, StringComparison.OrdinalIgnoreCase))
            return true;

        // 바탕화면 위에서는 배지·헤일로 모두, 작업 표시줄 위에서는 배지만 숨기지 않는다. 클래스 매칭만
        // 건너뛰므로 사용자가 system_hide_processes_user 에 넣은 프로세스 규칙은 그대로 적용되고, FG 축
        // (SystemFilter)도 불변이라 그 표면을 클릭해 포커스가 넘어가면 배지는 기존대로 숨는다. 고정 정책이라
        // system_hide_classes(_user) 에 넣어도 이 예외는 바뀌지 않는다.
        if (DefaultConfig.IsDesktopClass(className))
            return false;
        if (target == OverlaySuppressTarget.Badge && DefaultConfig.IsTaskbarClass(className))
            return false;

        return SystemFilter.MatchesAny(className, config.SystemHideClasses, config.SystemHideClassesUser);
    }
}
