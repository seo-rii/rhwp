# #8701 데스크톱 엔진 동기화 검증

[포크 #96](https://github.com/seo-rii/rhwp/pull/96)의 제품 `4c92b8c0863`과
[공용 엔진 24b460ac686](https://github.com/edwardkim/rhwp/commit/24b460ac686e2a589c2578eca3c636b857eeba3b)을 통합했다.
검증 도중 들어온 Studio iOS 입력 수정 `d8c0d4b56ac`과 쪽 영역 제한 그림의 저장 띠 원점 수정
`aeab5b859e1`은 이 검증에 포함하지 않았다.
포크의 편집 명령, 선택 가능한 PDF 단어, 복구, Windows 셸 연동과 제품 빌드 설정을 유지했다.
`apps/`와 CI 워크플로에는 변경이 없다. 제품 입력의 전체 커밋과 트리 ID는
[고정 파일](../../workbench-tools/product-sources.json)에서 확인할 수 있다.

## 동작 확인

Linux x86_64에서 Rust 1.93.1과 skia-safe 0.158.0을 사용했다. 최종 엔진과 앱 코드를 담은 `146f63b107c`를
별도 작업 트리에서 빌드했다. 이후 커밋에는 검사 입력을 만드는 코드, 문서 및 제품 입력 확인 절차가 있다.

- 실제 공유 라이브러리로 WinUI 계약 10개, 실시간 PDF 1개, 패키지·Native 계약 15개가 통과했다.
  저장과 PDF 내보내기가 진행되거나 취소될 때 타일과 한글 입력이 처리됐다.
- Qt 오프스크린에서 한글 조합, 클립보드, 저장과 편집의 경합, 다시 열기, 머리말·꼬리말과 워터마크를 확인했다.
  AppKit Swift 소스는 구문만 검사했다. Windows·macOS 실기기, 물리 GPU, 프린터, 실제 IME 지연은 미측정이다.
- 디버그 라이브러리의 열기 실패를 GDB로 추적했다. 최적화를 끈 worker의 명령 처리와 문서 구성 함수의
  스택 프레임 합이 2 MiB를 넘었다. 디버그 worker에서만 8 MiB를 지정했다.
  이 변경을 포함한 `6ee48311592`에서 별도 스택 환경 변수 없이 앱 검사 26개가 통과했다.
- 본문 글자 없이 표 두 개가 붙어 있을 때 DocInfo 스트림을 재조립하면 이전 캐럿 위치가 되살아났다.
  원본 속성 레코드와 스트림에 같은 UTF-16 위치를 기록한다. 중첩 표에서는 앞 글자가 차지하는 폭까지
  포함해 바깥 그림과의 겹침을 판단한다. 겹침 거절과 분리된 그림의 편집·재열기를 각각 검사했다.

## 출력 대조

공공기관 공개 HWP 3개와 HWPX 1개의 모든 쪽을 96 dpi, 호환 모드 2022로 비교했다.
[원본 해시](task_m100_8701_engine_sync/sha256.tsv)는
[공용 엔진 #10231의 기록](https://github.com/edwardkim/rhwp/blob/24b460ac686e2a589c2578eca3c636b857eeba3b/mydocs/report/task_m100_10231/sha256.tsv)과 비교한 값이다.
이후 SVG·PDF 내보내기 기능이 바뀌어 해당 두 출력은 [별도 비교표](task_m100_8701_engine_sync/exports.tsv)에
각 경로의 기준 리비전을 기록했다.

| 공개 입력 | 쪽 | Native 최소 실루엣 일치율 | 새 WASM 최소 실루엣 일치율 |
| --- | ---: | ---: | ---: |
| 회의 결과 | 2 | [99.04%](task_m100_8701_engine_sync/native/kmcc.tsv) | [99.59%](task_m100_8701_engine_sync/wasm/kmcc.tsv) |
| 수산 기후 | 4 | [98.90%](task_m100_8701_engine_sync/native/nifs.tsv) | [99.82%](task_m100_8701_engine_sync/wasm/nifs.tsv) |
| 남부 프로그램 양식 | 3 | [99.97%](task_m100_8701_engine_sync/native/south.tsv) | [99.94%](task_m100_8701_engine_sync/wasm/south.tsv) |
| 서부 위임전결 규정 | 6 | [97.06%](task_m100_8701_engine_sync/native/west.tsv) | [97.17%](task_m100_8701_engine_sync/wasm/west.tsv) |

- Native와 WASM의 PNG 30장은 #10231 기록과 바이트가 일치했다.
  [Native 1쪽](task_m100_8701_engine_sync/native/west-1.png)과 [2쪽](task_m100_8701_engine_sync/native/west-2.png),
  [WASM 1쪽](task_m100_8701_engine_sync/wasm/west-1.png)이 98% 미만이다.
  [기존 판독](https://github.com/edwardkim/rhwp/blob/24b460ac686e2a589c2578eca3c636b857eeba3b/mydocs/report/task_m100_10231_report.md)의
  HY헤드라인M 등 대체 글꼴과 서명행 차이가 있는 쪽이다. [WASM 2쪽](task_m100_8701_engine_sync/wasm/west-2.png)은 99.70%다.
- SVG 15개는 공용 엔진 검증본 `956778d17ad`와 일치했다. Direct PDF의 `pdftotext -enc UTF-8 -layout`
  출력은 `3610995d22b`와 3개가 같았다. 서부 문서는 6,687바이트에서 6,685바이트로 바뀌었다.
  공백을 제외한 문자 순서는 같다. 텍스트를 추출할 때의 띄어쓰기 차이는 남아 있다.

## 회귀 검사 및 남은 판단

첫 전체 검사 `4322b3b4b84`에서 14,455건을 실행해 13,836건이 통과했다.
희소 체크아웃에서 런타임에 참조하는 자료를 복원하고 같은 바이너리로 재실행해 554건이 더 통과했다.
이후의 집중 검사는 각 변경과 환경에 해당하는 경로를 확인한다.
Native Skia 라이브러리는 `6ee48311592`에서 본 패키지 3,866건과 의존 패키지 182건이 통과했다.
별도 입력을 필요로 한 KTX 캐럿 검사 1건은 같은 바이너리와 추적한 원본으로 재실행해 통과했다.

남은 65건은 다음과 같이 확인했다. 마지막 커밋에서 전체 검사를 다시 실행하지는 않았다.

- Linux 호스트에서 Landlock을 사용할 수 없었던 PDF 검사 15건은 같은 검사 소스를
  `146f63b107c`의 라이브러리에 연결해 Linux 6.12 가상 머신에서 모두 통과했다.
- 11건은 수정한 벤치·편집 코드, 캐시 무효화 목록 및 문서에 대해 집중 검사에서 확인했다.
- 9건은 엄격한 CFB 열기 실패와 본문이 참조하는 지연 그림이 필요하다. 업스트림과 같은 방식으로
  합성 입력을 만들어 제품 라이브러리와 검사한 뒤 세 파일을 `8c139cea5da`에 반영했다.
- 일반 검사 30건은 포크의 기대와 다르다.

Native Skia는 `146f63b107c`에서 464건 중 처음 457건이 통과했다. 별도 입력 2건은 추적하는
원본 파일을 복원했고, Landlock이 필요한 4건은 Linux 6.12 가상 머신에서 같은 바이너리로 재실행했다.
6건 모두 통과해 총 463건이 통과했다. 나머지 1건은 포크가 Direct PDF에서 실선 이중선을 거절하도록
요구하지만, 공용 엔진은 두 개의 벡터 선으로 출력하기 때문이다. 업스트림의
`render_p37_direct_pdf_export.rs`에 제품 전용 `PageBackgroundNode.pattern` 두 곳을 `None`으로
초기화해 별도로 실행한 51건은 통과했다. 이중선의 벡터 경로와 화살표 꼭짓점을 확인했으며
그림자와 지원하지 않는 연결선은 여전히 거절했다.

[일반 30건과 Native Skia 1건의 목록](task_m100_8701_engine_sync/unresolved.tsv)을 첨부했다.
중복 조판을 정리한 제품 라이브러리로 다시 확인했다. 기존 골든과 기대값은 유지했다.
예를 들어 #2063은 포크에서 161쪽, 업스트림에서 162쪽을 요구한다.
#9239의 용지 밖 개체 276건과 회의 결과 HWPX의 원본 헤더 필드 차이 27·1·52건은
업스트림에 기록된 값과 일치하지만 포크의 기준과 다르다. 일반 검사 중 나머지 28건과 연관된 업스트림 검사
22개 파일을 별도 하네스에서 제품 라이브러리에 연결한 213건은 통과했다.
포크 기준을 변경하려면 양쪽의 의도와 독립 인쇄본을 다시 검토해야 한다.

## 재현

```bash
node scripts/rust-test-suite-manifest.mjs --prepare
cargo fmt --all -- --check
cargo clippy --locked -- -D warnings
cargo clippy --locked --workspace --all-targets -- -D warnings
cargo clippy --locked -p rhwp --lib --target wasm32-unknown-unknown -- -D warnings
cargo nextest run --locked --cargo-profile release-test --tests --test-threads 4 --no-fail-fast
cargo test --locked --profile release-test --features native-skia --lib
report=mydocs/report/task_m100_8701_engine_sync
args=()
while read -r target; do args+=(--test "$target"); done < "$report/native-targets.txt"
pattern=$(paste -sd'|' "$report/native-modules.txt")
cargo nextest run --locked -p rhwp --cargo-profile release-test --features native-skia "${args[@]}" --no-fail-fast --test-threads 3 -E "binary(cli_exit_codes_native) | binary(issue_1144_native) | test(/(^|::)($pattern)::/)"
cargo build --locked --profile release-test -p rhwp -p rhwp-native-ffi --bin rhwp --lib --features rhwp/native-skia,rhwp-native-ffi/native-skia
scripts/wasm-pack-locked.sh --target web --out-dir pkg --dev
lib="${CARGO_TARGET_DIR:-target}/release-test/librhwp_native_ffi.so"
dotnet build apps/WinUI.Smoke/Rhwp.WinUI.Smoke.csproj --configuration Release
python3 -B scripts/package-native-host.py --probe-library "$lib"
python3 -B bindings/Native/tests/native_background_overlap.py --library "$lib"
python3 -B bindings/Native/tests/native_search_contract.py "$lib"
QT_QPA_PLATFORM=offscreen python3 -B bindings/Native/tests/native_window_smoke.py --library "$lib" --screenshot qt-release.png
python3 workbench-tools/product-sources.py verify --revision "$(git rev-parse HEAD)"
```

Linux에서는 `ttfs/opensource`로 글꼴을 제한하고 `RHWP_WEBFONT_OFFLINE=1`로 실행했다.
위 빌드의 `librhwp_native_ffi.so`를 사용한다. 실제 제품 빌드 프로필은 `lto="thin"`과
`codegen-units=16`을 유지했다. Codex와 Git을 사용해 통합하고 GDB로 스택 고갈을 추적했다.
글꼴 경로 격리에는 bubblewrap, PDF 검사에는 QEMU, 새 WASM 실행에는 Chromium을 사용했다.
시각 검사는 공개 입력마다 2020 기준 PDF를 지정해 `scripts/visual_sweep.py --silhouette-only --rasterizer png --dpi 96 --compat 2022 --page-workers 1`을 실행했다.
WASM 검사는 새로 빌드한 패키지 경로를 `--wasm-pkg`으로 지정했다.
