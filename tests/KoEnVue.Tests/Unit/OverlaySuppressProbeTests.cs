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
    // 소유자 판정 (2026-12-10) — Win11 새 컨텍스트 메뉴는 WinUI 팝업 창에 그려지고 그 소유자가 셸 XAML 호스트다
    // (실측: WindowFromPoint 루트 = Microsoft.UI.Content.PopupWindowSiteBridge, GA_ROOTOWNER = XamlExplorerHostIslandWindow_WASDK).
    // ================================================================

    private const string WinUiPopupClass = "Microsoft.UI.Content.PopupWindowSiteBridge";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Win11ContextMenu_RootMisses_OwnerCatches(bool cursorHalo)
    {
        var target = cursorHalo ? OverlaySuppressTarget.CursorHalo : OverlaySuppressTarget.Badge;
        // 루트 클래스·프로세스만 보던 판정은 이 메뉴를 놓쳤다 — 메뉴 위에서 커서 헤일로가 숨지 않았다(사용자 실기 2026-12-10).
        Assert.False(OverlaySuppressProbe.MatchesSuppressRoot(WinUiPopupClass, "explorer", DefaultCfg(), target));
        // 소유자가 셸 XAML 호스트라 숨김 표면이다.
        Assert.True(OverlaySuppressProbe.MatchesSuppressOwnerClass(
            "XamlExplorerHostIslandWindow_WASDK", DefaultCfg(), target));
    }

    [Theory]
    [InlineData("WinUIDesktopWin32WindowClass")]   // 다른 WinUI 앱의 팝업 — 소유자는 그 앱 창
    [InlineData("Notepad")]
    [InlineData("")]
    public void OwnerClass_AppOwner_NotSuppressed(string ownerClass)
    {
        Assert.False(OverlaySuppressProbe.MatchesSuppressOwnerClass(ownerClass, DefaultCfg(), OverlaySuppressTarget.Badge));
        Assert.False(OverlaySuppressProbe.MatchesSuppressOwnerClass(ownerClass, DefaultCfg(), OverlaySuppressTarget.CursorHalo));
    }

    [Theory]
    [InlineData("Progman")]
    [InlineData("WorkerW")]
    public void OwnerClass_DesktopOwnedDialog_NotSuppressed(string ownerClass)
    {
        // 바탕화면이 소유한 탐색기 대화상자(실측: 루트 #32770, 소유자 Progman) 위에서는 숨기지 않는다 — 바탕화면 예외가 소유자에도 적용.
        Assert.False(OverlaySuppressProbe.MatchesSuppressOwnerClass(ownerClass, DefaultCfg(), OverlaySuppressTarget.Badge));
        Assert.False(OverlaySuppressProbe.MatchesSuppressOwnerClass(ownerClass, DefaultCfg(), OverlaySuppressTarget.CursorHalo));
    }

    [Fact]
    public void OwnerClass_TaskbarOwnedPopup_HidesCursorOnly()
    {
        // 작업 표시줄 자체와 같은 규칙 — 배지는 예외, 커서 헤일로는 숨김.
        Assert.False(OverlaySuppressProbe.MatchesSuppressOwnerClass("Shell_TrayWnd", DefaultCfg(), OverlaySuppressTarget.Badge));
        Assert.True(OverlaySuppressProbe.MatchesSuppressOwnerClass("Shell_TrayWnd", DefaultCfg(), OverlaySuppressTarget.CursorHalo));
    }
}
