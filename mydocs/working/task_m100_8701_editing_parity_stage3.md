# #8701 편집 기능 격차 3단계 · 링크·책갈피·누름틀과 찾기 범위

[구현 계획](../plans/task_m100_8701_editing_parity_impl.md)의 3단계다. 네이티브 앱에서는 본문에 넣기만 할 수
있던 링크·책갈피·누름틀을 고치고 지울 수 있게 하고, 찾기와 도형·수식 삽입의 남은 차이를 메웠다.

## 바뀐 동작

- **링크·책갈피·누름틀**을 표 칸과 글상자 안에도 넣는다. 우클릭해 링크와 누름틀을 고치거나 지운다.
- **Ctrl+클릭**으로 링크를 연다. 웹과 메일 주소는 기본 앱에서 열고 책갈피는 문서 안에서 옮긴다. 문서에
  적힌 파일이나 프로그램 주소는 실행하지 않는다.
- **책갈피 목록…**에서 이동·이름 바꾸기·지우기를, **누름틀 채우기…**에서 문서의 누름틀을 한꺼번에 채우기를
  한다. 채우기는 되돌리기 한 번으로 모두 돌아온다.
- **찾기와 바꾸기**가 머리말·꼬리말, 각주·미주, 글상자까지 본다.
- **도형 삽입…**에 글상자, 삼각형·마름모·오각형·육각형, 호와 연결선이 늘었다. 글상자를 넣으면 커서가 그
  안으로 들어간다.
- **수식**은 문단을 새로 만들지 않고 커서가 있는 문장 안에 들어간다.

같은 문단에 책갈피나 표, 주석이 있으면 링크를 넣지 못한다. Studio와 같은 한계다.

## 호스트 계약

- 새 명령 `editReference`. `action.kind`는 `insertLink`, `updateLink`, `removeLink`, `insertBookmark`,
  `renameBookmark`, `deleteBookmark`, `insertField`, `updateField`, `removeField`, `fillFields`다.
- `documentQuery`에 `linkAt`, `bookmarks`, `fieldAt`, `fields`가 늘었다.
- 검색 요청의 `includeStories`, `insertEquation`의 `inline`, `insertShape`의 도형 종류가 늘었다. 생략하면
  전과 같다.
- `capabilities`에 `referenceEditing`, `storySearch`, `shapeKinds`, `inlineEquation`이 늘었다.

없는 책갈피나 누름틀을 가리키면 `documentError`로 답한다. 조판 결과는 바꾸지 않았다.

## 기대값을 바꾼 기존 검사

| 검사 | 예전 기대 | 지금 기대 |
| --- | --- | --- |
| `issue_10272_range_history` 1개 | 책갈피가 낀 문단 병합을 거절하고 판과 취소 토큰을 보존 | 거절과 보존은 잠긴 개체로 확인한다. 책갈피가 낀 문단은 합쳐지고 되돌리면 그대로 돌아옴 |

이 차이는 책갈피가 낀 범위를 지울 수 있게 한 2단계에서 생겼다. 2단계 회귀 목록에 이 파일이 빠져 있어
이번에 찾았다.

## 검증

Linux x86-64, Rust 1.93.1, .NET SDK 10.0.405에서 실행했다.

| 검사 | 결과 |
| --- | --- |
| 새 회귀 `tests/cases/issue_8701_native_references.rs` | 9개 통과 |
| 링크·책갈피·필드·검색·머리말·수식·도형을 다루는 `tests/cases` 177개 파일 | 1,028개 가운데 1,010개 통과, 3개는 원래 제외된 검사. 나머지 15개 가운데 14개는 표본이 체크아웃에 없어서, 1개는 위 표의 이유로 실패했다. 표본을 받고 검사를 고친 뒤 해당 5개 파일의 34개가 모두 통과 |
| 새 계약 검사 `native_references_contract.py`와 관련 계약 검사 6개 | 통과 |
| WinUI 형 검사 | 오류 0건 |
| `apps/WinUI.Smoke` | Skia 라이브러리가 필요한 `--background-save-contract-only`를 뺀 나머지 모두 통과 |
| clippy (라이브러리, 네이티브와 wasm32) | 경고 없음 |
| rustfmt | 차이 없음 |

통합 검사까지 포함한 clippy는 마지막 단계에서 한 번에 돌린다. 실행하지 못한 검사는 2단계와 같다. Windows가
없어 WinUI 화면에서 링크를 Ctrl+클릭하는 동작과 새 창의 모양은 확인하지 못했다.
