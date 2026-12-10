using System.Runtime.InteropServices;
using KoEnVue.Core.Dpi;
using KoEnVue.Core.Logging;
using KoEnVue.Core.Native;

namespace KoEnVue.Core.Windowing;

/// <summary>
/// 커서 헤일로 (동심원 3개 + 헤일로) 의 레이어드 오버레이 렌더 엔진.
/// <see cref="LayeredOverlayBase"/> 와 형제 — 한/영 배지는 GDI 텍스트/RoundRect/폰트/드래그/스냅
/// 책임이 있는 반면, 본 엔진은 분석적 AA 픽셀 셰이딩 (콜백에 ppvBits 직접 전달) 하나만 책임진다.
/// <para>
/// P4 ("하나의 구현만") 예외 정당화는 [docs/dev-notes/2026-05-27-cursor-indicator.md](../../docs/dev-notes/2026-05-27-cursor-indicator.md):
/// 한/영 배지 알파 race 미해결 영역에 변경면을 추가하지 않기 위한 의도적 분리. 공유 가능한
/// ~120 LOC 중 PR-18 의 <see cref="DibSectionFactory"/> + <see cref="LayeredWindowBlit"/> 로
/// ~50 LOC 가 공유되었고, 남은 ~40 LOC <see cref="ApplyPremultipliedAlpha"/> 는 의미 차이
/// (overlay = AA 엣지 보존 / cursor = 외곽 잡티 제거) 로 의도적 분기 보존.
/// </para>
/// <para>
/// 콜백 시그니처 — 한/영 배지의 콜백 (hdc 받음) 과 다르게 ppvBits 를 직접 받는다. 커서 헤일로는
/// GDI 그리기 (DrawTextW / RoundRect) 사용 없이 픽셀 셰이딩만 수행하므로 GetCurrentObject +
/// GetObjectDibSection 호출이 불필요 → main 의 Gdi32.cs 변경 0.
/// </para>
/// <para>
/// 모든 메서드는 단일 스레드 (메인 UI) 에서만 호출.
/// </para>
/// </summary>
internal sealed class LayeredCursorBase : IDisposable
{
    private const double DpiScaleTolerance = 0.001;

    private readonly IntPtr _hwnd;
    private readonly Func<IntPtr, CursorStyle, CursorMetrics, (int w, int h)> _renderToDib;

    private IntPtr _memDC;
    private SafeBitmapHandle? _currentBitmap;
    private IntPtr _ppvBits;

    private double _currentDpiScale = 1.0;

    private int _currentWidth;
    private int _currentHeight;

    // _memDC 에 **실제로 선택된** DIB 의 크기. _currentWidth/Height 는 캐시 무효화(DPI·설정 변경)에 0 이 되지만
    // 이 값은 DIB 를 바꿀 때만 바뀐다 — Hide 의 투명 블리트 기준(아래 Hide 주석).
    private int _dibWidth;
    private int _dibHeight;

    private bool _dibFailureLogged;

    private bool _isVisible;
    private CursorStyle? _lastRenderedStyle;
    private int _lastX;
    private int _lastY;
    // 의도 표시 알파 (PR-29 이동 딤·평상시 Full). Hide/PrepareResources 의 임시 alpha=0 블리트는
    // 이 값을 덮지 않는다 — 과거 _lastAlpha=0 캐시 + 수동 255 복원 누락이 "배지 통째로 안 보임"
    // 침묵 회귀 원인이었다 (PR-28 A안).
    private byte _displayAlpha = 255;

    public LayeredCursorBase(
        IntPtr hwnd,
        Func<IntPtr, CursorStyle, CursorMetrics, (int w, int h)> renderToDib)
    {
        _hwnd = hwnd;
        _renderToDib = renderToDib;
        _memDC = Gdi32.CreateCompatibleDC(IntPtr.Zero);
        if (_memDC == IntPtr.Zero)
            throw new InvalidOperationException("CreateCompatibleDC failed");
    }

    /// <summary>
    /// <b>DC 를 먼저 지운 뒤 비트맵을 해제한다</b> (AUDIT-2026-07-30 §N-39).
    /// <see cref="DibSectionFactory"/> 는 생성한 DIB 를 <c>_memDC</c> 에 <c>SelectObject</c> 한 채로
    /// 넘기고 복원하지 않는데, GDI 는 <b>DC 에 선택된 비트맵의 <c>DeleteObject</c> 를 거부</b>한다.
    /// 순서가 반대면 마지막 DIB 핸들이 해제되지 않고 샌다 — <c>DeleteDC</c> 가 선택 관계를 끊어야
    /// 뒤따르는 해제가 실제로 성공한다.
    /// <para>
    /// 렌더 중 DIB 교체는 이 문제가 없다 — 새 DIB 의 <c>SelectObject</c> 가 옛 것을 자동으로
    /// 밀어내므로, 그 뒤의 Dispose 는 선택되지 않은 핸들에 대한 것이다.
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
    }

    public IntPtr Hwnd => _hwnd;
    public bool IsVisible => _isVisible;
    public (int w, int h) GetBaseSize() => (_currentWidth, _currentHeight);
    public (int x, int y) GetLastPosition() => (_lastX, _lastY);

    /// <summary>
    /// 지정 좌표 기준 모니터 DPI 갱신 + 위치 캐시 업데이트. 블리트 안 함 — 후속 <see cref="Render"/>
    /// 가 DIB 그리기 + UpdateLayeredWindow 수행.
    /// </summary>
    public void Show(int x, int y)
    {
        UpdateDpiFromPoint(x, y);
        _lastX = x;
        _lastY = y;
        _isVisible = true;
    }

    /// <summary>
    /// cursor 가 위치한 모니터의 DPI 를 사전 계산해 정확한 bbox 중심 좌표로 위치 캐시 세팅.
    /// <para>
    /// <see cref="Show(int, int)"/> 는 좌상단 좌표만 받아 호출자가 halfBbox 를 미리 계산해야 했는데,
    /// 호출자가 직전 DIB 크기 (이전 모니터 DPI 기준) 로 halfBbox 계산 → DPI 다른 모니터 진입 시
    /// 한 프레임 위치 race + 좌표 오차 발생. 본 메서드는 (1) 새 DPI 갱신, (2) style.BoundingBoxLogicalPx
    /// 를 새 DPI 로 스케일, (3) cursor center 기준 좌상단 = (centerX - bbox/2, centerY - bbox/2) 직접
    /// 계산 — race 없이 정확한 중심 보장.
    /// </para>
    /// </summary>
    public void ShowAtCenter(int centerX, int centerY, CursorStyle style)
    {
        UpdateDpiFromPoint(centerX, centerY);
        int targetSize = DpiHelper.Scale(style.BoundingBoxLogicalPx, _currentDpiScale);
        int halfBbox = targetSize / 2;
        _lastX = centerX - halfBbox;
        _lastY = centerY - halfBbox;
        _isVisible = true;
    }

    /// <summary>
    /// 윈도우는 항상 WS_VISIBLE 상태 유지 (CreateCursorOverlayWindow 가 생성 직후 SW_SHOWNA 로 1회 표시) — Hide 시 SW_HIDE 가
    /// 아닌 SourceConstantAlpha=0 으로 UpdateLayeredWindow 호출해 시각만 완전 투명. z-order 변경 0
    /// → 트레이 메뉴 modal loop 안에서 호출되어도 메뉴 dismiss 트리거 안 함.
    /// 임시 투명 블리트는 <see cref="_displayAlpha"/> 를 바꾸지 않는다.
    /// </summary>
    public void Hide()
    {
        // 무효화된 캐시 크기(_currentWidth)가 아니라 선택된 DIB 크기로 숨긴다. 캐시 무효화 직후 DIB 재생성이
        // 실패하면(GDI 압박·300% 큰 bbox) 옛 DIB 는 남고 _currentWidth 만 0 이라, 예전 가드는 숨김 블리트를
        // 건너뛰어 마지막 헤일로 프레임이 화면에 고착됐다 — 이 창은 SW_HIDE 없이 알파 0 블리트로만 숨는다
        // (bug-hunt 2026-11-04 확정 #6).
        BlitTransparent();
        _isVisible = false;
    }

    /// <summary>선택된 DIB 크기로 알파 0 블리트 — 이 창의 유일한 숨김 수단(<see cref="Hide"/>·<see cref="Render"/> 실패 경로 공용).</summary>
    private void BlitTransparent()
    {
        if (_hwnd != IntPtr.Zero && _dibWidth > 0)
            BlitOverlay(_lastX, _lastY, _dibWidth, _dibHeight, 0, updateDisplayAlpha: false);
    }

    /// <summary>
    /// DIB 사전 생성 + alpha=0 으로 첫 UpdateLayeredWindow 호출 — WS_VISIBLE 윈도우의 비트맵 캐시
    /// 보장 (dev-notes/2026-05-20 가설 A). 시각적으론 완전 투명. <see cref="_displayAlpha"/> 불변.
    /// </summary>
    public void PrepareResources(CursorStyle style)
    {
        EnsureDib(style);
        if (_currentWidth > 0)
            BlitOverlay(_lastX, _lastY, _currentWidth, _currentHeight, 0, updateDisplayAlpha: false);
    }

    /// <summary>
    /// CursorStyle 에 따라 DIB 를 (재) 생성하고 콜백을 호출해 픽셀 셰이딩 + premultiply +
    /// UpdateLayeredWindow. flip-flop 가드 — 동일 스타일이면 DIB 재생성 스킵 + 블리트만.
    /// 블리트 알파는 <see cref="_displayAlpha"/> (UpdateAlpha 로 설정).
    /// </summary>
    /// <returns>
    /// 그렸으면 true. DIB 재생성이 실패하면(캐시 무효화 직후 GDI 압박) 마지막 프레임을 투명 블리트로 지우고 false — 종전엔 그냥
    /// 반환해 이 창이 WS_VISIBLE·알파 255 인 채 직전 프레임을 옛 자리에 topmost 로 남겼다(Hide 경로만 고친 확정 #6 의 잔여,
    /// bug-hunt 2026-12-10). 호출자는 false 면 가시 상태로 치지 않아야 다음 호출이 다시 시도한다.
    /// </returns>
    public bool Render(CursorStyle style)
    {
        if (_lastRenderedStyle is CursorStyle prev && prev == style)
        {
            BlitOverlay(_lastX, _lastY, _currentWidth, _currentHeight, _displayAlpha, updateDisplayAlpha: false);
            return true;
        }

        if (!PaintDib(style))
        {
            BlitTransparent();
            return false;
        }
        BlitOverlay(_lastX, _lastY, _currentWidth, _currentHeight, _displayAlpha, updateDisplayAlpha: false);
        return true;
    }

    public void UpdateAlpha(byte alpha)
    {
        BlitOverlay(_lastX, _lastY, _currentWidth, _currentHeight, alpha, updateDisplayAlpha: true);
    }

    /// <summary>의도 표시 알파만 갱신 (블리트 없음). 후속 <see cref="Render"/> 가 이 값으로 한 번 블리트.</summary>
    public void SetDisplayAlpha(byte alpha) => _displayAlpha = alpha;

    public void UpdatePosition(int x, int y)
    {
        _lastX = x;
        _lastY = y;
        BlitOverlay(x, y, _currentWidth, _currentHeight, _displayAlpha, updateDisplayAlpha: false);
    }

    /// <summary>
    /// DPI 변경 시 캐시 무효화. 다음 <see cref="Render"/> 호출이 DIB 를 재생성.
    /// </summary>
    public void HandleDpiChanged()
    {
        _currentWidth = 0;
        _currentHeight = 0;
        _lastRenderedStyle = null;
    }

    private bool PaintDib(CursorStyle style)
    {
        EnsureDib(style);

        int w = _currentWidth;
        int h = _currentHeight;
        if (w == 0 || h == 0) return false;
        if (_ppvBits == IntPtr.Zero) return false;

        unsafe
        {
            new Span<byte>((void*)_ppvBits, w * h * DibSectionFactory.BytesPerPixel).Clear();
        }

        var metrics = new CursorMetrics(_currentDpiScale, w, h);
        _renderToDib(_ppvBits, style, metrics);

        ApplyPremultipliedAlpha(w, h);
        _lastRenderedStyle = style;
        return true;
    }

    private void UpdateDpiFromPoint(int x, int y)
    {
        IntPtr hMonitor = DpiHelper.GetMonitorFromPoint(x, y);
        (uint dpiX, uint _) = DpiHelper.GetRawDpi(hMonitor);
        double dpiScale = dpiX / (double)DpiHelper.BASE_DPI;

        if (Math.Abs(dpiScale - _currentDpiScale) > DpiScaleTolerance)
        {
            _currentWidth = 0;
            _currentHeight = 0;
            _lastRenderedStyle = null;
        }

        _currentDpiScale = dpiScale;
    }

    private void EnsureDib(CursorStyle style)
    {
        int targetSize = DpiHelper.Scale(style.BoundingBoxLogicalPx, _currentDpiScale);
        if (targetSize == _currentWidth && targetSize == _currentHeight && _currentBitmap is not null)
            return;

        if (!DibSectionFactory.TryCreate(_memDC, targetSize, targetSize, out var bitmap, out var ppvBits))
        {
            if (!_dibFailureLogged)
            {
                _dibFailureLogged = true;
                LogProvider.Sink?.Warning($"CreateDIBSection failed (cursor): {targetSize}x{targetSize}. Keeping previous DIB.");
            }
            return;
        }

        _dibFailureLogged = false;
        _ppvBits = ppvBits;
        _currentBitmap?.Dispose();
        _currentBitmap = bitmap;
        _currentWidth = targetSize;
        _currentHeight = targetSize;
        _dibWidth = targetSize;
        _dibHeight = targetSize;
        _lastRenderedStyle = null;
    }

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
                // 커서 헤일로 셰이더는 alpha 를 명시적으로 쓰므로 a==0 && RGB!=0 픽셀은 ShadeDib 의
                // round-down 부산물 (avgAlpha × 255 < 0.5). 메인 LayeredOverlayBase 의 동명 가드는
                // GDI AA 엣지 보존 목적으로 a=255 복구하지만, 커서 헤일로에선 그 픽셀이 fully-opaque
                // 점이 되어 외곽 잡티의 원인 — RGB 까지 0 으로 정리한다.
                if ((r | g | b) != 0)
                {
                    ptr[offset] = 0;
                    ptr[offset + 1] = 0;
                    ptr[offset + 2] = 0;
                }
                continue;
            }

            if (a == byte.MaxValue) continue;

            ptr[offset] = (byte)(b * a / 255);
            ptr[offset + 1] = (byte)(g * a / 255);
            ptr[offset + 2] = (byte)(r * a / 255);
        }
    }

    /// <param name="updateDisplayAlpha">
    /// true 면 <see cref="_displayAlpha"/> 갱신(의도 표시값). Hide/Prepare 의 임시 0 블리트는 false.
    /// </param>
    private void BlitOverlay(int x, int y, int displayW, int displayH, byte alpha, bool updateDisplayAlpha)
    {
        if (updateDisplayAlpha)
            _displayAlpha = alpha;
        if (_hwnd == IntPtr.Zero || _memDC == IntPtr.Zero) return;

        LayeredWindowBlit.Blit(_hwnd, _memDC, x, y, displayW, displayH, alpha);
    }
}
