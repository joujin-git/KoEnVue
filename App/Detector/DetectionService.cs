using System.Diagnostics;
using System.Runtime.InteropServices;
using KoEnVue.App.Config;
using KoEnVue.App.Models;
using KoEnVue.App.Messaging;
using KoEnVue.Core.Logging;
using KoEnVue.Core.Native;
using KoEnVue.Core.Windowing;

namespace KoEnVue.App.Detector;

/// <summary>
/// IME/포그라운드 감지 스레드 루프. Program 정적 상태는 <see cref="DetectionHost"/> 콜백으로만 읽는다.
/// </summary>
internal static class DetectionService
{
    /// <summary>
    /// 감지 루프의 tick 간 상태. 로컬 변수 9개를 한 구조체로 묶어
    /// 분할된 헬퍼들이 ref 로 공유한다. 스레드 간 공유 상태 아님 (감지 스레드 전용).
    /// </summary>
    private struct DetectionState
    {
        public IntPtr LastHwndFocus;
        public IntPtr LastHwndForeground;
        public string LastForegroundProcessName;
        public RECT LastSystemInputFrame;

        /// <summary>
        /// 시스템 입력 창이 실제로 보이는 왼쪽 끝(<see cref="SystemInputPanelProbe.ResolveVisibleLeft"/>) — 프레임과 함께 추적한다
        /// (2026-12-10). 프레임은 그대로인데 이 값만 바뀌는 경우가 있다: 시작 메뉴가 열리는 순간에는 창 전체가 잡혀 값이
        /// <c>frame.Left</c> 로 나오다가(미확정), 0.2초쯤 뒤 패널 모양이 잡히면 진짜 왼쪽 끝이 된다(실측). <see cref="LastSystemInputFrame"/>
        /// 와 한 쌍으로만 갱신한다.
        /// </summary>
        public int LastSystemInputVisibleLeft;
        public RECT LastWindowFrame;
        public bool WindowMoving;

        /// <summary>
        /// <see cref="LastWindowFrame"/> 이 낡았다 — 창 기준 모드가 아닌 동안에는 기준 프레임을 갱신하지 않으므로, 창 기준으로
        /// 돌아오는 첫 틱이 이동 판정 없이 다시 심는다 (bug-hunt 2026-12-10, <see cref="TrackWindowMove"/>).
        /// </summary>
        public bool WindowFrameStale;
        public bool LastFiltered;
        public int FilteredStreak;   // 연속 filtered 폴링 수 — HIDE 디바운스(flip-flop 흡수)용
        public ImeState LastImeState;

        /// <summary>
        /// 이 틱이 시작될 때 읽은 메인 창 핸들 — 틱 안의 모든 post 가 같은 값을 쓴다 (bug-hunt 2026-11-05).
        /// 틱 시작의 Zero 가드(확정 #54) 뒤에 post 마다 volatile 필드를 다시 읽으면, 그 사이 WM_DESTROY 가 Zero 로
        /// 내린 경우 PostMessageW(NULL) 이 이 스레드의 펌프되지 않는 큐에 쌓였다 — #54 가 막으려던 바로 그 현상.
        /// 파괴된 HWND 로의 post 는 ERROR_INVALID_WINDOW_HANDLE 로 깨끗하게 실패한다.
        /// </summary>
        public IntPtr HwndMain;

        /// <summary>마지막 설정 파일 확인 시각(<see cref="Environment.TickCount64"/>).</summary>
        public long LastConfigCheckTick;

        /// <summary>
        /// 우리 트레이 메뉴 위 포인터 때문에 <b>보이던</b> 배지를 숨겼다 — 포인터가 메뉴를 벗어나면 WM_RESTORE_INDICATOR 로
        /// 되돌린다(<see cref="HandleOwnMainForeground"/>). 포그라운드가 메인 창을 떠나면 내린다(그 뒤는 일반 경로 몫).
        /// </summary>
        public bool OwnMenuHidVisibleBadge;
    }

    /// <summary>
    /// 감지 루프가 "지금 포그라운드 위의 배지는 숨겨져 있어야 한다" 고 판정했는지 — 메인 스레드의 WinEvent 훅
    /// 경로(<c>Program.HandleImeStateChanged</c>)가 읽는다 (bug-hunt 2026-11-05).
    ///
    /// <para>
    /// 숨김 판정(필터 확정·모달·포인터 suppress·창 이동)은 이 스레드의 로컬 상태에만 있었다. 훅 경로는
    /// "포그라운드가 배지 주인 앱과 같은가" 만 보는데(확정 #52), 필터 구간에서는 WM_POSITION_UPDATED 를 보내지
    /// 않으므로 <b>같은 창이 그 자리에서 필터 대상이 된 경우</b>(F11 전체화면, 리로드로 enabled:false, 창 이동 중)
    /// 그 검사를 그대로 통과했다 — 한/영을 누를 때마다 숨겨 둔 배지가 강조 팝과 함께 떴다가 다음 틱에 사라졌다.
    /// 히스테리시스 유예 구간(연속 N폴링 전)은 값을 바꾸지 않는다 — 감지 루프와 같은 기준이다.
    /// </para>
    /// </summary>
    private static IntPtr[] s_suppressedWindows = [];

    /// <summary>
    /// <see cref="s_suppressedWindows"/> 상한 — 가장 오래 다시 판정되지 않은 창부터 버린다. 남는 항목은 "숨김 판정을 받은 뒤 아직
    /// 다시 통과하지 못한 창" 인데, 바탕화면·작업 표시줄처럼 늘 걸리는 창도 들어오므로 상한이 필요하다(파괴된 창은 넣을 때 정리).
    /// </summary>
    private const int MaxSuppressedWindows = 8;

    /// <summary>
    /// 감지 루프가 <paramref name="hwnd"/> 위의 배지를 숨김으로 판정했고 그 창이 아직 다시 통과하지 않았는가 (메인 스레드에서 읽는다).
    /// 판정은 **창마다** 기억한다 — 바탕화면에서 내린 판정이 다음 틱 전에 앱으로 돌아온 한/영 표시까지 막지 않고(릴리즈 리뷰
    /// 1회차), 반대로 전체화면 앱 A 의 판정이 중간에 바탕화면·우리 메뉴를 거쳤다고 사라지지도 않게(릴리즈 리뷰 2회차) — 단일 값은
    /// 둘 중 하나를 놓쳤다. 감지 스레드만 쓰는 copy-on-write 배열이라 읽기에 잠금이 없다.
    /// </summary>
    internal static bool IsForegroundSuppressed(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        foreach (IntPtr h in Volatile.Read(ref s_suppressedWindows))
        {
            if (h == hwnd) return true;
        }
        return false;
    }

    /// <summary>
    /// 숨김 판정을 기억한다 (감지 스레드 전용). **최근에 판정한 창이 맨 뒤** 다 — 이미 있으면 맨 뒤로 옮기고, 상한을 넘으면 맨
    /// 앞(가장 오래 다시 판정되지 않은 창)부터 버린다. 파괴된 창은 먼저 정리한다. 처음 넣은 순서로만 버리던 때는 전체화면 앱처럼
    /// 계속 유효한 판정이 다시는 쓰이지 않을 항목(닫힌 창)에 밀려났다(릴리즈 리뷰 3회차 2026-11-05). 필터 확정 분기는 그 창이 앞에
    /// 있는 동안 매 틱 다시 판정하므로, 지금 쓰이는 판정은 늘 맨 뒤에 있다.
    ///
    /// <para>
    /// <b>호출자는 <c>WM_HIDE_INDICATOR</c> 를 post 하기 전에 부른다</b> (bug-hunt 2026-12-10). 메인 스레드의 훅 경로는 이 판정만
    /// 보고 표시를 막는데, 예전엔 모든 숨김 분기가 HIDE 를 먼저 보내고 판정을 나중에 게시했다 — 그 사이(목록 재구성·IsWindow
    /// 최대 8회) 감지 스레드가 선점되면 HIDE 를 처리한 메인이 아직 빈 판정을 보고, 그 틈에 누른 한/영이 방금 숨긴 배지를 다시
    /// 띄웠다. 판정을 먼저 쓰면 HIDE 를 본 메인은 반드시 판정도 본다(표시 쪽 MarkShowable → post 와 같은 순서).
    /// </para>
    /// </summary>
    private static void MarkSuppressed(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        IntPtr[] cur = s_suppressedWindows;
        if (cur.Length > 0 && cur[^1] == hwnd) return;   // 이미 맨 뒤 — 흔한 경로(필터 확정이 매 틱 다시 판정)

        var list = new List<IntPtr>(cur.Length + 1);
        foreach (IntPtr h in cur)
        {
            if (h != hwnd && User32.IsWindow(h))
                list.Add(h);
        }
        list.Add(hwnd);
        if (list.Count > MaxSuppressedWindows)
            list.RemoveRange(0, list.Count - MaxSuppressedWindows);
        Volatile.Write(ref s_suppressedWindows, list.ToArray());
    }

    /// <summary>통과 판정 — 그 창의 숨김 판정을 지운다 (감지 스레드 전용).</summary>
    private static void MarkShowable(IntPtr hwnd)
    {
        IntPtr[] cur = s_suppressedWindows;
        int i = Array.IndexOf(cur, hwnd);
        if (i < 0) return;
        var next = new IntPtr[cur.Length - 1];
        Array.Copy(cur, 0, next, 0, i);
        Array.Copy(cur, i + 1, next, i, cur.Length - i - 1);
        Volatile.Write(ref s_suppressedWindows, next);
    }

    /// <summary>RECT 의 4 필드를 모두 비교해 동등 여부 판정.</summary>
    private static bool RectsEqual(in RECT a, in RECT b) =>
        a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    /// <summary>
    /// 시스템 입력 창(시작 메뉴·검색 창)에서 배지의 기준점이 바뀌었는가 — 프레임이 다르거나, <b>프레임은 같아도</b> 실제로 보이는
    /// 왼쪽 끝이 다르다. 뒤 조건이 빠지면 시작 메뉴가 열리는 동안 프레임 기준으로 잡힌 첫 자리(실측 135px 안쪽)에 배지가 굳는다
    /// (<see cref="TrackSystemInputFrame"/>). 판정만 떼어 테스트로 고정한다 — 실제 창이 있어야 하는 나머지는 실기 몫.
    /// </summary>
    internal static bool SystemInputAnchorChanged(in RECT frame, int visibleLeft, in RECT lastFrame, int lastVisibleLeft) =>
        !RectsEqual(frame, lastFrame) || visibleLeft != lastVisibleLeft;

    internal static void RunLoop(DetectionHost host)
    {
        var state = new DetectionState
        {
            LastForegroundProcessName = string.Empty,
            LastImeState = ImeState.English,
            // 부팅 로드 직후라 첫 확인은 한 주기 뒤에 — 종전 "62번째 폴링" 과 같은 위치.
            LastConfigCheckTick = Environment.TickCount64,
        };

        // 연속 실패 누적용 로컬 상태. 지수 백오프로 로그 홍수·CPU 낭비 차단.
        // 동일 메시지 억제를 위한 마지막 오류 텍스트도 함께 추적한다.
        int backoffMs = 0;
        string lastErrorMessage = string.Empty;

        while (!host.IsStopping())
        {
            Thread.Sleep(host.GetConfig().PollIntervalMs + backoffMs);
            try
            {
                ProcessDetectionTick(host, ref state);

                // 성공 — 이전 틱에서 백오프 중이었다면 복구 로그 + 카운터 리셋.
                if (backoffMs > 0)
                {
                    Logger.Info($"Detection loop recovered after backoff (prev={backoffMs}ms)");
                    backoffMs = 0;
                    lastErrorMessage = string.Empty;
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
                or InvalidOperationException
                or COMException
                or ArgumentException)
            {
                // 감지 루프 본문은 P/Invoke(User32/Dwmapi/Imm32) + VDM COM + Process.GetProcessById
                // 조합이므로 일시적 Win32/COM/프로세스 실패는 흡수하고 다음 폴링에서 재개한다.
                // 로직 버그(NullRef 등)는 전파되어 감지 스레드 종료로 드러난다.
                //
                // 지속 실패 대응: 200ms 씩 가산해 2000ms 까지 backoff. 동일 메시지 재발생은
                // Debug 로 강등해 Warning 홍수 억제. 메시지가 바뀌거나 첫 발생은 Warning 유지.
                backoffMs = Math.Min(backoffMs + DefaultConfig.DetectionBackoffStepMs,
                    DefaultConfig.DetectionBackoffMaxMs);
                if (ex.Message != lastErrorMessage)
                {
                    Logger.Warning($"Detection loop error: {ex.Message} (backoff={backoffMs}ms)");
                    lastErrorMessage = ex.Message;
                }
                else
                {
                    Logger.Debug($"Detection loop error repeats: {ex.Message} (backoff={backoffMs}ms)");
                }
            }
        }
    }

    /// <summary>
    /// 감지 루프의 한 틱. 각 단계가 tick 종료(continue) 를 요청하면 즉시 반환.
    /// </summary>
    private static void ProcessDetectionTick(DetectionHost host, ref DetectionState state)
    {
        // 틱 스냅샷 — 이 틱이 도는 동안 메인 스레드가 _config 를 with 로 교체해도 한 틱 안의 모든
        // 분기가 같은 인스턴스를 참조하도록 시작 시 한 번만 읽는다 (틱 내 일관성). 분할 헬퍼들은
        // 이미 appConfig 스냅샷 또는 DefaultConfig 상수를 쓰므로 직접 _config 를 읽던 곳만 cfg 로 통일.
        AppConfig cfg = host.GetConfig();

        // 메인 창이 이미 파괴됐으면(트레이 「관리자 권한」 토글의 WM_CLOSE → WM_DESTROY 가 핸들을 Zero 로 내림,
        // 프로세스 종료 전까지 이 스레드는 계속 돈다) 이 틱은 보낼 곳이 없다. Program 의 WM_DESTROY·OnProcessExit
        // 주석이 기대하던 "감지 스레드가 Zero 를 보고 멈춤" 가드가 실제로는 없어, PostMessageW(NULL) 이 이 스레드의
        // 펌프되지 않는 큐로 쌓였다(bug-hunt 2026-11-04 확정 #54). 값은 **한 번만** 읽어 이 틱의 모든 post 에 쓴다
        // (DetectionState.HwndMain 참조).
        IntPtr hwndMain = host.GetHwndMain();
        if (hwndMain == IntPtr.Zero) return;
        state.HwndMain = hwndMain;

        // 0. koenvue_config.json 변경 감지 (~5초마다, 시간 기준). 잠금 게이트보다 앞이다 — 잠긴 동안 저장된 편집도
        //    반영돼야 하고, 폴링 횟수로 세던 시절엔 잠금 중 확인 자체가 멈췄다 (bug-hunt 2026-11-05).
        long now = Environment.TickCount64;
        if (now - state.LastConfigCheckTick >= DefaultConfig.ConfigCheckIntervalMs)
        {
            state.LastConfigCheckTick = now;
            Settings.CheckConfigFileChange(hwndMain);
        }

        // 세션 잠금 중이고 HideOnLockScreen 활성 상태면 상태 전파 자체를 건너뜀.
        // LastFiltered=true 로 세팅해 잠금 해제 후 첫 정상 틱에서 foregroundChanged 가 유도되도록 한다.
        if (host.IsSessionLocked() && cfg.HideOnLockScreen)
        {
            state.LastFiltered = true;
            return;
        }

        // 1. 포그라운드 윈도우 확인 — 자기 자신 무시 (메인/오버레이/커서 헤일로 3 hwnd 모두).
        // Zero 선행: 커서 OFF 시 GetHwndCursorOverlay()==Zero 라 FG=0 이 self-hwnd 로
        // 오인되는 틱 스킵을 막는다 (Program.TryShowIndicatorIfForegroundAllowed 와 대칭).
        // 커서 HWND 가드는 non-zero 일 때만 — cursor 가 FG 잡혀 SystemFilter 가 cursor
        // 클래스 평가하는 race 차단 (안전망).
        IntPtr hwndForeground = User32.GetForegroundWindow();
        if (hwndForeground == IntPtr.Zero) return;
        if (hwndForeground == hwndMain)
        {
            HandleOwnMainForeground(host, ref state, cfg);
            return;
        }
        state.OwnMenuHidVisibleBadge = false;
        IntPtr hwndCursor = host.GetHwndCursorOverlay();
        if (hwndForeground == host.GetHwndOverlay()
            || (hwndCursor != IntPtr.Zero && hwndForeground == hwndCursor))
            return;

        // 모달 게이트용 PID 와 GUITHREADINFO 용 threadId 를 한 번에 확보.
        uint threadId = User32.GetWindowThreadProcessId(hwndForeground, out uint fgPid);

        if (TryHandleModalGate(host, ref state, fgPid)) return;

        IntPtr hwndFocus = ResolveFocusWindow(threadId, hwndForeground);

        if (TryHandleFilter(host, ref state, hwndForeground, hwndFocus, cfg, out AppConfig appConfig)) return;

        bool leavingSystemInput = UpdateForegroundProcessCache(ref state, hwndForeground);

        // 필터 해소 또는 포그라운드 변경 → 위치/포커스 갱신
        bool foregroundChanged = (hwndForeground != state.LastHwndForeground) || state.LastFiltered;
        state.LastFiltered = false;

        if (TryHandleSystemInputClose(host, ref state, hwndForeground, hwndFocus, leavingSystemInput))
            return;

        TrackSystemInputFrame(ref state, hwndForeground, ref foregroundChanged);
        TrackWindowMove(host, ref state, hwndForeground, appConfig, ref foregroundChanged);

        // 필터를 통과했다 — 창이 움직이는 중이 아니면 배지를 보여도 되는 상태다.
        if (state.WindowMoving)
            MarkSuppressed(hwndForeground);
        else
            MarkShowable(hwndForeground);

        EmitStateChanges(host, ref state, hwndForeground, hwndFocus, threadId, appConfig, foregroundChanged);
    }

    /// <summary>
    /// 포그라운드가 보이지 않는 메인 창이다 — 트레이 우클릭 메뉴가 TrackPopupMenu 앞에서 SetForegroundWindow(hwndMain)
    /// 을 부른 뒤, 사용자가 다른 창을 누를 때까지 이 상태가 이어진다 (bug-hunt 2026-11-05).
    ///
    /// <para>
    /// 예전엔 self-HWND 가드로 그냥 돌아갔다. 그 결과 (1) 우리 메뉴 위에서는 Pointer 축(PR-32)이 평가되지 않아 다른 앱
    /// 메뉴와 달리 배지가 메뉴 위에 남았고(헤일로는 숨는데), (2) <c>LastFiltered</c> 가 서지 않아 사용자가 원래 앱의
    /// 같은 창을 다시 눌러도 포그라운드 변화로 보이지 않았다 — 메뉴로 「배지 숨김」을 풀었는데 배지가 끝내 돌아오지
    /// 않는 경로였다. 원래 앱으로 돌아오는 첫 틱이 재게시하도록 래치를 세운다.
    /// </para>
    ///
    /// <para>
    /// 포인터 숨김은 <b>되돌릴 수 있어야 한다</b> (릴리즈 리뷰 2026-11-05). 메뉴가 닫혀도 포그라운드는 이 창이라 다른 앱 메뉴처럼
    /// 필터 통과로 돌아오지 못한다 — 그래서 숨길 때 배지가 보이고 있었으면 표식을 남기고, 포인터가 메뉴를 벗어나면
    /// WM_RESTORE_INDICATOR 로 되돌린다. 숨기기 전에 이미 숨어 있던 배지(작업 표시줄 클릭의 FG 필터 등)는 건드리지 않는다 —
    /// 사용자가 원래 앱으로 돌아오면 위 래치가 띄운다.
    /// </para>
    /// </summary>
    private static void HandleOwnMainForeground(DetectionHost host, ref DetectionState state, AppConfig cfg)
    {
        if (OverlaySuppressProbe.IsPointerOverSuppressSurface(cfg, OverlaySuppressTarget.Badge))
        {
            if (host.IsIndicatorVisible())
            {
                Logger.Info("Pointer suppress HIDE (own tray menu)");
                User32.PostMessageW(state.HwndMain, AppMessages.WM_HIDE_INDICATOR, IntPtr.Zero, IntPtr.Zero);
                state.OwnMenuHidVisibleBadge = true;
            }
        }
        else if (state.OwnMenuHidVisibleBadge)
        {
            state.OwnMenuHidVisibleBadge = false;
            // 메뉴 명령이 다이얼로그를 만드는 중이면(모달 표식은 창을 보이기 전에 선다) 되돌리지 않는다 — 그 위로 배지가 떴다.
            if (!ModalDialogLoop.IsActive)
            {
                Logger.Debug("Pointer left own tray menu; restoring the badge hidden over it");
                User32.PostMessageW(state.HwndMain, AppMessages.WM_RESTORE_INDICATOR, IntPtr.Zero, IntPtr.Zero);
            }
        }
        state.LastFiltered = true;
        state.FilteredStreak = 0;
    }

    /// <summary>
    /// 모달 대화상자 활성 + 포그라운드가 자기 프로세스일 때만 인디를 숨긴다.
    /// Win32 다이얼로그는 소유자 기준 모달일 뿐이라 Alt+Tab 으로 외부 앱에 포커스가
    /// 넘어가면 해당 앱에서는 인디가 정상 표시돼야 한다. PID 비교는 자체 대화상자 +
    /// MessageBoxW (HWND 가 user32 내부 소유라 ActiveDialog HWND 로 식별 불가) 를
    /// 모두 커버하는 유일한 견고 해법 — Environment.ProcessId 는 .NET BCL 속성이라
    /// P/Invoke 불필요. lastFiltered=true 로 모달 종료 후 원 앱 foreground 복귀 첫
    /// 틱에서 foregroundChanged=true 를 유도 → 자연 재표시.
    /// </summary>
    /// <returns>tick 종료 필요 시 true.</returns>
    private static bool TryHandleModalGate(DetectionHost host, ref DetectionState state, uint fgPid)
    {
        // **자기 프로세스 창이면 모달 플래그와 무관하게 숨긴다** (bug-hunt 2026-11-05). 메인·배지·헤일로 세 창은 앞에서
        // 걸렀으므로 여기 오는 자기 창은 다이얼로그·안내 박스뿐이다. 플래그(s_activeDialog)는 다이얼로그가 화면에 뜨고
        // 포그라운드가 된 **뒤에** 서고, 닫힐 때는 창이 파괴되기 **전에** 내려간다 — 그 틈에 걸린 틱이 우리 설정 창을
        // 일반 앱으로 보고 배지를 그 위에 띄운 뒤 `_lastForegroundHwnd` 를 다이얼로그로 박았다. 배지가 우리 창에 붙을
        // 이유는 없으므로 판정을 PID 하나로 단순화한다.
        if (fgPid != (uint)Environment.ProcessId)
            return false;

        // PR-26: 레벨 트리거 — LastFiltered 래치와 무관하게 가시 중이면 HIDE.
        // (설정 모달 위 잔류 파생 결함과 동일 뿌리)
        if (host.IsIndicatorVisible())
        {
            if (!state.LastFiltered)
                Logger.Info($"ModalGate triggered HIDE: fgPid={fgPid}, processId={Environment.ProcessId}, ModalActive={ModalDialogLoop.IsActive}");
            else if (Logger.IsEnabled(LogLevel.Debug))
                Logger.Debug($"ModalGate re-HIDE while still visible: fgPid={fgPid}");
            User32.PostMessageW(state.HwndMain, AppMessages.WM_HIDE_INDICATOR,
                IntPtr.Zero, IntPtr.Zero);
        }
        // 우리 창(다이얼로그·안내 박스)은 배지 주인이 될 수 없어(_lastForegroundHwnd 가 되지 않는다) 판정을 기억할 이유가 없다 —
        // 열 때마다 새 창이라 목록만 채워 쓸모 있는 판정을 밀어냈다(릴리즈 리뷰 3회차).
        state.LastFiltered = true;
        return true;
    }

    /// <summary>
    /// GUITHREADINFO 로 hwndFocus 를 획득한다. 콘솔 호스트(conhost) 및
    /// UWP 앱 프레임(ApplicationFrameWindow)은 hwndFocus=0 이므로 포그라운드 윈도우로 대체.
    /// </summary>
    internal static IntPtr ResolveFocusWindow(uint threadId, IntPtr hwndForeground)
    {
        GUITHREADINFO gti = default;
        gti.cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>();
        // 실패 시 gti 가 부분만 채워질 수 있으므로 반환값을 체크해 명시적으로 0(no-focus)으로 떨어뜨린다.
        IntPtr hwndFocus = User32.GetGUIThreadInfo(threadId, ref gti) ? gti.hwndFocus : IntPtr.Zero;

        if (hwndFocus == IntPtr.Zero)
        {
            // conhost: 콘솔 호스트는 GUITHREADINFO 에 포커스를 보고하지 않는다.
            // UWP 프레임(ApplicationFrameWindow): 콘텐츠가 별도 프로세스 CoreWindow 라
            //   프레임 스레드 기준 hwndFocus=0 (conhost 와 동형). 둘 다 foreground 를
            //   포커스 타깃으로 대체해 ShouldHide 조건 6(no-focus HIDE) 오탐을 막는다.
            //   단, 시작 메뉴/검색의 Windows.UI.Core.CoreWindow 는 SystemInputProcesses
            //   경로로 정상 숨김되므로 폴백에서 제외 — ApplicationFrameWindow(일반 UWP
            //   앱 프레임)로만 한정한다.
            string fgClass = WindowProcessInfo.GetClassName(hwndForeground);
            if (fgClass.Equals(Win32Constants.ConsoleWindowClass, StringComparison.OrdinalIgnoreCase)
                || fgClass.Equals(Win32Constants.ApplicationFrameWindowClass, StringComparison.OrdinalIgnoreCase))
                hwndFocus = hwndForeground;
        }
        return hwndFocus;
    }

    /// <summary>
    /// 앱별 프로필 + 시스템 필터 평가. 매 폴링 재평가 — 단순함이 정확성을 보장하고,
    /// 같은 앱으로 복귀(데스크톱 → 같은 앱) 시 인디가 다시 보이도록 한다.
    /// 필터링된 경우 숨김 메시지 전송 후 true 반환(continue).
    /// </summary>
    private static bool TryHandleFilter(DetectionHost host, ref DetectionState state, IntPtr hwndForeground, IntPtr hwndFocus,
        AppConfig cfg, out AppConfig appConfig)
    {
        // PR-32 Pointer 축 — FG 히스테리시스와 독립. #32768 등 FG 미변경 메뉴는 즉시 HIDE.
        // Start/Search 와 바탕화면·작업 표시줄 위는 배지 표시 유지(Badge). 커서 헤일로는 Start/Search·작업 표시줄
        // 위에서만 숨김 — 바탕화면 위는 둘 다 표시.
        if (OverlaySuppressProbe.IsPointerOverSuppressSurface(cfg, OverlaySuppressTarget.Badge))
        {
            // 판정을 **먼저** 게시하고 HIDE 를 보낸다 — 아래 MarkSuppressed 주석 참조.
            MarkSuppressed(hwndForeground);
            if (host.IsIndicatorVisible())
            {
                if (!state.LastFiltered)
                    Logger.Info("Pointer suppress HIDE");
                else if (Logger.IsEnabled(LogLevel.Debug))
                    Logger.Debug("Pointer suppress re-HIDE while still visible");
                User32.PostMessageW(state.HwndMain, AppMessages.WM_HIDE_INDICATOR,
                    IntPtr.Zero, IntPtr.Zero);
            }
            // 파생 캐시(프로세스명·창 프레임)를 hwnd 와 **함께** 갱신한다. 종전에는 여기서
            // LastHwndForeground 만 앞당겨 세웠는데, UpdateForegroundProcessCache 는 그 필드 하나만
            // 보고 조기 반환하므로 필터가 풀린 뒤에도 이름과 프레임이 **영원히 이전 앱 값**으로
            // 남았다 — per-app 프로필 매칭과 창 이동 추적이 둘 다 엉뚱한 앱 기준으로 돈다
            // (bug-hunt 2026-08-02 확정 #5). 같은 hwnd 면 그 함수가 즉시 반환하므로 비용도 없다.
            UpdateForegroundProcessCache(ref state, hwndForeground);
            state.LastHwndForeground = hwndForeground;
            state.LastHwndFocus = hwndFocus;
            state.LastFiltered = true;
            state.FilteredStreak = 0; // Pointer 축과 FG 히스테리시스 카운터 분리
            state.LastSystemInputFrame = default;
            appConfig = default!;
            return true;
        }

        AppConfig? resolved = Settings.ResolveForApp(cfg, hwndForeground);
        bool currentlyFiltered = (resolved is null)
            || SystemFilter.ShouldHide(hwndForeground, hwndFocus, resolved);

        if (currentlyFiltered)
        {
            state.FilteredStreak++;

            // flip-flop 디바운스: 일부 창(파일 탐색기 CabinetWClass 등)은 포커스 직후 hwndFocus 가
            // 0↔정상 으로 진동해 매 폴링 filtered↔non-filtered 가 뒤집힌다. 연속 HideHysteresisPolls
            // 회 filtered 일 때만 HIDE 를 확정 — 단발 진동은 흡수해 한/영 배지 깜박임/사라짐(애니 ON 시
            // FadingOut race 박제)을 막는다. 잠정 구간엔 상태를 갱신하지 않아(LastFiltered/LastHwnd 불변)
            // 현 배지 상태를 유지하고, 다음 틱이 진동의 반대 위상이면 Show 가 자연 복원한다.
            if (state.FilteredStreak < DefaultConfig.HideHysteresisPolls)
            {
                // 감지 스레드 핫패스 — GetClassName(P/Invoke) 가 레벨과 무관하게 매 폴링 평가되던 것을 가드.
                if (Logger.IsEnabled(LogLevel.Debug))
                    Logger.Debug($"Filter HIDE deferred (streak={state.FilteredStreak}/{DefaultConfig.HideHysteresisPolls}, fgClass={WindowProcessInfo.GetClassName(hwndForeground)}, hwndFocus=0x{hwndFocus.ToInt64():X})");
                appConfig = default!;
                return true;
            }

            // 필터 확정(연속 N폴링) — PR-26: 레벨 트리거(_indicatorVisible).
            // LastFiltered 는 중복 억제·foregroundChanged 유도용으로만 유지(PRD §7.2).
            // UserHidden 등 외부 경로로 인디가 다시 켜져도 필터 대상에 머무는 한 HIDE 재전송.
            MarkSuppressed(hwndForeground);   // HIDE 보다 먼저 — MarkSuppressed 주석 참조
            if (host.IsIndicatorVisible())
            {
                if (!state.LastFiltered)
                    Logger.Info($"Filter triggered HIDE: hwndFg=0x{hwndForeground.ToInt64():X}, hwndFocus=0x{hwndFocus.ToInt64():X}, resolved_null={resolved is null}, fgClass={WindowProcessInfo.GetClassName(hwndForeground)}, streak={state.FilteredStreak}");
                else if (Logger.IsEnabled(LogLevel.Debug))
                    Logger.Debug($"Filter re-HIDE while still visible: hwndFg=0x{hwndForeground.ToInt64():X}, fgClass={WindowProcessInfo.GetClassName(hwndForeground)}");
                User32.PostMessageW(state.HwndMain, AppMessages.WM_HIDE_INDICATOR,
                    IntPtr.Zero, IntPtr.Zero);
            }
            // 위 Pointer suppress 분기와 같은 이유로 파생 캐시를 함께 갱신한다 (확정 #5).
            UpdateForegroundProcessCache(ref state, hwndForeground);
            state.LastHwndForeground = hwndForeground;
            state.LastHwndFocus = hwndFocus;
            state.LastFiltered = true;
            state.LastSystemInputFrame = default;
            appConfig = default!;
            return true;
        }

        state.FilteredStreak = 0;
        appConfig = resolved!;
        return false;
    }

    /// <summary>
    /// hwnd 변경 시에만 프로세스 이름 캐시 갱신 (폴링당 Process.GetProcessById 호출 회피).
    /// </summary>
    /// <returns>시스템 입력 프로세스(검색 창 등)에서 일반 앱으로 전환되었는지 — 갱신 전 이름 기준.</returns>
    private static bool UpdateForegroundProcessCache(ref DetectionState state, IntPtr hwndForeground)
    {
        if (hwndForeground == state.LastHwndForeground)
            return false;

        bool leavingSystemInput = DefaultConfig.IsSystemInputProcess(state.LastForegroundProcessName);
        state.LastForegroundProcessName = WindowProcessInfo.GetProcessName(hwndForeground);
        state.LastSystemInputFrame = default;
        // LastWindowFrame 을 default(all-zero) 로 리셋하면 다음 틱의 TrackWindowMove 가
        // 현재 rect 와 0,0,0,0 을 비교해 "창이 이동했다"고 오판정 → 불필요한 hide/show
        // 사이클 + PositionUpdated 로그 중복이 발생. 현재 프레임을 즉시 주입해 첫 비교가
        // 안정 상태(rectChanged=false)로 시작되게 한다.
        state.LastWindowFrame = Dwmapi.TryGetVisibleFrame(hwndForeground, out RECT frame)
            ? frame
            : default;
        state.WindowMoving = false;
        return leavingSystemInput;
    }

    /// <summary>
    /// 시스템 입력 프로세스 닫힘 감지.
    /// 시작 메뉴(StartMenuExperienceHost)와 검색 창(SearchHost)은 SystemFilter 블랙리스트에
    /// 없어 한/영 배지를 표시하지만, ESC로 닫힌 뒤에도 숨김 전환이 발생하지 않는 문제가 있다.
    /// 두 프로세스의 ESC 후 동작이 다르므로 두 가지 체크가 필요하다:
    /// <para>
    /// (A) SMEH: ESC 후 foreground를 유지한 채 DWM cloaked 상태가 됨 (수 초간 지속).
    ///     IsWindowVisible=true, hwndFocus≠0이라 ShouldHide 8조건을 모두 통과한다.
    ///     → IsCloaked로 감지하여 숨김.
    /// </para>
    /// <para>
    /// (B) SearchHost: ESC 후 cloaked 없이 foreground가 즉시 다른 앱으로 변경됨.
    ///     non-filtered→non-filtered 전환이라 기존 숨김 로직이 동작하지 않음.
    ///     → leavingSystemInput 플래그로 감지하여 숨김.
    /// </para>
    /// </summary>
    private static bool TryHandleSystemInputClose(DetectionHost host, ref DetectionState state, IntPtr hwndForeground,
        IntPtr hwndFocus, bool leavingSystemInput)
    {
        // (A) HWND 유지 + cloaked: 시작 메뉴 ESC 후 foreground가 아직 안 바뀐 경우
        if (!leavingSystemInput
            && DefaultConfig.IsSystemInputProcess(state.LastForegroundProcessName)
            && Dwmapi.IsCloaked(hwndForeground))
        {
            MarkSuppressed(hwndForeground);   // HIDE 보다 먼저 — MarkSuppressed 주석 참조
            if (host.IsIndicatorVisible())
            {
                User32.PostMessageW(state.HwndMain, AppMessages.WM_HIDE_INDICATOR,
                    IntPtr.Zero, IntPtr.Zero);
            }
            state.LastHwndForeground = hwndForeground;
            state.LastHwndFocus = hwndFocus;
            state.LastSystemInputFrame = default;
            return true;
        }

        // (B) 즉시 전환: 검색 창 등에서 일반 앱으로 직접 변경된 경우
        //     시스템 입력 간 전환(시작 메뉴 ↔ 검색)은 제외.
        //     인디가 이미 숨겨진 경우(A에 의해)에는 fall-through하여 새 앱에 즉시 표시.
        if (leavingSystemInput
            && !DefaultConfig.IsSystemInputProcess(state.LastForegroundProcessName)
            && host.IsIndicatorVisible())
        {
            MarkSuppressed(hwndForeground);   // HIDE 보다 먼저 — MarkSuppressed 주석 참조
            User32.PostMessageW(state.HwndMain, AppMessages.WM_HIDE_INDICATOR,
                IntPtr.Zero, IntPtr.Zero);
            // lastHwndForeground 미갱신 → 다음 틱에서 foreground 변경 감지 → 새 앱에 배지 표시
            state.LastHwndFocus = hwndFocus;
            state.LastSystemInputFrame = default;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 시스템 입력 프로세스(시작 메뉴 ↔ 검색 창)는 하나의 HWND를 모드별로 재사용하면서
    /// rect만 바꾸기 때문에 hwnd 비교만으로는 전환을 감지할 수 없다. 같은 hwnd라도
    /// 시각적 프레임이 달라졌다면 포그라운드 변경으로 취급해 위치를 갱신한다.
    /// </summary>
    private static void TrackSystemInputFrame(ref DetectionState state, IntPtr hwndForeground,
        ref bool foregroundChanged)
    {
        if (!DefaultConfig.IsSystemInputProcess(state.LastForegroundProcessName)
            || !Dwmapi.TryGetVisibleFrame(hwndForeground, out RECT currentFrame))
            return;

        // 프레임이 같아도 **실제로 보이는 왼쪽 끝**이 달라지면 위치를 다시 잡는다 (2026-12-10). 배지의 가로 위치는 그 값으로
        // 정해지는데(Overlay.GetDefaultPosition), 시작 메뉴는 열리는 순간 창 전체가 잡혀 첫 계산이 프레임 기준(미확정)으로
        // 나온다(실측) — 패널 모양이 잡히는 틱에 다시 알려야 배지가 제자리로 간다. 포인터 판정 수십 회라 매 틱 불러도 가볍다.
        // 가로선 중간에 다른 창(시작 메뉴의 오른쪽 클릭 메뉴 등)이 떠도 값은 같다 — SystemInputPanelProbe 가 "가장 왼쪽에서
        // 잡히는 곳" 을 본다(릴리즈 리뷰 5회차). 예외는 그 클래스 주석의 「한계」(가림이 패널 왼쪽 끝 근처에서 시작하는 경우).
        int visibleLeft = SystemInputPanelProbe.ResolveVisibleLeft(currentFrame);
        if (SystemInputAnchorChanged(currentFrame, visibleLeft,
                state.LastSystemInputFrame, state.LastSystemInputVisibleLeft))
        {
            foregroundChanged = true;
            state.LastSystemInputFrame = currentFrame;
            state.LastSystemInputVisibleLeft = visibleLeft;
        }
    }

    /// <summary>
    /// 창 기준 모드: 포그라운드 창 rect 변화 감지 → 이동 중 배지 숨김, 안정화 시 재표시.
    /// 시스템 입력 프로세스는 전용 블록에서 처리하므로 제외.
    /// appConfig 로 틱 스냅샷 일관성 유지 — 같은 틱 안에서 _config 가 교체돼도 경계 조건 안전.
    /// </summary>
    private static void TrackWindowMove(DetectionHost host, ref DetectionState state, IntPtr hwndForeground,
        AppConfig appConfig, ref bool foregroundChanged)
    {
        // 창 기준 모드가 아니면 이동 추적은 무의미하다. 그러나 **래치는 반드시 풀고 나가야 한다** —
        // 배지를 숨긴 뒤 복구 전에 position_mode 가 window→fixed 로 바뀌면, 복구 경로(아래 else if)가
        // 이 가드 뒤에 있어 영영 실행되지 않고 WindowMoving 이 true 로 굳는다. 그 틱들에서
        // foregroundChanged 는 false(같은 hwnd·미필터)라 EmitStateChanges 도 아무것도 post 하지 않고,
        // 메인 쪽 자기치유도 막힌다 — RefreshVisibleIndicator 는 _indicatorVisible 이 false 라 no-op.
        // 결과적으로 사용자가 창을 바꾸거나 한/영을 토글할 때까지 배지가 숨겨진 채 남는다
        // (bug-hunt 2026-08-02 확정 #18).
        //
        // 나머지 가드 조건은 영구적이지 않다 — 시스템 입력 프로세스·foregroundChanged·프레임 조회
        // 실패는 모두 다음 틱에 정상 경로로 돌아와 래치를 푼다. 모드 전환만 복구 경로 자체를 없앤다.
        if (appConfig.PositionMode != PositionMode.Window)
        {
            if (state.WindowMoving)
            {
                state.WindowMoving = false;
                foregroundChanged = true;
            }
            // 이 모드에서는 기준 프레임을 갱신하지 않는다 — 그동안 창을 옮긴 뒤 창 기준으로 바뀌면(트레이 「위치 모드」·리로드·
            // 제목 매칭 프로필) 낡은 기준과 비교해 가만히 있는 창을 '이동'으로 보고 배지를 한 번 껐다 켰다 (bug-hunt 2026-12-10).
            state.WindowFrameStale = true;
            return;
        }

        if (DefaultConfig.IsSystemInputProcess(state.LastForegroundProcessName)
            || !Dwmapi.TryGetVisibleFrame(hwndForeground, out RECT windowFrame))
            return;

        // 포그라운드 변경 틱(필터 해제 포함)은 위치를 새로 잡는 틱이라 이동을 판정하지 않는다 — 대신 기준을 지금 프레임으로 다시
        // 심는다. 같은 창의 필터 해제(제목 표시줄 메뉴의 「최대화」 등)는 UpdateForegroundProcessCache 가 기준을 다시 잡지 않아,
        // 다음 틱이 필터 전 기준과 비교해 거짓 이동으로 봤다 (bug-hunt 2026-12-10). 창 기준 모드로 막 돌아온 틱도 같다.
        if (foregroundChanged || state.WindowFrameStale)
        {
            state.LastWindowFrame = windowFrame;
            state.WindowFrameStale = false;
            return;
        }

        bool rectChanged = !RectsEqual(windowFrame, state.LastWindowFrame);

        if (rectChanged)
        {
            // **레벨 트리거다** — 보이는 동안 매 이동 틱 HIDE 를 보낸다 (bug-hunt 2026-12-10, 필터·모달 경로와 같은 규칙). 이동 1회에
            // 한 번만 보내던 래치(3차 J)는 이동 도중 다른 경로(포커스 변경·리로드의 강제 표시)가 배지를 다시 띄우면 이동이 끝날 때까지
            // 다시 숨기지 않아, 배지가 창을 따라가지 않고 중간 좌표에 박혔다. 레벨 트리거는 3차 J 의 원래 문제(배지가 막 올라오는
            // 찰나라 IsIndicatorVisible 이 아직 false 인 틱)도 다음 틱이 그대로 만회한다. 판정은 HIDE 보다 먼저 게시한다.
            MarkSuppressed(hwndForeground);
            if (host.IsIndicatorVisible())
            {
                User32.PostMessageW(state.HwndMain, AppMessages.WM_HIDE_INDICATOR,
                    IntPtr.Zero, IntPtr.Zero);
            }
            state.WindowMoving = true;
            state.LastWindowFrame = windowFrame;
        }
        else if (state.WindowMoving)
        {
            // 창 이동 멈춤 → 새 위치에서 배지 재표시
            state.WindowMoving = false;
            foregroundChanged = true;
        }
    }

    /// <summary>
    /// 포그라운드/IME/포커스 변경을 메인 스레드로 PostMessage.
    /// </summary>
    private static void EmitStateChanges(DetectionHost host, ref DetectionState state, IntPtr hwndForeground,
        IntPtr hwndFocus, uint threadId, AppConfig appConfig, bool foregroundChanged)
    {
        // 3. 포그라운드 변경 시 위치 갱신
        if (foregroundChanged)
        {
            User32.PostMessageW(state.HwndMain, AppMessages.WM_POSITION_UPDATED,
                hwndForeground, IntPtr.Zero);
            state.LastHwndForeground = hwndForeground;
        }

        // 4. IME 상태 감지 — 샘플 시각은 조회 **시작** 시점이다. 대상 앱이 응답한 값은 그 뒤 어느 순간의 상태이므로, 같은 구간에
        //    WinEvent 훅이 더 늦게 찍은 샘플이 있으면 메인이 이쪽을 낡은 값으로 버린다 (AppMessages.WM_IME_STATE_CHANGED 참조).
        long sampleStamp = Stopwatch.GetTimestamp();
        ImeState currentIme = ImeStatus.Detect(hwndFocus, threadId, appConfig.DetectionMethod);
        if (currentIme != state.LastImeState || foregroundChanged)
        {
            state.LastImeState = currentIme;
            User32.PostMessageW(state.HwndMain, AppMessages.WM_IME_STATE_CHANGED,
                (IntPtr)(int)currentIme, (IntPtr)sampleStamp);
        }

        // 5. 포커스 변경 감지
        if (hwndFocus != state.LastHwndFocus || foregroundChanged)
        {
            state.LastHwndFocus = hwndFocus;
            User32.PostMessageW(state.HwndMain, AppMessages.WM_FOCUS_CHANGED,
                hwndFocus, IntPtr.Zero);
        }
    }
}
