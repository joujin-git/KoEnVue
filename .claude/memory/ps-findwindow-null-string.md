---
name: ps-findwindow-null-string
description: "PowerShell 에서 KoEnVue 창을 찾거나 닫을 때 FindWindowW(클래스, $null) 금지 — $null 이 빈 문자열로 넘어가 0 을 돌려준다. EnumWindows + PID + 클래스 필터만 쓴다 (4회 재발)"
metadata:
  node_type: memory
  type: feedback
  originSessionId: 02b9c59a-f089-4591-ae93-d224e191ac27
  modified: 2026-12-10T11:57:48.991Z
---

**PowerShell `Add-Type` P/Invoke 로 KoEnVue 창을 찾거나 `WM_CLOSE` 를 보낼 때 `FindWindowW("KoEnVueMain", $null)` 을 쓰지 않는다.** `string` 매개변수에 `$null` 을 넘기면 빈 문자열로 마샬링돼 "제목이 빈 창"만 찾는다 — 메인 창에는 제목이 있어 0 이 나온다. **`EnumWindows` + `GetWindowThreadProcessId`(PID 일치) + `GetClassNameW`(클래스 일치)** 로 찾는다. 이렇게 하면 내가 띄운 테스트 인스턴스인지도 함께 확인된다.

**Why:** 네 번 재발했다 — 2026-11-05 오전·오후, 2026-12-10 오전, 2026-12-10 저녁(릴리즈 §5 업데이트 감지 확인 뒤 시험용 1.0.5.0 을 닫을 때 또 `FindWindowW(…, $null)` → `window=0 pid=0`, 10초 대기 뒤에도 종료 안 됨). 매번 "창이 없다 / 종료되지 않는다" 로 오독할 뻔했다. 앞선 세 번은 [[negative-result-verify-instrument]] 의 긴 본문 속 사례로만 적혀 있어 인덱스 한 줄에서 규칙이 보이지 않았다 — 그래서 따로 뗐다(이 문단은 내 해석).

**How to apply:**
- 창을 닫는 스크립트를 새로 쓸 때 첫 줄부터 `EnumWindows` 로 시작한다. 실측으로 동작한 형태: `EnumWindows((h,l)=>{ GetWindowThreadProcessId(h,out p); if(p==pid && Cls(h)=="KoEnVueMain") … })` → `PostMessageW(hwnd, 0x0010, 0, 0)`. 2026-12-10 실측 — 0.5초 안에 종료, 로그 `KoEnVue stopped`.
- 굳이 `FindWindow` 계열을 쓴다면 null 이 들어갈 인자를 처음부터 `IntPtr` 로 선언해 `[IntPtr]::Zero` 를 넘긴다.
- 메인 창(`KoEnVueMain`)은 숨은 최상위 창이다(메시지 전용 창 아님) — `EnumWindows` 에 잡힌다. 같은 프로세스의 다른 최상위 창: `KoEnVueOverlay` ×2(배지·커서 헤일로), `MSCTFIME UI`, `IME`.
