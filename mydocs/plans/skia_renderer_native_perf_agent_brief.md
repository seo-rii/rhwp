# Skia 기능·렌더러 성능·네이티브 앱 성능 작업 지시서 (에이전트 인계용)

작성일: 2026-12-12

이 문서는 저장소 쓰기 권한과 GitHub 이슈·PR 권한이 있는 에이전트에게 작업을 넘기기 위한 지시서다.
조사 결과(무엇이 비어 있는가), PR 묶음(어떻게 나눠 올리는가), 묶음별 구현 방법과 검증 기준을 한 문서에 담았다.

읽는 순서: 1장(전제) → 2장(공통 규칙) → 3장(PR 구성과 순서) → 4장에서 맡은 PR → 5장에서 해당 항목 상세.

---

## 1. 전제

### 1.1 기준 시점

| 대상 | 기준 |
| --- | --- |
| 업스트림 | `edwardkim/rhwp` `main` `c200afa55` (2026-12-08, v0.9.2) |
| 포크 제품 라인 | `seo-rii/rhwp` `task/8701-native-app-preview-audit-20261209` `4beb621b1` |
| 트래킹 이슈 | [#536](https://github.com/edwardkim/rhwp/issues/536) 다중 렌더러 지원, [#8701](https://github.com/edwardkim/rhwp/issues/8701) Skia/Native 코어와 WinUI 3 편집기 로드맵 |

포크의 기본 브랜치 `skia`는 v0.7.3 기반의 오래된 상태다. 작업 기반으로 쓰지 않는다.

### 1.2 이 문서의 신뢰 수준

- 항목 대부분은 코드와 `mydocs/` 문서의 정적 조사 결과다. 조사자가 직접 측정한 값은 없다.
- 수치는 저장소 문서와 이슈 본문에 적힌 값을 옮긴 것이다(1.4).
- `[추정]` 표시는 코드 형태에서 추론한 것이다. **구현 전에 실제로 재현하거나 측정해 확인한다.** 확인되지 않으면 그 항목은 빼고 PR 본문에 뺀 이유를 적는다.
- 파일 경로는 업스트림 `main` `c200afa55` 기준이다. 줄 번호는 근사값이므로 심볼 이름으로 다시 찾는다.
- 업스트림 이슈는 공개 페이지로 읽었다. #536·#8701 본문 뒷부분과 댓글은 요약본이라 체크박스 상태는 확인하지 못했다. 착수 전에 두 이슈 본문을 직접 다시 읽는다.

### 1.3 착수 전에 상태를 다시 확인할 것

아래는 이 문서 작성 시점에 진행 중이던 작업이다. 중복 구현을 피하기 위해 각 PR 착수 전에 머지 여부를 확인한다.

| 대상 | 내용 | 관련 묶음 |
| --- | --- | --- |
| 업스트림 #10143 | 수식 프레임 캐시 | U7 |
| 업스트림 #10144 | 접힌 IME 조합 미리보기 제자리 교체 | U4 |
| 업스트림 #10184 (머지됨) | 미주 단 맞춤 1단계(재생당 준비 비용 축소) | U7 |
| 업스트림 #10174, #10195 | 큰 문서 부분 조판([#10041](https://github.com/edwardkim/rhwp/issues/10041)) | U6, U9 |
| 업스트림 #9616 | WinUI 조합·연속 삭제([#9591](https://github.com/edwardkim/rhwp/issues/9591) 일부) | U4 |
| [seo-rii/rhwp#78](https://github.com/seo-rii/rhwp/pull/78) | Studio 가시 쪽 레이어 트리 중복 읽기 제거 | U9 |
| [seo-rii/rhwp#80](https://github.com/seo-rii/rhwp/pull/80) | Canvas2D 화면 배치에서 그림 정보만 조회 | U9 |
| [seo-rii/rhwp#81](https://github.com/seo-rii/rhwp/pull/81) | WinUI 스크롤 타일, 래스터 캐시 24MiB, 유휴 저장 | U5, D1 |
| [seo-rii/rhwp#82](https://github.com/seo-rii/rhwp/pull/82) | 중첩 표 캐럿 조회, PDF 인쇄 캐시 | U1(R16) |
| [seo-rii/rhwp#86](https://github.com/seo-rii/rhwp/pull/86) | 수식 프레임 캐시, IME 제자리 미리보기(제품 라인판) | U4, U7 |
| 포크 브랜치 `task/8701-direct-pdf-conical-gradient`, `-square-gradient`, `-hatches` | Direct PDF 그라데이션·해치(내용 미확인) | F3 |

### 1.4 확인된 기준 수치

목표를 세울 때 쓰는 값이다. 모두 저장소 문서나 이슈 본문에 기록된 것이다.

| 구분 | 값 | 출처 |
| --- | --- | --- |
| 네이티브 열기(Linux worker) | 383쪽 편람 79,854ms, 첫 타일 80,115ms, 최대 RSS 2.99GB. 195쪽 보고서 25,139ms, 2.72GB | `mydocs/pr/assets/seo-rii-20261204/claims/9774-linux-long-document.json` |
| cold 타일(512², 배율 1) | 12–660ms, warm 약 4ms | 같은 파일 |
| 표 셀 한글 확정 | 17쪽 중첩 표 HWP: `applyImeEdit` 중앙값 73.96ms, 확정→캐럿 픽셀 199.37ms | `…/claims/9781-9785-linux-cell-typing.json` |
| WinUI 조합 표시 | 빈 문서 5.06ms, 17쪽 본문 259.75ms, 같은 문서 표 셀 583.15ms, 383쪽 본문 750.20ms. 목표 조합 p95 33ms, 확정 p95 50ms | [#9591](https://github.com/edwardkim/rhwp/issues/9591) |
| `insertText` 1회 | 수식 많은 23쪽 문서 2.5–4.7초 | [#9663](https://github.com/edwardkim/rhwp/issues/9663) |
| 미주 단 맞춤 | 23쪽·미주 46개 문서 0.95초, 하단 재생 1,217회 | [#10177](https://github.com/edwardkim/rhwp/issues/10177) |
| Studio 첫 쪽 | 383쪽 편람 약 10.1초 | [#10041](https://github.com/edwardkim/rhwp/issues/10041) |
| PDF 내보내기 | Windows 글꼴 717개 환경에서 1쪽 0.5–1.5초, 19쪽 30–33초 | [#9433](https://github.com/edwardkim/rhwp/issues/9433) |
| WinUI 메모리 | 공개 HWP 첫 쪽 후 working set 약 1.7GB | `mydocs/pr/archives/pr_9504_review.md` |
| WinUI 단일 EXE | 237,923,284 B | 같은 파일 |
| 레이어 트리 JSON | 큰 그림 문서에서 한 번에 48,539,511자 | [seo-rii/rhwp#78](https://github.com/seo-rii/rhwp/pull/78) |

### 1.5 필요한 권한과 환경

- `upstream/devel`을 fetch하고 포크(`seo-rii/rhwp`)의 `task/…` 브랜치에 push할 수 있어야 한다.
- 업스트림에 이슈와 PR을 만들 수 있어야 한다.
- 트랙 A의 U11과 포크 D1–D3는 Windows·macOS 실기기와 물리 GPU가 필요하다. 없으면 해당 검증을 `미측정`으로 적고 사람에게 넘긴다.
- Rust는 `rust-toolchain.toml`의 툴체인, `cargo nextest`, WASM target이 필요하다. Studio는 Node 24와 잠금 파일 기준 설치.

### 1.6 하지 말 것

- 원격 push, PR 생성, 이슈 종료, 머지는 작업지시자 승인 없이 하지 않는다.
- Draft PR을 만들지 않는다. 번호 확보나 CI 시작 목적의 PR도 만들지 않는다.
- 리뷰어가 지정된 PR 브랜치에 임의로 push하지 않는다. 메인테이너가 요청한 보정만 올린다.
- 테스트를 끄거나 기대값·골든을 바꿔서 통과시키지 않는다.
- `mydocs/orders/`와 `mydocs/pr/`는 건드리지 않는다. 메인테이너 전용이다.
- 측정하지 않은 개선 수치를 PR 본문에 쓰지 않는다. 측정 환경이 없으면 `미측정`이라고 쓴다.
- 조판 결과(줄바꿈, 쪽 나눔, 쪽 수)를 바꾸는 변경을 성능 PR에 섞지 않는다. U7만 예외다.

---

## 2. 공통 작업 규칙

업스트림 `CONTRIBUTING.md`, `mydocs/manual/pr_review/*.md`, 저장소 `CLAUDE.md`의 규칙을 이 작업에 맞게 줄였다. 착수 전에 원문을 읽는다.

### 2.1 묶음 하나의 절차

1. **이슈**: #536 또는 #8701 하위로 이슈를 만든다. 제목은 4장의 "이슈 제목(안)"을 쓴다.
2. **브랜치**: 최신 `upstream/devel`에서 `task/<이슈번호>-<영문 설명>`으로 딴다.
3. **수행 계획서**: `mydocs/plans/task_m100_<이슈번호>.md`. 작업지시자 승인을 받는다.
4. **구현 계획서**: `mydocs/plans/task_m100_<이슈번호>_impl.md`. 3–6단계. 4장의 "구현 단계"를 출발점으로 삼는다. 승인을 받는다.
5. **단계 반복**: 분석 → 코드 수정·검증 → 결과 기록 → 커밋. 단계 보고서는 `mydocs/working/task_m100_<이슈번호>_stage<N>.md`이고 해당 단계 소스와 같은 커밋에 넣는다. 단계마다 승인을 받고 다음으로 간다.
6. **최종 보고서**: `mydocs/report/task_m100_<이슈번호>_report.md`.
7. **검증**: 2.3의 변경 범위별 검증을 별도 worktree에서 실행한다. 순서는 로컬 커밋 → 그 커밋의 worktree 검증 → 같은 커밋 push.
8. **PR**: 대상은 `devel`. Open PR로 낸다. 본문에 검증한 SHA, 실제 명령, 환경, 결과를 적는다. 에이전트 보조 작업이면 사용한 도구와 재현 명령도 적는다.

### 2.2 PR 묶는 원칙

- 한 묶음이 한 이슈, 한 PR이다. 구현 계획서의 단계가 그 PR의 커밋이다.
- 한 PR에 여러 수정을 담을 때는 수정 단위로 커밋을 분리한다.
- 1,000줄을 넘으면 메인테이너가 별도 검토 주기로 처리한다(`pr_review/rework_and_exceptions.md` 11.3). 이 계획의 묶음은 대부분 넘는다. 감수한다.
- 스택 PR을 만들지 않는다. 같은 트랙의 다음 PR은 앞 PR이 머지된 뒤 최신 `upstream/devel`에서 브랜치를 딴다.
- 동시에 열어 두는 PR은 트랙당 1개, 합쳐서 최대 3개다.
- 새 PR을 내기 전에 본인 계정의 기존 열린 PR에서 CI 실패와 충돌을 먼저 해결한다.
- 묶음을 더 잘게 쪼개지 않는다. 지난 #8701 시리즈는 열린 PR 70건을 메인테이너가 통합 브랜치로 다시 묶어 검토했다(`mydocs/pr/seo_rii_20261129_first30_review_plan.md`).

### 2.3 변경 범위별 필수 검증

정본은 `mydocs/manual/pr_review/local_validation.md` 4.3이다.

| 변경 범위 | 필수 검증 |
| --- | --- |
| Rust renderer/layout/typeset/WASM | fmt, Clippy 3종, 관련 focused 회귀, `release-test` 전체, Native Skia 3종(lib·누락 이미지·직접 PDF 회귀), fresh WASM 빌드, 시각 검증 |
| Rust parser/model/CLI | fmt, Clippy 3종, 관련 focused 회귀, `release-test` 전체 |
| 조판·렌더링 결과에 영향 | 위에 더해 검증 입력 HWP/HWPX를 커밋에 포함, 전쪽 Native TSV와 fresh WASM TSV 원본, 대표 PNG. 글꼴로 설명되지 않는 98% 미만 쪽은 고친 뒤 제출 |
| 편집·저장·열기 | 편집 → 저장 → 다시 열기 → 재저장 → 다시 열기로 내용 보존 확인 |
| Studio 단독 | fresh dev WASM, TypeScript 검사, 단위 테스트, production 빌드, 관련 E2E |
| Rust와 Studio 혼합 | 해당하는 모든 행 |

Clippy 3종:

```bash
cargo clippy --locked -- -D warnings
```

```bash
cargo clippy --locked -p rhwp --lib --target wasm32-unknown-unknown -- -D warnings
```

```bash
cargo clippy --locked --workspace --all-targets -- -D warnings
```

모든 범위 공통인 커밋 공백 검사:

```bash
git fetch upstream devel && git diff --check upstream/devel...HEAD && git diff --check
```

보조 진단 도구:

```bash
python tools/object_visual_regression.py --preset ovr5 -o output/ovr --diff-against devel
```

```bash
cargo run --release --example edit_sweep -- samples -o output/sweep/branch.tsv
```

### 2.4 성능 PR의 증거

- 절대 시간은 제출 기준이 아니다. 같은 환경의 전후 상대 비교를 적는다(`CONTRIBUTING.md` "성능 검증 책임").
- 회귀 게이트는 결정적인 **작업량 카운터**로 만든다(트리 복사 횟수, 재조판 문단 수, 타일 재생 횟수 등). 시간 기준 테스트를 추가하지 않는다.
- 출력이 바뀌지 않아야 하는 PR은 변경 전후의 Native PNG 해시, SVG 바이트, PDF 추출 텍스트가 같음을 보인다.
- 재현 절차와 사용한 공개 샘플 이름을 적는다.

### 2.5 업스트림과 포크의 경계

업스트림 `ROADMAP.md`의 "업스트림과 다운스트림의 경계"에 따른다.

- **업스트림(`devel`)**: 코어 엔진, 조판, 렌더러, WASM API, Studio, `src/native_host`, `bindings/`.
- **포크 제품 라인**: `apps/WinUI`, `apps/AppKit`, 패키징, 기기별 검증. PR 대상 브랜치는 포크의 현재 제품 브랜치다.

두 범위가 섞이면 공용 확장점만 업스트림 PR에 넣고 앱 코드는 포크 PR로 뺀다.

---

## 3. PR 구성과 순서

항목 번호(S·R·N·M)의 내용은 5장에 있다.

### 3.1 트랙 A: 코어·네이티브 성능 (업스트림)

| PR | 묶음 | 포함 항목 | 선행 |
| --- | --- | --- | --- |
| U0 | 계측 기반 | M1, M2, M4, M6, M9, M10, N7 | 없음 |
| U1 | 캐시된 트리 공유 | R13–R17, R20, R22–R25, N5, N6 | U0 |
| U2 | Skia 재생 캐시 비용 | R21, R34–R39, R53, R54, N4, N44, N45 | U1 |
| U3 | 쪽 단위 무효화와 메모리 예산 | R3, R18, R19, N12, N13, N41–N43 | U1 |
| U4 | 편집 이력·IME | N8–N11, N14, N15 | U3 |
| U5 | 타일 래스터 | R40, N19–N22, N26, N27, S64, S65 | U2, U3 |
| U6 | 네이티브 열기 | N1–N3 | U3 |
| U7 | 증분 조판 | R1, R2, R4–R6, R9–R12, N51 | U0, 메인테이너 방향 합의 |
| U8 | 저장·PDF·검색 비차단 | N46, N47, N49, N50, N52, R50–R52, R67 | U4 |
| U11 | GPU 프레젠터·surface | N16, N29–N39, S67, S69–S72, S74 | U5 |

### 3.2 트랙 B: Skia 기능 (업스트림)

| PR | 묶음 | 포함 항목 | 선행 |
| --- | --- | --- | --- |
| F1 | SVG·메타파일 벡터 재생과 이미지 품질 | S32–S42, S47, S75, S76 | 없음 |
| F2 | 채움·선·수식·양식 | S24–S27, S30, S31, S43–S46, S48 | U2 |
| F3 | Direct PDF 벡터 범위 | S49–S54, S58, S60, S62 | F1, F2 |
| F4 | Direct PDF 구조·텍스트 | S55–S57, S59, S61 | F3 |
| F5 | TextRun 경로 텍스트 | S3, S5–S7, S13, S17, S19–S21, S23 | F2 |
| F6 | GlyphRun strict 경로 | S1, S2, S4, S8–S12, S14–S16, S18, S22 | F5, authority 결정 |
| F8 | 레이어 합성·그림 효과·백엔드 계약 | S28, S29, S63, S66 | F6 |

### 3.3 트랙 C: Studio (업스트림)

| PR | 묶음 | 포함 항목 | 선행 |
| --- | --- | --- | --- |
| U9 | WASM 경계 | R26–R33, R56, R57, R65, R66 | U1, U3 |
| U10 | 재생·뷰 | R8, R41–R49, R60–R62, M7, M8 | U9 |

### 3.4 포크 제품 라인

| PR | 묶음 | 포함 항목 | 선행 |
| --- | --- | --- | --- |
| D1 | WinUI GPU 표시·타일 소비 | N17, N23–N25 | U5, U11 |
| D2 | 앱 수명주기 | N48, U3·U8의 앱 측 소비 | U3, U8 |
| D3 | 패키징·기기 검증 | N18, N40, N53, N54, N56, N57, R68, M3, M5 | 없음 |

### 3.5 진행 순서

| 단계 | 트랙 A | 트랙 B | 트랙 C | 포크 |
| --- | --- | --- | --- | --- |
| 0 | 기존 열린 PR 정리 → U0 | | | |
| 1 | U1 → U2 | F1 | | D3 |
| 2 | U3 → U4 | F2 → F3 | U9 | |
| 3 | U5 → U6 → U8 | F4 → F5 | U10 | |
| 4 | U7, U11 | F6 → F8 | | D1, D2 |

### 3.6 충돌이 나는 파일

순서를 바꿀 때는 아래 파일을 건드리는 묶음끼리 동시에 열지 않는다.

| 파일 | 건드리는 묶음 |
| --- | --- |
| `src/renderer/skia/renderer.rs` | U2, U5, F2, F5, F6, F8 |
| `src/document_core/queries/rendering.rs` | U1, U3, U6, U7 |
| `src/native_host/mod.rs`, `src/native_host/editor.rs` | U3, U4, U6, U8 |
| `src/renderer/pdf.rs` | F3, F4, U8 |
| `src/paint/builder.rs`, `src/paint/paint_op.rs` | U1, U2, F6, F8 |

---

## 4. PR별 작업 지시

각 묶음의 "구현 단계"는 구현 계획서의 초안이다. 착수 시 코드를 다시 읽고 조정한다.

### U0. 계측 기반

- **이슈 제목(안)**: 렌더·편집 경로의 단계별 벤치와 작업량 회귀 검사 추가
- **브랜치 설명(안)**: `render-edit-bench-stages`
- **목표**: 이후 모든 성능 PR이 전후 비교에 쓸 도구와 결정적 회귀 검사의 틀을 만든다.
- **대상 파일**: `src/diagnostics/bench.rs`, `bindings/Native/examples/native_long_document_probe.py`, `bindings/Native/examples/benchmark_cell_typing.py`, `gym/tools/competitive_bench.py`, `tests/issue_1949_giant_cell_render_perf.rs`
- **구현 단계**
  1. `rhwp bench`에 단계를 추가한다: 레이어 트리 생성, JSON 직렬화, Skia 래스터(`native-skia`), Direct PDF, 본문 한 글자 삽입, hit-test. 기존 단계(파싱, 조판, SVG, HWPX 직렬화)는 그대로 둔다.
  2. `--json` 출력 스키마를 고정하고 문서화한다(`mydocs/tech/agent_roadmap/track_f_scale_perf.md`의 R53).
  3. 작업량 카운터를 진단 경로로 노출한다: 쪽 트리 복사 횟수, 레이어 트리 생성 횟수, 재조판 문단 수, 타일 재생 횟수, 문서 스냅샷 횟수. 수식 프레임 캐시 PR이 쓴 카운터 방식을 따른다.
  4. 네이티브 worker의 열기 응답에 단계별 시간(파싱, 스타일, 재구성, 페이지네이션, 글꼴 준비)을 선택 필드로 추가하고 probe가 읽게 한다.
  5. 거대 셀 테스트에 작업량 예산을 넣고(M9), `competitive_bench.py`를 release 빌드로 돌리게 한다(M10).
- **완료 기준**: 공개 샘플 3종 이상에 대해 단계별 중앙값이 JSON으로 나온다. 카운터 기반 회귀 테스트가 3개 이상 있다. 최종 보고서에 기준선 표가 있다.
- **주의**: CI 워크플로는 바꾸지 않는다. 시간 기준 게이트를 넣지 않는다.

### U1. 캐시된 트리 공유

- **이슈 제목(안)**: 캐시된 쪽 트리와 레이어 트리를 복사 없이 공유
- **브랜치 설명(안)**: `share-cached-page-trees`
- **목표**: 캐시 hit 경로에서 트리와 이미지 바이트의 깊은 복사를 없앤다. 출력은 바뀌지 않는다.
- **대상 파일**: `src/document_core/queries/rendering.rs`(`build_page_layer_tree_with_profile`, `build_page_layer_tree_shared_with_profile`, `build_page_tree_cached`, `with_page_tree_cached`), `src/document_core/queries/cursor_rect.rs`, `cursor_nav.rs`, `form_query.rs`, `src/document_core/commands/table_ops.rs`, `shape.rs`, `src/wasm_api.rs`, `src/wasm_api/layer_export.rs`, `src/native_host/mod.rs`(`page_size`, `render_page`), `src/paint/builder.rs`, `src/paint/resources.rs`, `src/renderer/render_tree.rs`(`ImageNode`), `src/renderer/layout/utils.rs`(`find_bin_data_bytes`), `src/model/bin_data.rs`
- **구현 단계**
  1. 레이어 트리: 내부 호출자를 모두 `*_shared_*`(Arc 반환)로 옮긴다. 소유 복사 API는 외부 호환용으로만 남긴다.
  2. 쪽 트리: clone 경로 호출자 약 29곳을 `with_page_tree_cached` 빌림으로 옮긴다. 수명 때문에 안 되는 곳은 필요한 값만 꺼내 반환한다.
  3. `ImageNode.data`를 `Arc<[u8]>`로 바꾸고 `builder.rs`의 서브트리·이미지 복제를 없앤다.
  4. 이미지 intern을 문서 단위로 dedupe하고, BinData 압축 해제 결과에 bin id + epoch 키의 작은 LRU를 둔다. 임베디드 글꼴 조회도 문서 단위로 캐시한다.
  5. 쪽 크기 전용 조회와 일괄 조회를 추가한다(N5, N6). ABI 추가는 capability 플래그로 알린다.
  6. Print 프로필의 캐시 우회 조건(R17)을 캐시 키에 넣는다. R16은 포크 #82의 내용이 업스트림에 없으면 여기에 넣는다.
- **완료 기준**: 캐시 hit에서 트리 복사 카운터가 0이다. 변경 전후 Native PNG 해시와 SVG 바이트가 같다.
- **주의**: `Arc`를 오래 쥔 호출자는 캐시가 비워져도 메모리를 붙잡는다(`native_shared_layer_tree.md`). 빌림 범위를 짧게 둔다.

### U2. Skia 재생 캐시 비용

- **이슈 제목(안)**: Native Skia 재생 캐시의 키 계산과 조회 비용 축소
- **브랜치 설명(안)**: `skia-replay-cache-cost`
- **목표**: 캐시가 아끼는 재생보다 캐시 관리가 더 비싼 구간을 없앤다.
- **대상 파일**: `src/renderer/skia/cache.rs`(`BoundedCache`, `debug_key`, `resource_identity`), `src/renderer/skia/renderer.rs`(picture·글리프 키 생성부), `src/renderer/skia/culling.rs`, `src/paint/replay_order.rs`, `src/paint/builder.rs`(`cache_hint_for`), `src/renderer/shaping.rs`, `src/renderer/shaping_context.rs`, `src/renderer/image_resolver.rs`, `src/native_host/fonts.rs`
- **구현 단계**
  1. `debug_key`의 Debug 포맷 + blake3를 빌더가 한 번 계산해 노드에 실어 둔 서브트리 digest로 바꾼다.
  2. `BoundedCache`를 O(1) LRU로 바꾼다.
  3. `resource_identity`를 문서·리소스 세대 단위로 메모한다.
  4. replay plane 순회를 한 번의 분류로 합친다. 네 백엔드(Skia, Canvas2D, SVG, CanvasKit) 중 Rust 쪽 세 곳을 같은 헬퍼로 맞춘다.
  5. 캐시 seed에서 쪽 종속 값을 분리해 머리말·꼬리말 picture를 쪽 사이에 재사용한다(R37). `StaticSubtree` 힌트를 바뀌지 않은 본문 표·문단으로 넓히는 것(R21)은 측정 후 결정한다.
  6. 셰이핑 Face 캐시에 축출을 넣고(R53), 시스템 글꼴 열거 캐시를 프로세스 단위로 올린다(N4). TTC face별 복사(N45)와 회색조 판별 전체 디코드(R54)를 줄인다.
- **완료 기준**: 같은 문서의 warm 재생에서 키 계산 시간이 재생 시간보다 작다. 픽셀 해시가 변경 전후 같다.
- **주의**: sidecar(`variantOps`)와 `outputOptions`가 키에서 빠지면 잘못된 picture를 재사용한다. `mydocs/tech/canvaskit-parity-implementation.md`의 캐시 키 계약을 지킨다.

### U3. 쪽 단위 무효화와 메모리 예산

- **이슈 제목(안)**: 편집 후 바뀐 쪽만 무효화하고 캐시에 바이트 상한 적용
- **브랜치 설명(안)**: `page-granular-invalidation`
- **목표**: 키 한 번 누를 때마다 모든 쪽의 캐시를 버리는 동작을 없앤다.
- **대상 파일**: `src/native_host/mod.rs`(`did_mutate`, `clear_caches`), `src/native_host/region_cache.rs`, `src/native_host/gpu_tiles/`, `src/document_core/queries/rendering.rs`(`invalidate_page_tree_cache*`, `paginate_pass`), `src/document_core/mod.rs`(세 캐시 필드), `src/renderer/layout.rs`(`clear_layout_caches`)
- **구현 단계**
  1. 코어가 쪽별 내용 세대(쪽 트리가 실제로 달라졌을 때만 증가)를 제공하게 한다.
  2. `did_mutate`가 변경 쪽 범위를 받도록 바꾸고, region·tile 캐시 키를 전역 revision 대신 쪽별 세대로 바꾼다.
  3. GPU 타일 키도 같은 세대를 쓰게 한다(N13).
  4. `invalidate_page_tree_cache_page`가 뒤쪽 파생 캐시를 무조건 지우는 동작을, 페이지네이션이 실제로 밀린 경우로 한정한다(R19). `paginate_pass`의 전역 셀 캐시 삭제도 dirty 구역으로 좁힌다(R3).
  5. `page_tree_cache`, `layer_tree_json_cache`, `page_layer_tree_cache`에 바이트 상한 LRU를 넣는다(R18, [#7986](https://github.com/edwardkim/rhwp/issues/7986)).
  6. `native_host`에 메모리 압박 시 코어·렌더러 캐시를 줄이는 진입점을 추가한다(N42, N43).
- **완료 기준**: 17쪽 문서에서 한 쪽을 편집했을 때 나머지 쪽의 타일 재생 카운터가 0이다. 편집 후 전체 재렌더한 결과와 픽셀이 같다.
- **주의**: 무효화가 부족하면 낡은 픽셀이 남는다. 쪽 나눔이 밀리는 편집, 머리말·꼬리말 편집, 쪽 번호 필드, 글꼴 세대 변경을 회귀 테스트에 넣는다.

### U4. 편집 이력·IME

- **이슈 제목(안)**: 네이티브 편집 이력을 문단 범위 기록으로 바꾸고 IME 조합 비용 축소
- **브랜치 설명(안)**: `native-range-history`
- **목표**: 편집 확정과 조합 갱신에서 문서 전체 스냅샷과 전체 재조판을 없앤다.
- **대상 파일**: `src/native_host/editor.rs`(`commit_edit_transaction`, `update_composition`, `cancel_composition`, `undo`, `redo`), `src/native_host/ime_edit.rs`, `src/document_core/commands/document.rs`(`save_snapshot_native`, `restore_snapshot_native`), `src/document_core/commands/text_editing.rs`(`replace_body_text_local_native`), `src/document_core/native_interaction.rs`
- **구현 단계**
  1. 이력 항목을 "변경 문단 범위 + 이전 내용"으로 기록하는 형식을 추가한다. 포크에 이미 있는 한 음절 덮어쓰기·문단 단위 입력 이력을 일반화한다.
  2. 텍스트 편집(본문, 표 셀)의 확정 경로를 새 이력으로 옮긴다. 구조 편집(표 삽입, 구역 변경 등)은 스냅샷을 유지한다.
  3. IME 조합 갱신·취소를 미리보기 구간 교체로 통일한다.
  4. 빠른 로컬 편집 경로의 조건(같은 문단 본문 8자 이하)을 표 셀과 더 긴 입력으로 넓힌다(N11).
  5. 이력에 바이트 예산을 둔다(N14). hit-test와 선택 사각형이 JSON 문자열을 거치지 않고 타입으로 돌아오게 한다(N15).
- **완료 기준**: 17쪽 중첩 표 문서의 표 셀 조합에서 문서 스냅샷 카운터가 0이다. undo/redo 뒤 저장한 파일이 스냅샷 방식과 바이트 단위로 같다.
- **주의**: raw 캐시를 지우는 setter는 스냅샷 undo를 강제한다([#5890](https://github.com/edwardkim/rhwp/issues/5890)). 편집 → 저장 → 다시 열기 → 재저장 검증이 필수다. 조합 상한(4096 스칼라, 16KiB)은 유지한다.

### U5. 타일 래스터

- **이슈 제목(안)**: Native Skia 타일을 쪽 picture에서 재생하고 병렬 래스터
- **브랜치 설명(안)**: `skia-picture-tiles`
- **목표**: 캐시 없는 타일이 쪽 트리 전체를 다시 재생하는 비용을 없앤다.
- **대상 파일**: `src/renderer/skia/tiled_region.rs`, `region_plan.rs`, `prepared_page.rs`, `culling.rs`, `renderer.rs`, `src/native_host/region_cache.rs`, `src/native_host/runtime/worker.rs`, `src/native_host/view.rs`
- **구현 단계**
  1. 쪽을 R-tree가 있는 `SkPicture`로 한 번 기록한다. `recorder.begin_recording(bounds, true)`는 정적 서브트리 캐시가 이미 쓰고 있다. 타일은 clip을 걸어 picture를 재생한다.
  2. 기존 타일 경로와의 픽셀 일치를 확인한다. 배율에 따라 달라지는 정책(SVG 래스터 배율, 장치 정렬 clip, 인쇄 최소 선 굵기)이 있는 op은 picture 키에 배율 구간을 넣거나 기존 경로로 남긴다.
  3. picture 재생은 스레드 안전하므로 타일 래스터를 병렬로 돌린다. `!Send`인 세션·렌더러 상태는 건드리지 않는다.
  4. 같은 picture로 다른 배율 타일을 만든다(N22). 확대 중에는 낮은 배율 타일을 먼저 보여 줄 수 있게 조회 API를 연다.
  5. non-tiled `RenderRegion`·`RenderPatch`에도 취소 지점을 넣는다(N26). 작은 영역 요청이 쪽 전체를 래스터하지 않게 한다(N21).
  6. `visible_regions`의 쪽 탐색을 이분 탐색으로 바꾼다(N27).
- **완료 기준**: cold 타일 요청에서 트리 재생 카운터가 쪽당 1회다. 타일 결과가 기존 경로와 픽셀 단위로 같다(차이가 있으면 원인과 범위를 보고서에 적는다).
- **주의**: skia-safe API는 버전마다 다르다. 구현 전에 현재 고정 버전(업스트림 0.158.0)의 문서를 확인한다. 타일 캐시 한도(기본 8MiB, 최대 64MiB)는 picture 메모리와 합산해 다시 정한다.

### U6. 네이티브 열기

- **이슈 제목(안)**: 네이티브 세션에 지연 페이지네이션 적용
- **브랜치 설명(안)**: `native-deferred-pagination`
- **목표**: 첫 화면 전에 문서 전체를 페이지네이션하는 동작을 없앤다.
- **대상 파일**: `src/native_host/editor.rs`(주석 "does not yet own Studio's deferred-pagination scheduler" 부근), `src/native_host/runtime/worker.rs`, `src/native_host/mod.rs`, `src/document_core/queries/rendering.rs`(`begin_deferred_pagination`, `step_deferred_pagination`, `flush_deferred_pagination`, `cancel_deferred_pagination`), `bindings/Native`
- **구현 단계**
  1. 열기에서 첫 화면에 필요한 쪽까지만 조판하고 worker 유휴 시간에 `step_deferred_pagination`을 돈다.
  2. 저장, 인쇄, PDF, 검색, 전체 쪽 수가 필요한 조회는 `flush_deferred_pagination`으로 완료를 강제한다.
  3. ABI에 "쪽 수 미확정" 상태와 진행 이벤트를 capability로 노출한다.
  4. 열기 취소를 구역 경계에서 받는다(N2). 열기 경로의 글꼴 준비를 필요한 글꼴로 한정한다(N3).
- **완료 기준**: 383쪽 편람에서 첫 타일까지의 시간이 U0 probe로 전후 비교된다. 완료 후 쪽 수와 전쪽 픽셀이 동기 열기와 같다.
- **주의**: [#10041](https://github.com/edwardkim/rhwp/issues/10041)은 메인테이너가 담당하는 Studio 측 작업이다. 코어 API를 바꿔야 하면 그 이슈에서 먼저 조율한다.

### U7. 증분 조판

- **이슈 제목(안)**: 편집 문단부터 재개하는 증분 조판과 미주 맞춤 재사용
- **브랜치 설명(안)**: `incremental-retypeset`
- **목표**: 한 글자 편집에 구역 전체를 다시 조판하는 비용을 줄인다.
- **선행 조건**: [#10177](https://github.com/edwardkim/rhwp/issues/10177) 2단계는 작성자가 메인테이너 방향 결정이 필요하다고 적어 두었다. 수행 계획서 승인 전에 방향을 받는다.
- **대상 파일**: `src/document_core/queries/rendering.rs`(`paginate_pass`), `src/renderer/typeset.rs`, `src/renderer/pagination*`, `src/document_core/commands/text_editing.rs`, `src/document_core/commands/formatting.rs`, `src/renderer/equation/cache.rs`, `src/renderer/layout/text_measurement.rs`, `src/native_host/cell_appearance.rs`
- **구현 단계**
  1. 편집 문단부터 다시 조판하다가 쪽 경계가 이전 결과와 일치하면 멈춘다([#9663](https://github.com/edwardkim/rhwp/issues/9663) 제안).
  2. 본문 `insert_text_native`를 지연·분할 페이지네이션 대상에 넣는다(R5). `beginBatch`의 문단 모양·스타일 호출을 문단 단위 지연 재구성으로 옮긴다(R6, [#8902](https://github.com/edwardkim/rhwp/issues/8902)).
  3. 미주 단 맞춤이 이전 재생 상태에서 이어가게 한다(R2).
  4. 번호 매김 재할당을 dirty 구역으로 한정하고(R4), 환경 변수 읽기를 한 번으로 줄인다(R12).
  5. 수식 캐시를 LRU로 바꾸고(R9), 글꼴 이름 분류 캐시를 키운다(R10).
- **완료 기준**: #9663의 재현 문서에서 재조판 문단 수 카운터가 구역 전체가 아니라 영향 범위로 준다. 전쪽 TSV와 편집-스윕에서 신규 변동이 없다.
- **주의**: 이 묶음만 조판 결과에 영향을 줄 수 있다. 검증 입력 HWP/HWPX 커밋, 전쪽 Native·fresh WASM TSV, 대표 PNG가 필수다. 높이 측정 이중화(R11)는 `shared_layout_measurement_engine.md` 설계가 정해진 뒤 별도로 다룬다.

### U8. 저장·PDF·검색 비차단

- **이슈 제목(안)**: 네이티브 저장·PDF·검색이 편집과 렌더를 막지 않게 분리
- **브랜치 설명(안)**: `native-nonblocking-save-export`
- **목표**: 문서당 worker FIFO에서 긴 작업이 입력과 스크롤을 막는 구간을 없앤다.
- **대상 파일**: `src/native_host/runtime.rs`, `runtime/worker.rs`, `save.rs`, `live_pdf.rs`, `search.rs`, `accessibility.rs`, `src/renderer/pdf.rs`(`usvg::fontdb::Database::new`, `load_system_fonts`), `src/renderer/native_webfonts.rs`, `src/renderer/font_environment.rs`
- **구현 단계**
  1. U4로 싸진 문서 스냅샷을 받아 저장 직렬화를 보조 스레드에서 수행한다. 취소와 진행률을 넣는다.
  2. Live PDF가 쪽 트리를 복제하지 않고 공유하게 하고, 쪽 수 상한(32쪽) 대신 진행률·취소로 전체 문서를 지원한다. 포크 #82의 ABI와 맞춘다.
  3. PDF 글꼴 DB를 프로세스 캐시로 둔다. [#9433](https://github.com/edwardkim/rhwp/issues/9433)은 작성자가 PR 의사를 밝혔으므로 착수 전에 그 이슈에 댓글로 조율한다.
  4. 검색에 문단별 텍스트 인덱스를 두고 dirty 문단만 갱신한다. 128건 상한을 페이지 방식 결과로 바꾼다.
  5. 모두 바꾸기를 `batch_mode` 한 번과 페이지네이션 한 번으로 처리한다. 쪽 레이어 트리 생성을 내보내기에서 병렬화할지(R67)는 측정 후 결정한다.
- **완료 기준**: 저장·PDF 진행 중에 타일 요청과 조합 입력이 처리된다(worker 계약 테스트). 저장 결과가 동기 저장과 바이트 단위로 같다.
- **주의**: 스냅샷 시점 이후의 편집이 저장본에 섞이면 안 된다. 강제 종료 복구(자동 저장, `.bak`) 경로를 회귀에 넣는다.

### U11. GPU 프레젠터·surface

- **이슈 제목(안)**: GPU 프레젠터의 대기 방식·복구·surface 종류 정리
- **브랜치 설명(안)**: `gpu-presenter-wait-recovery`
- **목표**: 프레임마다 생기는 대기와 복사를 줄이고 백엔드별 기능 차이를 맞춘다.
- **대상 파일**: `src/native_host/gpu_d3d.rs`(`wait_producer_fence`), `gpu_metal.rs`, `gpu_gl.rs`, `gpu_gl/recovery.rs`, `gpu_tiles/`, `src/renderer/skia/surface.rs`, `tools/skia-surface-probe`, `bindings/Flutter/{windows,macos,linux}`, `Cargo.toml`
- **구현 단계**
  1. D3D producer fence의 1ms sleep 폴링을 `SetEventOnCompletion` 대기로 바꾼다(N29). worker 완료 통지도 폴링 대신 대기 primitive로 통일한다(N16).
  2. Metal의 `submit(SyncCpu::Yes)`를 완료 핸들러 방식으로 바꾼다(N32, N33).
  3. Metal·D3D에 GL과 같은 device-loss 복구 API를 넣는다(S70). orphan slot·불변 프레임의 환불 경로를 만든다(N31, N35).
  4. Vulkan Ganesh surface를 probe에서 제품 feature(`native-skia-vulkan`)로 올린다(S67). MSAA 옵션을 추가한다(S69).
  5. GL 타일 miss가 쪽 전체를 렌더하는 경로를 U5의 picture 타일로 바꾼다(N38). Flutter 경로의 복사 횟수를 줄인다(N30, N36, N37).
  6. skia-safe 버전을 probe·루트·주석에서 맞춘다(S74).
- **완료 기준**: `wholeFrameReadbacks`, `flushSubmitMicros` 등 기존 프레젠터 카운터로 전후 비교한다. GL 복구 테스트와 같은 계약 테스트가 Metal·D3D에도 있다.
- **주의**: CI는 llvmpipe·Xvfb뿐이다. 물리 GPU에서의 프레임 시간, VRAM, 기기 손실은 `미측정`으로 적고 D3에 넘긴다. Graphite·Dawn(S68)과 HDR·P3(S73)는 이 묶음에서 다루지 않는다.

### F1. SVG·메타파일 벡터 재생과 이미지 품질

- **이슈 제목(안)**: Native Skia에서 정적 SVG·메타파일을 벡터로 재생
- **브랜치 설명(안)**: `skia-vector-svg-replay`
- **목표**: WMF·EMF·EPS·차트·OLE 미리보기가 모두 SVG를 거쳐 resvg로 래스터되는 경로를 벡터 재생으로 바꾼다.
- **대상 파일**: `src/renderer/skia/image_conv.rs`, `renderer.rs`(RawSvg·Placeholder 재생부), `metafile_print.rs`, `anisotropic_image.rs`, `print_image_sampling.rs`, `image_effect.rs`, `replay_policy.rs`, `src/renderer/image_resolver.rs`, `src/renderer/static_svg.rs`, `src/renderer/layer_renderer.rs`(`RasterOutputFormat`)
- **구현 단계**
  1. usvg 트리를 Skia 캔버스 호출로 옮기는 재생기를 만든다. 대상은 `static_svg.rs`가 정적이라고 검증한 SVG다.
  2. 필터·마스크 등 옮기지 못하는 노드가 있으면 그 SVG 전체를 기존 래스터 경로로 보낸다. 진단 카운터로 센다.
  3. WMF·EMF·EPS·차트(RawSvg) 경로를 새 재생기로 연결한다. prepared-WMF 인쇄 경로의 CTM 제한(S42)을 푼다.
  4. 이미지 샘플링: 회전·기울임 이미지의 고품질 샘플링, cubic 옵션, 표시 크기 기준 축소 디코드(S34, S35, S40).
  5. 색·형식: ICC 프로파일을 sRGB로 변환, WebP 입력, 흑백·Pattern8x8의 4096² 상한과 타일 4096회 상한 처리(S36–S39).
  6. 출력: JPEG·WebP 인코더, PNG 압축 수준 옵션, pHYs DPI 기록(S75, S76).
- **완료 기준**: 메타파일이 든 공개 샘플에서 400% 이상 확대 시 벡터로 그려진다. 100% 배율에서는 기존 래스터 결과와의 차이를 TSV로 보인다.
- **주의**: 벡터 재생은 픽셀이 달라질 수 있다. 전쪽 Native TSV가 필수이고, WASM 경로는 바뀌지 않음을 확인한다. OLE 네이티브 렌더(S41)는 미리보기 SVG 벡터화까지만 한다.

### F2. 채움·선·수식·양식

- **이슈 제목(안)**: Native Skia 채움·선·수식 장식의 근사 재생 제거
- **브랜치 설명(안)**: `skia-fill-line-equation-parity`
- **대상 파일**: `src/renderer/skia/fill.rs`, `fill_shader.rs`, `line_replay.rs`, `rectangle_fill.rs`, `equation_conv.rs`, `equation_conv/`, `renderer.rs`(양식·워터마크), `src/renderer/svg/`와 `canvas` 쪽 수식 렌더
- **구현 단계**
  1. 원뿔형(type 3) 그라데이션을 `conical_center`가 없는 경우에도 sweep으로 정확히 그린다(S24). 한컴 출력과의 대조 fixture를 만든다.
  2. 그라데이션과 패턴이 함께 있을 때의 합성(S26)과 잘못된 그라데이션의 진단(S25).
  3. 해치 패턴을 벡터 타일(picture 셰이더)로 바꾼다(S27).
  4. 점선 다중선과 커넥터 다중선(S30), perspective에서의 최소 선 굵기(S31).
  5. 수식 장식 Check·Acute·Grave·Arch(S43). SVG·Canvas 백엔드에도 없으므로 세 백엔드를 같이 구현한다. 세로 스케일 수식의 재배치(S44), 폴백 글꼴 사다리 검증(S45).
  6. 양식 캡션 글꼴과 잘림(S46), 워터마크 opacity를 문서 값에서 가져오기(S48).
- **완료 기준**: 항목별 fixture가 Native·SVG·Canvas에서 같은 모양을 낸다. 전쪽 TSV에서 기존 문서의 하락이 없다.
- **주의**: `fill.rs` 주석은 원뿔·사각 근사를 "이번에 확인한 원형 계약으로 바꾸지 않는다"고 적고 있다. 근거 문서(`direct_pdf_preflight.md`)를 읽고 독립 기준(한컴 Print PDF)으로 확인한다.

### F3. Direct PDF 벡터 범위

- **이슈 제목(안)**: Direct PDF preflight 거절 사유 해소(그라데이션·패턴·그림자·커넥터·이미지 효과)
- **브랜치 설명(안)**: `direct-pdf-vector-coverage`
- **대상 파일**: `src/renderer/pdf.rs`(`DirectPdfPreflightReason`), `src/renderer/skia/fill.rs`, `image_effect.rs`, `mydocs/tech/direct_pdf_preflight.md`, `native_direct_pdf_connectors.md`
- **구현 단계**
  1. 포크 브랜치 `task/8701-direct-pdf-conical-gradient`, `-square-gradient`, `-hatches`의 내용을 확인하고 최신 `devel` 위로 옮긴다.
  2. type 3·4 그라데이션을 PDF에서 벡터로 표현한다(S49). 사각 그라데이션은 SkSL 런타임 셰이더가 PDF로 나가지 않으므로 분할한 선형 그라데이션으로 구성한다.
  3. 패턴 채움(S50)과 도형·선 그림자(S51).
  4. 커넥터·화살표: ArcTo와 닫힌 경로의 화살표, 퇴화 접선(S52, [#7501](https://github.com/edwardkim/rhwp/issues/7501)).
  5. 이미지 효과를 픽셀로 미리 구워 넣기(S53), 메타파일·PCX 쪽 배경(S54), F1의 벡터 재생을 PDF에 연결(S58), 쪽 크기 상한(S60).
- **완료 기준**: 383쪽 편람 전체가 Direct PDF로 변환된다(S62). 각 거절 사유별 회귀 테스트가 "거절"에서 "통과 + 내용 일치"로 바뀐다.
- **주의**: 통과시킨 뒤의 PDF를 Poppler 래스터와 추출 텍스트로 확인한다. preflight만 통과시키고 내용이 틀리면 안 된다.

### F4. Direct PDF 구조·텍스트

- **이슈 제목(안)**: Direct PDF 태그 구조 확장과 텍스트 레이어 보완
- **브랜치 설명(안)**: `direct-pdf-structure-text`
- **대상 파일**: `src/renderer/pdf.rs`, `src/renderer/skia/pdf_fonts.rs`, `src/renderer/pdf_outline.rs`, `src/renderer/skia/renderer.rs`(태그 노드 id), `src/renderer/skia/legacy_font_outline.rs`
- **구현 단계**
  1. 텍스트 레이어 누락을 먼저 고친다(S61, [#10180](https://github.com/edwardkim/rhwp/issues/10180)).
  2. 레이어 트리의 TextLine·Table·Cell 그룹에서 문단·표·그림 태그를 만든다. 그림에 대체 텍스트를 붙인다(S55).
  3. CFF·fvar·합성 글꼴의 임베딩 처리(S57).
  4. preflight가 디코드·글꼴 준비·링크 목록까지 검사하게 한다(S59).
  5. 날짜 메타데이터와 PDF/A 옵션(S56). 결정적 출력이 깨지지 않게 기본값은 끈다.
- **완료 기준**: 추출 텍스트가 문서 본문과 일치한다. 태그 구조가 PDF 검사 도구에서 유효하다.

### F5. TextRun 경로 텍스트

- **이슈 제목(안)**: Native Skia TextRun 경로의 셰이핑 범위와 글꼴 폴백 확장
- **브랜치 설명(안)**: `skia-textrun-shaping-fallback`
- **대상 파일**: `src/renderer/skia/text_shaping.rs`, `text_replay.rs`, `text_replay/`(fonts, monochrome, lines, marks), `native_pua_fonts.rs`, `font_lookup.rs`, `declared_font_fallbacks.rs`, `renderer.rs`(쓰이지 않는 `TypefaceConstructionNotImplemented`)
- **구현 단계**
  1. 코드포인트 허용 목록을 유니코드 스크립트 기반 run 분할로 바꾼다(S5). 4096자 초과 span은 나눠서 셰이핑한다(S6). 제외 문자 경계의 결합을 처리한다(S7).
  2. 세로쓰기에서 `vert`/`vrt2` 치환과 세로 메트릭을 적용한다(S3).
  3. TextRun 경로에서 컬러 글꼴을 색으로 그린다(S13).
  4. PUA 폴백 체인(S19: [#7945](https://github.com/edwardkim/rhwp/issues/7945), [#10138](https://github.com/edwardkim/rhwp/issues/10138), [#10034](https://github.com/edwardkim/rhwp/issues/10034)), 글꼴 공급 순서 의존(S20, [#9732](https://github.com/edwardkim/rhwp/issues/9732)), 커닝 쌍(S21, [#7503](https://github.com/edwardkim/rhwp/issues/7503)).
  5. hinting·AA 정책을 프로필별로 정리한다(S17). 낡은 변형과 문서 문구를 정리한다(S23).
- **완료 기준**: 항목별 fixture의 Native 출력이 기대와 맞고, 기존 문서의 전쪽 TSV 하락이 없다.
- **주의**: 조판 폭(줄바꿈)은 건드리지 않는다. 셰이핑 결과로 글리프 advance가 달라져도 조판 권한은 HWP 호환 측정에 있다(`canvaskit-parity-implementation.md` Non-Goals).

### F6. GlyphRun strict 경로

- **이슈 제목(안)**: GlyphRun strict 재생의 방향·세로·효과·글리프 형식 확장
- **브랜치 설명(안)**: `glyphrun-strict-coverage`
- **선행 조건**: `SyntheticStyleAuthorityPending`, `BidiDirectionAuthorityPending`, `BidiLevelAuthorityPending`, `WritingModeAuthorityPending`, `MixedPerGlyphAuthorityPending`은 `mydocs/tech/text-ir-v2.md`의 authority 결정이 먼저다. 수행 계획서 단계에서 메인테이너 합의를 받는다.
- **대상 파일**: `src/renderer/skia/renderer.rs`(GlyphRun proof), `glyph_replay.rs`, `src/paint/paint_op.rs`, `shaping_glyph.rs`, `text_shape.rs`, `text_v2.rs`, `text_variants.rs`, `color_glyph.rs`, `src/renderer/layer_renderer.rs`
- **구현 단계**
  1. 생산자: 결합 문자, 옛한글, 이모지, variation, 합성 스타일까지 GlyphRun을 방출한다(S8). 가변 글꼴 outline(S11).
  2. 방향: RTL·bidi 수준(S1), HWPX·sideways·혼합 세로(S2), 글리프별 변환(S4).
  3. 효과: 장평, 밑줄, 취소선, 첨자, 강조점, 음영, 탭 리더가 붙은 run의 strict 재생(S9). 비트맵 전용 글리프가 섞인 run(S10).
  4. 글리프 형식: COLRv1 합성 모드·부분 sweep(S12), SVG 글리프 벡터 재생(S14, F1의 재생기 사용), 비트맵 다중 strike(S15), 네이티브 기본 옵션에서 허용(S16).
  5. 합성 굵게·기울임 authority(S18), multi-line·inferred axes(S22).
- **완료 기준**: 각 항목의 fallback reason 카운터가 fixture에서 0이 된다. 스키마 변경이 있으면 JSON·JS·TypeScript export와 CanvasKit·SVG 소비자가 같이 갱신된다.
- **주의**: 스키마는 additive로만 바꾼다. 구버전 artifact가 필드를 생략한 경우의 기본값을 문서에 적는다.

### F8. 레이어 합성·그림 효과·백엔드 계약

- **이슈 제목(안)**: 레이어 그룹의 opacity·blend와 그림 효과 모델 추가
- **브랜치 설명(안)**: `layer-compositing-picture-effects`
- **대상 파일**: `src/paint/layer_tree.rs`(`LayerNodeKind`, `GroupKind`), `src/paint/paint_op.rs`, `json.rs`, `js_value.rs`, `schema.rs`, `src/model/image.rs`(`PictureEffects`), 파서(HWP·HWPX), `src/renderer/skia/renderer.rs`, `surface.rs`, `svg_layer.rs`, `web_canvas.rs`, `rhwp-studio`의 CanvasKit 렌더러, `src/render_backend/skia_adapter.rs`
- **구현 단계**
  1. 그룹 opacity·blend·isolation을 레이어 트리에 추가한다(S28). `[추정]` 항목이므로 실제 문서에서 필요한 경우를 먼저 찾는다.
  2. 그림 효과(glow, reflection, soft edge, 3D)를 파서 → 모델 → PaintOp로 전달한다(S29). 한컴이 저장하는 필드를 스펙에서 확인한다.
  3. 네 백엔드(Skia, SVG, Canvas2D, CanvasKit)에 재생을 구현한다.
  4. host surface 재생을 picture 기록 후 한 번에 그리는 방식으로 원자화한다(S66).
  5. `RenderBackend` Skia 어댑터가 그룹·clip 구조를 유지하게 한다(S63).
- **완료 기준**: 효과가 든 공개 샘플에서 네 백엔드의 출력이 일치한다. HWP·HWPX 라운드트립에서 필드가 보존된다.
- **주의**: 모델·스키마·저장 경로를 모두 건드리는 가장 넓은 묶음이다. 1단계에서 실제 수요가 확인되지 않으면 S28은 뺀다.

### U9. Studio WASM 경계

- **이슈 제목(안)**: Studio가 레이어 트리를 받는 경로에서 이미지 바이트와 중복 조회 제거
- **브랜치 설명(안)**: `studio-wasm-boundary`
- **대상 파일**: `src/wasm_api/canvas_metrics.rs`(`getCanvasPageLayerTree`, `select_canvas_metrics`), `src/wasm_api/layer_export.rs`, `src/paint/json.rs`(`write_visual_resources`), `src/document_core/queries/rendering.rs`(JSON 캐시), `rhwp-studio/src/core/wasm-bridge.ts`, `layer-tree-transport.ts`, `layer-resource-store.ts`, `canvas-metric-session.ts`, `rhwp-studio/src/view/canvas-view.ts`(`refreshPages`), `page-renderer.ts`, `scripts/wasm-pack-locked.sh`
- **구현 단계**
  1. 이미지 바이트를 JSON에서 빼고 리소스 키로 받는 바이너리 조회(`Uint8Array`)를 추가한다. `omit_image_bytes`를 기본으로 켠다(R27, R28). R28은 `[추정]`이므로 실제 JSON을 덤프해 중복 여부를 먼저 확인한다.
  2. 쪽·revision별 파싱 트리 캐시를 bridge에 둔다(R26, R31). 포크 #78·#80과 겹치는 부분은 그쪽을 기준으로 한다.
  3. "지난 revision 이후 바뀐 쪽"을 돌려주는 부분 revision 계약을 추가하고, `refreshPages`와 `pageSurfaceLru`가 바뀐 쪽만 처리하게 한다(R30). U3의 쪽별 세대를 쓴다.
  4. `hitTest`와 `getPageControlLayout`을 좁은 타입 조회로 바꾸고 JS 쪽에 revision별 캐시를 둔다(R33). 리소스 hydration의 복사를 줄인다(R32).
  5. 열 때 조판이 두 번 도는 것(R56)과 `withPortableMetrics`의 재조판(R57)을 없앤다.
  6. WASM 빌드 설정(simd128, `opt-level`, cdylib 전용 LTO)을 측정하고 효과가 있는 것만 넣는다(R65, R66).
- **완료 기준**: 큰 그림 문서에서 JS로 넘어오는 JSON 길이와 조회 횟수가 전후 비교된다. Canvas RGBA 해시가 같다. Studio 전체 테스트와 관련 E2E가 통과한다.
- **주의**: 구버전 WASM과의 폴백 경로를 유지한다. npm 패키지의 공개 API가 바뀌면 package 계약 검사가 필요하다.

### U10. Studio 재생·뷰

- **이슈 제목(안)**: Studio CanvasKit·Canvas2D 재생의 반복 해시와 호출 축소
- **브랜치 설명(안)**: `studio-replay-cost`
- **대상 파일**: `rhwp-studio/src/view/canvaskit-renderer.ts`(`replayFingerprint`, `currentPictureContext`, `imageForOp`), `rhwp-studio/src/view/canvaskit/surface-cache.ts`, `page-renderer.ts`, `renderer-session.ts`, `canvas-view.ts`, `rhwp-studio/src/engine/input-handler-hyperlink.ts`, `rhwp-studio/src/core/font-loader.ts`, `src/renderer/web_canvas.rs`, `src/renderer/svg.rs`, `rhwp-studio/e2e/renderer-baseline.mjs`
- **구현 단계**
  1. CanvasKit의 JS blake3 지문을 Rust가 준 키·digest로 대체한다(R41, R43). 캐시를 먼저 조회하고 삽입할 때만 검증한다.
  2. 정적 picture 컨텍스트 키에서 트리 전체 지문과 진단을 빼고 서브트리 digest를 쓴다(R42). surface를 쪽 캔버스 사이에 재사용한다(R44).
  3. Canvas2D: 같은 글꼴 run을 묶어 그리고 중복 `set_font`를 건너뛴다(R45). 이미지 캐시를 바이트 상한 LRU로 바꾸고 리소스 키로 조회한다(R46, R47). cache miss를 `createImageBitmap`과 부분 무효화로 처리한다(R48).
  4. SVG 출력의 이미지 dedupe와 문자열 조립(R49).
  5. 하이퍼링크 hover throttle(R61), auto 백엔드 preflight를 가시 쪽·유휴 시간으로 한정(R60), 글꼴 이중 보관(R62), 개체 드래그 미리보기(R8, [#8263](https://github.com/edwardkim/rhwp/issues/8263)).
  6. 큰 문서 스크롤·확대 probe를 추가하고 CanvasKit 예산을 회귀 검사로 조인다(M7, M8).
- **완료 기준**: Canvas2D와 CanvasKit의 출력 해시가 변경 전후 같다. 전체 Studio 테스트와 렌더러 E2E가 통과한다.
- **주의**: Worker·OffscreenCanvas(R58), 웹 타일링(R59), 첫 쪽 먼저 열기(R55)는 [#10041](https://github.com/edwardkim/rhwp/issues/10041)의 범위이므로 여기서 다루지 않는다.

### D1. WinUI GPU 표시·타일 소비 (포크)

- **목표**: `WriteableBitmap` CPU 복사 대신 GPU 표시 경로를 쓴다.
- **대상 파일**: `apps/WinUI/DocumentEditor.Pages.cs`, `NativeWorkerDispatcher.cs`, `apps/WinUI/README.md`
- **구현 단계**
  1. SwapChainPanel(또는 Composition surface)과 `native-skia-d3d` producer를 연결한다. 실패하면 기존 `WriteableBitmap` 경로로 떨어진다.
  2. U5의 picture 타일과 배율 간 재사용을 소비한다. 확대 중에는 낮은 배율 타일을 먼저 보여 준다.
  3. 정지 시 선행 로드(N23)를 #81 위에서 다듬고, 프레임 상한(N25)과 서식 상태 조회 지연(N17)을 정리한다.
- **완료 기준**: Windows 실기기에서 조합·스크롤의 입력→화면 지연을 전후 측정한다. 목표는 #9591의 조합 p95 33ms, 확정 p95 50ms다.

### D2. 앱 수명주기 (포크)

- **목표**: U3·U8이 추가한 코어 API를 앱에서 쓴다.
- **구현 단계**
  1. OS 메모리 압박 알림을 받아 U3의 캐시 축소 진입점을 호출한다.
  2. 자동 저장과 `.bak` 백업을 U8의 비차단 저장으로 옮긴다.
  3. 여러 탭을 열었을 때의 GPU 슬롯·래스터 캐시 배분 정책을 정한다.
  4. 인쇄 경로의 쪽당 CPU 변환(N48)을 줄인다.

### D3. 패키징·기기 검증 (포크)

- **목표**: CI로 확인할 수 없는 항목을 실기기에서 확인하고 배포 크기를 줄인다.
- **구현 단계**
  1. `rhwp-native-ffi`에 PDF import를 뺀 뷰어·편집기용 feature 구성을 만든다(N54). 공용 확장점이면 업스트림 PR로 낸다.
  2. release 프로필을 비교한다(R68). 포크는 `lto="thin"`, `codegen-units=16`이고 업스트림은 `lto=true`, `codegen-units=1`이다.
  3. 검증 매트릭스: Windows 100%/150% DPI, Microsoft 한국어 IME와 한컴 입력기, 내레이터, 실제 인쇄, WebView2 없는 PC(N56). macOS Retina, 한글 입력, VoiceOver, Metal handoff(N57). 물리 GPU의 프레임 시간과 VRAM(N40, M5).
  4. 입력→화면 지연과 스크롤 jank 계측을 앱에 넣는다(M3).

---

## 5. 항목 상세

경로는 업스트림 `main` `c200afa55` 기준이고 `src/` 접두어를 생략한 곳이 있다. `[추정]`은 측정이나 재현으로 확인이 필요한 항목이다.

### 5.1 Skia에 추가로 구현할 기능 (S)

#### 텍스트

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| S1 | GlyphRun이 LTR·가로쓰기만 받는다. 나머지는 `DirectionUnsupported`로 TextRun 폴백 | `renderer/skia/renderer.rs` |
| S2 | 세로 글리프 방향은 HWP5 표 셀의 한 글자 upright만 열려 있다. HWPX·sideways·혼합은 닫힘 | `renderer/skia/renderer.rs`, `mydocs/tech/native_glyph_followups.md` |
| S3 | TextRun 폴백이 `_is_vertical`을 무시한다. `vert`/`vrt2`와 세로 메트릭이 없다 [추정] | `renderer/skia/text_replay.rs` |
| S4 | 글리프별 변환(`glyph_transforms`)이 있으면 `GlyphTransformUnsupported` | `renderer/skia/renderer.rs`, `mydocs/tech/text-ir-v2.md` |
| S5 | 복합 스크립트 셰이핑이 코드포인트 허용 목록이다. 목록 밖 스크립트(몽골어, 자바어 등)는 셰이핑 없이 그려진다 [추정] | `renderer/skia/text_shaping.rs` |
| S6 | 4096자 초과 span은 셰이핑을 건너뛴다 | `renderer/skia/text_shaping.rs`, `paint/mod.rs` |
| S7 | 공백, U+00B7, U+2018–2027, 원문자 등은 셰이핑 span에서 제외되어 그 경계의 결합이 처리되지 않는다 | `renderer/skia/text_shaping.rs` |
| S8 | 생산자가 GlyphRun을 좁은 범위에서만 낸다(결합 문자, 옛한글, 이모지, variation, 합성 스타일 제외) | `mydocs/tech/text-ir-v2.md` 후속 목록 |
| S9 | 장평≠1, 밑줄, 취소선, 첨자, 강조점, 음영, 탭 리더가 붙은 GlyphRun은 `UnsupportedPaintEffect` | `paint/paint_op.rs`, `renderer/skia/renderer.rs` |
| S10 | 경로 없는 비트맵 전용 글리프가 섞인 run은 외곽선·그림자 효과에서 거절 | `renderer/skia/glyph_replay.rs` |
| S11 | 생산자 측 가변 글꼴 outline 미지원(`VariableOutlineUnavailable`) | `paint/shaping_glyph.rs` |
| S12 | COLRv1은 SourceOver 합성, 360° sweep만 지원 | `renderer/skia/glyph_replay.rs`, `paint/paint_op.rs` |
| S13 | TextRun 경로는 컬러 글꼴을 단색 윤곽으로 다시 만든다 | `renderer/skia/text_replay/monochrome.rs`, `fonts.rs` |
| S14 | OpenType SVG 글리프는 래스터로 그려지고 정사각 viewBox만 받는다 | `renderer/skia/glyph_replay.rs` |
| S15 | 비트맵 글리프는 단일 strike, 가로·무변형 run만 | `mydocs/tech/canvaskit-parity-implementation.md` |
| S16 | 네이티브 기본 옵션에서 COLR·비트맵·SVG 글리프 허용이 꺼져 있다 | `renderer/layer_renderer.rs` |
| S17 | 모든 글꼴이 `Edging::AntiAlias`다. LCD·hinting 정책이 없다 [추정] | `renderer/skia/glyph_replay.rs`, `text_replay/fonts.rs` |
| S18 | 합성 굵게·기울임 authority 미확정(`SyntheticStyleAuthorityPending`) | `renderer/layer_renderer.rs` |
| S19 | PUA 폴백: Wingdings tofu, 수식 PUA 상자, U+2024/U+2219 | [#7945](https://github.com/edwardkim/rhwp/issues/7945), [#10138](https://github.com/edwardkim/rhwp/issues/10138), [#10034](https://github.com/edwardkim/rhwp/issues/10034) |
| S20 | 글꼴 공급 순서에 따라 출력이 달라진다 | [#9732](https://github.com/edwardkim/rhwp/issues/9732) |
| S21 | 커닝 쌍 그리기와 캐럿이 어긋난다 | [#7503](https://github.com/edwardkim/rhwp/issues/7503) |
| S22 | Text IR v2 exact replay의 multi-line, inferred axes, HWPX 혼합 세로 | #536 장기 항목 |
| S23 | 쓰이지 않는 `TypefaceConstructionNotImplemented` 변형과 낡은 문서 문구 | `renderer/skia/renderer.rs`, `mydocs/tech/text-ir-v2.md` |

#### 채움·선·효과

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| S24 | 원뿔형(type 3) 그라데이션은 `conical_center`가 없으면 원형 근사 | `renderer/skia/fill.rs` |
| S25 | 잘못된 그라데이션(색 2개 미만, 4096개 초과 등)이 진단 없이 단색으로 떨어진다 | `renderer/skia/fill_shader.rs` |
| S26 | 그라데이션과 패턴이 함께 있으면 패턴 무시 | `renderer/skia/fill_shader.rs` |
| S27 | 해치 패턴이 8×8 래스터 타일 셰이더다 | `renderer/skia/fill_shader.rs` |
| S28 | 레이어 트리에 blend mode, 그룹 opacity, isolation 표현이 없다 [추정] | `paint/layer_tree.rs` |
| S29 | 그림 효과 모델에 shadow와 soft edge만 있다(glow, reflection, 3D 없음) [추정] | `model/image.rs` |
| S30 | 복합선은 직선 실선만 재생. 점선 다중선·커넥터 다중선 미지원 | `renderer/skia/line_replay.rs` |
| S31 | perspective 변환에서 인쇄용 최소 선 굵기 보정이 빠진다 | `renderer/skia/renderer.rs`, `replay_policy.rs` |

#### 이미지·개체

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| S32 | WMF·EMF·EPS·SVG가 모두 resvg 래스터로 그려진다 | `renderer/image_resolver.rs`, `renderer/skia/image_conv.rs` |
| S33 | SVG 래스터 배율이 1–4×로 제한되어 고배율에서 흐려진다 [추정] | `renderer/skia/image_conv.rs` |
| S34 | anisotropic·인쇄 샘플링이 축 정렬 CTM만 지원 | `renderer/skia/anisotropic_image.rs`, `print_image_sampling.rs` |
| S35 | 일반 경로에 cubic·명시적 anisotropic 샘플링이 없다 [추정] | `renderer/skia/replay_policy.rs` |
| S36 | 출력과 surface가 sRGB 8비트뿐이다. ICC, CMYK, wide gamut 없음 [추정] | `renderer/layer_renderer.rs` |
| S37 | 흑백·Pattern8x8 효과가 4096²·64MiB 초과 시 grayscale 필터로 대체 | `renderer/skia/image_effect.rs` |
| S38 | 이미지 타일 채움이 4096회에서 잘리고 초과분이 누락 | `renderer/skia/image_conv.rs` |
| S39 | WebP는 감지되지만 변환되지 않는다 [추정] | `renderer/image_resolver.rs` |
| S40 | 표시 크기에 맞춘 축소 디코드가 없다 [추정] | `renderer/skia/image_cache.rs` |
| S41 | OLE 개체가 placeholder나 SVG 조각으로만 그려진다 [추정] | `renderer/skia/renderer.rs` |
| S42 | prepared-WMF 인쇄 경로가 정수 이동·축 정렬 CTM만 받는다 | `renderer/skia/metafile_print.rs` |

#### 수식·양식·차트

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| S43 | 수식 장식 Check·Acute·Grave·Arch가 일반 짧은 선으로 그려진다(SVG·Canvas도 동일) | `renderer/skia/equation_conv.rs` |
| S44 | 세로 스케일 수식을 비균등 `canvas.scale`로 그린다 | `renderer/skia/renderer.rs` |
| S45 | HancomGlyphs 수식의 폴백 글꼴 사다리가 실문서로 검증되지 않았다 | `mydocs/tech/native_glyph_followups.md` |
| S46 | 양식 개체가 기본 도형·텍스트뿐이고 Direct PDF에 AcroForm이 없다 [추정] | `renderer/skia/renderer.rs` |
| S47 | 차트(RawSvg)가 resvg 래스터로 그려진다 | `renderer/skia/renderer.rs`, `image_conv.rs` |
| S48 | 워터마크 opacity가 고정 상수다 | `renderer/skia/renderer.rs` |

#### Direct PDF

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| S49 | 그라데이션은 type 1·2만 허용. 3·4는 `UnsupportedGradientType` | `renderer/pdf.rs`, `mydocs/tech/direct_pdf_preflight.md` |
| S50 | 패턴 채움 거절(`UnsupportedPatternFill`) | `renderer/pdf.rs` |
| S51 | 도형·선 그림자 거절(`UnsupportedShapeShadow`, `UnsupportedLineStyle`) | `renderer/pdf.rs` |
| S52 | ArcTo·닫힌 경로 화살표, 퇴화 접선 거절(`UnsupportedArrowTangent`) | `mydocs/tech/native_direct_pdf_connectors.md`, [#7501](https://github.com/edwardkim/rhwp/issues/7501) |
| S53 | 굽지 않은 이미지 효과 거절(`UnsupportedBlackWhiteAdjustment`, `UnsupportedImageWatermark`, `UnsupportedPattern8x8`) | `renderer/pdf.rs` |
| S54 | 메타파일·PCX 쪽 배경 이미지 거절 [추정] | `renderer/pdf.rs` |
| S55 | Tagged PDF가 제목(`H<n>`)만 태깅한다 | `renderer/pdf_outline.rs` |
| S56 | PDF/A, 날짜 메타데이터, 압축 옵션이 없다 [추정] | `renderer/pdf.rs` |
| S57 | 합성·CFF·fvar 글꼴은 서브셋 재구성을 하지 않고 Skia 기본 임베딩에 맡긴다 | `renderer/skia/pdf_fonts.rs` |
| S58 | RawSvg·SVG·메타파일이 `raster_dpi`(기본 144) 래스터로 들어간다 | `mydocs/tech/canvaskit-parity-implementation.md` |
| S59 | preflight가 정적 검사뿐이다. 디코드·글꼴·링크 목록은 보지 않는다 | `mydocs/tech/direct_pdf_preflight.md` |
| S60 | 쪽 크기 14,400pt 상한 | `renderer/pdf.rs` |
| S61 | 글리프는 그려지는데 텍스트 레이어에서 빠지는 경우가 있다 | [#10180](https://github.com/edwardkim/rhwp/issues/10180) |
| S62 | 383쪽 편람 전체 Direct PDF와 full-corpus gate | #536 장기 항목, `native_direct_pdf_connectors.md` |

#### 백엔드 계약·레이어·GPU·출력

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| S63 | `RenderBackend` Skia 어댑터가 모든 op을 leaf 하나로 평탄화한다. clip, 다중 쪽, `ResourceArena` 없음 | `render_backend/skia_adapter.rs`, `mydocs/tech/render_backend.md` |
| S64 | culling이 단색 사각형·타원만 가린다 | `renderer/skia/culling.rs`, `mydocs/tech/native_skia_culling.md` |
| S65 | 타일 결과가 전체 쪽 crop과 픽셀 일치를 보장하지 않는다 | `mydocs/tech/native_skia_region.md` |
| S66 | host surface 재생이 원자적이지 않다 | `renderer/skia/surface.rs` |
| S67 | Vulkan이 `tools/skia-surface-probe`에만 있다 | `mydocs/tech/native_skia_host_surface.md` |
| S68 | Graphite·Dawn 없음 [추정] | `Cargo.toml` |
| S69 | GL·Metal·D3D 모두 단일 샘플(MSAA 없음) | `native_host/gpu_gl.rs`, `gpu_metal.rs`, `gpu_d3d.rs` |
| S70 | device-loss 복구가 GL에만 있다 [추정] | `native_host/gpu_gl/recovery.rs` |
| S71 | 교차 컨텍스트 텍스처 내보내기와 consumer 완료 fence가 없다 | `native_host/gpu_gl.rs`, `gpu_d3d.rs` |
| S72 | GPU surface에서도 SVG·메타파일·이진 효과는 CPU로 처리 | `renderer/skia/surface.rs` |
| S73 | HDR·P3 surface 없음 [추정] | `native_host/gpu_gl.rs`, `gpu_metal.rs` |
| S74 | skia-safe 버전 불일치: probe 0.156, 업스트림 0.158, 포크 제품 브랜치 0.157 | `tools/skia-surface-probe/Cargo.toml`, `Cargo.toml` |
| S75 | 쪽 출력 인코더가 PNG뿐이다 [추정] | `renderer/layer_renderer.rs` |
| S76 | PNG zlib 수준이 1로 고정이고 pHYs DPI를 쓰지 않는다 [추정] | `renderer/skia/renderer.rs` |

### 5.2 렌더러 성능 (R)

#### 조판·페이지네이션

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| R1 | dirty 구역 전체를 다시 조판한다. 편집 문단부터 재개하지 못한다 | [#9663](https://github.com/edwardkim/rhwp/issues/9663) |
| R2 | 미주 단 맞춤이 후보마다 단 전체를 재배치한다 | [#10177](https://github.com/edwardkim/rhwp/issues/10177) |
| R3 | `paginate_pass`가 매번 모든 셀 캐시를 지운다 | `document_core/queries/rendering.rs`, `renderer/layout.rs` |
| R4 | `assign_numbering_markers`가 매 패스 전 구역을 돈다 [추정] | `document_core/queries/rendering.rs` |
| R5 | 본문 `insert_text_native`가 동기 페이지네이션을 한다. 지연·분할은 1–8자 셀 편집뿐 | `document_core/commands/text_editing.rs` |
| R6 | `beginBatch`에서도 문단 모양·스타일 호출이 구역 전체를 재배치한다 | [#8902](https://github.com/edwardkim/rhwp/issues/8902) |
| R7 | 큰 표 문서 로드 약 60초 | [#7639](https://github.com/edwardkim/rhwp/issues/7639) |
| R8 | 개체 드래그 중 매 프레임 재조판 | [#8263](https://github.com/edwardkim/rhwp/issues/8263) |
| R9 | 수식 캐시가 넘치면 전체를 비운다 | `renderer/equation/cache.rs` |
| R10 | 글꼴 이름 분류 캐시가 8개짜리다 [추정] | `renderer/layout/text_measurement.rs`, `renderer/font_metrics_data.rs` |
| R11 | 페이지네이터와 렌더러가 높이를 따로 잰다 | `mydocs/tech/shared_layout_measurement_engine.md` |
| R12 | `RHWP_USE_PAGINATOR`를 구역·패스마다 읽는다 [추정] | `document_core/queries/rendering.rs` |

#### 트리 생성·캐시

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| R13 | `build_page_layer_tree_with_profile`이 `tree.as_ref().clone()`을 반환한다 | `document_core/queries/rendering.rs` |
| R14 | `build_page_tree_cached`의 clone 경로를 쓰는 호출자가 약 29곳 | `cursor_rect.rs`, `cursor_nav.rs`, `form_query.rs`, `table_ops.rs`, `shape.rs`, `wasm_api.rs` |
| R15 | Canvas2D 레이어 모드가 레이어 캔버스마다 렌더해 쪽당 최대 4회 복사 [추정] | `rhwp-studio/src/view/page-renderer.ts` |
| R16 | Print 프로필에서 쪽마다 앞쪽 전체의 단색 채움을 조회한다(O(N²)) | `document_core/queries/rendering.rs`, 포크 #82 |
| R17 | Print에서 조판부호 표시나 그림 숨김이면 쪽 트리를 캐시 없이 다시 만든다 | `document_core/queries/rendering.rs` |
| R18 | `page_tree_cache`, `layer_tree_json_cache`, `page_layer_tree_cache`에 상한이 없다 | `document_core/mod.rs`, [#7986](https://github.com/edwardkim/rhwp/issues/7986) |
| R19 | 한 쪽 무효화가 이후 모든 쪽의 파생 캐시를 지운다 | `document_core/queries/rendering.rs` |
| R20 | `paint/builder.rs`가 clip·bbox 토글을 위해 서브트리와 이미지 데이터를 복제 | `paint/builder.rs` |
| R21 | `StaticSubtree` 힌트가 머리말·꼬리말·바탕쪽에만 붙는다 | `paint/builder.rs` |
| R22 | 쪽마다 같은 이미지를 다시 해시·복사한다 | `paint/resources.rs` |
| R23 | `ImageNode.data`가 `Vec<u8>` 소유 복사다 [추정] | `renderer/render_tree.rs` |
| R24 | 쪽마다 임베디드 글꼴을 선형 탐색·압축 해제한다 [추정] | `document_core/queries/rendering.rs` |
| R25 | BinData를 resolve할 때마다 압축 해제한다 [추정] | `model/bin_data.rs`, `renderer/layout/utils.rs` |

#### WASM 경계·직렬화

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| R26 | JSON 캐시 hit에서도 문자열을 복제하고 JS로 한 번 더 복사 | `document_core/queries/rendering.rs` |
| R27 | `getCanvasPageLayerTree`가 `omit_image_bytes:false`로 고정 | `wasm_api/canvas_metrics.rs` |
| R28 | `resources.images`가 옵션과 무관하게 base64를 내보내는 것으로 보인다 [추정] | `paint/json.rs` |
| R29 | 기본 transport가 JSON이고 object 경로도 내부에서 JSON을 거친다 | `wasm_api/layer_export.rs`, `layer-tree-transport.ts` |
| R30 | 편집마다 전 쪽 `getPageInfo`와 `pageSurfaceLru.clear()` | `rhwp-studio/src/view/canvas-view.ts` |
| R31 | CanvasKit 준비와 렌더가 같은 쪽 트리를 두 번 가져온다 [추정] | `rhwp-studio/src/view/page-renderer.ts` |
| R32 | 리소스 hydration의 `atob` + 바이트별 콜백 + 재복사 | `rhwp-studio/src/core/layer-resource-store.ts` |
| R33 | `hitTest`·`getPageControlLayout`이 호출마다 트리 clone + JSON [추정] | `document_core/queries/cursor_rect.rs` |

#### 백엔드 재생

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| R34 | replay plane 4개마다 트리 전체를 순회 [추정] | `paint/replay_order.rs` |
| R35 | `BoundedCache::get`이 O(n) `retain`을 한다 | `renderer/skia/cache.rs` |
| R36 | picture·글리프 캐시 키를 Debug 포맷 + blake3로 만든다 | `renderer/skia/cache.rs`, `renderer.rs` |
| R37 | 캐시 seed에 쪽 리소스 digest와 쪽 크기가 들어가 쪽 사이 재사용이 안 된다 [추정] | `renderer/skia/renderer.rs` |
| R38 | `resource_identity`가 재생 준비마다 리소스 바이트를 전부 해시 | `renderer/skia/cache.rs` |
| R39 | culling 인덱스를 재생마다 다시 만든다 | `renderer/skia/culling.rs` |
| R40 | 캐시 없는 타일이 쪽 트리 전체를 재생한다 | `mydocs/tech/native_skia_region.md` |
| R41 | CanvasKit `replayFingerprint`가 렌더마다 트리 전체를 JS blake3로 해시 | `rhwp-studio/src/view/canvaskit-renderer.ts` |
| R42 | CanvasKit picture 컨텍스트 키에 전체 지문과 진단이 들어간다 [추정] | 같은 파일 |
| R43 | CanvasKit `imageForOp`이 캐시 조회 전에 매번 atob + blake3 | 같은 파일 |
| R44 | CanvasKit surface가 하나뿐이라 쪽 캔버스를 바꿀 때마다 다시 만든다 | `rhwp-studio/src/view/canvaskit/surface-cache.ts` |
| R45 | Canvas2D가 클러스터마다 `fillText`·`measure_text`·`set_font` 호출 | `renderer/web_canvas.rs` |
| R46 | Canvas2D 이미지 캐시가 200개 초과 시 전부 비우고 바이트 상한이 없다 | `renderer/web_canvas.rs` |
| R47 | Canvas2D가 그릴 때마다 이미지 바이트 전체를 FNV 해시 | `renderer/web_canvas.rs` |
| R48 | 이미지 cache miss 때 base64 data URL → 비동기 로드 → 쪽 전체 재렌더 [추정] | `renderer/web_canvas.rs`, `page-renderer.ts` |
| R49 | SVG 출력이 이미지마다 base64를 반복하고 `push_str(&format!())`이 165곳 | `renderer/svg.rs` |
| R50 | 호환 PDF 경로가 SVG 문자열 → usvg → svg2pdf를 쪽마다 거친다 | `renderer/pdf.rs` |
| R51 | PDF 내보내기마다 글꼴 DB를 다시 만든다 | [#9433](https://github.com/edwardkim/rhwp/issues/9433) |
| R52 | 1쪽 양식 Direct PDF 2.76초의 글꼴 확인·대체 준비 비용 | #9276 보고서 |
| R53 | 호출마다 rustybuzz Face 파싱, 캐시가 차면 축출 없이 거절 | `renderer/shaping.rs`, `shaping_context.rs` |
| R54 | 32Mpx 회색조 JPEG 판별을 위한 전체 디코드 | `renderer/image_resolver.rs` |

#### Studio 뷰

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| R55 | 첫 쪽이 뜨기 전에 전체 조판을 마친다 | [#10041](https://github.com/edwardkim/rhwp/issues/10041) |
| R56 | 열 때 조판이 두 번 돈다(로드 + `selectCanvasMetrics`) | #7639 계획 문서 |
| R57 | `withPortableMetrics`가 내보내기·preflight마다 재조판 2회 [추정] | `rhwp-studio/src/core/canvas-metric-session.ts` |
| R58 | Worker·OffscreenCanvas가 없다 | `rhwp-studio/src/view/page-render-scheduler.ts` |
| R59 | 확대 시 웹 타일링이 없다 | `canvas-view.ts`, task_m100_6040 |
| R60 | auto 백엔드 재선택이 편집 후 300ms에 최대 1000쪽을 preflight [추정] | `renderer-session.ts`, `renderer/canvaskit_policy.rs` |
| R61 | 하이퍼링크 hover의 `hitTest`가 throttle 없이 호출 | `rhwp-studio/src/engine/input-handler-hyperlink.ts` |
| R62 | 글꼴을 ArrayBuffer와 blob URL로 이중 보관 | `rhwp-studio/src/core/font-loader.ts` |
| R63 | PDF 가져오기 첫 표시 139.95초 | `mydocs/plans/task_m100_8413_backlog.md` B01 |
| R64 | `export-text` 초선형 증가, 383쪽 `export-pdf` 180초 타임아웃 | `mydocs/tech/large_document_limits.md` |

#### 빌드·병렬

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| R65 | WASM simd128, `opt-level`, `panic`, `wasm-opt` 설정이 없다 [추정] | `Cargo.toml` |
| R66 | rlib+cdylib 혼합 빌드라 WASM 교차 크레이트 LTO가 꺼져 있다 | `scripts/wasm-pack-locked.sh` |
| R67 | rayon이 없다 [추정] | `Cargo.toml` |
| R68 | 포크 제품 브랜치 release 프로필이 `lto="thin"`, `codegen-units=16` | 포크 `Cargo.toml` |

### 5.3 네이티브 앱 성능 (N)

#### 열기·첫 화면

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| N1 | 네이티브 세션이 지연 페이지네이션을 쓰지 않는다 | `native_host/editor.rs` 주석 |
| N2 | 열기·저장·Skia 호출을 도중에 취소할 수 없다 | `native_host/runtime.rs` |
| N3 | 열기 경로에 글꼴 준비가 있다 | `native_host/mod.rs`, `renderer/skia/native_pua_fonts.rs` |
| N4 | 시스템 글꼴 열거 캐시가 스레드별이다 [추정] | `renderer/skia/renderer.rs` |
| N5 | `page_size()`와 `render_page`가 레이어 트리 전체를 복사 [추정] | `native_host/mod.rs` |
| N6 | 쪽 크기 조회가 쪽당 worker 왕복이다 | `apps/WinUI`, `bindings/Native/examples/QT_NATIVE_HOST.md` |
| N7 | 열기 단계별 프로파일이 없다 | `bindings/Native/examples/native_long_document_probe.py` |

#### 입력·IME·캐럿

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| N8 | 편집 확정마다 `Document` 전체 스냅샷 2회 | `native_host/editor.rs`, `document_core/commands/document.rs` |
| N9 | IME 조합 갱신·취소·undo·redo가 스냅샷 복원 + `rebuild_derived_state` | `native_host/editor.rs`, `ime_edit.rs` |
| N10 | WinUI 조합 지연 | [#9591](https://github.com/edwardkim/rhwp/issues/9591) |
| N11 | 빠른 로컬 편집 경로가 같은 문단 본문 8자 이하뿐 | `native_host/editor.rs`, `text_editing.rs` |
| N12 | `did_mutate`가 모든 캐시를 비운다(포크도 동일) | `native_host/mod.rs` |
| N13 | GPU 타일 키에 문서 revision이 들어간다 [추정] | `mydocs/tech/native_gl_tiles.md` |
| N14 | undo 이력이 개수 기준이고 바이트 예산이 없다 | `native_host/editor.rs`, [#5890](https://github.com/edwardkim/rhwp/issues/5890) |
| N15 | hit-test·선택 사각형이 내부에서 JSON을 만들고 다시 파싱 [추정] | `document_core/native_interaction.rs` |
| N16 | worker 완료를 폴링한다(WinUI 10ms, Flutter GPU 100ms) | `apps/WinUI/NativeWorkerDispatcher.cs`, `bindings/Flutter/GPU_PERFORMANCE.md` |
| N17 | WinUI 서식 상태 조회 120ms 지연 | `apps/WinUI` |
| N18 | 실제 Windows 한국어 IME·한컴 입력기 지연 미측정 | #8701 잔여 |

#### 스크롤·확대·타일

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| N19 | 타일이 512px 고정이고 순차 래스터다 | `renderer/skia/tiled_region.rs`, `native_skia_region.md` |
| N20 | CPU 타일 캐시 기본 8MiB, 최대 64MiB, 타일 64개 | `native_host/region_cache.rs` |
| N21 | `renderRegion`이 작은 영역에도 쪽 전체를 래스터 [추정] | `native_host/region_cache.rs` |
| N22 | 확대 단계마다 cold 재래스터. 배율 간 재사용 없음 | `native_skia_region.md` |
| N23 | 가시 영역 밖 선행 로드가 없다(포크 #81이 일부 처리) | `apps/WinUI` |
| N24 | WinUI가 `WriteableBitmap` CPU 복사로 표시한다(포크도 동일) | 포크 `apps/WinUI/DocumentEditor.Pages.cs` |
| N25 | WinUI 프레임 2048×2048 상한(업스트림 기준, 포크 재확인 필요) | `apps/WinUI/PageViewport.cs` |
| N26 | non-tiled `RenderRegion`·`RenderPatch`는 취소되지 않는다 | `native_host/runtime/worker.rs` |
| N27 | `NativeView::visible_regions`가 프레임마다 O(쪽 수) [추정] | `native_host/view.rs` |
| N28 | Flutter CPU 뷰의 가시 4쪽·메타데이터 256쪽 제한 | `bindings/Flutter/README.md` |

#### GPU 표시

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| N29 | D3D producer fence가 1ms sleep 폴링 | `native_host/gpu_d3d.rs` |
| N30 | Windows Flutter가 게시마다 D3D12 → D3D11 공유 텍스처로 복사 | `mydocs/tech/flutter_windows_texture.md` |
| N31 | legacy 불변 프레임 4개/64MiB가 프로세스 수명 동안 환불되지 않는다 | `flutter_windows_texture.md`, `bindings/Flutter/macos/README.md` |
| N32 | Metal이 프레임마다 `submit(SyncCpu::Yes)` | `native_host/gpu_metal.rs` |
| N33 | macOS 텍스처 콜백에 GPU 완료 신호가 없어 4프레임/64MiB 뒤 CPU 폴백 | #8701 제약 |
| N34 | Linux `GlStateGuard`가 콜백마다 최대 256 텍스처 유닛 상태를 저장·복원 | `mydocs/tech/flutter_linux_texture.md` |
| N35 | Linux orphan slot 4개가 쌓이면 프로세스 재시작 필요 | `flutter_linux_texture.md` |
| N36 | Android GLES 한계 초과 시 CPU Surface 경로의 Bitmap 복사 | `bindings/Flutter/README.md` |
| N37 | Flutter 데스크톱 기본이 CPU 경로다 | `bindings/Flutter/GPU_PRESENTATION.md` |
| N38 | GL 타일 miss가 쪽 전체를 렌더한 뒤 타일로 복사 | `mydocs/tech/native_gl_tiles.md` |
| N39 | 프로세스 전역 GPU 한도(Windows producer 2, Metal presenter 4, Linux 텍스처 2) | `flutter_windows_texture.md`, `bindings/Native/METAL_ADMISSION.md` |
| N40 | 물리 GPU 검증이 없다 | `mydocs/tech/native_gl_presenter.md` |

#### 메모리

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| N41 | 195–383쪽 문서 RSS 2.7–3.0GB, WinUI 첫 쪽 후 약 1.7GB | 1.4 표 |
| N42 | 프로세스 RSS 예산·전역 메모리 governor가 없다 [추정] | `native_host/runtime.rs` |
| N43 | 메모리 압박 처리가 관리형 GPU 타깃만 줄인다 [추정] | `native_host/gpu_tiles/cache_trim.rs` |
| N44 | 세션 렌더러 캐시가 각 64개/8MiB라 큰 이미지 재디코드가 잦다 [추정] | `native_host/mod.rs` |
| N45 | TTC 글꼴을 face 수만큼 복사한다 | `native_host/fonts.rs` |

#### 저장·내보내기·검색

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| N46 | 저장·자동 저장이 worker FIFO에서 문서 전체를 동기 직렬화 | `native_host/runtime.rs`, `runtime/worker.rs` |
| N47 | Live PDF가 요청당 32쪽/32MiB이고 쪽 트리를 복제 | `native_host/live_pdf.rs` |
| N48 | WinUI 인쇄가 쪽마다 CPU 뷰포트 → BGRA → GDI | `apps/WinUI/WindowsPrintJob.cs` |
| N49 | 검색이 호출마다 접근성 스냅샷을 다시 만든다. 텍스트 인덱스 없음 | `native_host/search.rs`, `accessibility.rs` |
| N50 | 모두 바꾸기가 128건 초과에서 실패하고 건별로 페이지네이션 [추정] | `native_host/search.rs` |
| N51 | 표 셀 서식 적용 후 전체 `paginate()` | `native_host/cell_appearance.rs` |

#### 프로세스·패키징

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| N52 | 문서당 worker 스레드 하나라 긴 작업이 렌더를 막는다 [추정] | `native_host/runtime.rs` |
| N53 | WinUI 단일 EXE 약 238MB | `mydocs/pr/archives/pr_9504_review.md` |
| N54 | `rhwp-native-ffi`가 PDF import 스택을 항상 링크 [추정] | `bindings/Native/Cargo.toml` |
| N55 | rhwp-desk가 쪽마다 `rhwp` CLI를 spawn | `rhwp-desk/src/commands.rs` |
| N56 | Windows 100%/150% DPI, 내레이터, 실제 인쇄, WebView2 없는 PC 검증 | #8701 잔여 |
| N57 | AppKit Retina·한글 입력·VoiceOver, macOS Metal handoff 검증 | #8701 잔여 |

### 5.4 계측·게이트 (M)

| 번호 | 내용 | 근거 |
| --- | --- | --- |
| M1 | 성능 회귀 CI 게이트가 없다 | `mydocs/tech/agent_roadmap/track_f_scale_perf.md` R54 |
| M2 | `rhwp bench`가 파싱·조판·SVG·HWPX 직렬화만 잰다 | `src/diagnostics/bench.rs` |
| M3 | WinUI 입력→화면 지연, 스크롤 jank 지표가 없다 [추정] | |
| M4 | 자동 저장 시간, undo 메모리, 검색·hit-test 지연 계측이 없다 [추정] | |
| M5 | 물리 GPU FPS·프레임 시간·VRAM, Android·iOS 기기 측정이 없다 | `bindings/Flutter/ANDROID_GPU_QUALIFICATION.md` |
| M6 | Studio 단계별 WASM 타이밍이 없다 [추정] | |
| M7 | 1000쪽 이상 문서의 Studio 스크롤·확대 벤치가 없다 [추정] | |
| M8 | CanvasKit 예산(cold 30초, warm 5초)이 느슨한 상한이다 | `rhwp-studio/e2e/renderer-baseline.mjs` |
| M9 | 거대 셀 회귀 테스트에 시간·작업량 예산이 없다 | `tests/issue_1949_giant_cell_render_perf.rs` |
| M10 | `competitive_bench.py`가 debug 빌드로 돈다 | `mydocs/tech/benchmark_vs_alternatives.md` |
| M11 | PR CI 대기 시간과 러너 사용량 | [#9911](https://github.com/edwardkim/rhwp/issues/9911) |

---

## 6. 이 계획에서 뺀 항목

| 항목 | 이유 |
| --- | --- |
| R55, R58, R59 | [#10041](https://github.com/edwardkim/rhwp/issues/10041)에서 메인테이너가 진행 중 |
| R7 | [#7639](https://github.com/edwardkim/rhwp/issues/7639)에 진행 중인 계획 문서가 있다 |
| R63, R64 | 원인이 조사되지 않았다. U0 계측 뒤에 별도 이슈로 판단한다 |
| R11 | 공유 HeightCursor 설계가 정해진 뒤 다룬다 |
| S68, S73 | Graphite·Dawn, HDR·P3. 수요와 skia-safe 지원 상태가 불확실하다 |
| N28, N55 | Flutter 가시 쪽 제한, rhwp-desk CLI spawn. 우선순위가 낮다 |
| M11 | 메인테이너 운영 범위 |

---

## 7. 사람이 정해야 하는 것

에이전트는 아래를 스스로 정하지 않는다. 작업지시자에게 묻는다.

1. `native_host`와 바인딩 변경을 업스트림에 먼저 낼지, 포크 제품 라인에 먼저 넣고 나중에 올릴지.
2. U7(증분 조판)의 방향. #10177 2단계와 #9663에 대한 메인테이너 의견이 필요하다.
3. F6의 authority 결정(RTL, 세로, 합성 스타일, 글리프별 변환).
4. F8의 S28(그룹 합성)을 실제 수요 없이 진행할지.
5. 물리 GPU와 실기기 검증을 누가 언제 수행할지(U11, D1, D3).
6. #9433처럼 다른 기여자가 PR 의사를 밝힌 이슈를 가져올지.
