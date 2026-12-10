using System;
using KoEnVue.App.Models;
using KoEnVue.Core.Windowing;

namespace KoEnVue.App.Config;

/// <summary>
/// 기본 상수값. 코드 전체에서 매직 넘버 대신 이 상수를 참조한다.
/// koenvue_config.json에서 오버라이드 가능한 값은 AppConfig 기본값에 정의하고,
/// 여기에는 코드 레벨 픽셀 오프셋/간격/타이밍 상수만 정의한다.
///
/// <para>
/// PR-11 D6: <c>partial</c> — <c>AppVersion</c> const 는 [Directory.Build.targets](../../Directory.Build.targets)
/// 의 <c>GenerateVersionConstants</c> Target 가 <c>obj/.../Version.g.cs</c> 로 emit 한
/// partial 조각에 정의된다. KoEnVue.csproj 의 <c>&lt;Version&gt;</c> 가 단일 진실원.
/// </para>
/// </summary>
internal static partial class DefaultConfig
{
    // === 배치 (px, DPI 스케일링 전 기본값) ===

    /// <summary>label 텍스트 좌우 패딩</summary>
    public const int LABEL_PADDING_X = 4;

    /// <summary>
    /// 모달 다이얼로그 (Settings / Cleanup / ScaleInput) 의 9pt 시스템 폰트 패밀리.
    /// <c>Core</c> 레이어 (<c>Win32DialogHelper</c> / <c>DialogShell</c>) 는 한국어 폰트
    /// 어휘를 알지 않도록 P6 게이트를 지키기 위해 본 상수가 App 측 단일 진실원이 된다.
    /// </summary>
    public const string DefaultDialogFontFamily = "맑은 고딕";

    /// <summary>
    /// 창 기준 모드 기본 앵커 코너.
    /// AppConfig.DefaultIndicatorPositionRelative가 null일 때 폴백.
    /// </summary>
    public const Corner DefaultRelativeCorner = Corner.BottomRight;

    /// <summary>
    /// 창 기준 모드 기본 위치 — 창의 앵커 코너 기준 X 오프셋.
    /// 음수 = 모서리에서 왼쪽으로.
    /// </summary>
    public const int DefaultRelativeOffsetX = -69;

    /// <summary>
    /// 창 기준 모드 기본 위치 — 창의 앵커 코너 기준 Y 오프셋 (양수 = 아래로, 음수 = 위로).
    /// </summary>
    public const int DefaultRelativeOffsetY = -58;

    /// <summary>
    /// 드래그 중 창 엣지 스냅 임계값 (DPI 스케일링 전 px).
    /// 한/영 배지 엣지와 타겟 엣지의 거리가 이 값 이하면 스냅.
    /// </summary>
    public const int SnapThresholdPx = 10;

    // === 애니메이션 타이밍 (ms) ===
    // 이름은 AppConfig 동등 필드와 일치시킨다 (N3) — AppConfig 의 init 디폴트에서 이 상수를
    // 참조하므로 한 곳에서 값을 변경하면 양쪽이 자동으로 동기화된다.

    /// <summary>페이드인 지속 시간 — <see cref="AppConfig.FadeInMs"/> 의 디폴트.</summary>
    public const int FadeInMs = 150;

    /// <summary>페이드아웃 지속 시간 — <see cref="AppConfig.FadeOutMs"/> 의 디폴트.</summary>
    public const int FadeOutMs = 400;

    /// <summary>IME 전환 시 확대 배율 — <see cref="AppConfig.HighlightScale"/> 의 디폴트.</summary>
    public const double HighlightScale = 1.3;

    /// <summary>확대 -> 원래 크기 복귀 시간 — <see cref="AppConfig.HighlightDurationMs"/> 의 디폴트.</summary>
    public const int HighlightDurationMs = 300;

    /// <summary>
    /// 애니메이션 프레임 간격.
    /// SetTimer uElapse 는 ~15.625ms 격자로 양자화되므로 15 → 실배달 ~15.6ms(≈64fps),
    /// 16 → ~30.8ms(≈32fps). 근거: docs/dev-notes/2026-07-22-settimer-tick-quantization.md
    /// </summary>
    public const uint AnimationFrameMs = 15;

    /// <summary>CAPS LOCK 폴링 간격 (메인 스레드 WM_TIMER 주기)</summary>
    public const uint CapsLockPollMs = 200;

    /// <summary>Dim 모드 투명도 감소 계수 (50%)</summary>
    public const double DimOpacityFactor = 0.5;

    // === 감지 ===

    /// <summary>감지 폴링 간격 — <see cref="AppConfig.PollIntervalMs"/> 의 디폴트.</summary>
    public const int PollIntervalMs = 80;

    /// <summary>
    /// 감지 루프 지수 백오프 가산치 — 연속 실패 시 tick 간격에 누적으로 더한다.
    /// 예: 실패 3회 후 Thread.Sleep(_config.PollIntervalMs + 600ms).
    /// </summary>
    public const int DetectionBackoffStepMs = 200;

    /// <summary>
    /// 감지 루프 지수 백오프 상한 — tick 간격 + backoff 합이 이 값을 넘지 않는다.
    /// 종료 신호(<c>_stopping</c>) 응답성을 위해 2초로 캡.
    /// </summary>
    public const int DetectionBackoffMaxMs = 2000;

    /// <summary>
    /// 시스템 필터 HIDE 디바운스 — 연속 이 폴링 수만큼 filtered 일 때만 HIDE 를 확정한다.
    /// 일부 창(파일 탐색기 CabinetWClass 등)은 포커스 전환 직후 hwndFocus 가 0↔정상 으로
    /// 진동(flip-flop)해 매 폴링 filtered↔non-filtered 가 뒤집히고, 애니메이션 ON 시 메인
    /// 인디가 깜박이다 FadingOut race 로 사라진 채 박제됐다. 단발 진동은 흡수하고 연속
    /// filtered(작업표시줄 등 실제 숨김 대상)만 HIDE → 약 PollIntervalMs×(N-1) 만큼 숨김 지연.
    /// </summary>
    public const int HideHysteresisPolls = 3;

    // === 앱 식별 ===

    /// <summary>
    /// 앱 표시명. 트레이 MessageBox 타이틀 등 사용자 노출 UI 의 단일 진실원.
    /// <see cref="UpdateRepoName"/> 와 값은 우연히 같으나 의미가 다르다 — 이건 앱 표시명,
    /// 그건 GitHub 레포명. 한쪽이 바뀌어도 다른 쪽이 따라가면 안 되므로 const 를 분리한다.
    /// </summary>
    public const string AppName = "KoEnVue";

    /// <summary>
    /// 고정 GUID. 트레이 아이콘 식별 + Mutex 이름에 사용.
    /// 크래시 복구(NIM_DELETE)에서 이전 찌꺼기를 정리하는 데 필수.
    /// </summary>
    public static readonly Guid AppGuid = new("B7E3F2A1-8C4D-4F6E-9A2B-1D5E7F3C8A9B");

    /// <summary>Mutex 이름: "KoEnVue_{GUID}"</summary>
    public static readonly string MutexName = $"KoEnVue_{AppGuid}";

    // AppVersion 은 Directory.Build.targets / GenerateVersionConstants Target 가 자동 생성하는
    // obj/.../Version.g.cs (partial DefaultConfig) 에 박힌다. csproj <Version> 만 바꾸면
    // PE 헤더 (AssemblyVersion/FileVersion/InformationalVersion 3종) 와 본 const 가 한 번에 정합.

    /// <summary>UpdateChecker 가 조회할 GitHub 레포 owner.</summary>
    public const string UpdateRepoOwner = "joujin-git";

    /// <summary>UpdateChecker 가 조회할 GitHub 레포 이름.</summary>
    public const string UpdateRepoName = "KoEnVue";

    // === 시스템 입력 프로세스 ===

    /// <summary>
    /// 시스템 입력 프로세스 — 시작 메뉴, 작업 표시줄 검색 창.
    /// 기본 위치를 포그라운드 창 중앙 상단으로 보정하여 가시성을 확보한다.
    /// 프로세스명 (확장자 없음, 대소문자 무관).
    /// </summary>
    public static readonly string[] SystemInputProcesses =
    [
        "StartMenuExperienceHost",
        "SearchHost",
        "SearchApp",
    ];

    /// <summary>
    /// 시작 메뉴·검색 창의 최상위 창 클래스. <b>이 클래스만으로 셸 패널이라 단정할 수 없다</b> — 같은 클래스의 최상위 창이
    /// <c>TextInputHost</c>(이모지·클립보드 패널)·<c>ShellExperienceHost</c>(알림 센터)·중단된 UWP 앱에도 있다(실측, 릴리즈 리뷰
    /// 5회차 — 평소엔 클로킹돼 포인터 판정에 안 잡힐 뿐). <c>SystemInputPanelProbe</c> 는 이 클래스로 먼저 거르고
    /// <see cref="IsSystemInputProcess"/> 로 프로세스까지 확인한다.
    /// </summary>
    public const string ShellCoreWindowClass = "Windows.UI.Core.CoreWindow";

    /// <summary>
    /// 시스템 입력 프로세스 여부. 위치 저장/복원 시 우회하기 위해 사용.
    /// 사용자가 인디를 시스템 창 위로 드래그해도 z-band 한계로 가려지므로
    /// 저장된 위치 대신 항상 기본 위치(창 중앙 상단)를 사용해야 한다.
    /// </summary>
    public static bool IsSystemInputProcess(string processName) =>
        ContainsIgnoreCase(SystemInputProcesses, processName);

    // === 바탕화면·작업 표시줄 표면 ===

    // 바탕화면·작업 표시줄 루트 클래스는 DefaultSystemHideClasses 의 일부이면서(FG 축 — 클릭해
    // 포커스가 넘어가면 배지를 숨김), 포인터 축에서는 대상별 숨김 예외로 쓰는 표면이다. 두 용도가 같은 이름을
    // 공유하도록 여기서 한 번만 정의한다. 감지 틱마다 조회하는 판정 테이블이라 호출마다 새 배열을 만드는
    // property 대신 private 필드로 두고, 밖에는 판정 함수만 노출한다.

    /// <summary>
    /// 바탕화면 루트 클래스. 포인터 축에서 한/영 배지·커서 헤일로 <b>모두</b> 숨기지 않는다 — 바탕화면은
    /// 맨 아래 창이라 topmost 오버레이가 가려지지 않는다 (2026-12-10 사용자 결정: 바탕화면에서도 헤일로 표시).
    /// </summary>
    private static readonly string[] DesktopClasses =
    [
        "Progman",
        "WorkerW",
    ];

    /// <summary>
    /// 작업 표시줄(주/보조 모니터) 루트 클래스. 포인터 축에서 한/영 배지만 숨기지 않는다. 커서 헤일로는
    /// 작업 표시줄이 활성화될 때마다 topmost 맨 위로 올라와 헤일로를 덮으므로 그 위에서 숨긴다 — 이 숨김은
    /// 고정 예외가 아니라 <see cref="DefaultSystemHideClasses"/>(<c>system_hide_classes</c>) 목록을 따른다.
    /// </summary>
    private static readonly string[] TaskbarClasses =
    [
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
    ];

    /// <summary>바탕화면 루트 클래스 여부 (대소문자 무관).</summary>
    public static bool IsDesktopClass(string className) =>
        ContainsIgnoreCase(DesktopClasses, className);

    /// <summary>작업 표시줄 루트 클래스 여부 (대소문자 무관).</summary>
    public static bool IsTaskbarClass(string className) =>
        ContainsIgnoreCase(TaskbarClasses, className);

    // === 화면 보호기 ===

    /// <summary>
    /// 화면 보호기 실행 파일 확장자. .NET <c>Process.ProcessName</c> 은 <c>.exe</c> 만 떼므로 화면 보호기는
    /// <c>scrnsave.scr</c> 처럼 확장자가 남는다. 창 클래스는 OS 언어별로 현지화되고(한국어 Windows 의
    /// 빈 화면 보호기는 한글 클래스명) 화면 보호기마다 달라 클래스로는 가려낼 수 없다. 직접 실행한
    /// 화면 보호기(<c>scrnsave.scr /s</c>)는 <c>SPI_GETSCREENSAVERRUNNING</c> 도 0 이라 프로세스가 유일한 단서다.
    /// </summary>
    private const string ScreenSaverExtension = ".scr";

    /// <summary>화면 보호기 프로세스 여부 (<see cref="ScreenSaverExtension"/>, 대소문자 무관).</summary>
    public static bool IsScreenSaverProcess(string processName) =>
        !string.IsNullOrEmpty(processName)
        && processName.EndsWith(ScreenSaverExtension, StringComparison.OrdinalIgnoreCase);

    // === 셸의 WinUI 팝업 (Win11 새 컨텍스트 메뉴) ===

    /// <summary>WinUI 3(Windows App SDK) 팝업 최상위 창 클래스 — 메뉴·드롭다운·플라이아웃이 이 창에 그려진다.</summary>
    private const string WinUiPopupClass = "Microsoft.UI.Content.PopupWindowSiteBridge";

    /// <summary>Windows 셸(탐색기) 프로세스 이름 (확장자 없음 — .NET <c>ProcessName</c> 형식).</summary>
    private const string ShellProcessName = "explorer";

    /// <summary>
    /// 셸(탐색기)이 띄운 WinUI 팝업인지 — Win11 새 컨텍스트 메뉴(바탕화면·탐색기 창)와 탐색기 명령 모음의 드롭다운이 이 창이다
    /// (실측 2026-12-10). 포인터 축은 이것을 클래식 메뉴(<c>#32768</c>)처럼 배지·헤일로 공통 숨김 표면으로 본다. 탐색기 창 안의 새
    /// 메뉴는 소유자가 탐색기 창(<c>CabinetWClass</c>, 숨김 대상 아님)이라 소유자 판정으로도 잡히지 않는다. 다른 앱의 WinUI 팝업은
    /// 대상이 아니다(PR-32 Tier D — 그 앱의 드롭다운·툴팁 위에서 숨기지 않는다). 고정 정책이라 설정으로 바꿀 수 없다.
    /// </summary>
    public static bool IsShellWinUiPopup(string className, string processName) =>
        string.Equals(className, WinUiPopupClass, StringComparison.OrdinalIgnoreCase)
        && string.Equals(processName, ShellProcessName, StringComparison.OrdinalIgnoreCase);

    private static bool ContainsIgnoreCase(string[] list, string value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        foreach (string item in list)
        {
            if (item.Equals(value, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    // === always 모드 ===

    /// <summary>always 모드 유휴 전환 타임아웃 — <see cref="AppConfig.AlwaysIdleTimeoutMs"/> 의 디폴트.</summary>
    public const int AlwaysIdleTimeoutMs = 3000;

    // === AppConfig 직접 디폴트 (PR-17) ===
    // 4-축 단일 진실원 (D7) 의 마지막 미참조 1-축 (AppConfig init) 회복.
    // 본 const 들은 AppConfig 의 해당 필드와 1:1 이름 일치 — Min/Max clamp 와 형제.

    // 외관 -- 스타일/크기
    public const int    LabelWidth         = 28;
    public const int    LabelHeight        = 24;
    public const int    LabelBorderRadius  = 6;
    public const int    BorderWidth        = 0;
    public const double IndicatorScale     = 2.0;
    public const int    FontSize           = 12;

    // 외관 -- 투명도
    public const double Opacity            = 0.85;
    public const double IdleOpacity        = 0.55;
    public const double ActiveOpacity      = 0.95;

    // 애니메이션
    public const int    SlideSpeedMs       = 500;

    // 표시 모드
    public const int    EventDisplayDurationMs = 2000;

    // 동작 -- 배치 (SnapThresholdPx 는 트리거 거리, SnapGapPx 는 스냅 후 가시 간격 — 의미 분리)
    public const int    SnapGapPx              = 10;

    // 시스템
    public const int    LogMaxSizeMb           = 1;

    // 고급 -- AdvancedConfig
    public const int    ForceTopmostIntervalMs = 5000;

    // 시스템 트레이 -- 빠른 투명도 프리셋 (트레이 메뉴 3단). AppConfig.TrayQuickOpacityPresets init +
    // Settings.EnsureSubObjects 폴백 + SettingsDialog getter fallback + SetPresetAt 확장 기본값의 단일 진실원.
    // property(=>) 라 호출마다 새 배열을 반환 — static readonly 배열 공유로 인한 의도치 않은 변형 위험 없음.
    public const  double TrayQuickOpacity1 = 0.95;
    public const  double TrayQuickOpacity2 = 0.85;
    public const  double TrayQuickOpacity3 = 0.6;
    public static double[] TrayQuickOpacityPresets => [TrayQuickOpacity1, TrayQuickOpacity2, TrayQuickOpacity3];

    // === AppConfig 색상/문자열/배열 디폴트 단일 진실원 (AUDIT 묶음 2, DUP-1) ===
    // AppConfig 의 init 디폴트 + Settings.EnsureSubObjects / ValidateAdvanced 의 null 폴백이 모두 본
    // const/property 를 참조한다. 이전엔 같은 리터럴이 양쪽에 흩어져 한쪽만 바꾸면 silent 불일치가 났다
    // (PR-17 이 numeric 만 단일화하고 남긴 비-numeric 축). 색상/문자열은 const, 배열은 property(=>) 라
    // 호출마다 새 배열 — static readonly 배열 공유로 인한 변형 위험 0 (TrayQuickOpacityPresets 패턴).

    // 상태 색상 (Hangul/English/NonKorean — 배경 Bg / 전경 Fg) + 테두리
    public const string DefaultHangulBg            = "#1A73E8";
    public const string DefaultHangulFg            = "#FFFFFF";
    public const string DefaultEnglishBg           = "#D97706";
    public const string DefaultEnglishFg           = "#FFFFFF";
    public const string DefaultNonKoreanBg         = "#6B7280";
    public const string DefaultNonKoreanFg         = "#FFFFFF";
    public const string DefaultBorderColor         = "#000000";
    // CapsLock 전용 색 — 한/영 어느 상태 색과도 겹치지 않게(보라). 커서 헤일로 바깥 띠 + 배지 테두리.
    // 예전엔 「반대 언어 색」이라 한글+CapsLock 이 영문처럼 보였다 (2026-11-04 사용자 보고).
    public const string DefaultCapsLockColor       = "#9333EA";

    // 한/영 배지 라벨 폰트/텍스트. DefaultDialogFontFamily 와 값은 같으나 의미 독립 (배지 폰트 vs 다이얼로그 폰트).
    public const string DefaultIndicatorFontFamily = "맑은 고딕";
    public const string DefaultHangulLabel         = "한";
    public const string DefaultEnglishLabel        = "En";
    public const string DefaultNonKoreanLabel      = "EN";

    // 오버레이 윈도우 클래스명 (AdvancedConfig.OverlayClassName 디폴트 + ValidateAdvanced 폴백).
    public const string DefaultOverlayClassName    = "KoEnVueOverlay";

    /// <summary>
    /// 앱 내부 창 클래스 이름 접두어(KoEnVueMain·KoEnVueSettingsDlg·KoEnVueSettingsViewport 등). <c>overlay_class_name</c>
    /// 이 이 접두어로 시작하면(기본값 제외) 거부한다 — 부팅 때 그 이름이 Program.WndProc 로 먼저 등록되면, 나중에
    /// 다이얼로그가 같은 이름을 등록할 때 "이미 있음" 으로 그 클래스를 재사용해 엉뚱한 WndProc 을 받는다. 설정 창이
    /// 닫히지 않는 채로 트레이가 영구히 막히거나, 스크롤 뷰포트끼리 메시지를 주고받다 스택 오버플로로 죽었다
    /// (bug-hunt 2026-11-05).
    /// </summary>
    public const string InternalClassNamePrefix = "KoEnVue";

    /// <summary>
    /// <c>overlay_class_name</c> 으로 쓰면 안 되는 시스템 컨트롤 클래스. 같은 이름의 앱 전용 클래스가 등록되면 이
    /// 프로세스 안의 해당 컨트롤 생성(다이얼로그의 버튼·입력칸 등)이 전부 우리 클래스로 바뀐다.
    /// </summary>
    private static readonly string[] ReservedSystemClassNames =
    [
        "Button", "ComboBox", "ComboLBox", "Edit", "ListBox", "MDIClient", "ScrollBar", "Static", "Message",
    ];

    /// <summary>
    /// <c>overlay_class_name</c> 으로 쓸 수 없는 이름인지 (대소문자 무관). 앱 내부 클래스(<see cref="InternalClassNamePrefix"/>,
    /// 기본값 제외)·시스템 컨트롤 클래스·셸 클래스(다른 앱의 <c>FindWindow</c> 가 최상위인 우리 배지를 잡는다)를 거른다.
    /// </summary>
    public static bool IsReservedWindowClassName(string name) =>
        (name.StartsWith(InternalClassNamePrefix, StringComparison.OrdinalIgnoreCase)
            && !name.Equals(DefaultOverlayClassName, StringComparison.OrdinalIgnoreCase))
        || ContainsIgnoreCase(ReservedSystemClassNames, name)
        || ContainsIgnoreCase(DefaultSystemHideClasses, name);

    // 시스템 숨김 클래스/프로세스 (메인 SystemFilter FG 축 + OverlaySuppressProbe WFP 축 공용 기본 목록).
    // 단 WFP 축에서 앞의 바탕화면 2종(IsDesktopClass)은 배지·헤일로 모두, 작업 표시줄 2종(IsTaskbarClass)은
    // 한/영 배지만 매칭하지 않는다. #32768(PopupMenuClass) 은 FG 목록에 넣지 않고 프로브 전용(PR-32) — FG
    // 미변경 메뉴는 WFP 축.
    public static string[] DefaultSystemHideClasses =>
        [.. DesktopClasses, .. TaskbarClasses, "XamlExplorerHostIslandWindow_WASDK", "TopLevelWindowForOverflowXamlIsland", "ControlCenterWindow"];
    public static string[] DefaultSystemHideProcesses => ["ShellExperienceHost"];

    // === Validate clamp / SettingsDialog field range — Min/Max 단일 진실원 (D7) ===
    // Settings.Validate 의 Math.Clamp 인자와 SettingsDialog.Fields.cs 의 min/max 인자를 모두 본 const
    // 참조로 통일한다. 두 곳에 같은 리터럴을 두면 한 쪽만 변경됐을 때 다이얼로그 입력 → Validate 클램프
    // 의 silent 보정 가능성이 생긴다.

    public const int    MinPollMs                = 50;
    public const int    MaxPollMs                = 500;
    public const int    MinEventDisplayMs        = 500;
    public const int    MaxEventDisplayMs        = 10000;
    public const int    MinAlwaysIdleMs          = 1000;
    public const int    MaxAlwaysIdleMs          = 30000;
    public const double MinOpacity               = 0.1;
    public const double MaxOpacity               = 1.0;
    public const double MinHighlightScale        = 1.0;
    public const double MaxHighlightScale        = 2.0;
    public const int    MinFadeMs                = 0;
    public const int    MaxFadeMs                = 2000;
    public const int    MinSnapGapPx             = 0;
    public const int    MaxSnapGapPx             = 10;
    public const int    MinFontSize              = 8;
    public const int    MaxFontSize              = 36;
    public const int    MinLabelWidth            = 16;
    public const int    MaxLabelWidth            = 128;
    public const int    MinLabelHeight           = 12;
    public const int    MaxLabelHeight           = 96;
    public const int    MinLabelBorderRadius     = 0;
    public const int    MaxLabelBorderRadius     = 48;
    public const int    MinBorderWidth           = 0;
    public const int    MaxBorderWidth           = 8;
    public const double MinIndicatorScale        = 1.0;
    public const double MaxIndicatorScale        = 5.0;
    public const int    MinLogMaxSizeMb          = 1;
    public const int    MaxLogMaxSizeMb          = 100;
    public const int    MinForceTopmostMs        = 0;
    public const int    MaxForceTopmostMs        = 60000;

    // === 커서 헤일로 (D7 — Settings.Validate clamp + SettingsDialog field range 단일 진실원) ===
    // AppConfig 의 init 디폴트가 이 const 를 참조하므로 한 곳에서 값을 변경하면 양쪽이 자동 동기화.

    public const bool   CursorIndicatorEnabled     = true;
    public const bool   CursorAlwaysShow           = true;
    public const int    CursorOuterRadius          = 96;
    public const int    CursorMiddleRadius         = 20;
    public const int    CursorInnerRadius          = 10;
    public const int    CursorCoreThickness        = 1;
    public const int    CursorHaloThickness        = 12;
    public const double CursorHaloOpacity          = 0.5;
    // 커서 비움 반지름 (logical px) — 안개 모드에서 커서 바로 주변 글자가 뿌옇게 보이지 않도록 이 안쪽은 안개 0.
    // 0 = 끔. 바깥으로 CursorClearFadeWidth 에 걸쳐 안개가 서서히 나타난다 (2026-11-04 사용자 요청).
    public const int    CursorClearRadius          = 48;
    public const int    CursorClearFadeWidth       = 16;
    public const int    CursorIdleDelayMs          = 100;
    public const int    CursorMotionThresholdPx    = 5;

    // 전환 효과 (IME 한↔영 변경 시 스케일 팝) — 한/영 배지 ChangeHighlight/HighlightScale/HighlightDurationMs 와 평행.
    public const bool   CursorChangeHighlight      = true;
    public const double CursorHighlightScale       = 1.3;
    public const int    CursorHighlightDurationMs  = 300;

    public const int    MinCursorOuterRadius       = 8;
    public const int    MaxCursorOuterRadius       = 96;
    public const int    MinCursorMiddleRadius      = 6;
    public const int    MaxCursorMiddleRadius      = 80;
    public const int    MinCursorInnerRadius       = 4;
    public const int    MaxCursorInnerRadius       = 64;
    public const int    MinCursorCoreThickness     = 1;
    public const int    MaxCursorCoreThickness     = 8;
    public const int    MinCursorHaloThickness     = 0;
    public const int    MaxCursorHaloThickness     = 12;
    public const double MinCursorHaloOpacity       = 0.0;
    public const double MaxCursorHaloOpacity       = 1.0;
    public const int    MinCursorClearRadius       = 0;
    public const int    MaxCursorClearRadius       = 96;
    public const int    MinCursorIdleDelayMs       = 0;
    public const int    MaxCursorIdleDelayMs       = 2000;
    public const int    MinCursorMotionThresholdPx = 1;
    public const int    MaxCursorMotionThresholdPx = 32;

    public const double MinCursorHighlightScale       = 1.0;
    public const double MaxCursorHighlightScale        = CursorStyle.MaxHighlightScale;  // 팝 상한 = bbox 기준 (Core 단일 진실원)
    public const int    MinCursorHighlightDurationMs   = 0;
    public const int    MaxCursorHighlightDurationMs   = 2000;

    /// <summary>커서 헤일로 마우스 모션 폴링 주기 (정지 검출 모드 — 50ms).</summary>
    public const uint   CursorMotionPollMs         = 50;

    /// <summary>
    /// 커서 헤일로 마우스 모션 폴링 주기 (항상 표시 모드).
    /// SetTimer uElapse 양자화: 15 → 실배달 ~15.6ms(≈64fps), 16 → ~30.8ms(≈32fps).
    /// 근거: docs/dev-notes/2026-07-22-settimer-tick-quantization.md
    /// </summary>
    public const uint   CursorAlwaysPollMs         = 15;

    /// <summary>
    /// 이동 딤(AlwaysShow) 전용 맨해튼 δ 임계 — 숨김 모드 <see cref="CursorMotionThresholdPx"/> 와 분리.
    /// δ &gt; 이 값이면 즉시 딤. 1 → 틱당 ≥2px(~128 px/s @15ms)부터 저속 이동도 딤.
    /// </summary>
    public const int    CursorMotionDimThresholdPx = 1;

    /// <summary>
    /// 이동 중 시인성 저하(PR-29/30) — Full 복귀까지 연속 정지 틱 수.
    /// CursorAlwaysPollMs≈15ms 기준 8틱 ≈ 125ms — 명확히 멈춘 뒤에만 또렷하게.
    /// </summary>
    public const int    CursorMotionDimSettlePolls = 8;

    /// <summary>커서 표시 방식 디폴트 — 항상 흐릿하게 (PR-31).</summary>
    public const CursorDisplayMode CursorDisplayModeDefault = CursorDisplayMode.Soft;

    /// <summary>
    /// Soft/Motion 안개 알파 기준 — 세 원에 거의 동일 적용.
    /// 창 SourceConstantAlpha 는 Full 유지. 사용자 체감 디폴트(publish config).
    /// </summary>
    public const double CursorMotionAlpha          = 0.55;
    /// <summary>Soft/Motion 안개 강도(0=선명하게, 1=최대 소프트). 사용자 체감 디폴트.</summary>
    public const double CursorMotionSoftness       = 0.8;

    /// <summary>soft=1 일 때 가우시안 σ = baseHaloHalf × 이 값 (클수록 더 흐림).</summary>
    public const double CursorMotionFogSigmaMul    = 14.0;
    /// <summary>이동 딤 시 DIB 여유 (logical px) — σ가 bbox를 넘지 않게.</summary>
    public const int    CursorMotionFogPadLogicalPx = 28;

    /// <summary>이동 중 원별 알파 배수 — 세 원 거의 균일(안개).</summary>
    public const double CursorMotionRingInnerFactor  = 1.00;
    public const double CursorMotionRingMiddleFactor = 0.97;
    public const double CursorMotionRingOuterFactor  = 0.94;

    public const double MinCursorMotionAlpha       = 0.04;
    public const double MaxCursorMotionAlpha       = 1.0;
    public const double MinCursorMotionSoftness    = 0.0;
    public const double MaxCursorMotionSoftness    = 1.0;

    /// <summary>가우시안 안개 흰색 혼합 기저 (soft=0 일 때 whiteness).</summary>
    public const double CursorFogWhitenessBase     = 0.45;
    /// <summary>soft=1 일 때 추가로되는 흰색 비중 폭 — whiteness = Base + SoftSpan * soft.</summary>
    public const double CursorFogWhitenessSoftSpan = 0.40;

    /// <summary>
    /// 커서 헤일로 HWND_TOPMOST 재적용 주기 (ms). 항상 표시 모드 + 정지 검출 모드(가시 상태)
    /// 양쪽에서 다른 topmost 창(풀스크린/토스트/UAC)이 위로 올라와도 복구하도록 주기 재적용.
    /// 한/영 배지의 <see cref="ForceTopmostIntervalMs"/>(5000) 와 같은 기본값이나 의미 분리 —
    /// 커서/메인 주기를 독립 조정 가능. 0 이면 주기 재적용 비활성 (첫 표시 set 만 유지).
    /// <para>셸 UI(작업 표시줄/시작/검색) 위에서는 커서 헤일로를 아예 숨기므로(<c>CursorOverlay.IsOverShellUi</c>),
    /// 그 영역 가려짐 대응으로 짧게 둘 필요가 없다 — 풀스크린/토스트/UAC 복구 목적의 5초가 적합.</para>
    /// </summary>
    public const int    CursorForceTopmostIntervalMs = 5000;

    // === 설정 파일 ===

    /// <summary>설정 파일명 (exe 디렉토리에 생성됨 — 완전 포터블).</summary>
    public const string ConfigFileName = "koenvue_config.json";

    /// <summary>
    /// 설정 파일 변경 감지 간격(ms). <b>시간 기준</b>이다 — 예전엔 "62폴링" 이라 80ms 폴링일 때만 5초였고,
    /// <c>poll_interval_ms</c> 500 이면 31초, 감지 루프 백오프가 겹치면 2분 넘게 반영이 늦었다(bug-hunt 2026-11-05).
    /// </summary>
    public const int ConfigCheckIntervalMs = 5000;

    /// <summary>
    /// 파싱할 수 없는 설정 파일을 앱이 덮어쓰기 전에 보관하는 사본의 확장자 — <c>koenvue_config.json.broken</c>.
    /// 사용자가 편집하다 깨뜨린 파일을 트레이 조작 한 번이 기본값으로 덮어 사라지게 하지 않는다(bug-hunt 2026-11-05).
    /// </summary>
    public const string BrokenConfigBackupSuffix = ".broken";

    /// <summary><c>indicator_positions</c> 항목 값의 길이 — [x, y]. 로드 정리와 조회 가드가 공유한다.</summary>
    public const int FixedPositionEntryLength = 2;

    /// <summary><c>indicator_positions_relative</c> 항목 값의 길이 — [corner, deltaX, deltaY].</summary>
    public const int RelativePositionEntryLength = 3;

    // === IME 감지 ===

    /// <summary>SendMessageTimeout 타임아웃 (ms)</summary>
    public const uint ImeMessageTimeoutMs = 100;

    // === 시스템 권한 (UIPI / admin 콘솔 IME) ===

    /// <summary>
    /// admin 권한 자동 elevation 기본값. false = asInvoker 그대로 (PR-03 정책 보존).
    /// true 시 자체 elevation (단일 실행, UAC 1회) + schtasks /RL HIGHEST (부팅 자동, UAC 0)
    /// 분담으로 UIPI 차단 우회. <see cref="AppConfig.AdminElevation"/> 의 디폴트.
    /// 상세: docs/improvement-plan/PR-15-admin-elevation.md
    /// </summary>
    public const bool AdminElevation = false;

}
