# 포크 #149의 병합 셀 수정과 HWPX 5종 재검증

2026-12-28 KST. [앱 커밋](https://github.com/seo-rii/rhwp/commit/a6a5b649ab4954bf3e4d8bd1cb0090c82d6cdafd) `a6a5b649ab4954bf3e4d8bd1cb0090c82d6cdafd`에서 Native Skia를 다시 빌드하고 [같은 커밋의 CI](https://github.com/seo-rii/rhwp/actions/runs/52243240016) 산출물로 WASM Canvas 2D를 실행했다. [이전 측정](https://github.com/seo-rii/rhwp/tree/9cef117da4cffe64c9e9c0b91c00ab56416c556c/mydocs/pr/assets/issue_536/review-20261228-followup/print12/)과 입력·기준 PDF·공급 글꼴이 같다. 저장본 재개봉 8쪽을 두 경로로 각각 대조한 결과, 16개 모두 `a415433a884` 및 `26cbeb5a94e`의 해당 출력과 RGBA 픽셀이 같다.

| 입력 | 쪽수 | Native 최저 | fresh WASM 최저 | 기준 대비 최소 변화(%p) |
|---|---:|---:|---:|---:|
| 33-first.hwpx | 2 | 100.00000% | 100.00000% | 0.00000 |
| 33-hidden.hwpx | 2 | 100.00000% | 100.00000% | 0.00000 |
| 98-100-draft.hwpx | 2 | 100.00000% | 100.00000% | 0.00000 |
| 101-editable.hwpx | 1 | 98.30623% | 98.31492% | 0.00000 |
| 101-fidelity.hwpx | 1 | 98.30623% | 98.31492% | 0.00000 |

[쪽별 값과 PNG 해시](measurements.tsv) · [입력과 PDF, 실행 시각](runs.tsv) · [빌드와 산출물](builds.tsv) · [글꼴](fonts.tsv)

- Visual Sweep Print 프로필, 호환 모드 2022, 96 dpi, 반경 2 px, `silhouette_raw_match_percent` 기준이다. 변화량은 `a415433a884`의 측정과 같은 페이지·경로의 차이를 구한 뒤 최솟값을 썼다.
- #33의 쪽 테두리 2종과 #98·#100의 DRAFT는 [무전처리 한컴 Print와 영수증](https://github.com/seo-rii/rhwp/tree/9cef117da4cffe64c9e9c0b91c00ab56416c556c/mydocs/pr/assets/issue_536/review-20261228-followup/print12/cases)을 사용했다. #101은 이전에 두 모드로 가져와 저장한 HWPX와 저장소의 한컴 의견제출서 원 PDF를 비교했다. 이번 측정은 기존 HWPX를 여는 경로에 한정한다.
- #101의 제목과 수신처가 원 PDF보다 가늘게 나타나는 [기존 차이](https://github.com/seo-rii/rhwp/blob/9cef117da4cffe64c9e9c0b91c00ab56416c556c/mydocs/pr/assets/issue_536/review-20261228-followup/print12/pdf-ink.tsv)가 남는다. 새 커밋에서의 인쇄본 생성이나 PDF 직접 가져오기, devel 자체와의 차이는 이 비교에 포함하지 않았다.

## #9566 병합 셀 너비 복원

- 수정 전 `26cbeb5a94e`의 라이브러리에서 `widening_a_reopened_merged_cell_releases_the_old_line_heights`를 단독 실행했다. 조직도의 아래 끝 340.72 px가 뒤 표의 시작 338.69 px를 지나 기존 실패를 재현했다.
- [수정 커밋](https://github.com/seo-rii/rhwp/commit/99e438b468e20b7cf6eb29fc4ef9464b3510ae2a)의 변경을 포함한 `a6a5b649ab4`에서 같은 파일의 [검사 12개](tests-9566.tsv)가 모두 통과했다. 두 실행은 `tests/cases/issue_9566_source_cell_line_cache.rs`를 각 커밋의 Native 라이브러리와 함께 `rustc --test`로 컴파일했다. 검사 파일과 조직도 샘플의 SHA-256은 양쪽이 같다.
