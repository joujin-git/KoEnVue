using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using KoEnVue.App.Models;
using KoEnVue.App.Messaging;
using KoEnVue.Core.Config;
using KoEnVue.Core.Logging;
using KoEnVue.Core.Native;
using KoEnVue.Core.Windowing;

namespace KoEnVue.App.Config;

/// <summary>
/// koenvue_config.json 로드/저장/핫 리로드/마이그레이션/검증 + 앱별 프로필.
/// 파이프라인 본체(MergeWithDefaults → Deserialize → EnsureSubObjects →
/// EnsureIndicatorPositions → Migrate → Validate → ApplyTheme)는
/// <see cref="JsonSettingsManager{T}"/> 가 Core 레벨에서 수행하고,
/// 본 정적 파사드는 AppConfig 특화 훅 바인딩과 앱 프로필 LRU 캐시만 담당한다.
/// </summary>
internal static class Settings
{
    // ================================================================
    // 상수
    // ================================================================

    /// <summary>앱 프로필 LRU 캐시 최대 크기.</summary>
    private const int ProfileCacheMaxSize = 50;

    /// <summary>
    /// title 매칭 모드에서 앱 프로필 키(Regex 패턴) 평가 타임아웃.
    /// koenvue_config.json 이 user-writable 이라 악의적 패턴으로 ReDoS 공격이 가능하므로 상한을 둔다.
    /// 100 ms 면 정상 패턴에는 충분히 여유가 있고 지수 백트래킹은 금방 컷오프된다.
    /// </summary>
    private static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromMilliseconds(100);

    // ================================================================
    // 상태
    // ================================================================

    // 감지 스레드(CheckConfigFileChange)와 메인 스레드(Load/Save)가 공유. volatile로 가시성 확보.
    private static volatile AppSettingsManager? _manager;

    // 앱 프로필 LRU 캐시 (감지 스레드 읽기 + 메인 스레드 클리어).
    //
    // **값에 계산 당시의 global 인스턴스를 함께 담는다.** 세대 카운터만으로는 §D 의 실제 창이 닫히지
    // 않는다 — 감지 스레드는 틱 시작에 `AppConfig cfg = host.GetConfig()` 를 스냅샷하고 Win32 조회를
    // 여럿 거친 뒤에야 ResolveForApp 을 부르므로, **호출자가 넘긴 global 이 이미 무효화 이전 값**일 수
    // 있다. 그 경우 계산 중 무효화가 없었어도(세대 동일) 옛 global 로 머지한 결과가 빈 캐시에 꽂힌다
    // (릴리즈 리뷰 2026-08-01 확정 #7, 단위 테스트로 실측 재현).
    //
    // AppConfig 는 record 라 `with` 마다 새 인스턴스다. 참조 동등성으로 "이 결과가 지금 쓰는 global 에서
    // 나온 것인가" 를 정확히 판정할 수 있고, 어긋나면 미스로 떨어져 **자기치유**된다 — 세대 카운터에는
    // 없던 성질이다.
    private static readonly Dictionary<string, (AppConfig? Value, AppConfig Global)> _profileCache = new();
    private static readonly LinkedList<string> _profileLruOrder = new();
    private static readonly object _profileCacheLock = new();

    /// <summary>
    /// 캐시 세대. <see cref="ClearProfileCache"/> 가 증가시킨다. <see cref="ResolveForApp"/> 는
    /// 값 계산을 <b>락 밖에서</b> 하므로(수 ms 걸릴 수 있다) 그 사이에 무효화가 일어날 수 있는데,
    /// 세대를 비교하지 않으면 <b>옛 global 로 머지된 결과가 무효화 이후에 꽂혀 영구 stale</b> 이 된다
    /// — 캐시 키가 config 와 무관해 자기치유도 없었다 (AUDIT-2026-07-30 §D).
    /// 체감 증상: config 를 저장했는데 특정 앱에서만 옛 색·크기가 계속 나온다.
    /// 접근은 전부 <see cref="_profileCacheLock"/> 아래.
    /// </summary>
    private static int _profileCacheGeneration;

    // MergeProfile 고속 경로: 직렬화된 global 의 스냅샷을 캐시. global 인스턴스 바뀌면 무효화.
    // **두 스레드가 읽고 쓴다** — 감지 스레드(매 틱 ResolveForApp)와 메인 스레드(TryResolveCurrent·ResolveCurrent·
    // Tray.EffectivePositionMode·드래그 저장·ImeStatus 해석기가 모두 ResolveForApp → MergeProfile 을 탄다). 접근은 전부
    // _profileCacheLock 아래이고, 그 잠금을 걷어내면 두 스레드가 다른 global 로 이 쌍을 덮는다. (종전 주석 「감지 스레드 전용」은
    // 틀렸다 — bug-hunt 2026-12-10.)
    private static AppConfig? _cachedGlobalForJson;
    private static string? _cachedGlobalJson;

    // ================================================================
    // Public 속성
    // ================================================================

    /// <summary>
    /// 현재 활성 config 파일 경로. <see cref="PortablePath.ResolveConfigPath"/> 가 결정 — exe 폴더가
    /// writable 이면 <c>BaseDirectory\koenvue_config.json</c>, 아니면 <c>%LOCALAPPDATA%\KoEnVue\koenvue_config.json</c>.
    /// </summary>
    public static string? ConfigFilePath => _manager?.FilePath;

    // ================================================================
    // Load — PortablePath 가 BaseDirectory ↔ %LOCALAPPDATA% fallback 결정
    // ================================================================

    /// <summary>
    /// koenvue_config.json 을 로드. 경로 결정은 <see cref="PortablePath.ResolveConfigPath"/>.
    /// - 파일 존재 + 정상: 로드
    /// - 파일 존재 + 파싱 실패: 덮어쓰지 않고 기본값 반환 (복구 가능성 보존). mtime 갱신으로 폴링 스팸 차단.
    /// - 파일 없음: 기본값을 즉시 디스크에 생성 (포터블 UX: exe만 있어도 koenvue_config.json이 바로 나타남).
    /// </summary>
    public static AppConfig Load()
    {
        string path = PortablePath.ResolveConfigPath();
        _manager ??= new AppSettingsManager(path, AppConfigJsonContext.Default.AppConfig);
        return _manager.Load();
    }

    /// <summary>
    /// <see cref="Load"/> 와 같되 파싱 실패를 <c>false</c> 로 알린다. **핫리로드 경로는 반드시 이쪽을
    /// 써야 한다** — 실패 시 반환되는 디폴트를 채택하면 이후 저장 경로가 그것을 디스크에 확정해
    /// 사용자 설정이 전멸한다 (AUDIT-2026-07-30 §G). 부팅처럼 유지할 기존 인스턴스가 없는 경로만
    /// <see cref="Load"/> 를 쓴다.
    /// </summary>
    public static bool TryLoad(out AppConfig config)
    {
        string path = PortablePath.ResolveConfigPath();
        _manager ??= new AppSettingsManager(path, AppConfigJsonContext.Default.AppConfig);
        return _manager.TryLoad(out config);
    }

    // ================================================================
    // Save — NF-25: 저장 실패 시 인메모리 유지
    // ================================================================

    /// <summary>
    /// koenvue_config.json 저장. path 미지정 시 현재 활성 경로 또는 <see cref="PortablePath.ResolveConfigPath"/>
    /// 가 결정한 기본 경로 사용.
    /// </summary>
    /// <returns>
    /// 디스크에 확정된 설정. 3-way 병합이 일어났으면 <paramref name="config"/> 와 다르다 —
    /// <b>호출자는 이 값을 `_config` 에 반영해야 한다.</b> 반환값을 버리면 병합 결과가 메모리에 없는
    /// 채로 mtime 이 self-bump 되어 핫리로드도 돌지 않고, 다음 저장이 옛 값으로 사용자 편집을 다시
    /// 덮는다 (릴리즈 리뷰 2026-08-01 확정 #1·#3·#5).
    /// </returns>
    public static AppConfig Save(AppConfig config, string? path = null)
    {
        if (_manager is null || (path is not null && path != _manager.FilePath))
        {
            string targetPath = path ?? PortablePath.ResolveConfigPath();
            _manager = new AppSettingsManager(targetPath, AppConfigJsonContext.Default.AppConfig);
        }
        return _manager.Save(config);
    }

    /// <summary>
    /// 마지막 로드(<see cref="Load"/>·<see cref="TryLoad"/>)가 실패한 이유. 핫리로드·부팅이 사용자에게 알릴지 정한다 —
    /// <see cref="LoadFailure.Content"/> 만 사용자가 고쳐야 하는 문제다.
    /// </summary>
    public static LoadFailure LastLoadFailure => _manager?.LastLoadFailure ?? LoadFailure.None;

    /// <summary>
    /// 저장 실패로 디스크에 닿지 못한 인메모리 변경이 남아 있는지. 핫리로드는 이때 디스크 내용으로 통째 교체하지 말고
    /// 그 변경을 디스크 위에 병합해야 한다 (bug-hunt 2026-11-05).
    /// </summary>
    public static bool HasUnsavedChanges => _manager?.HasUnsavedChanges ?? false;

    /// <summary>디스크의 설정 파일이 지금 JSON 으로 읽히는지 (문법만, 값 검증 없음).</summary>
    public static bool IsDiskContentParsable() => _manager?.IsDiskContentParsable() ?? false;

    // ================================================================
    // Validate — 범위 클램핑 (앱 프로필 머지 등에서 직접 호출됨)
    // ================================================================

    /// <summary>
    /// 모든 수치 설정값을 유효 범위로 클램핑하고 enum 필드는 정의된 멤버인지 검증해 기본값으로
    /// 폴백한다. 에러 아닌 조용한 보정.
    /// </summary>
    public static AppConfig Validate(AppConfig config)
    {
        return config with
        {
            // 감지
            PollIntervalMs = Math.Clamp(config.PollIntervalMs, DefaultConfig.MinPollMs, DefaultConfig.MaxPollMs),

            // 표시
            EventDisplayDurationMs = Math.Clamp(config.EventDisplayDurationMs, DefaultConfig.MinEventDisplayMs, DefaultConfig.MaxEventDisplayMs),
            AlwaysIdleTimeoutMs = Math.Clamp(config.AlwaysIdleTimeoutMs, DefaultConfig.MinAlwaysIdleMs, DefaultConfig.MaxAlwaysIdleMs),

            // 투명도
            Opacity = Math.Clamp(config.Opacity, DefaultConfig.MinOpacity, DefaultConfig.MaxOpacity),
            IdleOpacity = Math.Clamp(config.IdleOpacity, DefaultConfig.MinOpacity, DefaultConfig.MaxOpacity),
            ActiveOpacity = Math.Clamp(config.ActiveOpacity, DefaultConfig.MinOpacity, DefaultConfig.MaxOpacity),

            // 애니메이션
            HighlightScale = Math.Clamp(config.HighlightScale, DefaultConfig.MinHighlightScale, DefaultConfig.MaxHighlightScale),
            FadeInMs = Math.Clamp(config.FadeInMs, DefaultConfig.MinFadeMs, DefaultConfig.MaxFadeMs),
            FadeOutMs = Math.Clamp(config.FadeOutMs, DefaultConfig.MinFadeMs, DefaultConfig.MaxFadeMs),
            HighlightDurationMs = Math.Clamp(config.HighlightDurationMs, DefaultConfig.MinFadeMs, DefaultConfig.MaxFadeMs),
            SlideSpeedMs = Math.Clamp(config.SlideSpeedMs, DefaultConfig.MinFadeMs, DefaultConfig.MaxFadeMs),

            // 스냅
            SnapGapPx = Math.Clamp(config.SnapGapPx, DefaultConfig.MinSnapGapPx, DefaultConfig.MaxSnapGapPx),

            // 크기
            FontSize = Math.Clamp(config.FontSize, DefaultConfig.MinFontSize, DefaultConfig.MaxFontSize),
            LabelWidth = Math.Clamp(config.LabelWidth, DefaultConfig.MinLabelWidth, DefaultConfig.MaxLabelWidth),
            LabelHeight = Math.Clamp(config.LabelHeight, DefaultConfig.MinLabelHeight, DefaultConfig.MaxLabelHeight),
            LabelBorderRadius = Math.Clamp(config.LabelBorderRadius, DefaultConfig.MinLabelBorderRadius, DefaultConfig.MaxLabelBorderRadius),
            BorderWidth = Math.Clamp(config.BorderWidth, DefaultConfig.MinBorderWidth, DefaultConfig.MaxBorderWidth),
            IndicatorScale = Math.Round(Math.Clamp(config.IndicatorScale, DefaultConfig.MinIndicatorScale, DefaultConfig.MaxIndicatorScale), 1),

            // 커서 헤일로
            CursorOuterRadius = Math.Clamp(config.CursorOuterRadius, DefaultConfig.MinCursorOuterRadius, DefaultConfig.MaxCursorOuterRadius),
            CursorMiddleRadius = Math.Clamp(config.CursorMiddleRadius, DefaultConfig.MinCursorMiddleRadius, DefaultConfig.MaxCursorMiddleRadius),
            CursorInnerRadius = Math.Clamp(config.CursorInnerRadius, DefaultConfig.MinCursorInnerRadius, DefaultConfig.MaxCursorInnerRadius),
            CursorCoreThickness = Math.Clamp(config.CursorCoreThickness, DefaultConfig.MinCursorCoreThickness, DefaultConfig.MaxCursorCoreThickness),
            CursorHaloThickness = Math.Clamp(config.CursorHaloThickness, DefaultConfig.MinCursorHaloThickness, DefaultConfig.MaxCursorHaloThickness),
            CursorHaloOpacity = Math.Clamp(config.CursorHaloOpacity, DefaultConfig.MinCursorHaloOpacity, DefaultConfig.MaxCursorHaloOpacity),
            CursorClearRadius = Math.Clamp(config.CursorClearRadius, DefaultConfig.MinCursorClearRadius, DefaultConfig.MaxCursorClearRadius),
            CursorIdleDelayMs = Math.Clamp(config.CursorIdleDelayMs, DefaultConfig.MinCursorIdleDelayMs, DefaultConfig.MaxCursorIdleDelayMs),
            CursorMotionThresholdPx = Math.Clamp(config.CursorMotionThresholdPx, DefaultConfig.MinCursorMotionThresholdPx, DefaultConfig.MaxCursorMotionThresholdPx),
            CursorHighlightScale = Math.Clamp(config.CursorHighlightScale, DefaultConfig.MinCursorHighlightScale, DefaultConfig.MaxCursorHighlightScale),
            CursorHighlightDurationMs = Math.Clamp(config.CursorHighlightDurationMs, DefaultConfig.MinCursorHighlightDurationMs, DefaultConfig.MaxCursorHighlightDurationMs),
            CursorMotionAlpha = Math.Clamp(config.CursorMotionAlpha, DefaultConfig.MinCursorMotionAlpha, DefaultConfig.MaxCursorMotionAlpha),
            CursorMotionSoftness = Math.Clamp(config.CursorMotionSoftness, DefaultConfig.MinCursorMotionSoftness, DefaultConfig.MaxCursorMotionSoftness),

            // 시스템
            LogMaxSizeMb = Math.Clamp(config.LogMaxSizeMb, DefaultConfig.MinLogMaxSizeMb, DefaultConfig.MaxLogMaxSizeMb),

            // Enum — koenvue_config.json 수작업 편집이나 구버전 스키마로 정의되지 않은 정수가 들어오면
            // 기본값으로 폴백. STJ 소스 생성기가 integer enum 을 (EnumType)raw 캐스트로
            // 역직렬화하므로 BCL 레벨 범위 체크가 부재한다.
            DisplayMode = EnumOrDefault(config.DisplayMode, DisplayMode.Always),
            FontWeight = EnumOrDefault(config.FontWeight, FontWeight.Bold),
            Theme = EnumOrDefault(config.Theme, Theme.Custom),
            DetectionMethod = EnumOrDefault(config.DetectionMethod, DetectionMethod.Auto),
            NonKoreanIme = EnumOrDefault(config.NonKoreanIme, NonKoreanImeMode.Hide),
            AppProfileMatch = EnumOrDefault(config.AppProfileMatch, AppProfileMatch.Process),
            AppFilterMode = EnumOrDefault(config.AppFilterMode, AppFilterMode.Blacklist),
            TrayClickAction = EnumOrDefault(config.TrayClickAction, TrayClickAction.Toggle),
            LogLevel = EnumOrDefault(config.LogLevel, LogLevel.Info),
            Language = EnumOrDefault(config.Language, AppLanguage.Auto),
            PositionMode = EnumOrDefault(config.PositionMode, PositionMode.Window),
            DragModifier = EnumOrDefault(config.DragModifier, DragModifier.None),
            CursorDisplayMode = EnumOrDefault(config.CursorDisplayMode, DefaultConfig.CursorDisplayModeDefault),

            // 중첩 record 의 Corner — null 이면 건너뜀.
            DefaultIndicatorPosition = ValidateDefaultPosition(config.DefaultIndicatorPosition),
            DefaultIndicatorPositionRelative = ValidateRelativePosition(config.DefaultIndicatorPositionRelative),

            // 고급 — overlay_class_name 은 RegisterClassExW 에 그대로 전달되므로 비정상 값
            // (빈 문자열·과도한 길이·제어문자) 차단. 위반 시 디폴트로 폴백.
            Advanced = ValidateAdvanced(config.Advanced),
        };
    }

    private static T EnumOrDefault<T>(T value, T fallback) where T : struct, Enum
        => Enum.IsDefined(value) ? value : fallback;

    private static DefaultPositionConfig? ValidateDefaultPosition(DefaultPositionConfig? pos)
        => pos is null ? null : pos with { Corner = EnumOrDefault(pos.Corner, Corner.TopRight) };

    private static RelativePositionConfig? ValidateRelativePosition(RelativePositionConfig? pos)
        => pos is null ? null : pos with { Corner = EnumOrDefault(pos.Corner, Corner.TopRight) };

    /// <summary>
    /// AdvancedConfig 정리. <c>OverlayClassName</c> (영문/숫자/언더스코어 1-255 자 외 값은
    /// 디폴트로 폴백 — RegisterClassExW 가 받는 문자열이라 비정상 값이면 윈도우 클래스 등록
    /// 자체가 실패해 앱이 침묵 종료된다) + <c>ForceTopmostIntervalMs</c>
    /// (<see cref="DefaultConfig.MinForceTopmostMs"/>..<see cref="DefaultConfig.MaxForceTopmostMs"/>
    /// 로 clamp — 음수 / 과대 값이 들어와도 SettingsDialog 입력 범위와 동일하게 보정).
    /// </summary>
    private static AdvancedConfig ValidateAdvanced(AdvancedConfig adv)
    {
        int clampedMs = Math.Clamp(adv.ForceTopmostIntervalMs,
            DefaultConfig.MinForceTopmostMs, DefaultConfig.MaxForceTopmostMs);

        if (!IsValidWindowClassName(adv.OverlayClassName))
        {
            Logger.Warning(
                $"Invalid overlay_class_name '{adv.OverlayClassName}' (must be 1-255 chars, "
                + "ASCII letters/digits/underscore, and must not reuse an internal/system window class name). "
                + "Falling back to default.");
            return adv with { OverlayClassName = DefaultConfig.DefaultOverlayClassName, ForceTopmostIntervalMs = clampedMs };
        }

        return adv.ForceTopmostIntervalMs == clampedMs
            ? adv
            : adv with { ForceTopmostIntervalMs = clampedMs };
    }

    private static bool IsValidWindowClassName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 255) return false;
        foreach (char c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
                return false;
        }
        // 문자 집합만 보면 내부·시스템 클래스 이름이 그대로 통과한다 — 그 이름으로 오버레이 클래스가 먼저 등록되면
        // 같은 이름을 쓰는 다이얼로그·컨트롤이 엉뚱한 WndProc 을 받는다 (bug-hunt 2026-11-05).
        return !DefaultConfig.IsReservedWindowClassName(name);
    }

    // ================================================================
    // CheckConfigFileChange — 5초 mtime 체크
    // ================================================================

    /// <summary>
    /// koenvue_config.json mtime 변경 감지. 변경 시 WM_CONFIG_CHANGED PostMessage.
    /// 감지 스레드에서 ~5초마다 호출.
    /// </summary>
    public static void CheckConfigFileChange(IntPtr hwndMain)
    {
        if (_manager is null) return;
        if (_manager.CheckReload())
        {
            User32.PostMessageW(hwndMain, AppMessages.WM_CONFIG_CHANGED,
                IntPtr.Zero, IntPtr.Zero);
        }
    }

    // ================================================================
    // ResolveForApp — 앱별 프로필 매칭 + LRU 캐시
    // ================================================================

    /// <summary>
    /// 앱별 프로필 적용. 매칭된 프로필의 키만 오버라이드, 나머지 상속.
    /// null 반환 = enabled: false (해당 앱에서 한/영 배지 비활성화).
    /// </summary>
    public static AppConfig? ResolveForApp(AppConfig global, IntPtr hwnd)
    {
        if (global.AppProfiles.Count == 0) return global;

        string key = ResolveMatchKey(global, hwnd);
        if (string.IsNullOrEmpty(key)) return global;

        return ResolveForKey(global, key);
    }

    /// <summary>
    /// <see cref="ResolveForApp"/> 의 캐시 경로. hwnd 조회(Win32)와 분리해 단위 테스트
    /// (<c>ProfileCacheTests</c>) 박제 대상으로 노출한다 — private → internal 완화는 InternalsVisibleTo.
    /// </summary>
    internal static AppConfig? ResolveForKey(AppConfig global, string key)
    {
        // LRU 캐시 조회
        int generation;
        lock (_profileCacheLock)
        {
            if (_profileCache.TryGetValue(key, out var cached))
            {
                // **이 결과가 지금 쓰는 global 에서 나온 것일 때만** 히트다. 아니면 옛 global 기반이므로
                // 버리고 재계산한다 — 이것이 §D 의 자기치유다 (확정 #7).
                if (ReferenceEquals(cached.Global, global))
                {
                    // LRU 순서 갱신
                    _profileLruOrder.Remove(key);
                    _profileLruOrder.AddFirst(key);
                    return cached.Value;
                }

                _profileCache.Remove(key);
                _profileLruOrder.Remove(key);
            }
            // 계산을 시작하는 시점의 세대를 기억해 둔다 — 삽입 시 이 값이 그대로인지 확인한다.
            generation = _profileCacheGeneration;
        }

        // 프로필 매칭 — 락 밖에서 수 ms 걸릴 수 있다 (Regex 매칭 포함).
        AppConfig? resolved = MatchProfile(global, key);

        // 캐시 저장
        lock (_profileCacheLock)
        {
            // 계산 중에 무효화가 일어났다면 이 결과는 **옛 global 기반**이다. 넣으면 영구 stale 이
            // 되므로 이번 호출에만 쓰고 버린다 — 다음 호출이 새 global 로 다시 계산해 채운다 (§D).
            if (generation != _profileCacheGeneration)
                return resolved;

            // 같은 키를 다른 스레드가 먼저 넣었을 수 있다. 조회 락과 삽입 락이 분리돼 있어 생기는
            // 창인데, 이때 무조건 AddFirst 하면 _profileLruOrder 에 같은 키가 두 번 들어가
            // _profileCache 와 desync 된다(퇴출 시 살아 있는 항목의 키가 사라지거나 죽은 키가 남는다).
            if (_profileCache.TryGetValue(key, out var raced) && ReferenceEquals(raced.Global, global))
            {
                _profileLruOrder.Remove(key);
                _profileLruOrder.AddFirst(key);
                return raced.Value;
            }

            if (!_profileCache.ContainsKey(key) && _profileCache.Count >= ProfileCacheMaxSize)
            {
                string oldest = _profileLruOrder.Last!.Value;
                _profileLruOrder.RemoveLast();
                _profileCache.Remove(oldest);
            }
            // 같은 global 로 계산했음을 함께 박아 둔다 — 다음 조회가 이 짝으로 유효성을 판정한다.
            _profileCache[key] = (resolved, global);
            _profileLruOrder.Remove(key);
            _profileLruOrder.AddFirst(key);
        }

        return resolved;
    }

    /// <summary>
    /// LRU 캐시 전체 초기화. config 리로드 시 호출.
    /// MergeProfile 의 globalJson 스냅샷도 함께 무효화한다.
    /// </summary>
    public static void ClearProfileCache()
    {
        lock (_profileCacheLock)
        {
            _profileCache.Clear();
            _profileLruOrder.Clear();
            _cachedGlobalForJson = null;
            _cachedGlobalJson = null;
            // 계산 중이던 ResolveForApp 이 옛 global 기반 결과를 꽂지 못하도록 세대를 올린다 (§D).
            _profileCacheGeneration++;
        }
    }

    // ================================================================
    // Private — 프로필 매칭 헬퍼
    // ================================================================

    /// <summary>
    /// app_profile_match 설정에 따라 매칭 키를 추출.
    /// </summary>
    private static string ResolveMatchKey(AppConfig config, IntPtr hwnd)
    {
        return config.AppProfileMatch switch
        {
            AppProfileMatch.Process => WindowProcessInfo.GetProcessName(hwnd).ToLowerInvariant(),
            AppProfileMatch.Class => WindowProcessInfo.GetClassName(hwnd),
            AppProfileMatch.Title => GetWindowTitle(hwnd),
            _ => WindowProcessInfo.GetProcessName(hwnd).ToLowerInvariant(),
        };
    }

    /// <summary>
    /// 윈도우 타이틀 조회.
    /// </summary>
    private static string GetWindowTitle(IntPtr hwnd)
    {
        char[] buffer = new char[Win32Constants.MAX_WINDOW_TEXT];
        int len = User32.GetWindowTextW(hwnd, buffer, Win32Constants.MAX_WINDOW_TEXT);
        return len > 0 ? new string(buffer, 0, len) : string.Empty;
    }

    /// <summary>
    /// 프로필 딕셔너리에서 키 매칭. process/class: 직접 조회, title: Regex 패턴.
    /// enabled: false → null 반환.
    /// </summary>
    /// <remarks>
    /// 단위 테스트 (<c>SettingsProfileMergeTests</c>) 박제 대상. private → internal 완화는 InternalsVisibleTo.
    /// </remarks>
    internal static AppConfig? MatchProfile(AppConfig global, string key)
    {
        if (global.AppProfileMatch == AppProfileMatch.Title)
        {
            // title 모드: 각 프로필 키를 Regex 패턴으로 매칭
            // NativeAOT: RegexOptions.Compiled 금지 (Reflection.Emit 불가)
            // 타임아웃: koenvue_config.json 이 user-writable 일 때 악의적 패턴(지수 백트래킹)으로 매칭이
            // 고착되는 ReDoS 를 방지. 기본값 Regex.InfiniteMatchTimeout 은 catch 블록을 무력화한다.
            foreach (var (pattern, profile) in global.AppProfiles)
            {
                try
                {
                    if (Regex.IsMatch(key, pattern, RegexOptions.IgnoreCase, RegexMatchTimeout))
                    {
                        if (IsDisabledProfile(profile)) return null;
                        return MergeProfile(global, profile);
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
                {
                    // 잘못된 정규식 패턴(ArgumentException) 또는 매칭 타임아웃만 흡수.
                    // 로직 버그는 전파되어 드러난다.
                    _ = ex;
                }
            }
            return global;
        }

        // process/class 모드: 직접 Dictionary 조회
        if (!global.AppProfiles.TryGetValue(key, out JsonElement profile2))
            return global;

        if (IsDisabledProfile(profile2)) return null;
        return MergeProfile(global, profile2);
    }

    /// <summary>
    /// 프로필 JsonElement에 "enabled": false가 있는지 확인.
    /// </summary>
    private static bool IsDisabledProfile(JsonElement profile)
    {
        return profile.ValueKind == JsonValueKind.Object &&
               profile.TryGetProperty("enabled", out JsonElement enabled) &&
               enabled.ValueKind == JsonValueKind.False;
    }

    /// <summary>
    /// global config에 프로필 오버라이드를 JSON 레벨에서 머지.
    /// 프로필에 명시된 키만 오버라이드, 나머지는 global 상속.
    /// </summary>
    /// <remarks>
    /// 단위 테스트 (<c>SettingsProfileMergeTests</c>) 박제 대상. private → internal 완화는 InternalsVisibleTo.
    /// </remarks>
    internal static AppConfig MergeProfile(AppConfig global, JsonElement profile)
    {
        // 고속 경로: 프로필에 실질 키가 0개 (예: {} 또는 {"enabled": true}) — 전역과 동일하므로 JSON roundtrip 생략.
        // IsDisabledProfile 은 호출 전 판정되므로 여기서는 enabled:true 만 걸러낸다.
        if (profile.ValueKind == JsonValueKind.Object)
        {
            bool hasOverride = false;
            foreach (var prop in profile.EnumerateObject())
            {
                if (prop.NameEquals("enabled")) continue;
                hasOverride = true;
                break;
            }
            if (!hasOverride) return global;
        }

        try
        {
            // 1. global → JSON (같은 global 인스턴스면 캐시 재사용)
            string globalJson;
            lock (_profileCacheLock)
            {
                if (!ReferenceEquals(_cachedGlobalForJson, global) || _cachedGlobalJson is null)
                {
                    _cachedGlobalJson = JsonSerializer.Serialize(global, AppConfigJsonContext.Default.AppConfig);
                    _cachedGlobalForJson = global;
                }
                globalJson = _cachedGlobalJson;
            }
            using var globalDoc = JsonDocument.Parse(globalJson);

            // 2. Utf8JsonWriter로 머지
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                foreach (var prop in globalDoc.RootElement.EnumerateObject())
                {
                    if (profile.TryGetProperty(prop.Name, out JsonElement overrideValue))
                    {
                        writer.WritePropertyName(prop.Name);
                        overrideValue.WriteTo(writer);
                    }
                    else
                    {
                        prop.WriteTo(writer);
                    }
                }
                writer.WriteEndObject();
            }

            // 3. 머지된 JSON → AppConfig
            string mergedJson = Encoding.UTF8.GetString(stream.ToArray());
            AppConfig? merged = JsonSerializer.Deserialize(mergedJson, AppConfigJsonContext.Default.AppConfig);
            if (merged is null) return global;

            // 4. 메인 Load 파이프라인과 동일한 후처리:
            //    EnsureSubObjects → (Migrate: 현재 identity) → Validate → ApplyTheme.
            //    A1: 이 단계가 빠져 있던 시점에는 프로필이 "theme":"dark" 를 지정해도 색이
            //    안 바뀌고, "poll_interval_ms":999999 같은 범위 외 값이 clamp 안 됐다.
            //    Migrate 는 App 레벨 override 가 없어 identity — 추후 profile 단위 schema
            //    변경이 생기면 AppSettingsManager 에 정적 경유 훅을 추가해야 한다.
            return AppSettingsManager.ApplyMergedProfilePipeline(merged);
        }
        catch (Exception ex) when (ex is JsonException
            or NotSupportedException
            or ArgumentException
            or InvalidOperationException)
        {
            // STJ 직렬화/역직렬화·Utf8JsonWriter·JsonDocument 계열 실패만 흡수하고 global 로 폴백.
            // 로직 버그는 전파.
            Logger.Warning($"Failed to merge app profile, using global config: {ex.Message}");
            return global;
        }
    }
}

// ================================================================
// AppSettingsManager — JsonSettingsManager<AppConfig> 하위 클래스
// ================================================================

/// <summary>
/// AppConfig 전용 <see cref="JsonSettingsManager{T}"/> 서브클래스.
/// 5 개의 파이프라인 훅을 AppConfig-specific 로 구현한다.
/// Core 레이어는 AppConfig 스키마를 몰라야 하므로 이 클래스는 App/Config/ 에 위치.
/// </summary>
internal sealed partial class AppSettingsManager : JsonSettingsManager<AppConfig>
{
    public AppSettingsManager(string filePath, JsonTypeInfo<AppConfig> typeInfo)
        : base(filePath, typeInfo)
    {
    }

    /// <summary>깨진 설정 파일을 덮기 전 보관 사본 — <c>koenvue_config.json.broken</c>.</summary>
    protected override string? BrokenFileBackupSuffix => DefaultConfig.BrokenConfigBackupSuffix;

    /// <summary>
    /// STJ 소스 생성기는 JSON에 없는 init 속성의 기본값을 보존하지 않을 수 있다.
    /// 역직렬화 직후 모든 참조 타입 하위 객체를 null 체크하여 기본값으로 보정.
    /// </summary>
    protected override AppConfig ApplyNullSafetyNet(AppConfig config) => EnsureSubObjects(config);

    /// <summary>
    /// NativeAOT STJ source gen이 Dictionary&lt;string, int[]&gt; 역직렬화에 실패할 수 있음.
    /// JSON에서 indicator_positions를 수동 파싱하여 보정.
    /// </summary>
    protected override AppConfig PostDeserializeFixup(AppConfig config, string mergedJson, string userJson)
    {
        // PR-31: 구 cursor_motion_dim_enabled → cursor_display_mode (원본 user 내용 기준 — 이번 로드가 읽은 그 내용).
        if (CursorDisplayModeMigration.TryResolveFromUserJson(userJson, out CursorDisplayMode migratedMode))
        {
            if (config.CursorDisplayMode != migratedMode)
            {
                Logger.Info(
                    $"Migrated cursor display mode from legacy config → {migratedMode}");
                config = config with { CursorDisplayMode = migratedMode };
            }
        }

        bool needsFixedFixup = config.IndicatorPositions.Count == 0;
        bool needsRelativeFixup = config.IndicatorPositionsRelative.Count == 0;

        if (!needsFixedFixup && !needsRelativeFixup)
            return config;

        try
        {
            using var doc = JsonDocument.Parse(mergedJson);

            // 고정 모드 위치 수동 파싱
            if (needsFixedFixup
                && doc.RootElement.TryGetProperty("indicator_positions", out JsonElement posElement)
                && posElement.ValueKind == JsonValueKind.Object)
            {
                var positions = new Dictionary<string, int[]>();
                foreach (var prop in posElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() >= 2)
                    {
                        int x = prop.Value[0].GetInt32();
                        int y = prop.Value[1].GetInt32();
                        positions[prop.Name] = [x, y];
                    }
                }
                if (positions.Count > 0)
                {
                    Logger.Info($"Manual parse recovered {positions.Count} indicator position(s)");
                    config = config with { IndicatorPositions = positions };
                }
            }

            // 창 기준 모드 위치 수동 파싱
            if (needsRelativeFixup
                && doc.RootElement.TryGetProperty("indicator_positions_relative", out JsonElement relElement)
                && relElement.ValueKind == JsonValueKind.Object)
            {
                var relPositions = new Dictionary<string, int[]>();
                foreach (var prop in relElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() >= 3)
                    {
                        int corner = prop.Value[0].GetInt32();
                        if (!Enum.IsDefined((Corner)corner)) continue;
                        int dx = prop.Value[1].GetInt32();
                        int dy = prop.Value[2].GetInt32();
                        relPositions[prop.Name] = [corner, dx, dy];
                    }
                }
                if (relPositions.Count > 0)
                {
                    Logger.Info($"Manual parse recovered {relPositions.Count} relative position(s)");
                    config = config with { IndicatorPositionsRelative = relPositions };
                }
            }
        }
        catch (Exception ex) when (ex is JsonException
            or InvalidOperationException
            or FormatException
            or OverflowException
            or KeyNotFoundException)
        {
            // 수동 파싱 실패(JSON 구조/숫자 파싱/범위/키 부재)만 흡수. STJ 가 이미 빈 딕셔너리로
            // 역직렬화했으므로 데이터만 손실되고 앱은 정상 동작. 로직 버그는 전파.
            _ = ex;
        }

        return config;
    }

    protected override AppConfig Validate(AppConfig config) => Settings.Validate(config);

    protected override AppConfig ApplyTheme(AppConfig config) => ThemePresets.Apply(config);

    // ================================================================
    // EnsureSubObjects — AppConfig null 보정 로직 (MergeProfile 경로에서도 재사용)
    // ================================================================

    /// <summary>
    /// <c>Settings.MergeProfile</c> 경로의 후처리 파이프라인 (Load 와 동일한 순서):
    /// EnsureSubObjects → Validate → ApplyTheme.
    /// Migrate 는 현재 App 레벨 override 가 없어(JsonSettingsManager 의 identity) 생략.
    /// 추후 profile 단위 schema 변경이 필요해지면 여기에 끼워 넣는다.
    /// </summary>
    public static AppConfig ApplyMergedProfilePipeline(AppConfig config)
    {
        config = EnsureSubObjects(config);
        config = Settings.Validate(config);
        config = ThemePresets.Apply(config);
        return config;
    }

    // ================================================================
    // FormatJson — 숫자 배열 한 줄 압축
    // ================================================================

    /// <summary>
    /// 숫자 배열을 한 줄로 압축하여 koenvue_config.json 가독성 향상.
    /// <code>
    /// "TOTALCMD64": [        →  "TOTALCMD64": [ 2511, 1334 ]
    ///   2511,
    ///   1334
    /// ]
    /// </code>
    /// </summary>
    protected override string FormatJson(string json)
    {
        return NumericArrayPattern().Replace(json, match =>
        {
            var numbers = NumberPattern().Matches(match.Value);
            if (numbers.Count == 0) return match.Value;
            var sb = new StringBuilder("[ ");
            for (int i = 0; i < numbers.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(numbers[i].Value);
            }
            sb.Append(" ]");
            return sb.ToString();
        });
    }

    [GeneratedRegex(@"\[\s*\n(?:\s+-?\d+(?:\.\d+)?\s*,\s*\n)*\s*-?\d+(?:\.\d+)?\s*\n\s*\]")]
    private static partial Regex NumericArrayPattern();

    [GeneratedRegex(@"-?\d+(?:\.\d+)?")]
    private static partial Regex NumberPattern();

    /// <summary>
    /// null·공백 원소를 뺀 배열. 배열 자체가 null 이면 null(호출자가 기본값으로 보정), 걸러낼 것이 없으면 같은 인스턴스.
    /// </summary>
    internal static string[]? DropBlankEntries(string[]? list)
    {
        if (list is null) return null;
        int blank = 0;
        foreach (string? s in list)
        {
            if (string.IsNullOrWhiteSpace(s)) blank++;
        }
        if (blank == 0) return list;

        Logger.Warning($"Ignoring {blank} empty or null entries in a config string list");
        var kept = new string[list.Length - blank];
        int i = 0;
        foreach (string? s in list)
        {
            if (!string.IsNullOrWhiteSpace(s)) kept[i++] = s;
        }
        return kept;
    }

    /// <summary>
    /// 값이 null 이거나 <paramref name="minLength"/> 보다 짧은 위치 항목을 뺀 사전. 사전 자체가 null 이면 null,
    /// 걸러낼 것이 없으면 같은 인스턴스(참조 비교로 변경을 판정하는 호출자가 있다 — InvalidateSessionPositions).
    /// </summary>
    internal static Dictionary<string, int[]>? DropShortEntries(Dictionary<string, int[]>? positions, int minLength)
    {
        if (positions is null) return null;
        int bad = 0;
        foreach (int[]? v in positions.Values)
        {
            if (v is null || v.Length < minLength) bad++;
        }
        if (bad == 0) return positions;

        Logger.Warning($"Ignoring {bad} null or incomplete indicator position entries");
        var kept = new Dictionary<string, int[]>(positions.Count - bad, positions.Comparer);
        foreach (var (key, v) in positions)
        {
            if (v is not null && v.Length >= minLength) kept[key] = v;
        }
        return kept;
    }

    /// <summary>
    /// System.Text.Json 소스 생성기는 JSON에 없는 init 속성의 기본값을 보존하지 않을 수 있다.
    /// 역직렬화 직후 모든 참조 타입 하위 객체를 null 체크하여 기본값으로 보정.
    /// </summary>
    private static AppConfig EnsureSubObjects(AppConfig config)
    {
        return config with
        {
            EventTriggers = config.EventTriggers ?? new(),
            Advanced = config.Advanced ?? new(),
            // DefaultConfig 단일 진실원 참조 (AUDIT 묶음 2) — AppConfig init 디폴트와 같은 const/property.
            // **원소 단위 null 도 거른다** (bug-hunt 2026-11-05). 배열 자체의 null 만 보정하면 `[null]` 이
            // string[]{null} 로 들어와 감지 스레드·헤일로 타이머의 `s.Equals(...)` 가 NullReferenceException 을
            // 던지고, 그 예외는 어느 catch 필터에도 걸리지 않아 프로세스가 종료됐다. 파일에 남으므로 실행할
            // 때마다 첫 틱에 다시 죽는 크래시 루프였다(실측 0xC0000409).
            SystemHideClasses = DropBlankEntries(config.SystemHideClasses) ?? DefaultConfig.DefaultSystemHideClasses,
            SystemHideClassesUser = DropBlankEntries(config.SystemHideClassesUser) ?? [],
            SystemHideProcesses = DropBlankEntries(config.SystemHideProcesses) ?? DefaultConfig.DefaultSystemHideProcesses,
            SystemHideProcessesUser = DropBlankEntries(config.SystemHideProcessesUser) ?? [],
            AppProfiles = config.AppProfiles ?? new(),
            // 위치 기록도 같다 — `"notepad": null` 은 위치를 지우려는 자연스러운 편집인데, 조회 경로의 `pos.Length`
            // 가 메인 스레드에서 NRE 를 던져 그 앱을 앞에 둘 때마다 종료됐다.
            IndicatorPositions =
                DropShortEntries(config.IndicatorPositions, DefaultConfig.FixedPositionEntryLength) ?? new(),
            IndicatorPositionsRelative =
                DropShortEntries(config.IndicatorPositionsRelative, DefaultConfig.RelativePositionEntryLength) ?? new(),
            AppFilterList = DropBlankEntries(config.AppFilterList) ?? [],
            TrayQuickOpacityPresets = config.TrayQuickOpacityPresets ?? DefaultConfig.TrayQuickOpacityPresets,
            BorderColor = config.BorderColor ?? DefaultConfig.DefaultBorderColor,
            HangulBg = config.HangulBg ?? DefaultConfig.DefaultHangulBg,
            HangulFg = config.HangulFg ?? DefaultConfig.DefaultHangulFg,
            EnglishBg = config.EnglishBg ?? DefaultConfig.DefaultEnglishBg,
            EnglishFg = config.EnglishFg ?? DefaultConfig.DefaultEnglishFg,
            NonKoreanBg = config.NonKoreanBg ?? DefaultConfig.DefaultNonKoreanBg,
            NonKoreanFg = config.NonKoreanFg ?? DefaultConfig.DefaultNonKoreanFg,
            CapsLockColor = config.CapsLockColor ?? DefaultConfig.DefaultCapsLockColor,
            FontFamily = config.FontFamily ?? DefaultConfig.DefaultIndicatorFontFamily,
            HangulLabel = config.HangulLabel ?? DefaultConfig.DefaultHangulLabel,
            EnglishLabel = config.EnglishLabel ?? DefaultConfig.DefaultEnglishLabel,
            NonKoreanLabel = config.NonKoreanLabel ?? DefaultConfig.DefaultNonKoreanLabel,
            LogFilePath = config.LogFilePath ?? "",
        };
    }
}
