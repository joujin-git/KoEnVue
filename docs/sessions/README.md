# Sessions log — KoEnVue

작업 세션의 누적 기록. 다른 장비나 새 세션에서 이어받기 위해 git 으로 추적한다.

- 하루에 파일 하나, `YYYY-MM-DD.md`. 여러 세션이 같은 파일 끝에 덧붙이며 기존 블록은 고치지 않는다.
- GitHub 에 올라가는 기록이다. 턴 기록은 흔한 비밀값 형식만 가려지므로 비밀번호, 키, 개인정보를 대화에 넣지 않는다.

| 블록 | 누가 | 언제 |
|------|------|------|
| `## [HH:MM] 세션 정리 — <제목>` | Claude (`/wrap-up`) | 세션 마무리. 이어받기의 기준이 되는 블록으로, `### 다음` 에 이어질 작업을 적는다 |
| `## [HH:MM] turn` | stop-record hook | 턴이 끝날 때. 응답 앞부분 400자 |
| `## [YYYY-MM-DD HH:MM] session-end` | session-end hook | 커밋하지 않은 변경을 남기고 끝났을 때 |

이어받을 때는 `/pickup` — GitHub 와 맞춘 뒤 이 폴더의 최신 기록을 읽어 정리한다. 동작은 [../harness.md](../harness.md).
