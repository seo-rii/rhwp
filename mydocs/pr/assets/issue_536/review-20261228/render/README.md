# 수식 첨자와 원형 화살표 인쇄 대조

[10962번 Draft](https://github.com/edwardkim/rhwp/pull/10962)의 [코드](https://github.com/seo-rii/rhwp/commit/2649a20412d6acc79409964070e4dac64f6dc508)와 [같은 SHA의 CI](https://github.com/seo-rii/rhwp/actions/runs/52206804233)에서 생성한 WASM을 사용했다. Linux Native Skia와 Chromium Canvas2D로 출력하고 한컴 Print PDF를 PDFium으로 96 DPI에서 비교했다. 공개 웹 글꼴과 문서별 대체 매핑을 사용했다. 표에는 색 경계 보정 전 2px 실루엣 일치율의 최저값과 해당 쪽을 적었다. TSV는 도구가 생성한 파일 그대로다.

90%에 못 미친 쪽과 편집본의 독립 대조는 검토 대상으로 유지한다. 원본 결과만으로 편집·저장 후의 인쇄 결과를 보증할 수 없다.

| 문서 및 쪽수 | 인쇄본 및 호환 모드 | Native 최저 | WASM 최저 | 대표 이미지 |
|---|---|---|---|---|
| [pile-9pt](https://github.com/seo-rii/rhwp/blob/2649a20412d6acc79409964070e4dac64f6dc508/tests/fixtures/issue7642/pile-delimiter-controls-9pt.hwpx) 1쪽 | [Print PDF](https://github.com/seo-rii/rhwp/blob/2649a20412d6acc79409964070e4dac64f6dc508/pdf/issue7642-equation-print/pile-delimiter-controls-9pt-2024.pdf) · 2024 | [99.09615% · 1쪽](pile-9pt/native.tsv) | [99.04659% · 1쪽](pile-9pt/wasm.tsv) | [native review](pile-9pt/native-1-review.png) · [native overlay](pile-9pt/native-1-overlay.png) · [wasm review](pile-9pt/wasm-1-review.png) · [wasm overlay](pile-9pt/wasm-1-overlay.png) |
| [pile-18pt](https://github.com/seo-rii/rhwp/blob/2649a20412d6acc79409964070e4dac64f6dc508/tests/fixtures/issue7642/pile-delimiter-controls-18pt.hwpx) 1쪽 | [Print PDF](https://github.com/seo-rii/rhwp/blob/2649a20412d6acc79409964070e4dac64f6dc508/pdf/issue7642-equation-print/pile-delimiter-controls-18pt-2024.pdf) · 2024 | [89.15632% · 1쪽](pile-18pt/native.tsv) | [89.32470% · 1쪽](pile-18pt/wasm.tsv) | [native review](pile-18pt/native-1-review.png) · [native overlay](pile-18pt/native-1-overlay.png) · [wasm review](pile-18pt/wasm-1-review.png) · [wasm overlay](pile-18pt/wasm-1-overlay.png) |
| [nas-apiary-recovery-2025](https://github.com/seo-rii/rhwp/blob/2649a20412d6acc79409964070e4dac64f6dc508/tests/fixtures/institution-rendering/nas-apiary-recovery-2025.hwpx) 5쪽 | [Print PDF](https://github.com/seo-rii/rhwp/blob/2649a20412d6acc79409964070e4dac64f6dc508/pdf/institution-rendering/nas-apiary-recovery-2025-hwpx-2020.pdf) · 2022 | [99.14983% · 3쪽](nas-apiary-recovery-2025/native.tsv) | [99.11093% · 3쪽](nas-apiary-recovery-2025/wasm.tsv) | [native review](nas-apiary-recovery-2025/native-4-review.png) · [native overlay](nas-apiary-recovery-2025/native-4-overlay.png) · [wasm review](nas-apiary-recovery-2025/wasm-4-review.png) · [wasm overlay](nas-apiary-recovery-2025/wasm-4-overlay.png) |

검사에는 `scripts/visual_sweep.py --silhouette-only --rasterizer png --dpi 96`을 사용했다. 입력과 기준 PDF는 표의 파일로 지정하고 `--compat`에는 각 문서의 호환 모드를 전달했다. WASM에는 해당 CI의 `rhwp-wasm-pkg`를 사용했다. 대표 review는 왼쪽부터 엔진, 한컴, 겹쳐 보기 순이다.

## 표시 위치와 글자 간격

한컴 2024에서 인쇄한 대조식과 원형 화살표의 한컴 2020 인쇄본을 나란히 비교했다. 아래 확대 그림의 순서는 한컴, Native, WASM이다.

- [9pt의 윗첨자와 아랫첨자](pile-9pt/p001-D02-D12-x4.png)는 PILE 끝 행이 빈 식에서도 한 줄에 붙지 않는다. [D01](pile-9pt/p001-D01-x4.png)도 확인했다.
- [18pt 대괄호](pile-18pt/p001-D02-D13-x3.png)의 세로획은 D02와 D04에서 한컴 x=156~158px, 엔진 x=160px에 있다. [미대응 픽셀](pile-18pt-mismatch.tsv)이 이 두 열에 집중된다. D04의 아래첨자와 D07의 위첨자는 인쇄본에서도 가깝다.
- [양봉 자료 4쪽의 원형 화살표 세 개](nas-apiary-recovery-2025/p004-arrows-x6.png)는 원호와 화살촉을 유지했다. 외곽선은 인쇄보다 조금 가늘고 다음 글자와 겹치지 않았다. [SVG 위치](wingdings-svg.tsv)에서 검색 문자 3개와 글자 원점의 차이 0.08px를 확인했다.

## 인쇄 대조에 사용한 기관 자료

- 국립농업과학원, [농촌진흥청 국립농업과학원, 양봉 농가 수해복구 기술지원 나서](https://www.rda.go.kr/board/board.do?dataNo=100000803952&mode=updateCnt&prgId=day_farmprmninfoEntry&searchOrgDeptKey=org), 2025-07-22. [KOGL Type 1](https://www.kogl.or.kr/info/licenseType1.do) · [원본 정보](https://github.com/seo-rii/rhwp/blob/2649a20412d6acc79409964070e4dac64f6dc508/mydocs/pr/assets/institution-087/sources.json)
