# 별지의 쪽 첫머리 및 부동 개체 인쇄 대조

[10953번 Draft](https://github.com/edwardkim/rhwp/pull/10953)의 [코드](https://github.com/seo-rii/rhwp/commit/45e187f43f696342dbede032668da884497573fb)와 [같은 SHA의 CI](https://github.com/seo-rii/rhwp/actions/runs/52212240296)에서 생성한 WASM을 사용했다. Linux Native Skia와 Chromium Canvas2D로 출력하고 한컴 Print PDF를 PDFium으로 96 DPI에서 비교했다. 공개 웹 글꼴과 문서별 대체 매핑을 사용했다. 표에는 색 경계 보정 전 2px 실루엣 일치율의 최저값과 해당 쪽을 적었다. TSV는 도구가 생성한 파일 그대로다.

90%에 못 미친 쪽과 편집본의 독립 대조는 검토 대상으로 유지한다. 원본 결과만으로 편집·저장 후의 인쇄 결과를 보증할 수 없다.

| 문서 및 쪽수 | 인쇄본 및 호환 모드 | Native 최저 | WASM 최저 | 대표 이미지 |
|---|---|---|---|---|
| [issue2019](https://github.com/seo-rii/rhwp/blob/45e187f43f696342dbede032668da884497573fb/samples/hwpx/issue2019_floating_form_74312.hwpx) 18쪽 | [Print PDF](https://github.com/seo-rii/rhwp/blob/45e187f43f696342dbede032668da884497573fb/pdf/issue2019/issue2019_floating_form_74312-2020.pdf) · 2022 | [85.26649% · 9쪽](issue2019/native.tsv) | [85.24963% · 9쪽](issue2019/wasm.tsv) | [native review](issue2019/native-2-review.png) · [native overlay](issue2019/native-2-overlay.png) · [wasm review](issue2019/wasm-2-review.png) · [wasm overlay](issue2019/wasm-2-overlay.png) |

검사에는 `scripts/visual_sweep.py --silhouette-only --rasterizer png --dpi 96`을 사용했다. 입력과 기준 PDF는 표의 파일로 지정하고 `--compat`에는 각 문서의 호환 모드를 전달했다. WASM에는 해당 CI의 `rhwp-wasm-pkg`를 사용했다. 대표 review는 왼쪽부터 엔진, 한컴, 겹쳐 보기 순이다.

Native 빌드의 원본은 직전 코드 94af954942c에 해당 변경을 적용한 트리다. 커밋 전후의 소스 차이가 같은지 대조했다.

## 쪽 시작 간격을 조정한 결과

[변경 전 Native](issue2019/native-before.tsv)와 [변경 전 WASM](issue2019/wasm-before.tsv)은 위 표와 같은 입력을 사용했다. [쪽별 전후 비교표](comparison.tsv)의 값은 각 결과의 manifest에서 소수점 다섯째 자리까지 가져왔다. 원문 TSV는 도구의 반올림을 그대로 두었다.

두 경로에서 7쪽이 개선됐고 11쪽은 동일하다. [1쪽 Native](issue2019/native-1-review.png)의 첫 줄은 앞 문단이 차지하던 3.2px를 없앤 뒤에도 본문 문단의 앞 간격을 유지한다. [4쪽 WASM](issue2019/wasm-4-review.png)과 [10쪽 Native](issue2019/native-10-review.png)에서도 인쇄본에 맞게 글줄이 올라갔다.

2·6·9·14쪽은 여전히 90% 미만이다. 특히 [2쪽의 그림과 텍스트](issue2019/wasm-2-overlay.png)에서 ‘제출‧승인’의 마지막 ‘인’이 가려진다. 한컴 인쇄본의 첫 위치는 x=521.48px, SVG는 499.23px다. 공통 보호 검사 8건의 통과와 별도로 이 문서는 재검토가 필요하다.
