using System.Reflection;
using KoEnVue.Core.Native;
using Xunit;

namespace KoEnVue.Tests.Unit;

/// <summary>
/// 배지 오른쪽 클릭 = 트레이 메뉴 (2026-12-10). 실제 메뉴는 메시지 루프와 포그라운드가 필요해 단위로 띄우지 않는다 —
/// <c>_hwndMain</c> 을 Zero 로 두면 <c>Tray.ShowMenu</c> 가 첫 줄에서 돌아가므로, 메뉴 열기 경로를 탔는지는 그 경로가 남기는
/// 「메뉴를 열 때의 설정 파일 변경 세대」 기록으로 본다. <c>Program</c> 정적 필드를 쓰므로 <see cref="WindowLifecycleTests"/>
/// 컬렉션에서 직렬 실행한다.
/// </summary>
[Collection(nameof(WindowLifecycleTests))]
public class BadgeContextMenuTests
{
    private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;

    private static readonly Type ProgramType =
        typeof(KoEnVue.Core.Logging.LogLevel).Assembly.GetType("KoEnVue.Program")
        ?? throw new InvalidOperationException("KoEnVue.Program not found.");

    private static FieldInfo Field(string name) =>
        ProgramType.GetField(name, PrivateStatic)
        ?? throw new InvalidOperationException($"Program.{name} not found — 필드명이 바뀌었으면 테스트도 갱신할 것.");

    private static readonly IntPtr FakeOverlay = 0x2222;
    private static readonly IntPtr FakeCursor = 0x3333;
    private const int Generation = 7;

    [Fact]
    public void 배지_오른쪽_클릭만_메뉴를_연다()
    {
        string[] names = ["_hwndMain", "_hwndOverlay", "_hwndCursorOverlay", "_fileConfigGeneration",
            "_fileConfigGenerationAtMenuOpen", "_overlayDragPending"];
        var saved = names.ToDictionary(n => n, n => Field(n).GetValue(null));
        MethodInfo wndProc = ProgramType.GetMethod("WndProcCore", PrivateStatic)!;
        FieldInfo atOpen = Field("_fileConfigGenerationAtMenuOpen");
        IntPtr RightUp(IntPtr hwnd) =>
            (IntPtr)wndProc.Invoke(null, [hwnd, Win32Constants.WM_RBUTTONUP, IntPtr.Zero, IntPtr.Zero])!;
        try
        {
            Field("_hwndMain").SetValue(null, IntPtr.Zero);       // ShowMenu 가 실제 메뉴를 띄우지 않게
            Field("_hwndOverlay").SetValue(null, FakeOverlay);
            Field("_hwndCursorOverlay").SetValue(null, FakeCursor);
            Field("_fileConfigGeneration").SetValue(null, Generation);
            Field("_overlayDragPending").SetValue(null, false);

            // 배지 오른쪽 클릭 → 메뉴 열기 경로. 수정 전에는 WM_RBUTTONUP 을 처리하지 않아 기록이 남지 않았다(음성 대조).
            atOpen.SetValue(null, 0);
            Assert.Equal(IntPtr.Zero, RightUp(FakeOverlay));
            Assert.Equal(Generation, (int)atOpen.GetValue(null)!);

            // 헤일로 창(입력 투명) 등 다른 창의 오른쪽 클릭은 메뉴와 무관하다.
            atOpen.SetValue(null, 0);
            RightUp(FakeCursor);
            Assert.Equal(0, (int)atOpen.GetValue(null)!);

            // 왼쪽 버튼을 누른 채(드래그·클릭 숨김 판정 중)면 그 흐름과 섞지 않는다.
            Field("_overlayDragPending").SetValue(null, true);
            atOpen.SetValue(null, 0);
            Assert.Equal(IntPtr.Zero, RightUp(FakeOverlay));
            Assert.Equal(0, (int)atOpen.GetValue(null)!);
        }
        finally
        {
            foreach ((string n, object? v) in saved) Field(n).SetValue(null, v);
        }
    }
}
