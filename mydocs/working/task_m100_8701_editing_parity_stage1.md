# #8701 편집 기능 격차 1단계 · 머리말·꼬리말과 각주·미주 직접 편집

[구현 계획](../plans/task_m100_8701_editing_parity_impl.md)의 1단계다. 지금까지 WinUI에서 머리말과
꼬리말은 창에서 만들고 지울 수만 있었고, 각주와 미주는 창에 적은 한 줄을 넣는 것이 전부였다.
이제 문서 위에서 바로 고친다.

## 바뀐 동작

- 머리말·꼬리말 영역이나 주석 글을 두 번 누르면 그 자리에서 편집한다. 본문의 주석 번호를 두 번
  눌러도 주석 글로 간다. Esc를 누르거나 본문을 누르면 원래 본문 자리로 돌아온다.
- 편집하는 동안 도구 모음이 나온다. 앞뒤 머리말이나 주석으로 옮기고, 쪽 번호·전체 쪽수·파일
  이름을 넣고, 꾸밈 틀을 고르고, 머리말이나 주석을 지운다.
- 각주와 미주는 표 칸 안에도 넣을 수 있다.
- **쪽 → 감추기…**로 쪽마다 머리말·꼬리말·쪽 번호·테두리·바탕쪽을 숨긴다.

한글 조합 입력, 글자·문단 모양, 스타일, 복사와 붙여넣기, 되돌리기는 본문과 같은 경로를 쓴다.
네이티브 위치의 `cellPath`가 머리말·꼬리말·각주·미주까지 가리키게 넓혔고, 편집 명령을 따로 만들지
않았다.

## 호스트 계약

- 명령 `editStory`: 열기, 만들기, 지우기, 꾸밈 틀, 필드 넣기, 주석 넣기·열기·지우기, 나가기, 감추기.
- 조회 `documentQuery`: 앱이 도구 모음과 창을 채울 정보를 읽는다.
- `hitTest`에 `headerFooter`와 `within`, `caretRect`와 `selectionRects`에 `page`가 늘었다. 머리말은
  여러 쪽에 그려지므로 어느 쪽에서 편집하는지 함께 받는다. 값을 빼면 예전과 같다.
- `capabilities`의 `storyTextEditing`과 `documentQuery`로 지원 여부를 알린다.

조판 결과는 바꾸지 않았다. 렌더러에서는 미주 번호 글자 수를 돌려주는 조회 함수 하나만 늘었고,
쪽 나눔과 그리기 함수의 본문은 그대로다.

## 검증

Linux x86-64, Rust 1.93.1, .NET SDK 10.0.405에서 실행했다.

| 검사 | 결과 |
| --- | --- |
| 새 회귀 `tests/cases/issue_8701_native_story_editing.rs` | 5개 통과 |
| 커서·주석·머리말·네이티브 편집을 다루는 기존 `tests/cases` 187개 파일 | 1,062개 통과, 2개는 원래 제외된 검사 |
| 라이브러리 단위 검사 3,811개 | 3,800개 통과, 11개는 원래 제외된 검사 |
| 새 계약 검사 `native_story_editing_contract.py` | 통과 |
| 기존 네이티브 계약 검사 | 실행할 수 있는 검사 모두 통과 |
| WinUI 형 검사와 `apps/WinUI.Smoke`의 모의 검사 | 오류 0건, 통과 |
| clippy(네이티브 라이브러리, wasm32 라이브러리), rustfmt | 경고 0건, 차이 없음 |

기존 `tests/cases/issue_536_native_runtime.rs`는 요청 필드가 늘어 컴파일되지 않아 새 필드만 채웠다.
기대값은 바꾸지 않았다.

단위 검사는 검사 스레드의 스택을 8 MiB로 잡고 돌렸다. 기본값 2 MiB에서는
`claimed_open_and_recovery_cancel_only_before_owner_publication`이 디버그 빌드에서 스택을 넘긴다. 기준
커밋에서도 똑같이 넘기며, 실제 작업 스레드의 스택은 8 MiB다.

실행하지 못한 검사는 다음과 같다.

- `native_worker`, `native_input_ink`, `native_worker_pdf`, `native_pdf_import`, `native_pdf_text_paint`,
  `package_native_host` 계약 검사: Skia나 PDF 가져오기를 넣은 라이브러리와 별도 인자, 기준 PDF가 필요하다.
- WinUI 화면 실행과 `Verify-HeaderFooterAndNotes.ps1`: Windows가 없다. 스크립트는 새 편집 흐름에 맞게
  고쳤지만 실행해 보지 못했다.
