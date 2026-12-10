---
name: portable-exe-swap
description: "사용자가 실제로 쓰는 포터블 설치 위치와 exe 교체 규칙 — D:\\_portable\\KoEnVue, 교체는 종료 후 빌드마다 승인, KoEnVue.exe.prev 는 직전 공식 릴리즈 백업"
metadata:
  node_type: memory
  type: reference
  originSessionId: 02b9c59a-f089-4591-ae93-d224e191ac27
  modified: 2026-12-10T11:58:14.458Z
---

사용자가 실기 확인에 쓰는 KoEnVue 는 **`D:\_portable\KoEnVue\KoEnVue.exe`** 다(설정 `koenvue_config.json` · 로그 `koenvue.log` 도 같은 폴더).

- **교체 절차**: KoEnVue 가 실행 중이면 덮어쓸 수 없다 — 사용자에게 종료를 부탁하고, "종료했어, 교체해줘" 를 받은 뒤 `bin\Release\net10.0-windows\win-x64\publish\KoEnVue.exe` 를 복사한다. **승인은 빌드마다 새로 받는다**(2026-12-10 세션 내내 매번 그렇게 했다 — 한 번의 승인을 다음 빌드로 넘기지 않는다). 복사 전 `Get-Process KoEnVue` 로 실제로 꺼졌는지 확인하고, 복사 뒤 원본·대상의 SHA-256 을 대조한다.
- **`KoEnVue.exe.prev` 는 직전 공식 릴리즈의 백업이다 — 건드리지 않는다.** 2026-12-10 현재 공식 v1.0.5.0(SHA-256 `54E0B681…8B80`, 릴리즈 노트의 해시와 같음). v1.0.6.0 릴리즈 뒤에도 그대로 두었다.
- **릴리즈 §5(이전 버전의 업데이트 감지)에 이 백업을 그대로 쓸 수 있다** — 내려받지 않고 빈 임시 폴더에 `KoEnVue.exe` 로 복사해 실행하면 그 폴더에 새 설정·로그가 생겨 쓰던 설정을 건드리지 않는다(2026-12-10 실측: 0.35초 만에 `UpdateChecker: new version available`). 닫을 때는 [[ps-findwindow-null-string]].
- 2026-12-10 현재 시작 프로그램(`schtasks /tn KoEnVue`) 등록은 없다 — 등록돼 있으면 이전 버전 실행이 작업 경로를 바꾸므로 release-procedure §5 의 주의를 따른다.
- 릴리즈 직후에는 포터블 exe 를 **공식 asset 과 같은 파일**로 바꿔 둔다(릴리즈 전 빌드는 버전 표기가 이전 값이라 실행하면 업데이트 안내가 뜬다).
