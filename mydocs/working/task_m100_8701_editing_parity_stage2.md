# #8701 편집 기능 격차 2단계 · 기본 입력과 붙여넣기

[구현 계획](../plans/task_m100_8701_editing_parity_impl.md)의 2단계다. Studio에서는 되지만 네이티브 앱에서는
빠져 있던 글자판 동작과, 다른 앱에서 복사한 표·그림 붙여넣기를 넣었다.

## 바뀐 동작

- **Ctrl+←/→**로 낱말을 건너뛰고, **Ctrl+Backspace/Delete**로 낱말 하나를 지운다. 낱말 경계는 Studio와 같다.
- **Shift+Enter**는 문단을 나누지 않고 줄만 바꾼다. 본문의 **Tab**은 탭을 넣고 **Shift+Tab**은 커서 자리에
  내어쓰기를 맞춘다. 표의 마지막 칸에서 Tab을 누르면 줄이 하나 늘어난다.
- **Insert**로 덮어쓰기를 켜고 끈다. 한글 조합도 다음 글자를 덮으며, 조합을 취소하면 그 글자가 남는다.
- **입력** 메뉴에 탭, 줄 바꿈, 묶음 빈칸, 고정폭 빈칸을 넣었다.
- 웹과 Excel에서 복사한 표와 그림, 클립보드의 그림을 붙여넣는다. **Ctrl+Shift+V**는 글자만 넣는다.
- 표 칸에 여러 줄을 붙여넣으면 줄마다 문단이 된다.
- 표·그림·책갈피가 낀 범위를 지우거나 덮어쓸 수 있다. 되돌리기 한 번으로 모두 돌아온다. 잠긴 개체가
  있거나 필드의 한쪽 끝만 걸친 범위는 전처럼 거절한다.
- 암호가 걸린 문서를 열면 암호를 묻고, 틀리면 다시 묻는다.

## 호스트 계약

- 새 명령 `moveWordLeft`, `moveWordRight`, `deleteWordBackward`, `deleteWordForward`, `insertTextControl`,
  `overwriteText`, `setHangingIndent`, `advanceTableCell`.
- 새 요청 `beginOverwriteComposition`, `workerPasteHtml`.
- `capabilities`에 `wordEditing`, `insertTextControls`, `tabKeyCommands`, `overwriteTyping`,
  `htmlObjectPaste`, `maxHtmlObjectBytes`가 늘었다.

HTML의 그림은 `data:` 주소에 담긴 것만 읽는다. 앱이 클립보드가 가리키는 임시 폴더의 그림을 읽어 넣어
주며, 엔진은 파일과 네트워크를 열지 않는다. 조판 결과는 바꾸지 않았다.

## 기대값을 바꾼 기존 검사

예전 검사 가운데 일부는 "아직 하지 못한다"는 한계를 고정하고 있었다. 이번에 그 동작을 지원하므로,
거절 대신 결과와 되돌리기를 확인하도록 고쳤다.

| 검사 | 예전 기대 | 지금 기대 |
| --- | --- | --- |
| `issue_536_native_commands` 3개, `issue_536_native_editor` 1개 | 표·책갈피·글자 겹침이 낀 문단은 지우거나 합치지 못함 | 개체까지 한 번에 지우거나 옮기고, 되돌리면 문서와 선택이 그대로 돌아옴 |
| `issue_536_native_clipboard` | 표 칸에 여러 줄 붙여넣기와 탭 글자를 거절 | 줄마다 문단이 되고 탭을 받음. NUL 같은 제어 문자는 계속 거절 |
| `native_clipboard_contract.py`, `native_cell_paragraph_commands_contract.py` | 중첩 칸의 여러 줄 붙여넣기와 선택 위 Enter를 거절 | 문단이 나뉘고 되돌리면 그대로 돌아옴 |

일반 텍스트 복사와 잘라내기는 개체를 담지 못하므로 개체가 낀 범위를 계속 거절한다.

## 검증

Linux x86-64, Rust 1.93.1, .NET SDK 10.0.405에서 실행했다.

| 검사 | 결과 |
| --- | --- |
| 새 회귀 `tests/cases/issue_8701_native_typing_and_paste.rs` | 통과 |
| 네이티브 편집·커서·표·붙여넣기·HTML을 다루는 `tests/cases` 201개 파일 | 1,137개 가운데 1,131개 통과, 2개는 원래 제외된 검사. 나머지 4개는 위 표의 `issue_536` 검사이며 고친 뒤 통과 |
| 새 계약 검사 `native_typing_contract.py` | 통과 |
| 기존 네이티브 계약 검사 | 실행할 수 있는 검사 모두 통과 |
| WinUI 형 검사와 `apps/WinUI.Smoke` | 오류 0건, 통과. 암호 문서 두 개를 여는 검사 포함 |
| rustfmt | 차이 없음 |

계약 검사와 모의 검사, 고친 4개 검사는 3단계 엔진 변경까지 합친 라이브러리로 돌렸다. clippy 결과는 3단계
보고서에 적는다.

실행하지 못한 검사는 1단계와 같다. Skia나 PDF 가져오기를 넣은 라이브러리가 필요한 계약 검사와
`--background-save-contract-only`, 그리고 Windows가 필요한 WinUI 화면 실행이다. 따라서 실제 Windows
클립보드에서 Excel과 브라우저의 표를 붙여넣는 동작은 확인하지 못했다.
