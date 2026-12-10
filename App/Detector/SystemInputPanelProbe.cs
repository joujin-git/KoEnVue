using KoEnVue.App.Config;
using KoEnVue.Core.Dpi;
using KoEnVue.Core.Native;
using KoEnVue.Core.Windowing;

namespace KoEnVue.App.Detector;

/// <summary>
/// 시작 메뉴·검색 창이 <b>실제로 보이는</b> 왼쪽 끝을 찾는다 (2026-12-10).
///
/// <para>
/// 배지는 이 창들 위에 올라갈 수 없어(immersive 밴드) 창의 왼쪽 위 모서리 바로 위에 둔다. 그 기준으로 포그라운드 창의 DWM
/// 프레임을 써 왔는데, 시작 메뉴가 열려 있을 때의 포그라운드는 검색 프로세스(<c>SearchHost</c>)이고 그 프레임은 실제 시작 창보다
/// 좁다 — 실측(3440×1440, 100%): 보고된 프레임 x 1291~2149, 포인터 판정으로 짚은 실제 시작 창 x 1156~2284. 그래서 검색 창에서는
/// 배지가 창 왼쪽 끝에 놓이는데 시작 메뉴에서는 135px 안쪽에 놓였다(사용자 실기). 위쪽 y 는 두 창이 같아(프레임 502, 실제 508±4)
/// 가로만 맞춘다.
/// </para>
///
/// <para>
/// 프레임 한가운데 점에 실제로 떠 있는 최상위 창을 <see cref="User32.WindowFromPoint"/> 로 찾고, 같은 높이에서 왼쪽으로 그 창이
/// 끝나는 경계까지 따라간다 — 포인터 suppress 축(<see cref="OverlaySuppressProbe"/>)과 같은 판정이라 화면에 보이는 것과 맞는다.
/// 호출 수는 수십 회(성긴 걸음 + 이분 탐색)이고 다른 스레드 창에 메시지를 보내지 않는다. 감지 스레드(경계가 바뀌면 위치를 다시
/// 잡게 — 시작 메뉴는 열리는 애니메이션 동안 경계가 아직 안 잡힐 수 있다)와 메인 스레드(위치 계산)가 함께 쓴다. 상태가 없어
/// 스레드 안전하다.
/// </para>
/// </summary>
internal static class SystemInputPanelProbe
{
    /// <summary>왼쪽으로 따라갈 때의 성긴 걸음 (물리 px). 경계는 이어서 이분 탐색으로 1px 까지 좁힌다.</summary>
    private const int CoarseStepPx = 32;

    /// <summary>
    /// <paramref name="frame"/>(포그라운드 시스템 입력 창의 DWM 프레임) 자리에 실제로 보이는 패널의 왼쪽 끝 x.
    /// 프레임 가운데에 셸 패널이 잡히지 않으면(아직 열리는 중 등) <c>frame.Left</c> — 종전 기준 그대로다.
    /// </summary>
    internal static int ResolveVisibleLeft(RECT frame)
    {
        int seedX = frame.Left + (frame.Right - frame.Left) / 2;
        int seedY = frame.Top + (frame.Bottom - frame.Top) / 2;

        IntPtr panel = RootAt(seedX, seedY);
        if (panel == IntPtr.Zero
            || !string.Equals(WindowProcessInfo.GetClassName(panel), DefaultConfig.ShellCoreWindowClass, StringComparison.Ordinal))
            return frame.Left;

        int minX = DpiHelper.GetMonitorRect(DpiHelper.GetMonitorFromPoint(seedX, seedY)).Left;
        return FindLeftEdge(seedX, minX, CoarseStepPx, x => RootAt(x, seedY) == panel);
    }

    /// <summary>
    /// <paramref name="isInside"/> 가 참인 <paramref name="seedX"/> 에서 왼쪽으로 가며, 참인 가장 왼쪽 x 를 찾는다(경계 바로 안쪽).
    /// <paramref name="minX"/> 까지 전부 참이면 <paramref name="minX"/>. 안쪽 구간이 seed 에서 왼쪽으로 이어져 있다고 전제한다.
    /// </summary>
    internal static int FindLeftEdge(int seedX, int minX, int coarseStep, Func<int, bool> isInside)
    {
        if (seedX <= minX) return seedX;

        int inside = seedX;
        int outside;
        while (true)
        {
            int next = Math.Max(inside - coarseStep, minX);
            if (!isInside(next))
            {
                outside = next;
                break;
            }
            inside = next;
            if (inside == minX) return minX;
        }

        while (inside - outside > 1)
        {
            int mid = outside + (inside - outside) / 2;
            if (isInside(mid)) inside = mid;
            else outside = mid;
        }
        return inside;
    }

    private static IntPtr RootAt(int x, int y)
    {
        IntPtr hwnd = User32.WindowFromPoint(new POINT(x, y));
        if (hwnd == IntPtr.Zero) return IntPtr.Zero;
        IntPtr root = User32.GetAncestor(hwnd, Win32Constants.GA_ROOT);
        return root == IntPtr.Zero ? hwnd : root;
    }
}
