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
/// 프레임 세로 가운데 높이의 가로선을 <b>모니터 왼쪽 끝부터 프레임 왼쪽 끝까지</b> 짚어, 셸 패널(시스템 입력 프로세스의
/// 최상위 CoreWindow)이 잡히는 <b>가장 왼쪽</b> x 를 돌려준다 — 포인터 suppress 축(<see cref="OverlaySuppressProbe"/>)과 같은
/// 판정(<see cref="WindowProcessInfo.GetRootWindowAt"/>)이라 화면에 보이는 것과 맞는다. 패널이 프레임보다 왼쪽으로 나와 있지
/// 않으면 <c>frame.Left</c>(종전 기준) 그대로다. 결과의 <b>상한</b>은 항상 <c>frame.Left</c> — 패널을 <b>못 잡는</b> 쪽의 오류는
/// 종전 자리로 수렴한다. 반대로 패널이 아닌 것이 패널로 <b>잘못 잡히는</b> 쪽의 오류는 그보다 왼쪽(모니터 왼쪽 끝 바로 안쪽까지)으로
/// 갈 수 있다 — 열리는 순간의 x=0 이 그 방향이었다. 모니터 왼쪽 끝에서부터 잡히는 창은 아직 모양이 정해지지 않은 것으로 보고
/// <c>frame.Left</c> 를 돌려준다(<see cref="FindLeftmostHit"/> — 열리는 순간).
/// </para>
///
/// <para>
/// <b>"가운데에서 왼쪽으로 이어진 구간의 끝" 이 아니라 "가장 왼쪽에서 잡히는 곳" 인 이유</b> (릴리즈 리뷰 5회차): 시작 메뉴가
/// 띄우는 오른쪽 클릭 메뉴·툴팁, 이모지 패널 같은 다른 최상위 창이 그 가로선 위에 뜨면 이어진 구간이 거기서 끊겨, 배지가 그 창
/// 오른쪽 끝으로 밀렸다가 창이 닫히면 돌아올 수 있었다. 가장 왼쪽 기준은 선 중간이 가려져도 값이 같다 — 실측: 오른쪽 클릭 메뉴
/// 3건이 선을 가로질러도 1150 그대로(옛 방식의 계산값은 1442~1531). <b>한계</b>(릴리즈 리뷰 6회차, 감수): 값이 달라지는 것은 가림이
/// 패널의 왼쪽 끝을 덮을 때만이 아니다 — 가림이 <b>패널 왼쪽 끝과 그 안쪽 첫 표본점 사이</b>(걸음 격자에 따라 0~31px 폭의 조각)에서
/// 시작해도 그 조각에는 표본이 없어 통째로 놓치고, 가림의 오른쪽 끝(<c>frame.Left</c> 를 넘으면 <c>frame.Left</c>)을 돌려준다. 이
/// PC 의 실측 배치에서는 그 조각이 2px(끝 1150, 첫 표본 1152)다. 어느 경우에도 <c>frame.Left</c> 는 넘지 않는다. 패널 식별도
/// 클래스만 보지 않고 프로세스까지 본다 — 같은 클래스의 최상위 창이 입력 UI(<c>TextInputHost</c> — 이모지·클립보드 패널)·알림 센터
/// 등에도 있다(실측). 클래스 이름과 프로세스 이름은 같은 세션의 다른 프로그램이 흉내 낼 수 있지만, 그 결과로 바뀌는 것은 배지의
/// 가로 위치뿐이다(범위는 모니터 왼쪽 끝 안쪽~<c>frame.Left</c>).
/// </para>
///
/// <para>
/// 호출 수는 (프레임 왼쪽 − 모니터 왼쪽)/32 + 몇 회(이분 탐색)이고 다른 스레드 창에 메시지를 보내지 않는다. 감지 스레드(값이
/// 바뀌면 위치를 다시 잡게 — 시작 메뉴는 열리는 순간 창 전체가 잡혀 첫 값이 <c>frame.Left</c> 로 나온다)와 메인 스레드(위치 계산)가
/// 함께 쓴다. 상태가 없어 스레드 안전하다.
/// </para>
/// </summary>
internal static class SystemInputPanelProbe
{
    /// <summary>가로선을 짚는 성긴 걸음 (물리 px). 경계는 이어서 이분 탐색으로 1px 까지 좁힌다.</summary>
    private const int CoarseStepPx = 32;

    /// <summary>
    /// <paramref name="frame"/>(포그라운드 시스템 입력 창의 DWM 프레임) 자리에 실제로 보이는 패널의 왼쪽 끝 x.
    /// 패널이 프레임 왼쪽 밖으로 나와 있지 않거나, 어디서도 잡히지 않거나, 모니터 왼쪽 끝에서부터 잡히면(열리는 순간 — 창 전체가
    /// 잡힌다) <c>frame.Left</c>. 항상 <c>frame.Left</c> 이하.
    /// </summary>
    internal static int ResolveVisibleLeft(RECT frame)
    {
        int lineY = frame.Top + (frame.Bottom - frame.Top) / 2;
        int centerX = frame.Left + (frame.Right - frame.Left) / 2;
        int minX = DpiHelper.GetMonitorRect(DpiHelper.GetMonitorFromPoint(centerX, lineY)).Left;

        // 한 번의 탐색 안에서 같은 창을 거듭 조회하지 않게 직전 결과만 기억한다(호출 사이에는 남지 않는다).
        IntPtr knownPanel = IntPtr.Zero;
        IntPtr knownOther = IntPtr.Zero;
        return FindLeftmostHit(minX, frame.Left, CoarseStepPx, x =>
        {
            IntPtr root = WindowProcessInfo.GetRootWindowAt(new POINT(x, lineY));
            if (root == IntPtr.Zero) return false;
            if (root == knownPanel) return true;
            if (root == knownOther) return false;

            bool isPanel = IsShellPanel(root);
            if (isPanel) knownPanel = root;
            else knownOther = root;
            return isPanel;
        });
    }

    /// <summary>
    /// <paramref name="minX"/>~<paramref name="maxX"/> 를 왼쪽부터 <paramref name="coarseStep"/> 간격으로(마지막은
    /// <paramref name="maxX"/> 자체) 짚어, <paramref name="isPanel"/> 이 참인 <b>가장 왼쪽</b> x 를 찾는다 — 처음 참이 나온
    /// 표본과 그 직전 표본 사이를 이분 탐색으로 좁힌다. 어디서도 참이 아니거나 구간이 비어 있으면 <paramref name="maxX"/>.
    /// 걸음보다 좁은 틈·조각은 보지 못한다 — 놓친 조각 바로 뒤가 참이면 오차는 걸음 미만이지만, 그 뒤가 넓게 거짓이면(가림) 그
    /// 폭만큼 오른쪽 값이 나온다(클래스 주석의 「한계」).
    ///
    /// <para>
    /// <b><paramref name="minX"/> 에서 이미 참이면 <paramref name="maxX"/></b> — 왼쪽으로 잘린 데가 없다는 것은 경계를 찾지 못했다는
    /// 뜻이다. 시작 메뉴 창은 작업 영역 전체 크기이고 창 영역으로 패널 모양만 남기는데, <b>열리는 순간에는 그 영역이 아직 걸리지 않아
    /// 창 전체가 잡힌다</b>(실측 2026-12-10: 열린 직후 표본에서 가로선의 x 0~2144 전부, 0.23초 뒤 표본에서 1152~). 그 값(모니터 왼쪽
    /// 끝)을 그대로 쓰면 배지가 화면 맨 왼쪽에 떴다가 창 쪽으로 미끄러져 온다(같은 측정 — 배지 x 0 → 1150 에 0.5초).
    /// </para>
    ///
    /// <para>
    /// <b>이 규칙과 작업 표시줄 맞춤 = 왼쪽</b> (릴리즈 리뷰 6회차의 물음, 같은 날 실측): 패널이 <b>실제로</b> 모니터 왼쪽 끝에 닿는
    /// 배치다 — 시작 메뉴의 프레임이 (0,502)-(858,1392), 패널도 가로선의 x 0 부터 잡힌다. 프레임 왼쪽이 곧 모니터 왼쪽 끝이라 짚을
    /// 구간이 없고(<paramref name="maxX"/> ≤ <paramref name="minX"/>) 결과는 프레임 왼쪽 0 = 패널의 왼쪽 끝이다 — 보정할 것이 없다.
    /// 검색 창은 프레임 왼쪽 45 에서부터 잡힌다. <b>남은 한계(미실측, 감수)</b>: 기준점이 모니터 rect 의 왼쪽 한 점이라, 작업 영역
    /// 왼쪽이 모니터 왼쪽과 다르거나(화면 왼쪽에 붙은 앱바) 더 위 밴드의 창이 그 점을 덮고 있으면 열리는 순간을 가려내지 못해 배지가
    /// 그 자리에서 미끄러져 올 수 있다(다음 틱에 제자리).
    /// </para>
    /// </summary>
    internal static int FindLeftmostHit(int minX, int maxX, int coarseStep, Func<int, bool> isPanel)
    {
        if (maxX <= minX) return maxX;

        int lastMiss = minX - 1;
        for (int x = minX; ; x += coarseStep)
        {
            int sample = Math.Min(x, maxX);
            if (isPanel(sample))
            {
                // 구간의 왼쪽 끝(모니터 왼쪽 끝)에서부터 잡히면 왼쪽 경계를 본 것이 아니다 — 아직 모양이 정해지지 않은 창이다.
                if (sample == minX) return maxX;

                int outside = lastMiss;
                int inside = sample;
                while (inside - outside > 1)
                {
                    int mid = outside + (inside - outside) / 2;
                    if (isPanel(mid)) inside = mid;
                    else outside = mid;
                }
                return inside;
            }

            if (sample == maxX) return maxX;
            lastMiss = sample;
        }
    }

    /// <summary>
    /// 시작 메뉴·검색 창의 패널인가 — 최상위 CoreWindow <b>이면서</b> 시스템 입력 프로세스 소유. 클래스만으로는 부족하다
    /// (<see cref="DefaultConfig.ShellCoreWindowClass"/> 주석). 프로세스 조회는 클래스가 맞는 창에만 한다.
    /// </summary>
    private static bool IsShellPanel(IntPtr root)
    {
        string className = WindowProcessInfo.GetClassName(root);
        return IsShellPanelClass(className)
            && IsShellPanel(className, WindowProcessInfo.GetProcessName(root));
    }

    /// <summary>판정 규칙만 — 실제 창 없이 테스트로 고정한다(클래스가 같아도 프로세스가 다르면 패널이 아니다).</summary>
    internal static bool IsShellPanel(string className, string processName) =>
        IsShellPanelClass(className) && DefaultConfig.IsSystemInputProcess(processName);

    private static bool IsShellPanelClass(string className) =>
        string.Equals(className, DefaultConfig.ShellCoreWindowClass, StringComparison.Ordinal);
}
