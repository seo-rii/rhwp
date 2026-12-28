# 구형 HYhwpEQ의 점열과 집합 기호

[포크 리뷰 #119](https://github.com/seo-rii/rhwp/pull/119#discussion_r5019933067)에서 물었던 빈 버전 수식의 네 명령을 직접 대조했다. [수정 전](https://github.com/seo-rii/rhwp/commit/6c663c6fa4b9f0b5da9569956183b5281895616b)과 [수정 후](https://github.com/seo-rii/rhwp/commit/7e1cd6988eb47bcebde1f8a9c46e6cf8557f5928)의 Native Skia 및 같은 커밋에서 새로 만든 CI WASM Canvas2D를 썼다.

## 입력과 인쇄

빈 버전 속성과 HYhwpEQ를 명시한 합성 HWPX 두 개를 한컴 2020 11.0.0.9172에서 각각 인쇄했다. 인쇄 도구는 Hancom PDF이고 모드는 한 장에 한 쪽, 입력 전처리는 없다. 두 파일 모두 저장 제품 정보가 한컴 2022라 조판 세대를 2022로 설정했다. [원본·PDF 해시와 인쇄 기록](print-receipts.json) 두 쌍 모두 [저장소의 영수증 검사](audit.json)에서 verified 판정을 받았다.

- [고정 폭 HWPX](legacy-hy-commands.hwpx)와 [인쇄 PDF](legacy-hy-commands-2020.pdf)는 9pt, 선언 폭 15,629 HU다. C01~04는 43과 50 사이의 CDOTS·LDOTS·CAP·CUP이고, C05~08은 기호 양옆에 더하기를 넣었다. C09~12는 같은 네 명령을 Equation Version 60으로 지정했다.
- [여러 폭 HWPX](legacy-hy-slots.hwpx)와 [인쇄 PDF](legacy-hy-slots-2020.pdf)는 2,925~11,600 HU에서 9pt 수식과 12pt의 세 자리 수식을 비교한다. C01~12가 모두 빈 버전이다.
- 프로그램은 HWPX에서 version 속성이 없을 때 기본값으로 Equation Version 60을 사용한다. 구형 경로를 요청하려면 version을 빈 문자열로 둬야 한다. [검사 목록](inventory.tsv)은 기준 커밋에서 확장자가 HWP·HWPX인 경로 5,828개를 내용으로 중복 제거한 5,454개 Git 객체의 결과다. HWP 본문 EQEDIT와 HWPX section XML을 읽은 5,365개에서 수식 83,308개를 세었다. 버전이 비거나 생략되고 HYhwpEQ를 명시한 801개 식 중 해당 명령은 발견하지 못했다. 89개는 읽기에 실패했다. 이 검사는 배포용 문서와 손상된 파일 등을 모두 포함하는 판정이 아니다.

## 전쪽 대조

PDFium 96 DPI, RGB 최솟값 232 미만의 잉크, 양방향 2px 이내의 보정 전 실루엣 일치율이다. 각 문서는 1쪽이다. 입력별로 영역을 제외하지 않았다. [쪽별 점수](scores.tsv), [코드 및 산출물 해시](artifacts.tsv), [글꼴 공급 목록](fonts.tsv)을 기록했다.

| 문서 | Native 전 | Native 후 | WASM 전 | WASM 후 |
|---|---|---|---|---|
| 고정 폭 | [63.99%](commands-before-native.tsv) | [97.89%](commands-after-native.tsv) | [65.52%](commands-before-wasm.tsv) | [96.74%](commands-after-wasm.tsv) |
| 여러 폭 | [66.42%](slots-before-native.tsv) | [96.22%](slots-after-native.tsv) | [66.50%](slots-before-wasm.tsv) | [94.81%](slots-after-wasm.tsv) |

## 원점과 글리프 판독

두 인쇄본의 Type3 글꼴에서 숫자는 500/1000em, 네 기호는 모두 1000/1000em이다. 머리 여백을 1로 놓는 구형 문자 좌표계에서 이 기호는 전각이므로 4.5를 소비한다. 이전에는 명령 하나가 인정되지 않으면 같은 줄의 숫자도 저장 폭을 따르지 않았다. 수정 후에는 기호의 글꼴과 크기를 유지하면서 같은 글줄을 선언한 폭에 배치한다.

고정 폭의 C01에서 인쇄본의 CDOTS와 뒤 숫자 5는 x=188.19px와 252.14px에 있다. SVG에서 두 원점은 123.70px와 133.01px에서 188.11px와 252.68px로 옮겨졌다. 구형 20식에서 글리프 124개의 x 오차 최댓값은 146.90px에서 0.54px, 평균 절대 오차는 40.18px에서 0.19px로 줄었다. y 오차 최댓값은 수정 후 1.21px다. [인쇄본과 SVG의 실제 좌표](placement.tsv)를 직접 비교했고 [첫 문서](origins-commands.tsv)와 [둘째 문서](origins-slots.tsv)의 이론상 상대 위치도 별도로 계산했다.

아래 그림은 같은 위치를 네 배 확대했다. C번호 하나마다 위에서 아래로 인쇄본, 수정 전 Native, 수정 후 Native, 수정 전 WASM, 수정 후 WASM 순이다. [구간별 잉크 범위와 미일치 픽셀](regions.tsv) 및 [전후 RGB 변경 영역](changes.tsv)을 함께 읽을 수 있다.

| 대조 종류 | 숫자 사이 | 더하기 사이 | 추가 대조 |
|---|---|---|---|
| 고정 폭 | [C01~04](commands-1.png) | [C05~08](commands-2.png) | [현대식 C09~12](commands-3.png) |
| 여러 폭 | [C01~04](slots-1.png) | [C05~08](slots-2.png) | [12pt C09~12](slots-3.png) |

수정 전 C01~08에서 숫자가 여백 왼쪽에 모이고, 기호 뒤 50이 제자리를 찾지 못했다. 수정한 두 렌더러에서는 좌우 숫자와 더하기 기호가 인쇄본 순서로 벌어진다. 기호가 구분되고 누락이나 중첩은 보이지 않는다. 고정 폭 C09~12의 현대식 대조군은 두 렌더러에서 수정 전과 후의 픽셀이 같다.

[기호별 잉크 크기](glyphs.tsv)는 글꼴의 윤곽 차이를 보여 준다. C03과 C04에 인쇄된 교집합과 합집합은 폭 10px, 높이 11~12px다. Native와 WASM은 둘 다 8×8px이다. 두 경로에서 구형 LDOTS 잉크의 위쪽은 인쇄본보다 9pt C02에서 2px, 12pt C10에서 4px 아래에 있다. 원래 HFT 글꼴을 설치하지 않은 환경에서 수행한 이번 대조는 문자 배치 개선을 확인하며, 원 글꼴의 획 모양이나 그 밖의 구형 수식에 관한 검증은 남아 있다.

## 기존 수식 표본

신규 문서와 같은 후보에서 기존 두 문서를 추가로 확인했다. 각 1쪽이며 [원본·인쇄본·출력 해시와 쪽별 점수](other-controls.tsv)를 기록했다. 확대 그림은 왼쪽부터 인쇄본, Native, WASM이다.

| 원본 | 기준 | Native | WASM | 판독 |
|---|---|---|---|---|
| [현대식 #10077](https://github.com/seo-rii/rhwp/blob/7e1cd6988eb47bcebde1f8a9c46e6cf8557f5928/samples/issue10077/10077-equations.hwpx) | [한컴 2020](https://github.com/seo-rii/rhwp/blob/7e1cd6988eb47bcebde1f8a9c46e6cf8557f5928/pdf/issue10077/10077-equations-2020.pdf) | [97.81%](modern-native.tsv) | [98.52%](modern-wasm.tsv) | [확대 그림](modern.png) |
| [구형 그룹과 연산자](https://github.com/seo-rii/rhwp/blob/7e1cd6988eb47bcebde1f8a9c46e6cf8557f5928/mydocs/pr/assets/legacy_literal_operator_plane_20261025/inputs/legacy-group-operator-boundaries.hwpx) | [한컴 2020](https://github.com/seo-rii/rhwp/blob/7e1cd6988eb47bcebde1f8a9c46e6cf8557f5928/pdf/legacy-literal-operator-plane/legacy-group-operator-boundaries-2020.pdf) | [99.80%](guard-native.tsv) | [97.85%](guard-wasm.tsv) | [확대 그림](guard.png) |

#10077의 11개 수식은 모두 Equation Version 60이다. 현대식 점열과 집합 기호, 윗줄, 절댓값 기호 및 피연산자가 모두 표시되었다. 이 문서의 전체 PNG는 두 렌더러 모두 각각 [기존 비교](https://github.com/seo-rii/rhwp/commit/2649a20412d6acc79409964070e4dac64f6dc508) 때와 바이트 단위로 같았다. 별도의 구형 9개 수식에서는 라틴 문자와 한글의 더하기 및 등호 양옆, 빈 그룹이 들어간 G008까지 문자 누락이나 겹침이 없었다. 구형 대조군의 인쇄 기록은 [저장소에 보존한 증적](https://github.com/seo-rii/rhwp/blob/7e1cd6988eb47bcebde1f8a9c46e6cf8557f5928/mydocs/pr/assets/legacy_literal_operator_plane_20261025/evidence.json)에 있다.
