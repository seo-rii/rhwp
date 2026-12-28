# 포크 #149의 HWPX 5종 재검증

2026-12-28 KST. [앱 커밋](https://github.com/seo-rii/rhwp/commit/26cbeb5a94e1b0f06fe384f8175d479f5e562dee) `26cbeb5a94e1b0f06fe384f8175d479f5e562dee`에서 Native Skia를 다시 빌드하고 [같은 커밋의 CI](https://github.com/seo-rii/rhwp/actions/runs/52238692999) 산출물로 WASM Canvas 2D를 실행했다. [이전 측정](https://github.com/seo-rii/rhwp/tree/9cef117da4cffe64c9e9c0b91c00ab56416c556c/mydocs/pr/assets/issue_536/review-20261228-followup/print12/)과 입력·기준 PDF·공급 글꼴이 같다. 저장본 재개봉 8쪽을 두 경로로 각각 대조한 결과, 16개 모두 이전 커밋 `a415433a884`의 해당 출력과 RGBA 픽셀이 같다.

| 입력 | 쪽수 | Native 최저 | fresh WASM 최저 | 직전 대비 최소 변화(%p) |
|---|---:|---:|---:|---:|
| 33-first.hwpx | 2 | 100.00000% | 100.00000% | 0.00000 |
| 33-hidden.hwpx | 2 | 100.00000% | 100.00000% | 0.00000 |
| 98-100-draft.hwpx | 2 | 100.00000% | 100.00000% | 0.00000 |
| 101-editable.hwpx | 1 | 98.30623% | 98.31492% | 0.00000 |
| 101-fidelity.hwpx | 1 | 98.30623% | 98.31492% | 0.00000 |

[쪽별 값과 PNG 해시](measurements.tsv) · [입력과 PDF, 실행 시각](runs.tsv) · [빌드와 산출물](builds.tsv) · [글꼴](fonts.tsv)

- Visual Sweep Print 프로필, 호환 모드 2022, 96 dpi, 반경 2 px, `silhouette_raw_match_percent` 기준이다. 변화량은 이전 측정과 같은 페이지·경로의 차이를 구한 뒤 최솟값을 썼다.
- #33의 쪽 테두리 2종과 #98·#100의 DRAFT는 [무전처리 한컴 Print와 영수증](https://github.com/seo-rii/rhwp/tree/9cef117da4cffe64c9e9c0b91c00ab56416c556c/mydocs/pr/assets/issue_536/review-20261228-followup/print12/cases)을 사용했다. #101은 이전에 두 모드로 가져와 저장한 HWPX와 저장소의 한컴 의견제출서 원 PDF를 비교했다. 이번 측정은 기존 HWPX를 여는 경로에 한정한다.
- #101의 제목과 수신처가 원 PDF보다 가늘게 나타나는 [기존 차이](https://github.com/seo-rii/rhwp/blob/9cef117da4cffe64c9e9c0b91c00ab56416c556c/mydocs/pr/assets/issue_536/review-20261228-followup/print12/pdf-ink.tsv)가 남는다. 새 커밋에서의 인쇄본 생성이나 PDF 직접 가져오기, devel 자체와의 차이는 이 비교에 포함하지 않았다.
