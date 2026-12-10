using KoEnVue.App.Detector;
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
