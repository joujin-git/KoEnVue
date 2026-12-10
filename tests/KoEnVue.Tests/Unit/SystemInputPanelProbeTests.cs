using KoEnVue.App.Detector;
using Xunit;

namespace KoEnVue.Tests.Unit;

/// <summary>
/// 시작 메뉴·검색 창의 실제 왼쪽 끝 찾기 (2026-12-10) — 경계 탐색 계산만 고정한다. 실제 창을 짚는 부분
/// (<c>WindowFromPoint</c>)은 시작 메뉴가 떠 있어야 해 단위로 띄우지 않고, 실기 측정으로 확인한다
/// (docs/implementation-notes.md 「System-input process positioning」).
/// </summary>
public class SystemInputPanelProbeTests
{
    private const int Step = 32;

    [Theory]
    [InlineData(1720, 1156)]   // 실측 시작 메뉴: 보고된 프레임 가운데 1720, 실제 창 왼쪽 끝 1156 (프레임 왼쪽 1291 보다 135px 바깥)
    [InlineData(1390, 961)]    // 실측 검색 창: 프레임 가운데 1390, 왼쪽 끝 961 (프레임과 같음)
    [InlineData(1720, 1688)]   // 걸음(32)의 배수 지점이 경계
    [InlineData(1720, 1689)]   // 배수 바로 안쪽
    [InlineData(1720, 1719)]   // 씨앗 바로 왼쪽
    [InlineData(1720, 1720)]   // 씨앗이 곧 경계
    [InlineData(5, 3)]         // 걸음보다 가까운 화면 끝 근처
    public void 안쪽인_가장_왼쪽_x_를_찾는다(int seedX, int edge)
    {
        int calls = 0;
        int found = SystemInputPanelProbe.FindLeftEdge(seedX, 0, Step, x =>
        {
            calls++;
            return x >= edge;
        });

        Assert.Equal(edge, found);
        // 성긴 걸음 + 이분 탐색 — 3440px 모니터에서도 수십 회를 넘지 않는다(감지 틱마다 불린다).
        Assert.True(calls <= (seedX / Step) + 8, $"hit-tests: {calls}");
    }

    [Fact]
    public void 화면_왼쪽_끝까지_전부_안쪽이면_그_끝이다()
    {
        Assert.Equal(-2560, SystemInputPanelProbe.FindLeftEdge(-1000, -2560, Step, _ => true));
    }

    [Fact]
    public void 씨앗이_화면_왼쪽_끝이면_그대로다()
    {
        Assert.Equal(0, SystemInputPanelProbe.FindLeftEdge(0, 0, Step, _ => true));
    }

    [Fact]
    public void 음수_좌표_모니터에서도_같다()
    {
        // 주 모니터 왼쪽에 놓인 모니터(가상 화면 x 음수) — 실측 환경의 가상 화면은 x=-2560 에서 시작한다.
        Assert.Equal(-1800, SystemInputPanelProbe.FindLeftEdge(-1200, -2560, Step, x => x >= -1800));
    }
}
