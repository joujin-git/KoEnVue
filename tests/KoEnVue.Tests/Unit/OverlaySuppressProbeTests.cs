using KoEnVue.App.Config;
using KoEnVue.App.Detector;
using KoEnVue.App.Models;
using KoEnVue.Core.Native;
using Xunit;

namespace KoEnVue.Tests.Unit;

/// <summary>PR-32 OverlaySuppressProbe — 라이브 WFP 없이 클래스/프로세스 매칭만 박제.</summary>
public class OverlaySuppressProbeTests
{
    private static AppConfig DefaultCfg() => new();

    [Fact]
    public void MatchesSuppressRoot_PopupMenuClass_AlwaysTrue()
    {
        foreach (OverlaySuppressTarget target in Enum.GetValues<OverlaySuppressTarget>())
        {
            Assert.True(OverlaySuppressProbe.MatchesSuppressRoot(
                Win32Constants.PopupMenuClass, "notepad", DefaultCfg(), target));
            Assert.True(OverlaySuppressProbe.MatchesSuppressRoot(
                "#32768", "", DefaultCfg(), target));
        }
    }

    [Theory]
    [InlineData("Progman")]
    [InlineData("WorkerW")]
    [InlineData("progman")]
    public void MatchesSuppressRoot_Desktop_HidesNeither(string className)
    {
        // 바탕화면은 맨 아래 창이라 topmost 헤일로가 가려지지 않는다 — 배지·헤일로 모두 표시 (2026-12-10).
        foreach (OverlaySuppressTarget target in Enum.GetValues<OverlaySuppressTarget>())
            Assert.False(OverlaySuppressProbe.MatchesSuppressRoot(
                className, "explorer", DefaultCfg(), target));
    }

    [Theory]
    [InlineData("Shell_TrayWnd")]
    [InlineData("Shell_SecondaryTrayWnd")]
    [InlineData("shell_traywnd")]
    public void MatchesSuppressRoot_Taskbar_HidesCursorOnly(string className)
    {
        Assert.False(OverlaySuppressProbe.MatchesSuppressRoot(
            className, "explorer", DefaultCfg(), OverlaySuppressTarget.Badge));
        Assert.True(OverlaySuppressProbe.MatchesSuppressRoot(
            className, "explorer", DefaultCfg(), OverlaySuppressTarget.CursorHalo));
    }

    [Theory]
    [InlineData("scrnsave.scr")]
    [InlineData("Mystify.SCR")]
    public void MatchesSuppressRoot_ScreenSaverProcess_HidesBoth(string processName)
    {
        // 한국어 Windows 의 빈 화면 보호기는 클래스명이 현지화돼 클래스 목록으로는 못 잡는다 — 프로세스로만 판정.
        foreach (OverlaySuppressTarget target in Enum.GetValues<OverlaySuppressTarget>())
            Assert.True(OverlaySuppressProbe.MatchesSuppressRoot(
                "빈 화면 보호기", processName, DefaultCfg(), target));
    }

    [Theory]
    [InlineData("notepad")]
    [InlineData("scr")]
    [InlineData("")]
    public void MatchesSuppressRoot_NonScreenSaverProcess_NotHidden(string processName)
    {
        foreach (OverlaySuppressTarget target in Enum.GetValues<OverlaySuppressTarget>())
            Assert.False(OverlaySuppressProbe.MatchesSuppressRoot(
                "Notepad", processName, DefaultCfg(), target));
    }

    [Theory]
    [InlineData("XamlExplorerHostIslandWindow_WASDK")]
    [InlineData("TopLevelWindowForOverflowXamlIsland")]
    [InlineData("ControlCenterWindow")]
    public void MatchesSuppressRoot_ShellPopups_HideBoth(string className)
    {
        Assert.True(OverlaySuppressProbe.MatchesSuppressRoot(
            className, "explorer", DefaultCfg(), OverlaySuppressTarget.Badge));
        Assert.True(OverlaySuppressProbe.MatchesSuppressRoot(
            className, "explorer", DefaultCfg(), OverlaySuppressTarget.CursorHalo));
    }

    [Fact]
    public void MatchesSuppressRoot_Taskbar_BadgeStillHonorsUserProcessRule()
    {
        // 배지 예외가 클래스 매칭만 건너뛰는지(프로세스 규칙 우선순위) 박제용 입력일 뿐이다.
        // 실제로 explorer 를 넣으면 FG 축에서 파일 탐색기 창 전체의 배지도 숨으므로
        // "옛 동작으로 되돌리는 방법"으로 안내하면 안 된다.
        var cfg = new AppConfig() with { SystemHideProcessesUser = ["explorer"] };
        Assert.True(OverlaySuppressProbe.MatchesSuppressRoot(
            "Shell_TrayWnd", "explorer", cfg, OverlaySuppressTarget.Badge));
    }

    [Fact]
    public void MatchesSuppressRoot_Taskbar_UserClassListCannotOverrideBadgeExemption()
    {
        // 예외는 고정 정책 — system_hide_classes_user 에 넣어도 배지 포인터 축은 숨기지 않는다.
        var cfg = new AppConfig() with { SystemHideClassesUser = ["Shell_TrayWnd"] };
        Assert.False(OverlaySuppressProbe.MatchesSuppressRoot(
            "Shell_TrayWnd", "explorer", cfg, OverlaySuppressTarget.Badge));
    }

    [Fact]
    public void MatchesSuppressRoot_Taskbar_CursorHaloFollowsConfig()
    {
        // 작업 표시줄 위 커서 헤일로는 하드코딩이 아니라 system_hide_classes 를 따른다.
        var cfg = new AppConfig() with { SystemHideClasses = [] };
        Assert.False(OverlaySuppressProbe.MatchesSuppressRoot(
            "Shell_TrayWnd", "explorer", cfg, OverlaySuppressTarget.CursorHalo));
    }

    [Fact]
    public void MatchesSuppressRoot_Desktop_UserClassListCannotOverrideExemption()
    {
        // 바탕화면 예외는 두 대상 모두 고정 정책 — system_hide_classes_user 에 넣어도 포인터 축은 숨기지 않는다.
        var cfg = new AppConfig() with { SystemHideClassesUser = ["Progman", "WorkerW"] };
        foreach (OverlaySuppressTarget target in Enum.GetValues<OverlaySuppressTarget>())
        {
            Assert.False(OverlaySuppressProbe.MatchesSuppressRoot("Progman", "explorer", cfg, target));
            Assert.False(OverlaySuppressProbe.MatchesSuppressRoot("WorkerW", "explorer", cfg, target));
        }
    }

    [Fact]
    public void MatchesSuppressRoot_Desktop_StillHonorsUserProcessRule()
    {
        // 예외는 클래스 매칭만 건너뛴다 — 프로세스 규칙(system_hide_processes_user)은 바탕화면 위에서도 두 대상 모두 적용.
        var cfg = new AppConfig() with { SystemHideProcessesUser = ["explorer"] };
        foreach (OverlaySuppressTarget target in Enum.GetValues<OverlaySuppressTarget>())
            Assert.True(OverlaySuppressProbe.MatchesSuppressRoot("Progman", "explorer", cfg, target));
    }

    [Fact]
    public void DefaultSystemHideClasses_UnchangedAndDesktopTaskbarStayInForegroundList()
    {
        // 기본값 내용·순서 불변 (koenvue_config.json 에 기본값이 기록되므로 순서 변경도 diff).
        // 바탕화면·작업 표시줄 4종이 FG 목록에 남아야 클릭해 포커스가 넘어갔을 때 배지가 숨는다.
        Assert.Equal(
            ["Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
             "XamlExplorerHostIslandWindow_WASDK", "TopLevelWindowForOverflowXamlIsland", "ControlCenterWindow"],
            DefaultConfig.DefaultSystemHideClasses);
    }

    [Theory]
    [InlineData("Progman", true, false)]
    [InlineData("WORKERW", true, false)]
    [InlineData("Shell_TrayWnd", false, true)]
    [InlineData("SHELL_SECONDARYTRAYWND", false, true)]
    [InlineData("ControlCenterWindow", false, false)]
    [InlineData("TopLevelWindowForOverflowXamlIsland", false, false)]
    [InlineData("", false, false)]
    public void IsDesktopClass_IsTaskbarClass(string className, bool desktop, bool taskbar)
    {
        Assert.Equal(desktop, DefaultConfig.IsDesktopClass(className));
        Assert.Equal(taskbar, DefaultConfig.IsTaskbarClass(className));
    }

    [Fact]
    public void MatchesSuppressRoot_ShellExperienceHost_True()
    {
        foreach (OverlaySuppressTarget target in Enum.GetValues<OverlaySuppressTarget>())
        {
            Assert.True(OverlaySuppressProbe.MatchesSuppressRoot(
                "Windows.UI.Core.CoreWindow", "ShellExperienceHost", DefaultCfg(), target));
        }
    }

    [Fact]
    public void MatchesSuppressRoot_NormalApp_False()
    {
        Assert.False(OverlaySuppressProbe.MatchesSuppressRoot(
            "Notepad", "notepad", DefaultCfg(), OverlaySuppressTarget.Badge));
    }

    [Fact]
    public void MatchesSuppressRoot_SystemInput_OnlyForCursorHalo()
    {
        Assert.False(OverlaySuppressProbe.MatchesSuppressRoot(
            "Windows.UI.Core.CoreWindow", "SearchHost", DefaultCfg(),
            OverlaySuppressTarget.Badge));
        Assert.True(OverlaySuppressProbe.MatchesSuppressRoot(
            "Windows.UI.Core.CoreWindow", "SearchHost", DefaultCfg(),
            OverlaySuppressTarget.CursorHalo));
        Assert.True(OverlaySuppressProbe.MatchesSuppressRoot(
            "Windows.UI.Core.CoreWindow", "StartMenuExperienceHost", DefaultCfg(),
            OverlaySuppressTarget.CursorHalo));
    }

    [Fact]
    public void MatchesSuppressRoot_UserHideClass()
    {
        var cfg = new AppConfig() with { SystemHideClassesUser = ["MyMenuClass"] };
        Assert.True(OverlaySuppressProbe.MatchesSuppressRoot(
            "MyMenuClass", "foo", cfg, OverlaySuppressTarget.Badge));
    }

    // ================================================================
    // Win11 새 컨텍스트 메뉴 · 소유자 판정 (2026-12-10) — 새 메뉴는 explorer 의 WinUI 팝업 창에 그려진다. 실측(커서 아래 창 기록):
    // 바탕화면 새 메뉴 = 루트 Microsoft.UI.Content.PopupWindowSiteBridge, 소유자 XamlExplorerHostIslandWindow_WASDK /
    // 탐색기 창 안의 새 메뉴 = 같은 루트, 소유자 CabinetWClass(탐색기 창 — 숨김 대상 아님).
    // ================================================================

    private const string WinUiPopupClass = "Microsoft.UI.Content.PopupWindowSiteBridge";

    private const string ShellXamlHostClass = "XamlExplorerHostIslandWindow_WASDK";

    private static OverlaySuppressTarget Target(bool cursorHalo) =>
        cursorHalo ? OverlaySuppressTarget.CursorHalo : OverlaySuppressTarget.Badge;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Win11ContextMenu_ShellWinUiPopup_HidesBoth(bool cursorHalo)
    {
        // 바탕화면 새 메뉴(소유자 = 셸 XAML 호스트)와 탐색기 창 안의 새 메뉴(소유자 = CabinetWClass — 숨김 대상 아님) 모두 루트가
        // explorer 의 WinUI 팝업이다(실측 2026-12-10). 수정 전 루트 판정은 둘 다 놓쳐 메뉴 위에 헤일로가 남았다(사용자 실기).
        Assert.True(OverlaySuppressProbe.MatchesSuppressRoot(WinUiPopupClass, "explorer", DefaultCfg(), Target(cursorHalo)));
        Assert.True(OverlaySuppressProbe.MatchesSuppressRoot(WinUiPopupClass, "EXPLORER", DefaultCfg(), Target(cursorHalo)));
    }

    [Theory]
    [InlineData("MyWinUIApp")]
    [InlineData("")]
    public void OtherAppWinUiPopup_NotSuppressed(string processName)
    {
        // 다른 앱의 WinUI 팝업(드롭다운·툴팁)은 대상이 아니다 — PR-32 Tier D.
        Assert.False(OverlaySuppressProbe.MatchesSuppressRoot(WinUiPopupClass, processName, DefaultCfg(), OverlaySuppressTarget.Badge));
        Assert.False(OverlaySuppressProbe.MatchesSuppressRoot(WinUiPopupClass, processName, DefaultCfg(), OverlaySuppressTarget.CursorHalo));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShellOwnedPopup_OwnerCatches(bool cursorHalo)
    {
        // 셸 표면이 띄운 (WinUI 가 아닌) 팝업 — 루트로는 놓치고 같은 프로세스의 셸 XAML 호스트 소유자로 잡힌다.
        var target = Target(cursorHalo);
        Assert.False(OverlaySuppressProbe.MatchesSuppressRoot("SomeShellPopup", "explorer", DefaultCfg(), target));
        Assert.True(OverlaySuppressProbe.MatchesSuppressOwner(ShellXamlHostClass, "explorer", "explorer", DefaultCfg(), target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Owner_DifferentProcess_NotSuppressed(bool cursorHalo)
    {
        // FG 축 조건 4-b 와 같은 규칙 — 다른 앱 창이 셸 창을 소유자로 둔 경우(공용 파일 대화상자 등)는 숨기지 않는다.
        Assert.False(OverlaySuppressProbe.MatchesSuppressOwner(ShellXamlHostClass, "explorer", "notepad", DefaultCfg(), Target(cursorHalo)));
        Assert.False(OverlaySuppressProbe.MatchesSuppressOwner(ShellXamlHostClass, "", "", DefaultCfg(), Target(cursorHalo)));
    }

    [Theory]
    [InlineData("WinUIDesktopWin32WindowClass")]   // 다른 WinUI 앱의 팝업 — 소유자는 그 앱 창
    [InlineData("Notepad")]
    [InlineData("")]
    public void Owner_AppOwner_NotSuppressed(string ownerClass)
    {
        Assert.False(OverlaySuppressProbe.MatchesSuppressOwner(ownerClass, "app", "app", DefaultCfg(), OverlaySuppressTarget.Badge));
        Assert.False(OverlaySuppressProbe.MatchesSuppressOwner(ownerClass, "app", "app", DefaultCfg(), OverlaySuppressTarget.CursorHalo));
    }

    [Theory]
    [InlineData("Progman")]
    [InlineData("WorkerW")]
    public void Owner_DesktopOwnedDialog_NotSuppressed(string ownerClass)
    {
        // 바탕화면이 소유한 탐색기 대화상자(실측: 루트 #32770, 소유자 Progman) 위에서는 숨기지 않는다 — 바탕화면 예외가 소유자에도 적용.
        Assert.False(OverlaySuppressProbe.MatchesSuppressOwner(ownerClass, "explorer", "explorer", DefaultCfg(), OverlaySuppressTarget.Badge));
        Assert.False(OverlaySuppressProbe.MatchesSuppressOwner(ownerClass, "explorer", "explorer", DefaultCfg(), OverlaySuppressTarget.CursorHalo));
    }

    [Fact]
    public void Owner_TaskbarOwnedPopup_HidesCursorOnly()
    {
        // 작업 표시줄 자체와 같은 규칙 — 배지는 예외, 커서 헤일로는 숨김.
        Assert.False(OverlaySuppressProbe.MatchesSuppressOwner("Shell_TrayWnd", "explorer", "explorer", DefaultCfg(), OverlaySuppressTarget.Badge));
        Assert.True(OverlaySuppressProbe.MatchesSuppressOwner("Shell_TrayWnd", "explorer", "explorer", DefaultCfg(), OverlaySuppressTarget.CursorHalo));
    }

    /// <summary>
    /// 실제 창으로 진입점(<see cref="OverlaySuppressProbe.IsSuppressRootOrOwner"/>)을 고정한다 — 배지·헤일로가 모두 이 함수를 쓴다.
    /// 소유자 클래스(<c>Static</c>)를 사용자 숨김 목록에 넣고, 그 창이 소유한 팝업(<c>Button</c>)을 루트로 판정한다. 같은 테스트 프로세스라
    /// 같은 프로세스 조건도 실제 조회로 지난다. 수정 전 진입점(루트 판정만)은 소유된 팝업을 놓쳤다.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IsSuppressRootOrOwner_LiveOwnedPopup(bool cursorHalo)
    {
        var cfg = new AppConfig() with { SystemHideClassesUser = ["Static"] };
        IntPtr owner = User32.CreateWindowExW(0, "STATIC", "", Win32Constants.WS_POPUP, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        IntPtr owned = User32.CreateWindowExW(0, "BUTTON", "", Win32Constants.WS_POPUP, 0, 0, 0, 0,
            owner, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        IntPtr unowned = User32.CreateWindowExW(0, "BUTTON", "", Win32Constants.WS_POPUP, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        try
        {
            Assert.NotEqual(IntPtr.Zero, owner);
            Assert.NotEqual(IntPtr.Zero, owned);
            Assert.NotEqual(IntPtr.Zero, unowned);

            Assert.True(OverlaySuppressProbe.IsSuppressRootOrOwner(owned, cfg, Target(cursorHalo)));
            Assert.False(OverlaySuppressProbe.IsSuppressRootOrOwner(unowned, cfg, Target(cursorHalo)));
            Assert.False(OverlaySuppressProbe.IsSuppressRootOrOwner(owned, DefaultCfg(), Target(cursorHalo)));   // 소유자가 목록 밖
        }
        finally
        {
            User32.DestroyWindow(unowned);
            User32.DestroyWindow(owned);
            User32.DestroyWindow(owner);
        }
    }
}
