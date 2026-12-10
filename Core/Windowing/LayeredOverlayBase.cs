using System.Runtime.InteropServices;
using KoEnVue.Core.Dpi;
using KoEnVue.Core.Logging;
using KoEnVue.Core.Native;

namespace KoEnVue.Core.Windowing;

/// <summary>
/// GDI + UpdateLayeredWindow 기반 레이어드 오버레이 렌더 엔진.
/// <para>
/// 앱별 의존성(설정 레코드, 상태 enum)을 전혀 포함하지 않으며 파사드가 합성한
/// <see cref="OverlayStyle"/>만 받는다. 실제 GDI 그리기(RoundRect, DrawTextW 등)는
/// 생성자에 주입된 <c>renderToDib</c> 콜백이 담당하고, 엔진은 DIB/HFONT 리소스 생명주기,
/// 드래그 처리, 창 엣지 스냅, DPI 전환, premultiplied alpha 후처리, UpdateLayeredWindow
/// 호출을 책임진다.
/// </para>
/// <para>
/// 모든 메서드는 단일 스레드(메인 UI)에서만 호출되어야 한다. EnumWindows 콜백에서 사용하는
/// 스냅 후보 리스트와 overlay hwnd는 앱 당 하나의 엔진 인스턴스만 존재한다는 가정 하에
/// 정적 필드로 관리된다.
/// </para>
/// </summary>
internal sealed class LayeredOverlayBase : IDisposable
{
    // ================================================================
    // 상수
    // ================================================================

    // DPI 스케일 비교용 허용 오차. 부동소수 double 이므로 exact 비교 대신
    // |a-b| < tolerance 로 "사실상 같은 스케일" 을 판정한다.
    private const double DpiScaleTolerance = 0.001;

    // 폰트 포인트 크기 → 픽셀 변환 시 인치당 포인트 (MulDiv 분모). 1pt = 1/72 인치.
    private const int PointsPerInch = 72;

    // ================================================================
    // GDI 리소스 상태
    // ================================================================

    private readonly IntPtr _hwndOverlay;
    private readonly Func<IntPtr, OverlayStyle, OverlayMetrics, (int w, int h)> _renderToDib;

    private IntPtr _memDC;
    private SafeBitmapHandle? _currentBitmap;
    private SafeFontHandle? _currentFont;
    private IntPtr _ppvBits;

    // DPI 캐시
    private double _currentDpiScale = 1.0;
    private uint _currentDpiY = DpiHelper.BASE_DPI;

    // DIB 크기 캐시
    private int _currentWidth;
    private int _currentHeight;

    // 화면에 마지막으로 **실제로 블리트한** DIB 의 기본 크기 (강조 팝 확대 전). _currentWidth/Height 는 드래그 중 중첩 실행된
    // 처리기(리로드·DPI·표시)가 블리트 없이 바꾸거나 캐시 무효화·DIB 재생성 실패로 0 이 될 수 있어, 드롭 좌표를 환산하는
    // EndDrag 는 화면의 창과 짝이 맞는 이 값을 쓴다 (bug-hunt 2026-12-10).
    private int _blitBaseWidth;
    private int _blitBaseHeight;

    // 기본 크기 (DPI 미적용)
    private int _baseWidth;
    private int _baseHeight;

    // F-S01: 라벨 고정 너비
    private int _fixedLabelWidth;

    // 폰트 캐시 키
    private string _cachedFontFamily = "";
    private int _cachedFontSize;
    private bool _cachedFontIsBold;
    private double _cachedFontDpiScale;

    // 라벨 폭 계산 캐시 키 — (레이블 리스트 + 폰트 서명 + DPI + 패딩 + 최소폭) 이 불변이면
    // GetTextExtentPoint32W 호출을 생략한다. 각 EnsureResources 진입마다 같은 키로
    // 재진입하는 것이 일반적이므로 체감 이득은 크다.
    // 배열 reference equality 가 아닌 SequenceEqual 로 비교하여 파사드가 매번 새 배열을
    // 합성해도 캐시 히트가 정상 동작.
    private string[]? _cachedLabelMeasureKey;
    private int _cachedLabelPaddingLogicalPx = -1;
    private int _cachedLabelMinWidthLogicalPx = -1;
    private double _cachedLabelDpiScale;
    private string _cachedLabelFontFamily = "";
    private int _cachedLabelFontSize;
    private bool _cachedLabelFontIsBold;

    // CreateDIBSection 실패 시 sink Warning 을 한 번만 남기기 위한 래치.
    // 빠른 IME 토글/DPI 전환 시 매 호출마다 기록되면 로그 스팸이 되므로 초회 1회만 남기고
    // 이후 실패는 조용히 fall-through — 기존 _ppvBits / _currentBitmap 은 보존된다.
    private bool _dibFailureLogged;

    // DT_VCENTER가 셀 중앙(tmAscent+tmDescent의 중점)을 기준으로 정렬하기 때문에 발생하는
    // 시각적 하향 치우침 보정값. 양수일수록 텍스트를 위로 끌어올린다(픽셀 단위).
    // EnsureFont에서 GetTextMetricsW로 한 번 측정해 캐시하며, 폰트 캐시 키가 무효화될 때만
    // 재측정된다. → 부팅 1회 + 폰트/크기/굵기/DPI 변경 시점에만 호출.
    private int _textVCenterOffsetPx;

    // 위치/상태 추적
    private bool _isVisible;
    private OverlayStyle? _lastRenderedStyle;

    // 마지막으로 DIB 에 **실제로 그린** 스타일. _lastRenderedStyle 과 달리 캐시 무효화(InvalidateDpiCaches)
    // 에도 지우지 않는다 — 무효화 직후 새로 만든 빈 DIB 를 같은 모양으로 다시 채우는 데(RepaintLastPainted)와
    // 드래그 중 DPI 경계 재렌더(HandleDragDpiChange)가 화면의 per-app 모양을 이어받는 데 쓴다.
    private OverlayStyle? _lastPaintedStyle;
    private int _lastX;
    private int _lastY;
    private byte _lastAlpha;

    // 드래그 상태
    private bool _isDragging;

    /// <summary>
    /// 드래그 중에 도착한 <see cref="Hide"/> 요청 — <see cref="EndDrag"/> 가 소비한다 (§M).
    /// </summary>
    private bool _hidePendingDuringDrag;
    private int _dragStartX;
    private int _dragStartY;
    // 드래그 시작 시 커서가 창 안에서 잡고 있는 상대 오프셋(hot point).
    // HandleMoving에서 매 틱 (커서 - hot point)로 rect를 재동기화하기 위한 기준.
    // WM_MOVING이 우리 수정값을 새 base로 삼아 다음 틱 proposed를 계산하는 탓에
    // 스냅 델타가 누적되어 창과 커서가 벌어지는 현상을 방지한다.
    private int _dragHotPointX;
    private int _dragHotPointY;

    // ================================================================
    // 생성자 / 해제
    // ================================================================

    public LayeredOverlayBase(
        IntPtr hwnd,
        Func<IntPtr, OverlayStyle, OverlayMetrics, (int w, int h)> renderToDib)
    {
        _hwndOverlay = hwnd;
        _renderToDib = renderToDib;
        _memDC = Gdi32.CreateCompatibleDC(IntPtr.Zero);
        if (_memDC == IntPtr.Zero)
            throw new InvalidOperationException("CreateCompatibleDC failed");
    }

    /// <summary>
    /// <b>DC 를 먼저 지운 뒤 비트맵을 해제한다</b> (AUDIT-2026-07-30 §N-39 — 감사는 커서 엔진만
    /// 지적했지만 같은 구조라 여기도 해당한다). <see cref="DibSectionFactory"/> 는 생성한 DIB 를
    /// <c>_memDC</c> 에 <c>SelectObject</c> 한 채로 넘기고 복원하지 않는데, GDI 는 <b>DC 에 선택된
    /// 비트맵의 <c>DeleteObject</c> 를 거부</b>한다 — 순서가 반대면 마지막 DIB 핸들이 샌다.
    /// <para>
    /// 폰트는 해당 없다 — <see cref="RenderDibPixels"/> 가 <c>finally</c> 로 이전 HFONT 를 복원하므로
    /// Dispose 시점에는 선택돼 있지 않다.
    /// </para>
    /// </summary>
    public void Dispose()
    {
        if (_memDC != IntPtr.Zero)
        {
            Gdi32.DeleteDC(_memDC);
            _memDC = IntPtr.Zero;
        }
        _currentBitmap?.Dispose();
        _currentBitmap = null;
        _currentFont?.Dispose();
        _currentFont = null;
    }

    // ================================================================
    // Public 조회
    // ================================================================

    /// <summary>오버레이 윈도우 핸들. 파사드가 GetDefaultPosition 등에서 사용.</summary>
    public IntPtr Hwnd => _hwndOverlay;

    /// <summary>현재 가시성.</summary>
    public bool IsVisible => _isVisible;

    /// <summary>현재 DIB 물리 픽셀 크기. 첫 Render 이전에는 (0,0).</summary>
    public (int w, int h) GetBaseSize() => (_currentWidth, _currentHeight);

    /// <summary>마지막 표시 좌표.</summary>
    public (int x, int y) GetLastPosition() => (_lastX, _lastY);

    // ================================================================
    // Public 상태 변경
    // ================================================================

    /// <summary>
    /// 지정 좌표 기준 모니터 DPI로 리소스 갱신 + 위치 캐시 업데이트.
    /// 이 메서드는 블리트를 수행하지 않는다 — 후속 <see cref="Render"/> 호출이 DIB를 그리고
    /// UpdateLayeredWindow를 수행한다.
    /// </summary>
    public void Show(int x, int y)
    {
        // 보류된 숨김을 취소한다. 드래그 중에도 한/영 전환·포커스 변경으로 Show 가 도달하는데
        // (시스템 sizemove 루프는 WM_TIMER 뿐 아니라 그 메시지들도 그대로 디스패치한다),
        // 여기서 지우지 않으면 **다시 보여준 배지를 EndDrag 가 stale 한 보류분으로 지워버린다**
        // (릴리즈 리뷰 2026-08-01 확정 #10·#13·#19).
        _hidePendingDuringDrag = false;

        (int dpiRefX, int dpiRefY) = DpiReferencePoint(x, y);
        UpdateDpiFromPoint(dpiRefX, dpiRefY);
        _lastX = x;
        _lastY = y;
        _isVisible = true;
    }

    /// <summary>
    /// DPI 를 판정할 기준점. 드래그 중이면 넘겨받은 좌표 대신 **지금 창의 왼쪽 위**다 — <see cref="HandleDragDpiChange"/> 와 같은
    /// 기준 (bug-hunt 2026-12-10). 드래그 중에도 sizemove 루프가 리로드·한/영·DPI 처리기를 디스패치하는데, 그 처리기들은 드래그 전
    /// 좌표(앱 저장 위치·_lastX)를 넘긴다. 그 좌표로 엔진 DPI 를 되돌리면 배율이 다른 모니터로 끌고 온 배지의 화면 크기와 엔진 캐시가
    /// 어긋나, 이후 WM_MOVING 의 DPI 재렌더가 「같은 DPI」 로 보고 건너뛰어 다른 배율 비트맵이 드롭까지 남았다.
    /// </summary>
    private (int x, int y) DpiReferencePoint(int x, int y)
    {
        if (_isDragging && _hwndOverlay != IntPtr.Zero && User32.GetWindowRect(_hwndOverlay, out RECT rc))
            return (rc.Left, rc.Top);
        return (x, y);
    }

    /// <summary>
    /// ShowWindow(SW_HIDE) + 가시 상태 리셋.
    ///
    /// <para>
    /// <b>드래그 중이면 보류</b>한다 (AUDIT-2026-07-30 §M). 시스템 sizemove 모달 루프
    /// (<c>DefWindowProc</c> 내부의 자체 메시지 펌프)는 <c>WM_TIMER</c> 도 계속 디스패치하므로,
    /// 표시 시간이 만료된 애니메이션 타이머가 <b>사용자가 붙잡고 있는 배지를 그 자리에서 지워버렸다.</b>
    /// <see cref="UpdateOverlay"/> 에는 <c>_isDragging</c> 가드가 있었지만 이 경로엔 없어서, 위치는
    /// 지켜지되 창 자체가 사라지는 비대칭이 남아 있었다. 보류분은 <see cref="EndDrag"/> 가 처리한다 —
    /// 여기서 그냥 무시해 버리면 "시간이 지나면 숨는다"는 반대편 의도가 깨진다.
    /// </para>
    /// </summary>
    public void Hide()
    {
        if (_isDragging)
        {
            _hidePendingDuringDrag = true;
            return;
        }

        if (_hwndOverlay != IntPtr.Zero)
            User32.ShowWindow(_hwndOverlay, Win32Constants.SW_HIDE);
        _isVisible = false;
    }

    /// <summary>
    /// DIB/HFONT 리소스를 사전 생성한다 (첫 Render 없이도 GetBaseSize가 유의미한 값을
    /// 반환하도록). 파사드 Initialize가 호출하는 진입점. 그리기/블리트 없음.
    /// </summary>
    public void PrepareResources(OverlayStyle style)
    {
        EnsureResources(style);
        CalculateFixedLabelWidth(style);
    }

    /// <summary>
    /// OverlayStyle에 따라 DIB/HFONT 리소스를 (재)생성하고 파사드 콜백을 호출해
    /// DIB 버퍼에 그린 뒤 premultiplied alpha 후처리 + UpdateLayeredWindow.
    /// 이전 스타일과 값 동등성 비교 — 동일하면 DIB 재생성은 스킵하되 UpdateLayeredWindow는
    /// 수행한다 (flip-flop 가드는 그리기 비용만 절감하며, 블리트는 위치 변경 반영을 위해 필요).
    /// </summary>
    public void Render(OverlayStyle style)
    {
        // Flip-flop 가드: 스타일이 동일하면 DIB/HFONT 재생성을 스킵하고 기존 픽셀로 블리트만 수행.
        // 원본 Overlay.Show의 "RenderIndicator (내부에서 early return) → UpdateOverlay 항상 호출"
        // 시퀀스를 보존하기 위해 위치/알파는 항상 반영되어야 한다.
        if (_lastRenderedStyle is OverlayStyle prev && prev == style)
        {
            UpdateOverlay(_lastX, _lastY, _currentWidth, _currentHeight, _lastAlpha);
            return;
        }

        if (!PaintDib(style)) return;
        UpdateOverlay(_lastX, _lastY, _currentWidth, _currentHeight, _lastAlpha);
    }

    /// <summary>
    /// EnsureResources + CalculateFixedLabelWidth + DIB 픽셀 클리어 + 폰트 SelectObject +
    /// 파사드 콜백 호출 + 폰트 복원 + premultiplied alpha 후처리를 원자적으로 수행한다.
    /// <c>_lastRenderedStyle</c>은 성공 시 갱신. 리소스 초기화 실패(w/h = 0)는 false 반환.
    /// Render와 HandleDragDpiChange에서 공유.
    /// </summary>
    private bool PaintDib(OverlayStyle style)
    {
        EnsureResources(style);
        CalculateFixedLabelWidth(style);

        int w = _currentWidth;
        int h = _currentHeight;
        if (w == 0 || h == 0) return false;
        // EnsureDib 가 CreateDIBSection 실패 후 옛 _currentBitmap 을 유지하는 경로에서는
        // _ppvBits 가 이전 성공 할당의 유효 포인터다. 이론적으로 실패 한 번도 없이 첫 PaintDib
        // 이 호출되면 _ppvBits == Zero 지만 _currentWidth/Height 역시 0 이라 위 가드로 선차단.
        // 방어적 잔여 가드 — 예측 못한 상태 전이에서도 Span((void*)0, N) 으로 터지지 않도록.
        if (_ppvBits == IntPtr.Zero) return false;

        RenderDibPixels(style, w, h);
        return true;
    }

    /// <summary>
    /// DIB 픽셀 버퍼 클리어 → 폰트 SelectObject → 파사드 콜백(BuildMetrics + renderToDib) → 폰트 복원
    /// → premultiplied alpha 후처리 → <c>_lastRenderedStyle</c> 갱신. <see cref="PaintDib"/> 와
    /// <see cref="HandleDragDpiChange"/> 가 공유하는 픽셀 렌더 코어. 호출자는 진입 전 w/h &gt; 0 +
    /// <c>_ppvBits != IntPtr.Zero</c> 를 보장한다.
    /// <para>
    /// 콜백은 외부(파사드)에서 주입되며 예외 전파 경로가 완전히 검증되지 않으므로 try/finally 로
    /// SelectObject 복원을 보장한다 — 복원을 놓치면 _memDC 에 SafeFontHandle 의 HFONT 가 영구 선택된
    /// 상태가 되어, 다음 EnsureFont 의 _currentFont.Dispose() 후 DC 안 selected object 가 stale GDI
    /// 핸들로 남는다. 콜백 예외 시 ApplyPremultipliedAlpha / _lastRenderedStyle 갱신은 실행되지 않아
    /// (캐시 미갱신) 다음 Render 가 flip-flop 가드를 타지 않고 재시도 가능하다.
    /// </para>
    /// </summary>
    private unsafe void RenderDibPixels(OverlayStyle style, int w, int h)
    {
        new Span<byte>((void*)_ppvBits, w * h * DibSectionFactory.BytesPerPixel).Clear();

        IntPtr oldFont = IntPtr.Zero;
        if (_currentFont is not null)
            oldFont = Gdi32.SelectObject(_memDC, _currentFont.DangerousGetHandle());

        try
        {
            OverlayMetrics metrics = BuildMetrics(style, w, h);
            _renderToDib(_memDC, style, metrics);
        }
        finally
        {
            if (oldFont != IntPtr.Zero)
                Gdi32.SelectObject(_memDC, oldFont);
        }

        ApplyPremultipliedAlpha(w, h);
        _lastRenderedStyle = style;
        _lastPaintedStyle = style;
    }

    /// <summary>
    /// 마지막으로 그린 스타일로 DIB 를 다시 그린다(블리트 없음). 그린 적이 없거나 리소스가 없으면 false.
    /// <para>
    /// <see cref="HandleDpiChanged"/> 뒤의 리소스 재생성은 픽셀이 전부 0 인 새 DIB 를 고른다. 그 상태에서
    /// Render 없이 블리트만 하는 애니메이션 프레임(페이드아웃 UpdateAlpha 등)이 돌면 배지가 뚝 사라진다 —
    /// 페이드아웃 중 설정 저장(확정 #10), 숨긴 배지를 다른 배율 모니터에 처음 띄울 때 UpdateLayeredWindow
    /// 안에서 중첩 도착한 WM_DPICHANGED(확정 #37). 파사드가 무효화 직후 이걸 불러 빈 DIB 구간을 없앤다.
    /// </para>
    /// </summary>
    public bool RepaintLastPainted()
        => _lastPaintedStyle is OverlayStyle style && PaintDib(style);

    /// <summary>
    /// <paramref name="style"/> 로 DIB 를 그리되 **블리트하지 않는다**(이미 그 스타일이면 no-op). 다음 블리트
    /// 프레임(강조 UpdateScaledSize 등)이 새 픽셀을 올린다 — 강조 팝 도중 Render 가 기본 크기로 한 프레임
    /// 블리트해 배지가 떨리던 문제(확정 #30), 위치 계산 전에 표시할 스타일의 크기를 확정하는 데(확정 #24) 쓴다.
    /// </summary>
    public void Paint(OverlayStyle style)
    {
        if (_lastRenderedStyle is OverlayStyle prev && prev == style) return;
        PaintDib(style);
    }

    /// <summary>
    /// 엔진이 지금 <paramref name="dpiX"/> 기준으로 리소스를 잡고 있는지. Show 가 이미 새 모니터 DPI 로
    /// 맞춘 뒤 블리트 안에서 중첩 도착한 WM_DPICHANGED 를 걸러내는 데 쓴다(할 일 없음).
    /// </summary>
    public bool IsAtDpi(uint dpiX)
        => Math.Abs(dpiX / (double)DpiHelper.BASE_DPI - _currentDpiScale) < DpiScaleTolerance;

    /// <summary>(<paramref name="x"/>,<paramref name="y"/>) 가 속한 모니터의 DPI 가 지금 리소스의 DPI 와 같은가 — 블리트 없이 판정만.</summary>
    public bool IsAtDpiForPoint(int x, int y)
    {
        (uint dpiX, _) = DpiHelper.GetRawDpi(DpiHelper.GetMonitorFromPoint(x, y));
        return IsAtDpi(dpiX);
    }

    /// <summary>페이드 프레임: SourceConstantAlpha만 변경.</summary>
    public void UpdateAlpha(byte alpha)
    {
        UpdateOverlay(_lastX, _lastY, _currentWidth, _currentHeight, alpha);
    }

    /// <summary>슬라이드 프레임: 위치만 변경 (비트맵 불변).</summary>
    public void UpdatePosition(int x, int y)
    {
        _lastX = x;
        _lastY = y;
        UpdateOverlay(x, y, _currentWidth, _currentHeight, _lastAlpha);
    }

    /// <summary>
    /// 슬라이드+강조 합성 중 위치 추적 (blit 없이). 강조가 매 프레임 그리는 동안 slide 진행 위치를
    /// <c>_lastX/Y</c> 에만 반영해, 페이드/Hold/복원이 옛 출발 위치가 아닌 현재 위치 기준으로
    /// 동작하게 한다. 강조 없이 slide 단독이면 <see cref="UpdatePosition"/> 으로 직접 blit.
    /// </summary>
    public void TrackPosition(int x, int y)
    {
        _lastX = x;
        _lastY = y;
    }

    /// <summary>강조 프레임: 중심 기준 확대.</summary>
    public void UpdateScaledSize(int x, int y, int w, int h, byte alpha)
    {
        UpdateOverlay(x, y, w, h, alpha);
    }

    /// <summary>
    /// DPI/설정 변경 시 캐시를 무효화하고 DPI 스케일을 마지막 표시 위치 기준으로 재동기화한다.
    /// 다음 <see cref="Render"/>/<see cref="PrepareResources"/> 호출이 새 DPI로 리소스를 재생성하며,
    /// 이 메서드 자체는 블리트를 수행하지 않는다(가시성 불변).
    /// </summary>
    public void HandleDpiChanged()
    {
        // 마지막 표시 위치 기준으로 _currentDpiScale/_currentDpiY 를 재조회한다. 기존엔 캐시만 리셋하고
        // 스케일은 옛 값을 유지해, 파사드가 곧바로 호출하는 PrepareResources(및 Show 없이 들어오는
        // Render)가 옛 DPI 로 DIB 를 그렸다 — WM_DPICHANGED/DISPLAYCHANGE/POWERBROADCAST 경로는 다음
        // Show 전까지 자가치유되지 않는다. GetMonitorFromPoint 는 MONITOR_DEFAULTTONEAREST 라 인디
        // 미표시(_lastX/Y=0)·모니터 분리 상황에서도 가장 가까운 모니터로 안전 폴백. config 변경(같은
        // 모니터)이면 동일 스케일이 반환돼 DPI 분기가 안 일어난다(무해). 드래그 중이면 지금 창 위치 기준(DpiReferencePoint).
        (int dpiRefX, int dpiRefY) = DpiReferencePoint(_lastX, _lastY);
        UpdateDpiFromPoint(dpiRefX, dpiRefY);

        // 폰트 패밀리/라벨 측정 캐시는 DPI 동일(설정만 변경) 경로에서도 강제 무효화한다. UpdateDpiFromPoint
        // 는 DPI 가 실제 바뀐 경우에만 DIB/폰트scale/라벨폭 캐시를 리셋하므로 여기서 항상 보강한다.
        InvalidateDpiCaches();
        _cachedFontFamily = "";
        _cachedLabelDpiScale = 0;
    }

    /// <summary>SetWindowPos HWND_TOPMOST 재적용.</summary>
    public void ForceTopmost()
    {
        if (_hwndOverlay != IntPtr.Zero)
            User32.SetWindowPos(_hwndOverlay, Win32Constants.HWND_TOPMOST,
                0, 0, 0, 0,
                Win32Constants.SWP_NOMOVE | Win32Constants.SWP_NOSIZE | Win32Constants.SWP_NOACTIVATE);
    }

    // ================================================================
    // 드래그
    // ================================================================

    /// <summary>
    /// 드래그 시작 (WM_ENTERSIZEMOVE). UpdateOverlay 억제 + Shift 축 잠금용 시작 좌표 캐치
    /// + 커서 hot point 캐치 + snapToWindows 유효 시 WindowSnapHelper 가 EnumWindows 로
    /// 스냅 후보 rect 리스트를 캐싱.
    /// </summary>
    public void BeginDrag(bool snapToWindows)
    {
        _isDragging = true;
        if (_hwndOverlay != IntPtr.Zero
            && User32.GetWindowRect(_hwndOverlay, out RECT rc))
        {
            _dragStartX = rc.Left;
            _dragStartY = rc.Top;

            if (User32.GetCursorPos(out POINT cursor))
            {
                _dragHotPointX = cursor.X - rc.Left;
                _dragHotPointY = cursor.Y - rc.Top;
            }
        }

        if (snapToWindows)
            WindowSnapHelper.CollectTargets(_hwndOverlay);
        else
            WindowSnapHelper.ClearTargets();
    }

    /// <summary>
    /// 드래그 종료 (WM_EXITSIZEMOVE). 새 위치를 _lastX/_lastY에 반영 + 스냅 캐시 해제.
    /// </summary>
    /// <returns>
    /// 최종 좌표와 <c>Hidden</c> — 드래그 중 보류됐던 숨김을 여기서 적용했는지. <b>호출자는 Hidden 이면
    /// 자기 가시 상태도 내려야 한다</b>: 이 경로의 숨김은 파사드의 <c>onHide</c> 래퍼를 거치지 않아
    /// §N-34 의 <c>onHidden</c> 훅이 발화하지 않는다 (릴리즈 리뷰 2026-08-01 확정 #13).
    /// </returns>
    public (int x, int y, bool Hidden) EndDrag()
    {
        _isDragging = false;
        WindowSnapHelper.ClearTargets();
        if (_hwndOverlay != IntPtr.Zero
            && User32.GetWindowRect(_hwndOverlay, out RECT rc))
        {
            // 강조 팝으로 확대된 채 드래그가 시작되면 창 사각형이 기본 크기보다 크다. 그 왼쪽 위를 그대로 저장하면 놓는 순간
            // 기본 크기로 줄며 중심이 (배율-1)·폭/2 만큼 어긋난 자리가 저장됐다 (bug-hunt 2026-11-05). 같은 중심의 기본 크기
            // 사각형으로 환산한다 — 크기가 같으면 종전과 같은 값이다. 기본 크기는 **화면에 올린 DIB 의 것**이다(_blitBase*):
            // 엔진 캐시(_currentWidth)는 드래그 중 리로드·DPI 처리기가 블리트 없이 바꾸거나 DIB 재생성 실패로 0 이 될 수 있어,
            // 창 폭과 섞으면 그 차이의 절반만큼 어긋난 자리가 저장됐다 (bug-hunt 2026-12-10).
            int baseW = _blitBaseWidth > 0 ? _blitBaseWidth : _currentWidth;
            int baseH = _blitBaseHeight > 0 ? _blitBaseHeight : _currentHeight;
            _lastX = rc.Left + ((rc.Right - rc.Left) - baseW) / 2;
            _lastY = rc.Top + ((rc.Bottom - rc.Top) - baseH) / 2;
        }

        // 드래그 중 보류된 숨김을 지금 적용 (§M). 위치를 먼저 확정한 뒤라 저장 경로는 영향받지 않는다.
        bool hidden = false;
        if (_hidePendingDuringDrag)
        {
            _hidePendingDuringDrag = false;
            Hide();
            hidden = true;
        }

        return (_lastX, _lastY, hidden);
    }

    /// <summary>
    /// WM_MOVING 핸들러. 순서: 커서 기반 rect 재동기화 → Shift 축 잠금 → 창 엣지 스냅 → DPI 재계산.
    /// <para>
    /// 커서 재동기화가 필수인 이유: WM_MOVING의 movingRect은 이전 틱에 우리가 수정한 값을
    /// 새 base로 삼아 (base + cursor_delta)로 계산된다. 스냅으로 rect를 수정하면 그 델타가
    /// 시스템 base에 누적되어, 슬로우 드래그 시 창이 스냅 위치에 영구히 잠기고 커서는
    /// 계속 멀어진다. 매 틱 (cursor - hot_point)로 리셋하면 시스템의 누적 효과를 우회할 수 있다.
    /// </para>
    /// <para>
    /// rect를 항상 덮어쓰므로 리턴은 항상 true. w/h는 보존. Shift 잠금이 걸린 축은
    /// 스냅에서 제외되어 시작 좌표가 유지된다.
    /// </para>
    /// <paramref name="style"/>는 드래그 중 DPI 전환 시 리렌더용 — 파사드가 매 틱 <c>BuildStyle</c>로
    /// 합성해 넘겨야 한다.
    /// </summary>
    public bool HandleMoving(ref RECT movingRect, OverlayStyle style, bool snapToWindows, int snapThresholdPx, int snapGapPx)
    {
        if (!_isDragging) return false;

        int w = movingRect.Right - movingRect.Left;
        int h = movingRect.Bottom - movingRect.Top;

        if (User32.GetCursorPos(out POINT cursor))
        {
            movingRect.Left = cursor.X - _dragHotPointX;
            movingRect.Top = cursor.Y - _dragHotPointY;
            movingRect.Right = movingRect.Left + w;
            movingRect.Bottom = movingRect.Top + h;
        }

        bool xLocked = false;
        bool yLocked = false;

        if ((User32.GetAsyncKeyState(Win32Constants.VK_SHIFT) & Win32Constants.KEY_PRESSED) != 0)
        {
            int dx = movingRect.Left - _dragStartX;
            int dy = movingRect.Top - _dragStartY;

            if (Math.Abs(dx) >= Math.Abs(dy))
            {
                // 가로 축 우세 → Y 잠금
                movingRect.Top = _dragStartY;
                movingRect.Bottom = _dragStartY + h;
                yLocked = true;
            }
            else
            {
                // 세로 축 우세 → X 잠금
                movingRect.Left = _dragStartX;
                movingRect.Right = _dragStartX + w;
                xLocked = true;
            }
        }

        if (snapToWindows)
            WindowSnapHelper.ApplySnap(ref movingRect, xLocked, yLocked,
                _currentDpiScale, snapThresholdPx, snapGapPx);

        // 화면에 떠 있는 모양(per-app resolved)을 이어받는다 — 파사드가 넘기는 style 은 글로벌 config 로
        // 합성돼, 앱별 프로필로 색·크기를 바꾼 배지가 경계를 넘는 순간 글로벌 모양으로 바뀌었다(확정 #34).
        HandleDragDpiChange(movingRect.Left, movingRect.Top, _lastPaintedStyle ?? style);

        return true;
    }

    /// <summary>
    /// 드래그 중 모니터 변경 시 DPI 재계산 + 리렌더 (WM_MOVING).
    /// 시스템 이동 루프가 위치를 제어하므로 제안 위치 기준으로 모니터 판별.
    /// <c>_isDragging</c> 가드를 우회하여 UpdateLayeredWindow 직접 호출.
    /// </summary>
    private void HandleDragDpiChange(int x, int y, OverlayStyle style)
    {
        if (!_isDragging) return;

        IntPtr hMonitor = DpiHelper.GetMonitorFromPoint(x, y);
        (uint dpiX, uint dpiY) = DpiHelper.GetRawDpi(hMonitor);
        double dpiScale = dpiX / (double)DpiHelper.BASE_DPI;

        if (Math.Abs(dpiScale - _currentDpiScale) < DpiScaleTolerance) return;

        // DPI 캐시 리셋 + 리소스 재생성
        InvalidateDpiCaches();
        _currentDpiScale = dpiScale;
        _currentDpiY = dpiY;

        EnsureResources(style);
        CalculateFixedLabelWidth(style);

        int w = _currentWidth;
        int h = _currentHeight;
        if (w == 0 || h == 0) return;

        RenderDibPixels(style, w, h);

        // _isDragging 가드를 우회하여 UpdateLayeredWindow 직접 호출
        if (LayeredWindowBlit.Blit(_hwndOverlay, _memDC, x, y, w, h, _lastAlpha))
        {
            _blitBaseWidth = w;
            _blitBaseHeight = h;
        }
    }

    // ================================================================
    // 리소스 관리
    // ================================================================

    /// <summary>DPI 변경 시 무효화할 핵심 캐시 5필드 (DIB 크기 / 라벨 고정폭 / 폰트scale 캐시 / 렌더 스타일).
    /// <see cref="HandleDragDpiChange"/> · <see cref="UpdateDpiFromPoint"/> · <see cref="HandleDpiChanged"/>
    /// 가 공유 — <see cref="HandleDpiChanged"/> 는 추가로 폰트패밀리 · 라벨scale 캐시도 리셋한다.</summary>
    private void InvalidateDpiCaches()
    {
        _fixedLabelWidth = 0;
        _currentWidth = 0;
        _currentHeight = 0;
        _cachedFontDpiScale = 0;
        _lastRenderedStyle = null;
    }

    /// <summary>DPI 변경 시 캐시 리셋 (모니터 이동 또는 초기화 후 첫 Show).</summary>
    private void UpdateDpiFromPoint(int x, int y)
    {
        IntPtr hMonitor = DpiHelper.GetMonitorFromPoint(x, y);
        (uint dpiX, uint dpiY) = DpiHelper.GetRawDpi(hMonitor);
        double dpiScale = dpiX / (double)DpiHelper.BASE_DPI;

        if (Math.Abs(dpiScale - _currentDpiScale) > DpiScaleTolerance)
            InvalidateDpiCaches();

        _currentDpiScale = dpiScale;
        _currentDpiY = dpiY;
    }

    private void EnsureResources(OverlayStyle style)
    {
        // IndicatorScale은 OverlayStyle이 들어오기 전에 파사드가 이미 곱했으므로 여기서 재곱 불필요.
        _baseWidth = style.LabelWidthLogicalPx;
        _baseHeight = style.LabelHeightLogicalPx;

        int targetW = DpiHelper.Scale(_baseWidth, _currentDpiScale);
        int targetH = DpiHelper.Scale(_baseHeight, _currentDpiScale);

        EnsureFont(style);

        if (_fixedLabelWidth > 0)
            targetW = _fixedLabelWidth;

        EnsureDib(targetW, targetH);
    }

    private void EnsureFont(OverlayStyle style)
    {
        // 캐시 키는 scale이 곱해진 최종 폰트 크기(logical px, DPI 미적용)로 저장.
        // DPI 변경 시 _cachedFontDpiScale 비교로 캐시 미스 유도.
        int scaledFontSize = style.FontSizeLogicalPx;

        if (style.FontFamily == _cachedFontFamily
            && scaledFontSize == _cachedFontSize
            && style.IsBold == _cachedFontIsBold
            && Math.Abs(_currentDpiScale - _cachedFontDpiScale) < DpiScaleTolerance)
            return;

        // MulDiv로 정수 정밀도를 유지하며 DPI 곱셈 — 단순 round 대체 금지 (라벨 폭 1px 회귀 위험).
        int fontHeight = -Kernel32.MulDiv(scaledFontSize, (int)_currentDpiY, PointsPerInch);
        IntPtr hFont = Gdi32.CreateFontW(
            fontHeight, 0, 0, 0,
            style.IsBold ? Win32Constants.FW_BOLD : Win32Constants.FW_NORMAL,
            0, 0, 0,
            Win32Constants.DEFAULT_CHARSET,
            Win32Constants.OUT_TT_PRECIS,
            Win32Constants.CLIP_DEFAULT_PRECIS,
            Win32Constants.CLEARTYPE_QUALITY,
            Win32Constants.DEFAULT_PITCH,
            style.FontFamily);

        // CreateFontW 실패 시 기존 폰트/캐시를 유지해 다음 EnsureFont 호출에서 재시도를 유도.
        // 실패 후에도 캐시를 갱신하면 같은 파라미터로는 캐시 히트되어 영원히 재진입 없이
        // 빈 HFONT로 DrawText 가 실패하는 상태에 고착된다. Dispose 도 실패 경로에서는 생략.
        if (hFont == IntPtr.Zero)
        {
            LogProvider.Sink?.Warning($"CreateFontW failed: family='{style.FontFamily}' size={scaledFontSize} bold={style.IsBold}");
            return;
        }

        _currentFont?.Dispose();
        _currentFont = new SafeFontHandle(hFont, true);
        _cachedFontFamily = style.FontFamily;
        _cachedFontSize = scaledFontSize;
        _cachedFontIsBold = style.IsBold;
        _cachedFontDpiScale = _currentDpiScale;

        // 새 폰트의 메트릭을 측정해 vCenter 보정값 갱신.
        // 보정 = (tmInternalLeading - tmDescent) / 2  (>0이면 텍스트를 위로 그만큼 이동)
        // tmInternalLeading은 라틴 액센트용 상단 reserved 공간. 한글/대문자는 이 영역을 쓰지 않아
        // tmInternalLeading > tmDescent인 폰트는 글리프가 cell 중앙보다 아래로 치우친다.
        // GDI는 폰트가 SelectObject된 상태에서만 메트릭을 반환하므로 _memDC에 임시 SelectObject.
        IntPtr oldFont = Gdi32.SelectObject(_memDC, hFont);
        if (Gdi32.GetTextMetricsW(_memDC, out TEXTMETRICW tm))
            _textVCenterOffsetPx = (tm.tmInternalLeading - tm.tmDescent) / 2;
        else
            _textVCenterOffsetPx = 0;
        if (oldFont != IntPtr.Zero)
            Gdi32.SelectObject(_memDC, oldFont);
    }

    private void EnsureDib(int width, int height)
    {
        if (width == _currentWidth && height == _currentHeight && _currentBitmap is not null)
            return;

        if (!DibSectionFactory.TryCreate(_memDC, width, height, out var bitmap, out var ppvBits))
        {
            if (!_dibFailureLogged)
            {
                _dibFailureLogged = true;
                LogProvider.Sink?.Warning($"CreateDIBSection failed: {width}x{height}. Keeping previous DIB.");
            }
            return;
        }

        _dibFailureLogged = false;
        _ppvBits = ppvBits;
        _currentBitmap?.Dispose();
        _currentBitmap = bitmap;
        _currentWidth = width;
        _currentHeight = height;
        _lastRenderedStyle = null;
    }

    /// <summary>
    /// 3종 라벨의 텍스트 폭을 측정해 <c>_fixedLabelWidth</c>를 고정한다. 상태 전환 시 라벨 폭이
    /// 변동하면 DIB 재생성이 일어나 깜빡임이 발생하므로 3종 중 최대 폭 + 패딩으로 고정.
    /// 고정 폭이 현재 DIB 폭과 다르면 DIB를 재생성한다.
    /// <para>
    /// 캐시 키(레이블 3종 + 폰트 서명 + DPI + 패딩 + 최소폭) 가 불변이면 GetTextExtentPoint32W
    /// 3회를 생략한다. 설정 리로드/DPI 전환/리사이즈 같은 경로에서만 재측정이 필요하다.
    /// </para>
    /// </summary>
    private void CalculateFixedLabelWidth(OverlayStyle style)
    {
        if (_currentFont is null) return;

        // 캐시 히트 조건: 키 전부 일치 + _fixedLabelWidth 이미 계산됨.
        // 폰트 서명은 EnsureFont 가 방금 갱신한 _cachedFont* 를 그대로 비교한다.
        // 라벨 배열은 reference 가 아닌 SequenceEqual 로 비교 — 파사드가 매번 새 배열을
        // 합성해도 동일 시퀀스면 캐시 히트.
        if (_fixedLabelWidth > 0
            && _cachedLabelMeasureKey is { } cachedLabels
            && cachedLabels.AsSpan().SequenceEqual(style.MeasureLabels)
            && _cachedLabelPaddingLogicalPx == style.PaddingXLogicalPx
            && _cachedLabelMinWidthLogicalPx == style.LabelWidthLogicalPx
            && Math.Abs(_cachedLabelDpiScale - _currentDpiScale) < DpiScaleTolerance
            && _cachedLabelFontFamily == _cachedFontFamily
            && _cachedLabelFontSize == _cachedFontSize
            && _cachedLabelFontIsBold == _cachedFontIsBold)
        {
            // EnsureDib 은 EnsureResources 에서 이미 _fixedLabelWidth 기준으로 호출되어
            // _currentWidth 가 일치하는 상태다 — 추가 DIB 재생성 불필요.
            return;
        }

        IntPtr oldFont = Gdi32.SelectObject(_memDC, _currentFont.DangerousGetHandle());

        int maxTextWidth = 0;
        foreach (string label in style.MeasureLabels)
        {
            Gdi32.GetTextExtentPoint32W(_memDC, label, label.Length, out SIZE sz);
            if (sz.cx > maxTextWidth) maxTextWidth = sz.cx;
        }

        Gdi32.SelectObject(_memDC, oldFont);

        int padding = 2 * DpiHelper.Scale(style.PaddingXLogicalPx, _currentDpiScale);
        int calculated = maxTextWidth + padding;
        int minWidth = DpiHelper.Scale(style.LabelWidthLogicalPx, _currentDpiScale);
        _fixedLabelWidth = Math.Max(calculated, minWidth);

        _cachedLabelMeasureKey = style.MeasureLabels;
        _cachedLabelPaddingLogicalPx = style.PaddingXLogicalPx;
        _cachedLabelMinWidthLogicalPx = style.LabelWidthLogicalPx;
        _cachedLabelDpiScale = _currentDpiScale;
        _cachedLabelFontFamily = _cachedFontFamily;
        _cachedLabelFontSize = _cachedFontSize;
        _cachedLabelFontIsBold = _cachedFontIsBold;

        if (_fixedLabelWidth != _currentWidth)
        {
            int labelH = DpiHelper.Scale(style.LabelHeightLogicalPx, _currentDpiScale);
            EnsureDib(_fixedLabelWidth, labelH);
        }
    }

    /// <summary>현재 DPI 상태와 스타일에서 콜백에 전달할 OverlayMetrics 조립.</summary>
    private OverlayMetrics BuildMetrics(OverlayStyle style, int w, int h)
    {
        int scaledPadding = DpiHelper.Scale(style.PaddingXLogicalPx, _currentDpiScale);
        int scaledBorderW = DpiHelper.Scale(style.BorderWidthLogicalPx, _currentDpiScale);
        int scaledBorderR = DpiHelper.Scale(style.BorderRadiusLogicalPx, _currentDpiScale);
        int fontHeightPx = -Kernel32.MulDiv(style.FontSizeLogicalPx, (int)_currentDpiY, PointsPerInch);

        return new OverlayMetrics(
            DpiScale: _currentDpiScale,
            DpiY: _currentDpiY,
            ScaledWidth: w,
            ScaledHeight: h,
            ScaledPaddingX: scaledPadding,
            ScaledBorderWidth: scaledBorderW,
            ScaledBorderRadius: scaledBorderR,
            ScaledFontHeightPx: fontHeightPx,
            TextVCenterOffsetPx: _textVCenterOffsetPx);
    }

    // ================================================================
    // Premultiplied alpha 후처리
    // ================================================================

    /// <summary>
    /// GDI 출력은 non-premultiplied 상태이므로 UpdateLayeredWindow(ULW_ALPHA)에 전달하기 전에
    /// RGB 채널에 alpha를 사전 곱셈한다. alpha가 0인데 RGB가 0이 아닌 픽셀은 DrawTextW의
    /// 안티앨리어싱 엣지로 생기므로 alpha를 255로 올려 보존.
    /// </summary>
    private unsafe void ApplyPremultipliedAlpha(int w, int h)
    {
        int pixelCount = w * h;
        byte* ptr = (byte*)_ppvBits;

        for (int i = 0; i < pixelCount; i++)
        {
            int offset = i * DibSectionFactory.BytesPerPixel;
            byte b = ptr[offset];
            byte g = ptr[offset + 1];
            byte r = ptr[offset + 2];
            byte a = ptr[offset + 3];

            if (a == 0)
            {
                if ((r | g | b) != 0)
                    ptr[offset + 3] = byte.MaxValue;
                continue;
            }

            if (a == byte.MaxValue) continue;

            ptr[offset] = (byte)(b * a / 255);
            ptr[offset + 1] = (byte)(g * a / 255);
            ptr[offset + 2] = (byte)(r * a / 255);
        }
    }

    // ================================================================
    // UpdateLayeredWindow 래퍼
    // ================================================================

    private void UpdateOverlay(int x, int y, int displayW, int displayH, byte alpha)
    {
        _lastAlpha = alpha;
        if (_hwndOverlay == IntPtr.Zero || _memDC == IntPtr.Zero) return;
        if (_isDragging) return;  // 드래그 중 위치 충돌 방지

        // displayW/H 는 강조 팝이면 확대 크기다 — 기본 크기는 지금 DIB 의 것(_blitBase* 주석). 실패한 블리트(0×0 등)는 화면을
        // 바꾸지 않으므로 기록하지 않는다.
        if (LayeredWindowBlit.Blit(_hwndOverlay, _memDC, x, y, displayW, displayH, alpha))
        {
            _blitBaseWidth = _currentWidth;
            _blitBaseHeight = _currentHeight;
        }
    }
}
