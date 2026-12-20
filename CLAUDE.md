# CLAUDE.md — KoEnVue

Windows IME state indicator (한 / En / EN). C# 14 / .NET 10 + NativeAOT single exe (~5 MB). Zero external NuGet.

## Hard rules (P1–P6)

| Rule | What |
|------|------|
| P1 | Zero external NuGet in release exe. .NET 10 BCL + Win32 API only. tests/ 는 dev-only 예외 |
| P2 | UI 한국어, 로그/config 키 영어 |
| P3 | const/enum/config — no magic numbers, no string compare |
| P4 | 하나의 구현만 — 공유는 `Core/` |
| P5 | app.manifest=asInvoker; `%LOCALAPPDATA%\KoEnVue\` fallback |
| P6 | `App/ → Core/` 단방향 의존 |

`[DllImport]` 금지 — `[LibraryImport]` 사용. invariant grep 은 [docs/conventions.md](docs/conventions.md).

## Workflow

- **빌드 = 항상 둘 다**: `dotnet build` (debug) + `dotnet publish -r win-x64 -c Release` (AOT). 한쪽만 하면 release exe outdated.
- **테스트 = csproj 명시**: `dotnet test tests/KoEnVue.Tests/KoEnVue.Tests.csproj` (슬래시 — 백슬래시는 Bash 가 먹음). repo 루트에서 인자 없이 `dotnet test` 하면 메인 csproj 를 잡아 0개 실행·exit 0 착시.
- **커밋 = 항상 푸시까지**: `git commit` 후 즉시 `git push`. 놓친 것은 턴 끝 hook 이 푸시한다. main 에 바로 커밋하고 PR 은 만들지 않는다.
- **문서 동기화**: 코드를 바꾸면 같은 커밋에서 docs/ 와 CHANGELOG `[Unreleased]` 를 맞춘다. 여러 문서에 걸치면 docs-keeper 에 맡긴다.
- **커밋 전 점검**: 규칙 grep 은 reviewer, 빌드·테스트는 verifier. P/Invoke·app.manifest·NuGet 을 건드렸으면 `/security-review` 도 한다.
- **세션**: 시작은 `/pickup`(GitHub 동기화 + 이어받기), 마무리는 `/wrap-up`. 기록은 `docs/sessions/`.

## Documentation map

**[docs/INDEX.md](docs/INDEX.md) — 전체 개발문서 진입점** (implementation-notes·config-reference·release-procedure 등 여기서). 자주 쓰는: [harness.md](docs/harness.md) 하네스 · [architecture.md](docs/architecture.md) Core/App 분리 · [conventions.md](docs/conventions.md) P1–P6 grep.
