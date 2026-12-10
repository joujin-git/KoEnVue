using KoEnVue.App.Detector;
using KoEnVue.App.UI;
using KoEnVue.Core.Native;
using Xunit;

namespace KoEnVue.Tests.Unit;

/// <summary>
/// 시작 메뉴·검색 창의 실제 왼쪽 끝 찾기 (2026-12-10) — 경계 탐색 계산과 「기준점이 바뀌었는가」 판정만 고정한다. 실제 창을 짚는
/// 부분(<c>WindowFromPoint</c>)은 시작 메뉴가 떠 있어야 해 단위로 띄우지 않고, 실기 측정으로 확인한다
/// (docs/implementation-notes.md 「System input process exception」).
///
/// <para>좌표는 실측(3440×1440·100%): 시작 메뉴 — 포그라운드 프레임 왼쪽 1291, 실제 창 왼쪽 끝 1150. 검색 창 — 둘 다 961.</para>
/// </summary>
public class SystemInputPanelProbeTests
{
    private const int Step = 32;
    private const int StartFrameLeft = 1291;

    [Theory]
    [InlineData(1150)]   // 실측 시작 메뉴: 프레임 왼쪽(1291)보다 141px 바깥
    [InlineData(1152)]   // 걸음(32)의 배수 지점이 경계
    [InlineData(1153)]   // 배수 바로 안쪽
    [InlineData(1290)]   // 프레임 왼쪽 바로 바깥
    [InlineData(1291)]   // 프레임 왼쪽이 곧 경계 (검색 창과 같은 모양)
    [InlineData(1)]      // 모니터 왼쪽 끝 바로 안쪽
    public void 패널이_잡히는_가장_왼쪽_x_를_찾는다(int edge)
    {
        int calls = 0;
        int found = SystemInputPanelProbe.FindLeftmostHit(0, StartFrameLeft, Step, x =>
        {
            calls++;
            return x >= edge;
        });

        Assert.Equal(edge, found);
        // 성긴 걸음 + 이분 탐색 — 감지 틱마다 불리므로 수십 회를 넘지 않아야 한다.
        Assert.True(calls <= (StartFrameLeft / Step) + 8, $"hit-tests: {calls}");
    }

    /// <summary>
    /// 릴리즈 리뷰 5회차 — 가로선 중간에 다른 창(시작 메뉴의 오른쪽 클릭 메뉴 등)이 떠 있어도 값이 같아야 한다. 종전의
    /// "가운데에서 왼쪽으로 이어진 구간의 끝" 방식은 가림의 오른쪽 끝(여기서는 프레임 왼쪽)을 돌려줬다.
    /// </summary>
    [Theory]
    [InlineData(1250, 1550)]   // 프레임 왼쪽(1291)까지 덮는 메뉴
    [InlineData(1200, 1260)]   // 패널 안쪽의 좁은 창
    [InlineData(1184, 1291)]   // 걸음 배수에서 시작해 프레임 왼쪽 직전까지
    public void 가로선_중간이_가려져도_왼쪽_끝은_같다(int coverFrom, int coverTo)
    {
        int found = SystemInputPanelProbe.FindLeftmostHit(0, StartFrameLeft, Step,
            x => x >= 1150 && !(x >= coverFrom && x < coverTo));

        Assert.Equal(1150, found);
    }

    [Theory]
    [InlineData(1292)]   // 프레임 왼쪽 바로 오른쪽 — 다음 격자점(1312) 안쪽이라, 마지막 표본을 프레임 왼쪽으로 자르지 않으면 걸린다
    [InlineData(1300)]
    [InlineData(1400)]   // 패널의 왼쪽 끝이 가려져 프레임 왼쪽보다 오른쪽에서만 잡힘
    [InlineData(int.MaxValue)]   // 패널이 아예 안 잡힘 (열리는 중·닫히는 중)
    public void 프레임_왼쪽보다_왼쪽에서_안_잡히면_프레임_왼쪽이다(int firstVisibleX)
    {
        Assert.Equal(StartFrameLeft,
            SystemInputPanelProbe.FindLeftmostHit(0, StartFrameLeft, Step, x => x >= firstVisibleX));
    }

    [Fact]
    public void 탐색_도중_패널이_사라져도_프레임_왼쪽을_넘지_않는다()
    {
        // 처음 한 번만 잡히고 그 뒤로는 전부 빗나감 — 닫히는 순간의 경합.
        bool first = true;
        int found = SystemInputPanelProbe.FindLeftmostHit(0, StartFrameLeft, Step, x =>
        {
            if (x < 1150) return false;
            if (!first) return false;
            first = false;
            return true;
        });

        Assert.InRange(found, 0, StartFrameLeft);
    }

    /// <summary>
    /// 실측 2026-12-10 — 시작 메뉴가 열리는 순간에는 창 영역이 아직 걸리지 않아 작업 영역 전체 크기의 창이 통째로 잡힌다(가로선 x 0~2144).
    /// 그 값(모니터 왼쪽 끝)을 쓰면 배지가 화면 맨 왼쪽에 떴다가 창 쪽으로 미끄러져 온다 — 경계를 못 찾은 것으로 보고 프레임 왼쪽.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-2560)]
    public void 모니터_왼쪽_끝부터_잡히면_경계를_못_찾은_것이다(int monitorLeft)
    {
        int frameLeft = monitorLeft + StartFrameLeft;
        Assert.Equal(frameLeft, SystemInputPanelProbe.FindLeftmostHit(monitorLeft, frameLeft, Step, _ => true));
    }

    [Theory]
    [InlineData(0, -1200)]   // 모니터 조회 실패(왼쪽 0 으로 폴백) + 음수 좌표 모니터의 프레임
    [InlineData(5, 5)]       // 프레임이 모니터 왼쪽 끝에 붙음 (작업 표시줄 왼쪽 정렬)
    public void 짚을_구간이_없으면_프레임_왼쪽_그대로다(int minX, int frameLeft)
    {
        Assert.Equal(frameLeft, SystemInputPanelProbe.FindLeftmostHit(minX, frameLeft, Step, _ => true));
    }

    [Fact]
    public void 음수_좌표_모니터에서도_같다()
    {
        // 주 모니터 왼쪽에 놓인 모니터 — 가상 화면 x 가 음수.
        Assert.Equal(-1410, SystemInputPanelProbe.FindLeftmostHit(-2560, -1269, Step, x => x >= -1410));
    }

    /// <summary>
    /// 알려진 한계(릴리즈 리뷰 6회차, 감수) — 성긴 표본은 32px 격자점에만 찍혀, 패널 왼쪽 끝과 그 안쪽 첫 격자점 사이의 조각에는
    /// 표본이 없다. 가림이 그 조각 안에서 시작하면 조각을 통째로 놓치고 가림의 오른쪽 끝(프레임 왼쪽을 넘으면 프레임 왼쪽)이 나온다.
    /// 고친 것이 아니라 현재 동작을 적어 둔 것이다 — 값이 바뀌면 주석·문서의 「한계」 도 함께 고칠 것.
    /// </summary>
    [Theory]
    [InlineData(1121, 1140, 1400, 1291)]   // 끝 1121, 첫 격자점 1152 — 그 사이(1140)에서 시작해 프레임 왼쪽 너머까지 → 프레임 왼쪽
    [InlineData(1121, 1140, 1250, 1250)]   // 같은 조각, 가림이 1250 에서 끝남 → 가림의 오른쪽 끝
    [InlineData(1150, 1152, 1400, 1291)]   // 실측 배치(끝 1150): 조각은 2px — 첫 격자점(1152)부터 가려지면 놓친다
    [InlineData(1150, 1153, 1400, 1150)]   // 첫 격자점이 보이면 값이 같다
    public void 패널_왼쪽_끝_바로_안쪽에서_시작하는_가림은_놓친다(int edge, int coverFrom, int coverTo, int expected)
    {
        int found = SystemInputPanelProbe.FindLeftmostHit(0, StartFrameLeft, Step,
            x => x >= edge && !(x >= coverFrom && x < coverTo));

        Assert.Equal(expected, found);
    }

    // ---- 패널 식별 규칙 ----

    /// <summary>
    /// 릴리즈 리뷰 5회차 — 같은 클래스의 최상위 창이 입력 UI·알림 센터에도 있어(실측) 클래스만으로는 패널이라 할 수 없다.
    /// 시작 메뉴의 오른쪽 클릭 메뉴는 프로세스는 같지만 클래스가 다르다(실측 <c>Xaml_WindowedPopupClass</c>).
    /// </summary>
    [Theory]
    [InlineData("Windows.UI.Core.CoreWindow", "StartMenuExperienceHost", true)]
    [InlineData("Windows.UI.Core.CoreWindow", "SearchHost", true)]
    [InlineData("Windows.UI.Core.CoreWindow", "searchhost", true)]              // 프로세스 이름은 대소문자 무관
    [InlineData("Windows.UI.Core.CoreWindow", "TextInputHost", false)]          // 이모지·클립보드 패널
    [InlineData("Windows.UI.Core.CoreWindow", "ShellExperienceHost", false)]    // 알림 센터
    [InlineData("Windows.UI.Core.CoreWindow", "", false)]                       // 프로세스 조회 실패
    [InlineData("Xaml_WindowedPopupClass", "StartMenuExperienceHost", false)]   // 시작 메뉴의 오른쪽 클릭 메뉴
    public void 셸_패널은_클래스와_프로세스가_모두_맞아야_한다(string className, string processName, bool expected)
    {
        Assert.Equal(expected, SystemInputPanelProbe.IsShellPanel(className, processName));
    }

    // ---- 배지의 가로 위치: 창 왼쪽 끝(그림자 바깥) + 그림자 여백 12 + 들여쓰기 12 ----

    /// <summary>
    /// 사용자 실기 2026-12-10 — 작업 표시줄 맞춤이 왼쪽이면 시작 메뉴 배지가 모니터 왼쪽 끝(x 0)에 딱 붙어 보였다. 프레임·판정이
    /// 알려 주는 왼쪽 끝은 그림자 여백을 포함한 값이라서다. 실측(100%, 캡처의 픽셀 값) 네 경우 모두 테두리 선은 그 끝 + 12px:
    /// 시작(가운데) 1150→1162, 검색(가운데) 983→995, 시작(왼쪽) 0→12, 검색(왼쪽) 45→57. 배지는 그 테두리 선에서 다시 12px
    /// 안쪽에서 시작한다(사용자 결정 — 합계 24px, 화면 끝에서 여유가 있어 보이게).
    /// </summary>
    [Theory]
    [InlineData(1150, 1162)]   // 시작 메뉴, 가운데 맞춤
    [InlineData(983, 995)]     // 검색 창, 가운데 맞춤
    [InlineData(0, 12)]        // 시작 메뉴, 왼쪽 맞춤 — 종전엔 배지가 화면 끝(x 0)에 붙었다. 이제 x 24
    [InlineData(45, 57)]       // 검색 창, 왼쪽 맞춤
    public void 배지는_눈에_보이는_테두리_선에서_12px_안쪽에서_시작한다(int panelLeft, int visibleBorderX)
    {
        Assert.Equal(visibleBorderX + 12, Overlay.SystemInputBadgeX(panelLeft, 1.0));
    }

    [Theory]
    [InlineData(1.25, 30)]
    [InlineData(1.5, 36)]
    [InlineData(2.0, 48)]
    public void 여백은_모니터_배율을_따른다(double dpiScale, int expectedOffset)
    {
        // 다른 배율에서는 재지 않았다 — 그림자 여백이 논리 px 로 정해진다는 가정을 적어 둔 것이다.
        Assert.Equal(1000 + expectedOffset, Overlay.SystemInputBadgeX(1000, dpiScale));
    }

    // ---- 감지 루프의 「기준점이 바뀌었는가」 판정 ----

    private static RECT Frame(int left) => new() { Left = left, Top = 502, Right = left + 858, Bottom = 1392 };

    [Fact]
    public void 프레임이_같아도_보이는_왼쪽_끝이_다르면_바뀐_것이다()
    {
        // 시작 메뉴가 열리는 동안: 프레임은 그대로인데 패널이 잡히면서 1291 → 1150.
        Assert.True(DetectionService.SystemInputAnchorChanged(Frame(1291), 1150, Frame(1291), 1291));
    }

    [Fact]
    public void 프레임이_다르면_바뀐_것이다()
    {
        // 시작 메뉴 ↔ 검색 창 전환: 같은 hwnd 가 프레임만 바꾼다.
        Assert.True(DetectionService.SystemInputAnchorChanged(Frame(961), 961, Frame(1291), 961));
    }

    [Fact]
    public void 프레임과_왼쪽_끝이_모두_같으면_바뀌지_않았다()
    {
        Assert.False(DetectionService.SystemInputAnchorChanged(Frame(1291), 1150, Frame(1291), 1150));
    }
}
