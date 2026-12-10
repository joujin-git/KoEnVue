using System.Diagnostics;
using KoEnVue.Core.Native;
using KoEnVue.Core.Windowing;

namespace KoEnVue.Core.Animation;

/// <summary>
/// WM_TIMER 기반 오버레이 애니메이션 상태 머신.
/// Hidden → FadingIn → Holding → FadingOut → Idle 순환.
///
/// <para>
/// 이즈-아웃 큐빅 <c>1-(1-t)^3</c> 보간, 슬라이드 보간, 하이라이트 스케일, TOPMOST 재적용 타이머를
/// 모두 내부에 소유한다. Overlay의 public 표면(렌더, 위치, 알파, 크기, 숨김, TOPMOST 강제)은
/// 생성자 주입 콜백으로만 접근한다 — 엔진은 Overlay 타입을 모른다.
/// </para>
///
/// <para>
/// Stage 4-B 추출: 기존 App/UI/Animation.cs static 상태 머신에서 분리. IME 상태 enum과
/// 비한국어 IME 모드 enum은 엔진에 누출되지 않으며 Dim 여부는
/// <see cref="SetDimMode(bool)"/>로만 전달된다.
/// </para>
///
/// <para>
/// 모든 메서드는 메인 UI 스레드에서만 호출한다.
/// </para>
/// </summary>
public sealed class OverlayAnimator : IDisposable
{
    // ================================================================
    // 상태 모델
    // ================================================================

    private enum AnimPhase { Hidden, FadingIn, Holding, FadingOut, Idle }

    private AnimPhase _phase = AnimPhase.Hidden;
    private byte _currentAlpha;
    private byte _targetAlpha;

    // 페이드 보간
    private long _fadeStartTick;
    private byte _fadeStartAlpha;
    private byte _fadeEndAlpha;
    private int _fadeDurationMs;

    // Hold 타이머
    private int _holdDurationMs;

    // 강조 (HighlightScale → 1.0)
    private bool _highlightActive;

    /// <summary>강조 팝 진행 중인지 — 진행 중이면 블리트는 강조 프레임(확대 크기)이 맡는다.</summary>
    public bool IsHighlightActive => _highlightActive;

    /// <summary>슬라이드 진행 중인지 — 진행 중이면 위치 블리트는 슬라이드 프레임이 맡는다.</summary>
    public bool IsSlideActive => _slideActive;

    /// <summary>(<paramref name="x"/>,<paramref name="y"/>) 로 가는 슬라이드가 진행 중인가 — <see cref="Refresh"/> 뒤에도 계속될 슬라이드.</summary>
    public bool IsSlidingTo(int x, int y) => _slideActive && _slideToX == x && _slideToY == y;
    private long _highlightStartTick;
    private double _highlightStartScale;

    // 강조 지속시간 — **시작 시점에 고정**한다(페이드·슬라이드와 같은 규칙). 매 프레임 설정 스냅샷에서 다시 읽으면, 팝
    // 도중 다른 per-app 프로필로 전환되거나 리로드로 값이 바뀔 때 같은 시작 시각에 새 길이가 적용돼 배율이 튀었다
    // (bug-hunt 2026-11-05).
    private int _highlightDurationMs;

    // 슬라이드 보간
    private bool _slideActive;
    private long _slideStartTick;
    private int _slideFromX, _slideFromY, _slideToX, _slideToY;
    private int _slideDurationMs;
    private int _slideCurX, _slideCurY;   // slide 현재 보간 위치 — highlight 합성 기준(경합 방지)

    // forceHidden 플래그 (FadingOut 완료 시 Hidden 강제)
    private bool _forceHidden;

    // 강조·슬라이드 진행 중에 바뀐 투명도를 트랙이 끝날 때 올려야 하는가 (<see cref="SetAlphaAfterTracks"/>).
    private bool _alphaBlitPending;

    // Dim 모드 (비한국어 IME Dim 판정은 파사드에서 수행 후 이 플래그로만 전달)
    private bool _dimmed;

    // ================================================================
    // 의존성 (생성자 주입)
    // ================================================================

    private readonly IntPtr _hwndTimer;
    private readonly AnimationTimerIds _timerIds;
    private AnimationConfig _config;

    private readonly Action<byte> _onAlphaChange;
    private readonly Action<int, int> _onPositionOffset;
    private readonly Action<int, int> _onTrackPosition;   // 합성 중 위치만 추적(blit 없이)
    private readonly Action<int, int, int, int, byte> _onScaledSize;
    private readonly Action _onHide;
    private readonly TopmostWatchdog _topmostWatchdog;
    private readonly Func<(int w, int h)> _getBaseSize;

    // GetLastPosition — 슬라이드/하이라이트 시점 기준 좌표. 엔진이 Show 후 직접 기억한다.
    private int _lastX;
    private int _lastY;

    // ================================================================
    // 생성자 / Dispose
    // ================================================================

    public OverlayAnimator(
        IntPtr hwndTimer,
        AnimationTimerIds timerIds,
        AnimationConfig initialConfig,
        Action<byte> onAlphaChange,
        Action<int, int> onPositionOffset,
        Action<int, int> onTrackPosition,
        Action<int, int, int, int, byte> onScaledSize,
        Action onHide,
        Action onForceTopmost,
        Func<(int w, int h)> getBaseSize)
    {
        _hwndTimer = hwndTimer;
        _timerIds = timerIds;
        _config = initialConfig;
        _onAlphaChange = onAlphaChange;
        _onPositionOffset = onPositionOffset;
        _onTrackPosition = onTrackPosition;
        _onScaledSize = onScaledSize;
        _onHide = onHide;
        _getBaseSize = getBaseSize;

        // TOPMOST 재적용은 단일 책임 워치독에 위임 (C5 — fade / hold / highlight / slide
        // 와 무관한 시간 기반 트랙이라 분리해도 회귀 위험 최소).
        _topmostWatchdog = new TopmostWatchdog(
            hwndTimer, timerIds.Topmost, initialConfig.ForceTopmostIntervalMs, onForceTopmost);
    }

    public void Dispose()
    {
        User32.KillTimer(_hwndTimer, _timerIds.Fade);
        User32.KillTimer(_hwndTimer, _timerIds.Hold);
        User32.KillTimer(_hwndTimer, _timerIds.Highlight);
        User32.KillTimer(_hwndTimer, _timerIds.Slide);
        _topmostWatchdog.Dispose();
    }

    // ================================================================
    // 설정 / Dim 모드 갱신
    // ================================================================

    /// <summary>
    /// 새 AnimationConfig 스냅샷 적용. <see cref="TriggerShow"/>/<see cref="TriggerHide"/> 진입 시
    /// 파사드가 매번 호출한다. record struct 값 동등성으로 변화 없으면 저비용 경로.
    /// ForceTopmostIntervalMs가 바뀌면 타이머를 재시작한다.
    /// </summary>
    public void UpdateConfig(AnimationConfig config)
    {
        if (_config == config) return;

        bool topmostChanged = _config.ForceTopmostIntervalMs != config.ForceTopmostIntervalMs;
        _config = config;

        if (topmostChanged)
            _topmostWatchdog.SetInterval(config.ForceTopmostIntervalMs);
    }

    /// <summary>
    /// Dim 모드 (투명도 50% 감소) 플래그 설정. 파사드가 "비한국어 IME + Dim 모드" 조합을
    /// 판정해 이 메서드로만 전달한다. 엔진은 IME 상태 enum과 비한국어 IME 모드 enum을 모른다.
    /// </summary>
    public void SetDimMode(bool dimmed)
    {
        _dimmed = dimmed;
    }

    // ================================================================
    // TriggerShow
    // ================================================================

    /// <summary>
    /// 새 위치/상태로 한/영 배지 표시. 파사드가 <c>Overlay.Show(x, y, state)</c>를 호출하기 전/후에
    /// 필요한 작업(prev 좌표 기록, 슬라이드 시작, 하이라이트, 알파 목표 전이)을 수행한다.
    ///
    /// prev 좌표는 파사드가 <c>Overlay.GetLastPosition()</c>으로 먼저 조회하여 넘겨준다.
    ///
    /// <para>
    /// 리턴값: <c>true</c> = 이번 호출이 Hidden 상태에서 전이되었음 (파사드가 초기 SW_SHOW 복원 필요).
    /// <c>false</c> = 이미 가시 상태에서의 갱신.
    /// </para>
    /// </summary>
    public bool TriggerShow(int prevX, int prevY, int newX, int newY, bool highlightTrigger)
    {
        bool wasHidden = _phase == AnimPhase.Hidden;

        // 이번 호출에서 강조(스케일 팝)가 시작될지 — 아래 각 분기의 highlight 시작 판정에 쓴다.
        // (slide 와는 합성되므로 보류 판정엔 쓰지 않는다 — TryStartSlide 참조.)
        bool willHighlight = highlightTrigger && _config.ChangeHighlight;

        // hold 타이머 duration 선택
        _holdDurationMs = _config.AlwaysMode
            ? _config.AlwaysIdleTimeoutMs
            : _config.EventDisplayDurationMs;

        // targetAlpha 계산 (_dimmed 반영)
        _targetAlpha = GetTargetAlpha(active: true);

        // 새 좌표 저장 (GetLastPosition 대체)
        _lastX = newX;
        _lastY = newY;

        if (_phase == AnimPhase.Holding || _phase == AnimPhase.FadingIn)
        {
            User32.KillTimer(_hwndTimer, _timerIds.Hold);
            User32.SetTimer(_hwndTimer, _timerIds.Hold,
                (uint)_holdDurationMs, IntPtr.Zero);

            TryStartSlide(prevX, prevY, newX, newY, willHighlight);

            if (willHighlight)
                StartHighlight();

            SnapToTargetAlpha();
        }
        else if (_phase == AnimPhase.Idle)
        {
            BeginFadeIn(_currentAlpha);

            TryStartSlide(prevX, prevY, newX, newY, willHighlight);

            if (willHighlight)
                StartHighlight();

            SnapToTargetAlpha();
        }
        else if (_phase == AnimPhase.FadingOut)
        {
            User32.KillTimer(_hwndTimer, _timerIds.Fade);
            _forceHidden = false; // TriggerHide(forceHidden)가 남긴 플래그 초기화
            BeginFadeIn(_currentAlpha);

            TryStartSlide(prevX, prevY, newX, newY, willHighlight);

            if (willHighlight)
                StartHighlight();

            // 페이드아웃 도중 애니메이션이 꺼졌으면(리로드·트레이 「애니메이션 사용」 해제) 페이드인도 하지 않는다 — 즉시 목표 투명도
            // (bug-hunt 2026-12-10). Holding 전이·Hold 타이머 재등록은 SnapToTargetAlpha 가 한다.
            if (!_config.AnimationEnabled)
                SnapToTargetAlpha();
        }
        else // Hidden
        {
            // 숨은 동안 남은 위치·크기 트랙이 있으면 지운다 — 새 좌표에 그린 배지를 옛 슬라이드가 끌고 가거나 강조 팝이 아닌
            // 표시가 확대 상태로 나타났다 (bug-hunt 2026-11-05). 정상 경로(TriggerHide·자연 페이드 완료)에서도 정리하지만
            // 이 분기는 상태 머신의 입구라 한 번 더 막는다.
            StopMotionTracks();

            if (_config.AnimationEnabled)
            {
                // 창에 투명도 0 을 먼저 올린다 — 애니메이션이 꺼진 상태의 즉시 숨김은 알파를 내리지 않고 창만 숨겨, 엔진에 남은
                // 마지막 투명도로 다시 보였다가(한 프레임 번쩍) 첫 페이드 틱에 거의 0 으로 떨어졌다 (bug-hunt 2026-12-10). 파사드는
                // 이 호출 뒤에 창을 보인다(Animation.TriggerShow 의 wasHidden 분기).
                _currentAlpha = 0;
                _onAlphaChange(0);
                BeginFadeIn(0);
            }
            else
            {
                _currentAlpha = _targetAlpha;
                _onAlphaChange(_targetAlpha);
                _phase = AnimPhase.Holding;
                User32.SetTimer(_hwndTimer, _timerIds.Hold,
                    (uint)_holdDurationMs, IntPtr.Zero);
            }

            if (willHighlight)
                StartHighlight();
        }

        return wasHidden;
    }

    /// <summary>
    /// 페이드인 시작: StartFade + _phase=FadingIn + Fade 타이머 등록을 원자적으로 묶은 헬퍼.
    /// 4-분기 TriggerShow 중 3 곳(Idle/FadingOut/Hidden-animated)에서 공유.
    /// </summary>
    private void BeginFadeIn(byte fromAlpha)
    {
        StartFade(fromAlpha, _targetAlpha, _config.FadeInMs);
        _phase = AnimPhase.FadingIn;
        User32.SetTimer(_hwndTimer, _timerIds.Fade, _config.AnimationFrameMs, IntPtr.Zero);
    }

    /// <summary>
    /// 현재 alpha 를 즉시 target 으로 스냅. Holding/FadingIn 재진입 시 + Idle 탈출 시 사용.
    /// FadingIn 중 호출 시 Fade 타이머를 KillTimer 하고 Holding 으로 전이 — 다음 Fade 틱이
    /// <c>_fadeStartAlpha=0</c> 부터 보간한 작은 값으로 alpha 를 되돌리는 race 차단.
    /// </summary>
    // dev-notes/2026-05-20-post-pr10-attempts-reverted.md 가설 E: 부팅 시 detection thread 가
    // WM_POSITION_UPDATED + WM_IME_STATE_CHANGED + WM_FOCUS_CHANGED 를 연달아 post → TriggerShow
    // 3 회 호출. 1번째에서 Hidden→FadingIn 진입 + Fade 타이머 등록 + StartFade(0, 244, 150ms).
    // 2번째 (FadingIn 재진입) 가 SnapToTargetAlpha 로 alpha 를 즉시 244 로 set 하지만 Fade 타이머는
    // 안 죽임 → 다음 Fade 틱이 _fadeStartAlpha=0 부터 보간한 작은 값 (예 15) 으로 alpha 를 되돌림
    // → 사용자는 "보였다가 사라짐" 으로 인식 (회귀 #2/#3).
    private void SnapToTargetAlpha()
    {
        if (_currentAlpha != _targetAlpha)
        {
            _currentAlpha = _targetAlpha;
            _onAlphaChange(_targetAlpha);
        }

        if (_phase == AnimPhase.FadingIn)
        {
            User32.KillTimer(_hwndTimer, _timerIds.Fade);
            _phase = AnimPhase.Holding;
            // Idle 분기에서 호출된 경우 Hold 타이머 미등록 — 여기서 보장.
            // Holding/FadingIn 분기는 이미 line 185-187 에서 재등록함 — 같은 ID 재호출은 replace.
            User32.SetTimer(_hwndTimer, _timerIds.Hold,
                (uint)_holdDurationMs, IntPtr.Zero);
        }
    }

    // ================================================================
    // TriggerHide
    // ================================================================

    public void TriggerHide(bool forceHidden)
    {
        // 이미 숨김/유휴 상태면 처리
        if (_phase == AnimPhase.Hidden) return;
        if (_phase == AnimPhase.Idle && !forceHidden) return;

        // 1. 모든 타이머 정리
        User32.KillTimer(_hwndTimer, _timerIds.Fade);
        User32.KillTimer(_hwndTimer, _timerIds.Hold);
        StopMotionTracks();

        // 2. 모드별 분기
        if (_config.AlwaysMode && !forceHidden)
        {
            // Always 모드: IdleOpacity로 페이드 (dim-idle)
            FadeToIdle();
        }
        else
        {
            // OnEvent 모드 또는 forceHidden
            if (_config.AnimationEnabled && _currentAlpha > 0)
            {
                _forceHidden = forceHidden;
                StartFade(_currentAlpha, 0, _config.FadeOutMs);
                _phase = AnimPhase.FadingOut;
                User32.SetTimer(_hwndTimer, _timerIds.Fade, _config.AnimationFrameMs, IntPtr.Zero);
            }
            else
            {
                _onHide();
                _phase = AnimPhase.Hidden;
                _currentAlpha = 0;
            }
        }
    }

    // ================================================================
    // Refresh — 표시 이벤트가 아닌 제자리 갱신
    // ================================================================

    /// <summary>표시 단계(페이드인·유지·페이드아웃·유휴) 중인가 — Hidden 이 아니면 true.</summary>
    public bool IsVisiblePhase => _phase != AnimPhase.Hidden;

    /// <summary>
    /// 보이는 배지를 새 설정·좌표로 <b>제자리에서</b> 갱신한다 — 파사드가 새 스타일로 이미 그린 뒤 부른다. 단계와 타이머를
    /// 되돌리지 않는다는 점이 <see cref="TriggerShow"/> 와 다르다 (bug-hunt 2026-11-05).
    ///
    /// <para>
    /// 리로드·시스템 색 변경·디스플레이 변경 같은 <b>사용자 이벤트가 아닌</b> 갱신이 TriggerShow 를 재사용하면, 자연 페이드아웃
    /// 중인 배지가 되살아나 표시 시간이 다시 흐르고 Always 모드의 흐려진 배지가 밝아졌다. 여기서는 투명도 목표만 새 설정에
    /// 맞춘다 — 유지 중이면 활성 투명도, 유휴면 유휴 투명도. 진행 중인 페이드는 끝을 맺게 둔다.
    /// </para>
    /// </summary>
    public void Refresh(int newX, int newY)
    {
        if (_phase == AnimPhase.Hidden) return;

        // 위치가 바뀌었으면(디스플레이·작업 영역 변경 등) 옛 목적지로 가던 슬라이드를 끊는다. 강조는 새 중심에서 이어진다.
        if (_slideActive && (newX != _slideToX || newY != _slideToY))
            StopSlide();
        _lastX = newX;
        _lastY = newY;

        // 다음 유지 구간부터 새 설정의 길이를 쓴다 (진행 중인 Hold 타이머는 그대로).
        _holdDurationMs = _config.AlwaysMode ? _config.AlwaysIdleTimeoutMs : _config.EventDisplayDurationMs;

        if (_phase == AnimPhase.Holding)
        {
            _targetAlpha = GetTargetAlpha(active: true);
            if (_currentAlpha != _targetAlpha)
                SetAlphaAfterTracks(_targetAlpha);
        }
        else if (_phase == AnimPhase.FadingIn)
        {
            // 진행 중인 페이드인이 새 활성 투명도에서 끝나게 한다.
            _targetAlpha = GetTargetAlpha(active: true);
            _fadeEndAlpha = _targetAlpha;
        }
        else if (_phase == AnimPhase.FadingOut && !_forceHidden)
        {
            // 스스로 사라지거나 흐려지는 중 — 새 설정의 종착점으로 다시 겨눈다. on_event→always 로 바뀌었는데 0 을 향해 가던
            // 페이드를 그대로 두면, 완료 분기가 Always 를 보고 Idle 로 전이하면서 투명도 0 인 채 "보이는 단계" 에 갇혔다
            // (리뷰 2026-11-05). 반대로 always→on_event 면 유휴 투명도가 아니라 0 까지 내려가 숨는다. idle_opacity 변경도 반영.
            // 강제 숨김(HideOverlay)의 페이드는 그대로 끝까지 간다.
            byte end = _config.AlwaysMode ? GetTargetAlpha(active: false) : (byte)0;
            if (end != _fadeEndAlpha)
                StartFade(_currentAlpha, end, _config.FadeOutMs);
        }
        else if (_phase == AnimPhase.Idle)
        {
            if (_config.AlwaysMode)
            {
                byte idleAlpha = GetTargetAlpha(active: false);
                if (_currentAlpha != idleAlpha)
                    SetAlphaAfterTracks(idleAlpha);
            }
            else
            {
                // always → on_event 로 바뀌었다 — 유휴 상태는 더는 의미가 없으니 이벤트 표시가 끝난 것처럼 사라진다.
                BeginFadeOutToHidden();
            }
        }
    }

    /// <summary>
    /// 진행 중인 위치·크기 트랙(슬라이드·강조 팝)을 끝내고 기준 좌표를 <paramref name="x"/>,<paramref name="y"/> 로 맞춘다.
    /// 배지 드래그의 시작과 끝에서 부른다 (bug-hunt 2026-11-05). sizemove 모달 루프 동안에도 두 트랙의 타이머는 돌고 블리트만
    /// 막혀 있어서, 놓은 직후 남은 프레임이 드래그 전 좌표로 블리트해 배지가 놓은 자리에서 옛 자리로 튀었다(설정에는 놓은
    /// 자리가 저장된 채). 강조로 확대된 크기의 복원은 호출자가 이어서 그리는 기본 크기 Show 가 맡는다.
    /// </summary>
    public void CancelMotion(int x, int y)
    {
        StopMotionTracks();
        _lastX = x;
        _lastY = y;
        FlushPendingAlpha();
    }

    /// <summary>
    /// 투명도를 바꾼다 — 강조·슬라이드가 진행 중이면 블리트는 트랙이 끝날 때로 미룬다(<see cref="FlushPendingAlpha"/>). 알파 블리트는
    /// 엔진의 기본 크기·기준 좌표로 올라가므로, 트랙 도중에 올리면 팝 중 한 프레임 줄거나 슬라이드 중 기준 좌표로 튄다(릴리즈 리뷰
    /// 2회차 2026-11-05). 강조 프레임은 <see cref="_currentAlpha"/> 를 직접 쓰므로 그사이에도 새 투명도로 그린다.
    /// </summary>
    private void SetAlphaAfterTracks(byte alpha)
    {
        _currentAlpha = alpha;
        if (_highlightActive || _slideActive)
        {
            _alphaBlitPending = true;
            return;
        }
        _onAlphaChange(alpha);
    }

    /// <summary>트랙이 모두 끝났으면 미뤄 둔 투명도를 올린다.</summary>
    private void FlushPendingAlpha()
    {
        if (!_alphaBlitPending || _highlightActive || _slideActive) return;
        _alphaBlitPending = false;
        if (_phase != AnimPhase.Hidden)
            _onAlphaChange(_currentAlpha);
    }

    // ================================================================
    // TriggerHighlight (외부에서 강조만 발생시킬 때)
    // ================================================================

    public void TriggerHighlight()
    {
        if (_config.ChangeHighlight)
            StartHighlight();
    }

    // ================================================================
    // WM_TIMER 진입
    // ================================================================

    public void OnWmTimer(nuint timerId)
    {
        if (_topmostWatchdog.TryHandleTimer(timerId))
            return;

        if (timerId == _timerIds.Fade)
            HandleFadeTimer();
        else if (timerId == _timerIds.Hold)
            HandleHoldTimer();
        else if (timerId == _timerIds.Highlight)
            HandleHighlightTimer();
        else if (timerId == _timerIds.Slide)
            HandleSlideTimer();
    }

    // ================================================================
    // 타이머 핸들러
    // ================================================================

    private void HandleFadeTimer()
    {
        double elapsed = GetElapsedMs(_fadeStartTick);
        double ratio = _fadeDurationMs > 0 ? Math.Clamp(elapsed / _fadeDurationMs, 0.0, 1.0) : 1.0;

        byte alpha = (byte)(_fadeStartAlpha + (_fadeEndAlpha - _fadeStartAlpha) * ratio);
        _currentAlpha = alpha;
        _onAlphaChange(alpha);

        if (ratio >= 1.0)
        {
            User32.KillTimer(_hwndTimer, _timerIds.Fade);

            if (_phase == AnimPhase.FadingIn)
            {
                _currentAlpha = _fadeEndAlpha;
                _phase = AnimPhase.Holding;
                User32.SetTimer(_hwndTimer, _timerIds.Hold,
                    (uint)_holdDurationMs, IntPtr.Zero);
            }
            else if (_phase == AnimPhase.FadingOut)
            {
                if (_forceHidden || !_config.AlwaysMode)
                {
                    // OnEvent 모드 또는 forceHidden → 완전 숨김. 위치·크기 트랙도 함께 끝낸다 — 슬라이드가 표시 시간보다 길면
                    // (slide_speed_ms 2000 > 표시 500 + 페이드 0 같은 허용 조합) 숨은 창에 계속 블리트하며 엔진 좌표를 옛
                    // 목적지 쪽으로 덮었다 (bug-hunt 2026-11-05).
                    StopMotionTracks();
                    _onHide();
                    _phase = AnimPhase.Hidden;
                    _currentAlpha = 0;
                    _forceHidden = false;
                }
                else
                {
                    // Always 모드 → Idle
                    _currentAlpha = _fadeEndAlpha;
                    _phase = AnimPhase.Idle;
                }
            }
        }
    }

    private void HandleHoldTimer()
    {
        User32.KillTimer(_hwndTimer, _timerIds.Hold);

        if (_config.AlwaysMode)
        {
            // Always 모드: ActiveOpacity → IdleOpacity 페이드 (dim-idle)
            FadeToIdle();
            return;
        }

        // OnEvent 모드: 페이드아웃 → Hidden. 애니메이션이 꺼져 있으면 즉시 — 종전엔 이 분기만 AnimationEnabled 를 보지 않아
        // animation_enabled=false(「즉시 표시/숨김」) 여도 on_event 배지가 표시 시간이 끝날 때마다 fade_out_ms 동안 페이드했다
        // (bug-hunt 2026-12-10). TriggerHide·FadeToIdle 와 같은 규칙(켜져 있으면 페이드, 아니면 즉시)이며, 0 으로 가는 숨김은
        // Refresh 의 Idle 분기와 같은 BeginFadeOutToHidden 헬퍼를 쓴다.
        BeginFadeOutToHidden();
    }

    private void HandleHighlightTimer()
    {
        if (!_highlightActive) return;

        double elapsed = GetElapsedMs(_highlightStartTick);
        double ratio = _highlightDurationMs > 0
            ? Math.Clamp(elapsed / _highlightDurationMs, 0.0, 1.0) : 1.0;

        double scale = _highlightStartScale + (1.0 - _highlightStartScale) * ratio;

        var (baseW, baseH) = _getBaseSize();

        int newW = (int)Math.Round(baseW * scale);
        int newH = (int)Math.Round(baseH * scale);
        // 합성: slide 진행 중이면 slide 현재 보간 위치를 중심으로, 아니면 목적지(_lastX)를 중심으로
        // 확대한다. slide 가 따로 blit 하지 않고 highlight 가 위치+크기를 한 번에 그려 경합을 없앤다.
        int centerX = _slideActive ? _slideCurX : _lastX;
        int centerY = _slideActive ? _slideCurY : _lastY;
        int newX = centerX - (newW - baseW) / 2;
        int newY = centerY - (newH - baseH) / 2;

        _onScaledSize(newX, newY, newW, newH, _currentAlpha);

        if (ratio >= 1.0)
        {
            User32.KillTimer(_hwndTimer, _timerIds.Highlight);
            _highlightActive = false;

            // 원래 크기 복원 — slide 가 아직 진행 중이면 그 현재 위치, 아니면 목적지 기준.
            int restoreX = _slideActive ? _slideCurX : _lastX;
            int restoreY = _slideActive ? _slideCurY : _lastY;
            _onScaledSize(restoreX, restoreY, baseW, baseH, _currentAlpha);
            // 복원 프레임이 현재 투명도로 그렸다 — 슬라이드가 남아 있지 않으면 미룬 블리트도 끝난 셈이다.
            if (!_slideActive)
                _alphaBlitPending = false;
        }
    }

    private void HandleSlideTimer()
    {
        if (!_slideActive) return;

        double elapsed = GetElapsedMs(_slideStartTick);
        double t = _slideDurationMs > 0 ? Math.Clamp(elapsed / _slideDurationMs, 0.0, 1.0) : 1.0;

        // ease-out cubic: 1 - (1-t)^3
        double eased = 1.0 - (1.0 - t) * (1.0 - t) * (1.0 - t);

        int x = _slideFromX + (int)Math.Round((_slideToX - _slideFromX) * eased);
        int y = _slideFromY + (int)Math.Round((_slideToY - _slideFromY) * eased);

        _slideCurX = x;
        _slideCurY = y;
        // 합성: highlight 진행 중이면 위치만 추적(_lastX/Y 동기화, blit 은 highlight 가 합성 수행)하고,
        // highlight 가 없으면 slide 가 직접 위치 blit. 추적 덕에 페이드/Hold 가 옛 출발 위치가 아닌
        // 현재 slide 위치를 기준으로 동작한다(모니터 간 이동 시 출발점에서 사라지던 버그 방지).
        if (_highlightActive)
            _onTrackPosition(x, y);
        else
            _onPositionOffset(x, y);

        if (t >= 1.0)
        {
            User32.KillTimer(_hwndTimer, _timerIds.Slide);
            _slideActive = false;
            _slideCurX = _slideToX;
            _slideCurY = _slideToY;
            // 최종 위치 — highlight 진행 중이면 위치만 추적(highlight 가 마지막 프레임을 그림).
            if (_highlightActive)
                _onTrackPosition(_slideToX, _slideToY);
            else
                _onPositionOffset(_slideToX, _slideToY);
            FlushPendingAlpha();
        }
    }

    // ================================================================
    // 내부 헬퍼
    // ================================================================

    /// <summary>
    /// Always 모드 dim-idle 전이: 현재 alpha → IdleOpacity 페이드.
    /// 애니메이션 비활성이거나 alpha가 이미 일치하면 즉시 전이.
    /// FadingOut 완료 핸들러의 Always 분기가 Idle로 최종 전이한다.
    /// </summary>
    private void FadeToIdle()
    {
        byte idleAlpha = GetTargetAlpha(active: false);
        if (_currentAlpha != idleAlpha && _config.AnimationEnabled)
        {
            StartFade(_currentAlpha, idleAlpha, _config.FadeOutMs);
            _phase = AnimPhase.FadingOut;
            User32.SetTimer(_hwndTimer, _timerIds.Fade, _config.AnimationFrameMs, IntPtr.Zero);
        }
        else
        {
            if (_currentAlpha != idleAlpha)
            {
                _currentAlpha = idleAlpha;
                _onAlphaChange(idleAlpha);
            }
            _phase = AnimPhase.Idle;
        }
    }

    private byte GetTargetAlpha(bool active)
    {
        double raw;

        if (_config.AlwaysMode)
            raw = active ? _config.ActiveOpacity : _config.IdleOpacity;
        else
            raw = _config.Opacity;

        // Dim 모드 (파사드가 SetDimMode로 주입)
        if (_dimmed)
            raw *= _config.DimOpacityFactor;

        return (byte)(raw * byte.MaxValue);
    }

    /// <summary>
    /// 진행 중인 슬라이드를 끝낸다 (위치는 마지막 프레임 그대로). 트랙이 모두 끝났으면 미뤄 둔 투명도를 올린다 — 새 슬라이드 없이
    /// 끊기는 경로(다른 모니터로의 표시 등)가 이것을 빠뜨려 배지가 표시 시간 내내 옛 투명도로 남았다(릴리즈 리뷰 3회차 2026-11-05).
    /// </summary>
    private void StopSlide()
    {
        if (!_slideActive) return;
        User32.KillTimer(_hwndTimer, _timerIds.Slide);
        _slideActive = false;
        FlushPendingAlpha();
    }

    /// <summary>슬라이드·강조 팝 두 트랙을 모두 끝낸다 — 타이머와 활성 플래그를 함께 내리고, 미뤄 둔 투명도를 올린다.</summary>
    private void StopMotionTracks()
    {
        User32.KillTimer(_hwndTimer, _timerIds.Highlight);
        _highlightActive = false;
        StopSlide();
        FlushPendingAlpha();
    }

    /// <summary>현재 투명도에서 0 으로 페이드한 뒤 Hidden (애니메이션이 꺼져 있으면 즉시).</summary>
    private void BeginFadeOutToHidden()
    {
        User32.KillTimer(_hwndTimer, _timerIds.Hold);
        if (_config.AnimationEnabled && _currentAlpha > 0)
        {
            StartFade(_currentAlpha, 0, _config.FadeOutMs);
            _phase = AnimPhase.FadingOut;
            User32.SetTimer(_hwndTimer, _timerIds.Fade, _config.AnimationFrameMs, IntPtr.Zero);
        }
        else
        {
            StopMotionTracks();
            _onHide();
            _phase = AnimPhase.Hidden;
            _currentAlpha = 0;
        }
    }

    private void StartFade(byte from, byte to, int durationMs)
    {
        _fadeStartAlpha = from;
        _fadeEndAlpha = to;
        _fadeDurationMs = durationMs;
        _fadeStartTick = Stopwatch.GetTimestamp();
    }

    private void StartHighlight()
    {
        _highlightActive = true;
        _highlightStartScale = _config.HighlightScale;
        _highlightDurationMs = _config.HighlightDurationMs;
        _highlightStartTick = Stopwatch.GetTimestamp();
        User32.SetTimer(_hwndTimer, _timerIds.Highlight, _config.AnimationFrameMs, IntPtr.Zero);
    }

    // Stopwatch 틱 → 밀리초 변환 계수.
    private const double MsPerSecond = 1000.0;

    private static double GetElapsedMs(long startTick)
    {
        long now = Stopwatch.GetTimestamp();
        return (now - startTick) * MsPerSecond / Stopwatch.Frequency;
    }

    /// <summary>
    /// prev → new 위치 차이가 있고 슬라이드가 켜져 있으며 같은 모니터면 prev로 즉시 복원 후 슬라이드
    /// 시작. DWM VSync 내 같은 메시지 핸들러에서 Show→UpdatePosition 연속 호출이므로
    /// 중간 위치는 화면에 표시되지 않는다.
    ///
    /// <para>
    /// ⑩ slide+highlight 합성: 두 트랙이 같은 레이어드 윈도우의 위치(slide)와 위치·크기(highlight
    /// stretch)를 16ms 간격으로 번갈아 set 하면 base↔확대 크기 진동 + 위치 점프가 생긴다
    /// (last-writer-wins). 이를 보류 대신 합성으로 해소한다 — slide 진행 중엔 slide 가 위치만 추적
    /// (<see cref="_slideCurX"/>, blit 없음)하고 강조가 그 위치를 중심으로 한 번만 확대 blit 한다
    /// (<c>HandleSlideTimer</c>/<c>HandleHighlightTimer</c> 의 <see cref="_slideActive"/> 분기). 따라서
    /// 여기선 슬라이드를 정상 시작하면 되고 보류·종료가 필요 없다 — <paramref name="willHighlight"/> 는
    /// 더 이상 slide 판정에 쓰지 않는다.
    /// </para>
    /// </summary>
    private void TryStartSlide(int prevX, int prevY, int newX, int newY, bool willHighlight)
    {
        // ⑩ slide+highlight 합성: 두 효과가 같은 레이어드 윈도우를 16ms 간격으로 서로 다른 좌표·크기로
        // 경합 blit 해 인디가 찢기며 사라지던 결함(blit 로그로 확정)을, slide 진행 중엔 slide 가 위치만
        // 추적(_slideCurX)하고 highlight 가 그 위치 기준으로 확대 blit(한 번만) 하도록 합성해 해소했다
        // (HandleSlideTimer/HandleHighlightTimer 의 _slideActive 분기). 따라서 여기선 slide 를 정상
        // 시작하면 되고 보류·종료가 필요 없다. willHighlight 는 더 이상 slide 판정에 쓰지 않는다.
        _ = willHighlight;

        if (_config.SlideAnimation && _config.SlideSpeedMs > 0
            && (prevX != newX || prevY != newY)
            && IsSameMonitor(prevX, prevY, newX, newY))
        {
            // 이전 위치로 즉시 복원 (같은 프레임 — DWM이 수집 전)
            _onPositionOffset(prevX, prevY);
            StartSlide(prevX, prevY, newX, newY, _config.SlideSpeedMs);
            return;
        }

        // 새 슬라이드를 시작하지 않으면 **진행 중인 옛 슬라이드를 끊는다** (bug-hunt 2026-11-05). 파사드가 이미 새 목적지에
        // 그려 두었는데 옛 슬라이드가 살아 있으면 다음 프레임이 배지를 옛 목적지로 끌고 갔다 — 다른 모니터의 앱으로 바꾼
        // 경우(모니터 간에는 슬라이드하지 않는다) 배지가 표시 시간 내내 원래 모니터에 남았고, 배율이 다른 모니터면 프레임마다
        // DPI 변경이 중첩돼 두 모니터를 오가며 깜빡였다.
        StopSlide();
    }

    /// <summary>
    /// prev/new 두 좌표가 같은 모니터에 속하는지. 모니터 간 slide 는 DPI/확대비율 전환(배지 크기
    /// 변동)이 복잡하고 경계를 넘는 애니가 어색해, 다른 모니터면 slide 를 생략하고 즉시 이동한다
    /// (파사드 Show 가 이미 목적지에 그려두고, 도착 모니터 DPI 로 크기도 정확하다).
    /// </summary>
    private static bool IsSameMonitor(int x1, int y1, int x2, int y2)
    {
        IntPtr m1 = User32.MonitorFromPoint(new POINT(x1, y1), Win32Constants.MONITOR_DEFAULTTONEAREST);
        IntPtr m2 = User32.MonitorFromPoint(new POINT(x2, y2), Win32Constants.MONITOR_DEFAULTTONEAREST);
        return m1 == m2;
    }

    private void StartSlide(int fromX, int fromY, int toX, int toY, int durationMs)
    {
        _slideActive = true;
        _slideCurX = fromX;
        _slideCurY = fromY;
        _slideFromX = fromX;
        _slideFromY = fromY;
        _slideToX = toX;
        _slideToY = toY;
        _slideDurationMs = durationMs;
        _slideStartTick = Stopwatch.GetTimestamp();
        User32.SetTimer(_hwndTimer, _timerIds.Slide, _config.AnimationFrameMs, IntPtr.Zero);
    }
}
