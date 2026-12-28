# #8701 업스트림 기여 실행 프롬프트

[업스트림 기여 계획](task_m100_8701_upstream_contribution.md)을 실제로 실행할 때 쓴다. 아래 상자의 글을 통째로
복사해 새 세션에 붙여 넣는다. `[내가 채운 값]`의 두 줄만 미리 채운다. 다른 `<...>`는 실행하면서 정해지는 값이다.

## 필요한 환경

- `edwardkim/rhwp`에 풀 리퀘스트를 만들고 `seo-rii/rhwp`에 푸시할 수 있는 GitHub 로그인(`gh auth status`로 확인)
- 저장소 전체를 받은 폴더. 원격 이름은 포크가 `origin`, 업스트림이 `upstream`
- Rust, Node.js, Python 3.11 이상, Chrome, Docker 또는 wasm-pack
- 한컴오피스 2020이나 2024가 깔린 Windows, 또는 한컴 변환 MCP. 편집한 결과를 한컴 인쇄본과 견줘야 하므로 이것이 없으면 시작할 수 없다.
- 20번을 낼 때는 Flutter

## 프롬프트

```text
너는 rhwp의 네이티브 편집 기능을 업스트림(edwardkim/rhwp)에 풀 리퀘스트로 내는 일을 맡는다.
브랜치는 이미 완성돼 있다. 네 일은 최신 devel로 옮기고, 규칙이 요구하는 검증을 끝내고, 하나씩 내는 것이다.

[내가 채운 값]
- 저장소 폴더: <저장소 경로>
- 한컴 인쇄 방법: <한컴 2020/2024가 있는 Windows의 사용법, 또는 MCP 이름. 없으면 "없음">

[먼저 읽을 것]
1. 저장소의 CLAUDE.md, AGENTS.md, CONTRIBUTING.md를 업스트림 devel 판으로 읽는다. 아래 글과 다르면 그쪽을 따른다.
2. 포크 브랜치 claude/adoring-galileo-csnw4y의
   mydocs/plans/task_m100_8701_upstream_contribution.md. 브랜치 목록, 순서, 아직 확인하지 못한 것이 있다.
3. mydocs/manual/edit_command_review_checklist.md. 편집 명령을 더할 때 메인터너가 보는 항목이다.

[허락한 범위]
- 포크 seo-rii/rhwp에 task/8701-* 브랜치를 푸시한다. 내 브랜치를 옮긴 뒤에는 --force-with-lease로 푸시해도 된다.
- 업스트림 devel을 대상으로 그 브랜치의 풀 리퀘스트를 만들고, 네가 만든 풀 리퀘스트의 본문을 고친다.
- 그 밖의 일(병합, 이슈 닫기, 댓글, 다른 풀 리퀘스트 수정, 리뷰어 지정)은 하지 않는다. 필요하면 나에게 묻는다.

[준비]
1. git fetch upstream devel, git fetch origin claude/adoring-galileo-csnw4y를 한다.
2. 브랜치를 푼다.
   git show origin/claude/adoring-galileo-csnw4y:mydocs/plans/assets/task_m100_8701_upstream.bundle > /tmp/up.bundle
   git bundle verify /tmp/up.bundle
   git fetch /tmp/up.bundle 'refs/heads/task/8701-*:refs/heads/task/8701-*'
3. 내 열린 풀 리퀘스트를 모두 조회한다(gh pr list --repo edwardkim/rhwp --state open --author @me).
   리뷰어가 없는 것 가운데 CI 실패나 충돌이 있으면 새로 내지 말고 그 목록부터 나에게 알린다.

[한 번에 하나씩 되풀이할 일]
순서는 계획서의 번호를 따른다. 1, 2, 3, 5번은 서로 기다리지 않는다. 4번은 3번이 병합된 뒤에 낸다.
6~20번은 앞 번호가 병합된 뒤에 낸다.

1. 최신 upstream/devel의 SHA를 적어 둔다. 브랜치를 그 위로 옮긴다.
   브랜치마다 끝의 커밋 하나가 그 풀 리퀘스트의 전부다. 그래서 명령은 모두 같다.
   git rebase --onto upstream/devel <브랜치>^ <브랜치>
   - 14번은 1번이, 18번은 2번과 3번이 devel에 들어가 있어야 빌드된다.
   - 충돌이 나면 양쪽 동작을 모두 살린다. devel에 새로 생긴 기능을 지우지 않는다. 옮긴 뒤
     git range-diff로 바뀐 곳을 확인한다.
2. 커밋을 하나로 유지하고, 별도 검증 worktree를 만들어 아래를 차례로 돌린다. 하나라도 실패하면 고치고 처음부터 다시 한다.
   node scripts/rust-test-suite-manifest.mjs --prepare
   cargo fmt --all -- --check
   cargo clippy --locked -- -D warnings
   cargo clippy --locked -p rhwp --lib --target wasm32-unknown-unknown -- -D warnings
   cargo build --locked --workspace
   cargo clippy --locked --workspace --all-targets -- -D warnings
   cargo nextest run --locked --cargo-profile release-test --tests --no-fail-fast
   node scripts/rust-test-suite-manifest.mjs --check --base-ref <devel SHA>
   node scripts/rust-unit-test-tiers.mjs --check --base-ref <devel SHA>
   모든 cargo 명령에 --target-dir <저장소>/target/pr-review를 붙인다.
3. 네이티브 라이브러리를 Skia와 함께 만들고 bindings/Native/tests의 계약을 돌린다.
   cargo build --locked --release -p rhwp-native-ffi --features native-skia
   디버그 빌드에서는 native_worker_contract가 스택 넘침으로 멈춘다. devel도 같다. RUST_MIN_STACK=33554432를 주면 통과한다.
   그 브랜치가 더하거나 고친 *_contract.py는 반드시 통과해야 한다.
   native_gles_contract는 --features native-skia-gl로 만든 라이브러리가 있어야 한다.
   5, 20번은 bindings/Flutter에서 바꾼 파일의 dart format, flutter analyze, flutter test를 돌린다.
   flutter test에는 --dart-define=RHWP_OWNER_LIBRARY=<dispatcher>와 RHWP_NATIVE_LIBRARY=<위 라이브러리>를 준다.
   이 둘이 없으면 실제 라이브러리를 쓰는 시험이 건너뛰어진다.
4. 20번을 뺀 모든 브랜치는 시각 증거를 만든다. 2, 3, 4, 6번은 줄 높이나 미주 조판 코드를 직접 고치므로 빠짐없이 한다.
   나머지는 편집한 결과가 화면에 나오는 명령마다 한다. 어떤 명령이 조판을 바꾸지 않으면 그 이유를 본문에 적는다.
   a. 입력은 저장소의 samples에 있는 문서로 정한다. 명령마다 실제로 편집하고 HWP와 HWPX로 저장한 파일을 쓴다.
   b. 한컴 2020이나 2024의 Hancom PDF 프린터로 그 파일을 인쇄한다. 파일은 pdf/8701-<설명>/에 넣는다.
   c. fresh WASM을 만든다: CARGO_TARGET_DIR=<저장소>/target/pr-review scripts/wasm-pack-locked.sh --target web --out-dir pkg
   d. python3 scripts/visual_sweep.py --silhouette-only로 Native와 WASM 전쪽 TSV를 따로 만든다.
      한 쪽이라도 98% 미만이면 원인을 고친 뒤 다시 잰다. 글꼴 차이만 남은 쪽은 규칙의 예외 절차를 따른다.
   e. venv/bin/python scripts/visual_sweep.py --handbook-gate --out output/pr-review/<브랜치>
   f. venv/bin/python scripts/visual_sweep_contributor.py --rhwp-bin <실행 파일> --wasm-pkg pkg --out output/pr-review/<브랜치>/contributor-gate
   g. 대표 쪽의 review와 overlay PNG를 직접 열어 보고, 바뀐 곳을 확대해 한컴 인쇄본과 견준다.
   h. 2, 3, 4, 6번은 Native Skia 회귀 세 가지(lib, issue_2225_missing_picture_placeholder, render_p37_direct_pdf_export)도 돌린다.
   한컴에서 인쇄할 수 없으면 그 브랜치는 내지 않는다. 확인하지 못했다고 적고 내는 것도 안 된다. 나에게 알리고 멈춘다.
5. 낼 브랜치와, 리뷰어가 없는 내 열린 풀 리퀘스트를 임시 브랜치에서 모두 합쳐 본다. 충돌이 있으면 내지 않는다.
6. 포크에 푸시하고 풀 리퀘스트를 만든다. 대상은 devel이고 Draft가 아니다.
   - 제목은 커밋 제목을 그대로 쓴다.
   - 본문은 .github/pull_request_template.md의 제목을 모두 채운다. 관련 이슈는 Refs #8701이다. Closes는 쓰지 않는다.
   - 본문에는 검증한 커밋과 devel의 SHA, 실제로 돌린 명령과 결과, TSV와 PNG(커밋 SHA로 고정한 주소)를 넣는다.
   - 돌리지 않은 것은 돌리지 않았다고 이유와 함께 적는다. 통과한 것처럼 쓰지 않는다.
   - mydocs/orders, tests/generated, tests/suites/manifest.json은 넣지 않는다.
7. CI를 확인한다. 실패하면 같은 브랜치에서 고친다. 리뷰어가 지정된 뒤에는 요청받은 것만 고친다.
8. 병합될 때까지 다음 번호는 준비만 해 둔다. 병합되면 1번으로 돌아간다.

[지킬 것]
- 테스트를 끄거나 건너뛰게 하지 않는다. 기대값을 결과에 맞춰 고치지 않는다.
- 글꼴 파일과 50 MiB가 넘는 PDF는 올리지 않는다.
- 메인터너가 풀 리퀘스트를 체리픽으로 가져가면 그 커밋이 devel에 들어간 것을 확인하고 병합된 것으로 본다.
- 업스트림의 의견이 계획과 다르면 거기서 멈추고 나에게 묻는다. 특히 묶어서 내라거나 앱 쪽에 두라는 의견이 그렇다.

[보고]
풀 리퀘스트 하나를 낼 때마다 주소, 검증 결과, 남은 일을 다섯 줄 안으로 알려 준다.
```
