# 표 안쪽 문단과 쪽 분할 인쇄 대조

[네 원본의 확대 판독과 근거](detail/reading.md)에서 HWP 채용 공고의 27쪽 끝과 28쪽 제목 위치를 HWPX 및 한컴 인쇄본과 대조했다. 여기서 확인한 초기 후보의 28쪽은 재검토 대상이다.

[10958번 Draft](https://github.com/edwardkim/rhwp/pull/10958)의 [코드](https://github.com/seo-rii/rhwp/commit/b8507951a5f8bb4a57f1cce994a23cb1d6af10f3)와 [같은 SHA의 CI](https://github.com/seo-rii/rhwp/actions/runs/52079494205)에서 생성한 WASM을 사용했다. Linux Native Skia와 Chromium Canvas2D로 출력하고 한컴 Print PDF를 PDFium으로 96 DPI에서 비교했다. 공개 웹 글꼴과 문서별 대체 매핑을 사용했다. 표에는 색 경계 보정 전 2px 실루엣 일치율의 최저값과 해당 쪽을 적었다. TSV는 도구가 생성한 파일 그대로다.

90%에 못 미친 쪽과 편집본의 독립 대조는 검토 대상으로 유지한다. 원본 결과만으로 편집·저장 후의 인쇄 결과를 보증할 수 없다.

| 문서 및 쪽수 | 인쇄본 및 호환 모드 | Native 최저 | WASM 최저 | 대표 이미지 |
|---|---|---|---|---|
| [issue1686-hwp](https://github.com/seo-rii/rhwp/blob/b8507951a5f8bb4a57f1cce994a23cb1d6af10f3/samples/pr-1674.hwp) 35쪽 | [Print PDF](https://github.com/seo-rii/rhwp/blob/b8507951a5f8bb4a57f1cce994a23cb1d6af10f3/pdf/issue1686/pr-1674-hwp-2024.pdf) · 2024 | [41.12953% · 28쪽](issue1686-hwp/native.tsv) | [41.19437% · 28쪽](issue1686-hwp/wasm.tsv) | [native review](issue1686-hwp/native-28-review.png) · [native overlay](issue1686-hwp/native-28-overlay.png) · [wasm review](issue1686-hwp/wasm-28-review.png) · [wasm overlay](issue1686-hwp/wasm-28-overlay.png) |
| [issue1686-hwpx](https://github.com/seo-rii/rhwp/blob/b8507951a5f8bb4a57f1cce994a23cb1d6af10f3/samples/hwpx/pr-1674.hwpx) 35쪽 | [Print PDF](https://github.com/seo-rii/rhwp/blob/b8507951a5f8bb4a57f1cce994a23cb1d6af10f3/pdf/issue1686/pr-1674-hwpx-2024.pdf) · 2024 | [98.42217% · 14쪽](issue1686-hwpx/native.tsv) | [98.41483% · 14쪽](issue1686-hwpx/wasm.tsv) | [native review](issue1686-hwpx/native-14-review.png) · [native overlay](issue1686-hwpx/native-14-overlay.png) · [wasm review](issue1686-hwpx/wasm-14-review.png) · [wasm overlay](issue1686-hwpx/wasm-14-overlay.png) |
| [issue7063-hwpx](https://github.com/seo-rii/rhwp/blob/b8507951a5f8bb4a57f1cce994a23cb1d6af10f3/samples/hwpx_sample2.hwpx) 29쪽 | [Print PDF](https://github.com/seo-rii/rhwp/blob/b8507951a5f8bb4a57f1cce994a23cb1d6af10f3/pdf/issue7063/hwpx_sample2-hwpx-2024.pdf) · 2024 | [99.06076% · 3쪽](issue7063-hwpx/native.tsv) | [99.05440% · 3쪽](issue7063-hwpx/wasm.tsv) | [native review](issue7063-hwpx/native-8-review.png) · [native overlay](issue7063-hwpx/native-8-overlay.png) · [wasm review](issue7063-hwpx/wasm-8-review.png) · [wasm overlay](issue7063-hwpx/wasm-8-overlay.png) |
| [issue7063-hwp](https://github.com/seo-rii/rhwp/blob/b8507951a5f8bb4a57f1cce994a23cb1d6af10f3/samples/hwpx_sample2.hwp) 29쪽 | [Print PDF](https://github.com/seo-rii/rhwp/blob/b8507951a5f8bb4a57f1cce994a23cb1d6af10f3/pdf/issue7063/hwpx_sample2-hwp-2024.pdf) · 2024 | [99.39613% · 6쪽](issue7063-hwp/native.tsv) | [99.37900% · 6쪽](issue7063-hwp/wasm.tsv) | [native review](issue7063-hwp/native-8-review.png) · [native overlay](issue7063-hwp/native-8-overlay.png) · [wasm review](issue7063-hwp/wasm-8-review.png) · [wasm overlay](issue7063-hwp/wasm-8-overlay.png) |

검사에는 `scripts/visual_sweep.py --silhouette-only --rasterizer png --dpi 96`을 사용했다. 입력과 기준 PDF는 표의 파일로 지정하고 `--compat`에는 각 문서의 호환 모드를 전달했다. WASM에는 해당 CI의 `rhwp-wasm-pkg`를 사용했다. 대표 review는 왼쪽부터 엔진, 한컴, 겹쳐 보기 순이다.
