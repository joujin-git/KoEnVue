using System.Reflection;
using KoEnVue.App.Models;
using KoEnVue.App.UI;
using KoEnVue.Core.Animation;
using KoEnVue.Core.Native;
using KoEnVue.Core.Windowing;
using Xunit;

namespace KoEnVue.Tests.Unit;

/// <summary>
/// bug-hunt 2026-12-10 (8라운드, 확정 68건 → 약 20묶음) 중 단위로 재현 가능한 것들. 각 테스트는 수정 전 코드에서 실패하는
/// 조건(음성 대조)을 만든다. 메시지 루프·다른 스레드·실제 포그라운드가 필요한 묶음(숨김 판정 게시 순서, 창 이동 숨김의 레벨
/// 트리거, 메뉴 루프 안 SW_SHOW 활성화 등)은 코드 리뷰·실측 기록으로 갈음했다 — docs/implementation-notes.md 참조.
/// </summary>
public class BugHunt20261210AnimatorTests
{
    private static readonly nuint FadeId = 1;
    private static readonly nuint HoldId = 2;
    private static readonly nuint HighlightId = 3;
    private static readonly nuint TopmostId = 4;
    private static readonly nuint SlideId = 5;

    [Fact]
    public void 애니메이션이_꺼져_있으면_표시_시간_만료는_즉시_숨긴다()
    {
        // 수정 전: on_event 분기만 AnimationEnabled 를 보지 않아 fade_out_ms 페이드를 시작했다 — onHide 가 불리지 않고
        // 보이는 단계에 남았다.
        bool hidden = false;
        var animator = Make(MakeConfig(), onHide: () => hidden = true);

        animator.TriggerShow(0, 0, 100, 100, highlightTrigger: false);   // Hidden → Holding (즉시)
        animator.OnWmTimer(HoldId);                                       // 표시 시간 만료

        Assert.True(hidden);
        Assert.False(animator.IsVisiblePhase);
    }

    [Fact]
    public void 페이드아웃_도중_애니메이션이_꺼지면_다시_표시는_즉시_목표_투명도다()
    {
        var alphas = new List<byte>();
        AnimationConfig cfg = MakeConfig() with { AnimationEnabled = true, FadeInMs = 1, FadeOutMs = 1000 };
        var animator = Make(cfg, onAlphaChange: alphas.Add);

        animator.TriggerShow(0, 0, 100, 100, highlightTrigger: false);   // Hidden → FadingIn
        Thread.Sleep(5);
        animator.OnWmTimer(FadeId);                                       // → Holding
        animator.OnWmTimer(HoldId);                                       // → FadingOut (1000ms)
        Thread.Sleep(60);
        animator.OnWmTimer(FadeId);                                       // 조금 내려간 프레임
        byte target = (byte)(cfg.Opacity * byte.MaxValue);
        Assert.True(alphas[^1] < target, $"precondition: fading out (alpha {alphas[^1]})");

        animator.UpdateConfig(cfg with { AnimationEnabled = false });     // 트레이 「애니메이션 사용」 해제
        animator.TriggerShow(100, 100, 100, 100, highlightTrigger: false);

        // 수정 전: BeginFadeIn 만 해 투명도가 내려간 값에 머물고 페이드인이 이어졌다.
        Assert.Equal(target, alphas[^1]);
        Assert.True(animator.IsVisiblePhase);
    }

    [Fact]
    public void 즉시_숨김_뒤_애니메이션을_켠_첫_표시는_투명도_0_부터_올린다()
    {
        var alphas = new List<byte>();
        AnimationConfig off = MakeConfig();
        var animator = Make(off, onAlphaChange: alphas.Add);

        animator.TriggerShow(0, 0, 100, 100, highlightTrigger: false);   // 즉시 표시 (목표 투명도)
        animator.TriggerHide(forceHidden: true);                          // 즉시 숨김 — 알파는 내리지 않고 창만 숨긴다
        animator.UpdateConfig(off with { AnimationEnabled = true });
        alphas.Clear();

        animator.TriggerShow(0, 0, 100, 100, highlightTrigger: false);   // Hidden → FadingIn

        // 수정 전: 알파 블리트 없이 페이드만 시작해, 파사드가 창을 보이는 순간 엔진에 남은 옛 투명도로 한 프레임 번쩍였다.
        Assert.NotEmpty(alphas);
        Assert.Equal(0, alphas[0]);
    }

    private static OverlayAnimator Make(AnimationConfig cfg,
        Action<byte>? onAlphaChange = null,
        Action? onHide = null)
    {
        var ids = new AnimationTimerIds(FadeId, HoldId, HighlightId, TopmostId, SlideId);
        return new OverlayAnimator(
            IntPtr.Zero, ids, cfg,
            onAlphaChange: onAlphaChange ?? (_ => { }),
            onPositionOffset: (_, _) => { },
            onTrackPosition: (_, _) => { },
            onScaledSize: (_, _, _, _, _) => { },
            onHide: onHide ?? (() => { }),
            onForceTopmost: () => { },
            getBaseSize: () => (40, 40));
    }

    private static AnimationConfig MakeConfig() => new(
        AnimationEnabled: false,
        AlwaysMode: false,
        FadeInMs: 150,
        FadeOutMs: 150,
        AlwaysIdleTimeoutMs: 1000,
        EventDisplayDurationMs: 1000,
        Opacity: 0.9,
        IdleOpacity: 0.5,
        ActiveOpacity: 0.9,
        ChangeHighlight: false,
        HighlightScale: 1.3,
        HighlightDurationMs: 300,
        SlideAnimation: false,
        SlideSpeedMs: 100,
        ForceTopmostIntervalMs: 0,
        AnimationFrameMs: 16,
        DimOpacityFactor: 0.5);
}

/// <summary>배지 엔진 — 드래그 중 중첩 처리기가 블리트 없이 바꾼 크기는 드롭 좌표 환산에 쓰지 않는다.</summary>
public class BugHunt20261210EngineTests
{
    private static OverlayStyle Style(int labelWidth, int labelHeight) => new(
        FontFamily: "Segoe UI", FontSizeLogicalPx: 12, IsBold: true,
        LabelWidthLogicalPx: labelWidth, LabelHeightLogicalPx: labelHeight, BorderRadiusLogicalPx: 4,
        BorderWidthLogicalPx: 0, PaddingXLogicalPx: 4,
        BgHex: "#336699", FgHex: "#FFFFFF", BorderHex: "#000000",
        LabelText: "한", CapsLockOn: false, CapsLockHex: "#9333EA", CapsLockBorderWidthLogicalPx: 4,
        MeasureLabels: ["한", "En", "EN"]);

    private static (int w, int h) FillBackground(IntPtr hdc, OverlayStyle s, OverlayMetrics m) =>
        (m.ScaledWidth, m.ScaledHeight);

    [Fact]
    public void 드래그_중_블리트_없이_바뀐_크기는_드롭_좌표_환산에_쓰지_않는다()
    {
        // 화면 밖·숨은 레이어드 창 — UpdateLayeredWindow 는 숨은 창의 위치·크기도 바꾼다.
        IntPtr hwnd = User32.CreateWindowExW(
            Win32Constants.WS_EX_LAYERED | Win32Constants.WS_EX_TOOLWINDOW | Win32Constants.WS_EX_NOACTIVATE,
            "STATIC", "", Win32Constants.WS_POPUP, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        Assert.NotEqual(IntPtr.Zero, hwnd);
        try
        {
            using var engine = new LayeredOverlayBase(hwnd, FillBackground);
            engine.Show(100, 100);
            engine.Render(Style(40, 24));                       // 화면에 올린 배지
            Assert.True(User32.GetWindowRect(hwnd, out RECT shown));
            Assert.True(shown.Right > shown.Left, "precondition: blit sized the window");

            engine.BeginDrag(snapToWindows: false);
            // 드래그 중 sizemove 루프가 디스패치한 리로드·DPI 처리기 — 크기가 바뀌지만 드래그 가드로 블리트는 없다.
            engine.Show(100, 100);
            engine.Render(Style(80, 48));
            var (x, y, _) = engine.EndDrag();

            // 창은 그대로 처음 크기다 — 놓은 자리는 창의 왼쪽 위 그대로여야 한다. 수정 전: 엔진 캐시(새 크기)와 창 폭을 섞어
            // 그 차이의 절반만큼 왼쪽 위로 어긋난 좌표가 저장됐다.
            Assert.Equal(shown.Left, x);
            Assert.Equal(shown.Top, y);
        }
        finally
        {
            User32.DestroyWindow(hwnd);
        }
    }
}

/// <summary>트레이 메뉴 — 「기본 위치」 명령은 메뉴에 보였던 위치 모드를 다룬다.</summary>
[Collection(SettingsDialogStaticsCollection.Name)]
public class BugHunt20261210TrayTests
{
    private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;

    private static int MenuId(string name) =>
        (int)typeof(Tray).GetField(name, PrivateStatic)!.GetRawConstantValue()!;

    private static FieldInfo SnapshotField => typeof(Tray).GetField("_menuSnapshot", PrivateStatic)!;

    [Fact]
    public void 기본_위치_초기화는_메뉴에_보였던_모드의_값을_지운다()
    {
        var fixedDefault = new DefaultPositionConfig { DeltaX = 7 };
        var relativeDefault = new RelativePositionConfig { DeltaX = 9 };
        // 메뉴는 창 기준 모드로 그려졌다(초기화 항목이 창 기준 기본값으로 활성). 메뉴가 열린 사이 리로드로 고정 모드가 됐다.
        var shown = new AppConfig
        {
            PositionMode = PositionMode.Window,
            DefaultIndicatorPosition = fixedDefault,
            DefaultIndicatorPositionRelative = relativeDefault,
        };
        AppConfig current = shown with { PositionMode = PositionMode.Fixed };
        SnapshotField.SetValue(null, shown);

        AppConfig? committed = null;
        try
        {
            Tray.HandleMenuCommand(MenuId("IDM_DEFAULT_POS_RESET"), current, IntPtr.Zero, IntPtr.Zero,
                currentConfig: () => current, updateConfig: c => committed = c);
        }
        finally
        {
            SnapshotField.SetValue(null, null);
        }

        // 수정 전: 현재 모드(고정)로 정해 사용자가 보지 않은 고정 모드 기본 위치를 지웠다.
        Assert.NotNull(committed);
        Assert.Null(committed!.DefaultIndicatorPositionRelative);
        Assert.Equal(fixedDefault, committed.DefaultIndicatorPosition);
        Assert.Equal(PositionMode.Fixed, committed.PositionMode);   // 베이스는 현재 값
    }

    /// <summary>
    /// 배지를 숨기는 명령(「한/영 배지 표시」 체크 해제)은 적용 시점에도 되돌릴 경로(트레이 아이콘)를 다시 확인한다 (릴리즈 리뷰 2026-12-10 3회차). 메뉴를 그릴 때는
    /// 활성이었어도 메뉴가 열린 사이 리로드로 트레이가 꺼지면, 숨기는 순간 배지도 트레이도 없는 막다른 상태가 됐다.
    /// </summary>
    [Fact]
    public void 되돌릴_경로가_없으면_숨김_명령은_적용하지_않는다()
    {
        AppConfig? committed = null;
        void Run(AppConfig shown, AppConfig current, bool canUndo)
        {
            committed = null;
            SnapshotField.SetValue(null, shown);
            try
            {
                Tray.HandleMenuCommand(MenuId("IDM_USER_HIDDEN"), current, IntPtr.Zero, IntPtr.Zero,
                    currentConfig: () => current, updateConfig: c => committed = c, canUndoBadgeHide: () => canUndo);
            }
            finally
            {
                SnapshotField.SetValue(null, null);
            }
        }

        var visible = new AppConfig { UserHidden = false };
        var hidden = new AppConfig { UserHidden = true };

        Run(visible, visible, canUndo: false);   // 숨기는 방향 + 되돌릴 경로 없음 → 적용 안 함
        Assert.Null(committed);

        Run(visible, visible, canUndo: true);    // 경로가 있으면 적용
        Assert.True(committed!.UserHidden);

        Run(hidden, hidden, canUndo: false);     // 해제 방향은 막지 않는다
        Assert.False(committed!.UserHidden);
    }
}
