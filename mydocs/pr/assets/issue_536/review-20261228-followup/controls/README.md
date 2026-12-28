# 미주 차트와 본문 재조판

[포크 108번 검토](https://github.com/seo-rii/rhwp/pull/108)와 [통합 10953번](https://github.com/edwardkim/rhwp/pull/10953)의 대조 기록입니다. 2026-12-28 KST에 [45e187f43f6](https://github.com/seo-rii/rhwp/commit/45e187f43f696342dbede032668da884497573fb)의 Native Skia와 [같은 커밋의 WASM Canvas2D](https://github.com/seo-rii/rhwp/actions/runs/52212240296)를 사용했습니다. 호환 설정은 2022, 출력은 Print, 96 dpi, 반경 2px 실루엣 raw입니다.

## 재현 순서

1. tests/cases/issue_10385_endnote_chart.rs의 시가고가저가종가.hwp에서 본문 차트를 미주에서도 참조합니다. 본문 80문단을 더하고 10문단마다 쪽을 나눕니다. 본문에 ‘가’를 넣고 미주의 첫 값만 777로 수정합니다. 이 상태를 edited로 저장합니다.
2. 본문에 ‘나’를 더한 결과를 reflow로 저장합니다. 별도로 같은 시작점에서 ‘나’ 삽입과 차트 값을 한 번의 일괄 편집으로 묶은 결과를 batch로 저장합니다.
3. 각 저장본에서 Scripts 폴더와 해당 항목에 대한 content.hpf 참조만 제외해 print 사본을 만들었습니다. 원문 XML과 차트 등 나머지 항목은 바이트 단위로 대조했습니다. 한컴 2020은 사본을 전처리 없이 인쇄했습니다. 원래 저장본을 인쇄할 때는 스크립트 비활성화가 기록됐습니다.
4. 두 입력 모두 별도로 인쇄하고 다시 열어 9쪽을 모두 측정했습니다. 원래 저장본과 사본의 페이지별 PNG 해시는 한컴, Native, WASM에서 각각 동일했습니다. HWPX 재개봉 대조와 편집 캐시가 갱신되는지에 대한 관계형 검사는 구분합니다.

## 결과

각 사본의 1쪽 최저는 Native 99.46663%, WASM 99.79036%입니다. 미주 차트가 있는 9쪽은 99.91348%, 99.89080%입니다. 2~8쪽은 모두 100%입니다. pages.tsv에는 6개 입력의 두 경로 108행, inputs.tsv에는 입력과 독립 인쇄본의 SHA-256, builds.tsv에는 각 측정 시각과 실행 파일 식별자가 있습니다. 1쪽과 9쪽 PNG는 edited 사본에서 가져왔습니다.
