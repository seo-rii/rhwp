# RHWP macOS 문서 편집기

HWP와 HWPX를 열고 저장하는 AppKit 앱입니다. 빈 문서와 열린 파일에는 각자의 문서 창과 실행 취소 기록이 있습니다. 창은 macOS 표준 탭으로 합칠 수 있습니다. 본문과 표 셀에서 한글을 입력하고, 드래그 또는 Shift와 방향키로 선택합니다. 두 번 클릭하면 단어, 세 번 클릭하면 문장을 선택합니다. 표 안에서는 Tab과 Shift+Tab으로 셀을 이동합니다.

⌘O 또는 Finder로 PDF를 열면 원래 배치를 우선합니다. **파일 → PDF 편집용으로 열기…**로 열면 인식된 본문을 문단으로 편집할 수 있습니다. 글꼴, 줄바꿈, 쪽 경계가 달라질 수 있으며 스캔 이미지는 텍스트로 변환하지 않습니다. PDF는 원본과 분리하여 열므로 첫 ⌘S에서 새 HWPX 또는 HWP 경로를 고릅니다. **파일 → 문서 전체 PDF…**는 저장 전 편집까지 반영한 새 PDF 파일을 만듭니다. 이 작업은 편집 내용을 저장한 것으로 처리하지 않습니다.

⌘N으로 새 문서를 만들고, ⌘O로 파일을 엽니다. ⌘S로 저장하고 ⇧⌘S로 다른 이름이나 형식을 선택합니다. ⌘Z와 ⇧⌘Z로 편집을 취소하거나 다시 실행합니다. 굵게·기울임·밑줄은 서식 메뉴에서 고릅니다. 편집 영역을 스크롤하면 다음 쪽이 이어지며 트랙패드 핀치나 보기 메뉴로 배율을 조절합니다.

쪽 메뉴에서 머리말·꼬리말·워터마크 편집을 선택하면 문서 위에 편집 영역이 열립니다. 머리말과 꼬리말 영역을 두 번 클릭해도 편집할 수 있습니다. 하단의 적용 버튼으로 문서에 반영하거나 취소 버튼과 Esc로 변경을 버릴 수 있습니다. 워터마크는 현재 구역의 한 줄 텍스트이며, 비운 뒤 적용하면 지워집니다.

앱은 Swift 바인딩의 `NativeDocumentSession`으로 Rust 문서 워커에 접근합니다. 화면에 필요한 쪽과 주변 영역을 Native Skia가 그립니다. 클립보드에는 선택한 내용과 참조 리소스를 포함하는 HWPX 문서 조각을 기록합니다. 문서 창이나 별도로 실행된 RHWP 사이에서는 이 조각으로 붙여넣고, 다른 앱에는 HTML과 일반 텍스트를 제공합니다.

## 빌드와 확인

macOS 12 이상, Swift 5.9 이상에서 저장소의 Native Skia 라이브러리와 같은 아키텍처로 빌드합니다.

```sh
cargo build --locked --release -p rhwp-native-ffi --features native-skia
mkdir -p output
apps/AppKit/build-app.sh target/release/librhwp_native_ffi.dylib output/RHWP.app
output/RHWP.app/Contents/MacOS/RhwpAppKit --acceptance samples/issue5599_oracle/3191107_leave_request_form.hwpx
open output/RHWP.app
```

macOS 네이티브 호스트 패키지의 `RHWP-macOS.zip`에 라이브러리와 앱 아이콘이 들어 있는 개발용 .app이 포함됩니다. 번들은 ad-hoc 서명을 사용합니다. 패키지 생성 시 빈 문서 편집, 한국어 조합, 중첩 표 셀 편집, HWP/HWPX 재열기, Skia 렌더링, AppKit 입력 콜백과 NSDocument 저장을 실행합니다. 실제 macOS 한국어 입력기의 후보창 배치와 Retina 화면의 스크롤은 앱에서도 확인할 수 있습니다.

## 실제 화면 확인

Retina 기기에서 macOS 버전, 디스플레이 배율, 재생률, GPU 및 앱 빌드를 함께 기록한다.
위의 `--acceptance`가 통과한 뒤 같은 문서를 열고 다음 순서로 확인한다.

1. 본문과 중첩 셀에서 한국어 입력기를 선택한다. 조합 중 방향키 이동, 후보 선택,
   취소, 확정 후 실행 취소와 다시 실행을 확인한다. 새 경로로 저장하고 다시 열어
   입력한 한글이 보존됐는지 확인한다.
2. VoiceOver로 문서 창, 본문과 셀을 이동해 읽기 순서·선택·편집 위치를 확인한다.
3. 쪽 경계를 양방향으로 스크롤하고 확대 도중 창 크기와 탭을 바꾼다.
   Instruments에서 연속 프레임 간격과 메모리를 기록한다. Metal 표시 경로를
   실제 사용한 경우에만 Metal System Trace에서 제출·완료와 텍스처 인계 순서를
   대조한다. CPU 경로에서 얻은 값은 별도 표기한다.
