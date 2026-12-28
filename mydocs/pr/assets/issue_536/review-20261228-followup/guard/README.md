# 재난 서식 이월 수정 후 표 원본의 전쪽 대조

2026-12-28에 [표·쪽 나눔 PR #10958](https://github.com/edwardkim/rhwp/pull/10958)의 [원본 9개](https://github.com/seo-rii/rhwp/tree/f8b71d7de8457ad0c3c37f703ebef336dec89e94/mydocs/pr/assets/issue_536/review-20261228/hwp)로 작업했다. 1ad1638ceae와 제목을 편집한 표의 이월을 고친 a6ad593fa33을 같은 옵션으로 비교했다. PDFium 96 DPI, 반경 2px의 보정 전 실루엣 일치율이다. [제목과 법안 36쪽](https://github.com/seo-rii/rhwp/tree/4d902e17957aef4bc8ac64e6ed164eec5fad6d34/mydocs/pr/assets/issue_536/review-20261228-followup/title)과 같은 바이너리를 사용했다.

| 경로 | 원본 수 | 일치하는 PNG | 최저 일치율 |
| --- | ---: | ---: | ---: |
| [native](native.tsv) | 9 | 137/137 | 97.69054% |
| [wasm](wasm.tsv) | 9 | 137/137 | 97.69558% |

쪽별 TSV에서 두 빌드에 공통인 인쇄본과 출력 이미지의 SHA-256을 확인할 수 있다. 편집본의 차이와 이 원본들의 결과는 따로 판정했다.
