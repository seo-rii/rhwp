# 2025 행정업무운영 편람 HWPX 383쪽 인쇄 대조

저장소의 기여자용 보호 검사는 Native Skia로 편람 383쪽 전체를 대조한다. WASM Canvas2D에도 같은 문서와 한컴 인쇄본을 적용하고, 각 렌더러에 해당하는 정본으로 판정했다. [검사별 집계](summary.tsv)에서 반올림 전 최저값과 쪽 번호를 확인할 수 있다.

| 대상과 측정 커밋 | 출력 | 최저 일치율 | 미일치 화소 없는 쪽 | 표시 100.00% | 정본 하락 | 측정 자료 |
| --- | --- | ---: | ---: | ---: | ---: | --- |
| #10962 구형 수식 보정 전 [`6c663c6fa4b`](https://github.com/seo-rii/rhwp/commit/6c663c6fa4b9f0b5da9569956183b5281895616b) | Native | 99.96506% · 130쪽 | 368쪽 | 382쪽 | 0쪽 | [383쪽 TSV](10962-native/silhouette.tsv) · [쪽별 해시](10962-native/pages.tsv) · [판정](10962-native/gate.json) |
| #10962 구형 수식 보정 전 [`6c663c6fa4b`](https://github.com/seo-rii/rhwp/commit/6c663c6fa4b9f0b5da9569956183b5281895616b) | WASM | 99.96451% · 130쪽 | 367쪽 | 376쪽 | 6쪽 | [383쪽 TSV](10962-wasm/silhouette.tsv) · [쪽별 해시](10962-wasm/pages.tsv) · [판정](10962-wasm/gate.json) |
| #10962 구형 수식 보정 후 [`7e1cd6988eb`](https://github.com/seo-rii/rhwp/commit/7e1cd6988eb47bcebde1f8a9c46e6cf8557f5928) | Native | 99.96506% · 130쪽 | 368쪽 | 382쪽 | 0쪽 | [383쪽 TSV](10962-hft-native/silhouette.tsv) · [쪽별 해시](10962-hft-native/pages.tsv) · [판정](10962-hft-native/gate.json) |
| #10962 구형 수식 보정 후 [`7e1cd6988eb`](https://github.com/seo-rii/rhwp/commit/7e1cd6988eb47bcebde1f8a9c46e6cf8557f5928) | WASM | 99.96451% · 130쪽 | 367쪽 | 376쪽 | 6쪽 | [383쪽 TSV](10962-hft-wasm/silhouette.tsv) · [쪽별 해시](10962-hft-wasm/pages.tsv) · [판정](10962-hft-wasm/gate.json) |
| #10953 별지 [`33779ff74f9`](https://github.com/seo-rii/rhwp/commit/33779ff74f9799aedf2351629132750984f0a2df) | Native | 99.96506% · 130쪽 | 368쪽 | 382쪽 | 0쪽 | [383쪽 TSV](10953-native/silhouette.tsv) · [쪽별 해시](10953-native/pages.tsv) · [판정](10953-native/gate.json) |
| #10958 표·분할 [`1ad1638ceae`](https://github.com/seo-rii/rhwp/commit/1ad1638ceae8362df8a94daf99606e6f28fa436e) | Native | 99.96506% · 130쪽 | 368쪽 | 382쪽 | 0쪽 | [383쪽 TSV](10958-native/silhouette.tsv) · [쪽별 해시](10958-native/pages.tsv) · [판정](10958-native/gate.json) |
| #10922 편집·접근성 [`f25b2d1a3c7`](https://github.com/seo-rii/rhwp/commit/f25b2d1a3c7e79cbfd01bd6ef90e5d6c369f788a) | Native | 99.96506% · 130쪽 | 368쪽 | 382쪽 | 0쪽 | [383쪽 TSV](10922-native/silhouette.tsv) · [쪽별 해시](10922-native/pages.tsv) · [판정](10922-native/gate.json) |

## 변경 전후 비교

- Native 5건의 일치율 TSV는 [기존 #10912 보정 이후의 383쪽 TSV](https://github.com/edwardkim/rhwp/blob/9e96b23e110c27bf0a0144466a42d674bc3a4d63/mydocs/pr/assets/right-aligned-ideographic-tail/handbook-383-native.tsv)와 바이트 단위로 같다.
- 258쪽의 ‘업무인계･인수서’에서 U+FF65 주변 두 화소가 기준에 못 미쳤던 현상은 이번 전쪽 검사에서 재현되지 않았다. 모든 측정에서 258쪽의 미일치 화소가 0개였다.
- [변경 전후 비교](comparison.tsv)의 PNG 해시는 인쇄본과 엔진 출력을 따로 비교했다. 같은 쪽에 같은 점수가 나와도 PNG 해시까지 일치하는지 별도로 확인했다.
- 구형 수식 보정 전후를 비교했을 때 Native와 WASM 모두 383쪽의 엔진 출력 PNG가 각 경로에서 전부 같았다.
- Native 다섯 건은 383쪽의 엔진 출력과 인쇄본 PNG 해시, 반올림 전후 점수가 모두 같았다. 미일치 화소는 각 실행에서 15쪽에 걸쳐 45개였다. 그중 14개 쪽은 반올림으로 100.00%가 됐다.

### 130쪽 그림의 미일치 화소

130쪽의 [미일치 화소 23개](diagram.tsv)는 인쇄본에 실린 3000×2625 그림 영역의 x=412~580, y=720~790에 있다. Native와 WASM의 화소별 좌표와 RGB 대조값이 모두 같았다. 인쇄본과 엔진 출력에서 내용이 있는 화소의 합집합은 Native 65,824개, WASM 64,800개여서 일치율은 조금 달랐다. 이 차이는 두 경로 모두 기존 보호 기준에 반영돼 있다.

### WASM에서 차이가 난 기호

구형 수식 보정 전후 모두 14·22·168·169·272·368쪽이 보호 기준 100.00%에 못 미쳤다. 두 후보 사이에서는 이 여섯 쪽을 포함한 383쪽의 점수와 모든 PNG 해시가 같았다.

| 쪽 | 보호 기준 | 측정값 | 미일치 화소 | 인쇄본에서 가장 가까운 글자 |
| ---: | ---: | ---: | ---: | --- |
| [14](10962-hft-wasm/compare_014.png) · [겹쳐 보기](10962-hft-wasm/overlay_014.png) | 100.00% | 99.98968% | 7개 | U+FF62, U+FF63 |
| [22](10962-hft-wasm/compare_022.png) · [겹쳐 보기](10962-hft-wasm/overlay_022.png) | 100.00% | 99.99309% | 4개 | U+FF63 |
| [168](10962-hft-wasm/compare_168.png) · [겹쳐 보기](10962-hft-wasm/overlay_168.png) | 100.00% | 99.98352% | 9개 | U+FF62, U+FF63 |
| [169](10962-hft-wasm/compare_169.png) · [겹쳐 보기](10962-hft-wasm/overlay_169.png) | 100.00% | 99.99387% | 7개 | U+FF63 |
| [272](10962-hft-wasm/compare_272.png) · [겹쳐 보기](10962-hft-wasm/overlay_272.png) | 100.00% | 99.97256% | 10개 | U+3007 |
| [368](10962-hft-wasm/compare_368.png) · [겹쳐 보기](10962-hft-wasm/overlay_368.png) | 100.00% | 99.98033% | 9개 | U+2024 |

[좌표별 대조표](10962-wasm/offsets.tsv)에서 이 여섯 쪽의 미일치 화소 46개는 모두 한컴바탕으로 인쇄된 기호의 글자 상자에서 3.04px 이내에 있다. PDFium이 보고한 글자 상자를 96dpi로 변환한 뒤 각 미일치 화소의 중심부터 가장 가까운 상자까지의 거리를 계산했다. Canvas가 등록한 웹글꼴에는 함초롬바탕이 포함됐다. 글자별로 실제 선택된 글꼴과 원본 한컴바탕을 공급했을 때의 결과는 추가 확인이 필요하다.

WASM 최저점인 130쪽은 99.96451%로, 해당 쪽의 정본 표시값 99.96%를 충족했다. 100.00%로 표시된 쪽 중 일부에는 반올림 전 미일치 화소가 남았다.

## 대표 이미지

- #10962 구형 수식 보정 전 Native [130쪽 나란히 보기](10962-native/compare_130.png) · [겹쳐 보기](10962-native/overlay_130.png) · [258쪽 나란히 보기](10962-native/compare_258.png) · [겹쳐 보기](10962-native/overlay_258.png)
- #10962 구형 수식 보정 전 WASM [130쪽 나란히 보기](10962-wasm/compare_130.png) · [겹쳐 보기](10962-wasm/overlay_130.png) · [258쪽 나란히 보기](10962-wasm/compare_258.png) · [겹쳐 보기](10962-wasm/overlay_258.png)
- #10962 구형 수식 보정 후 Native [130쪽 나란히 보기](10962-hft-native/compare_130.png) · [겹쳐 보기](10962-hft-native/overlay_130.png) · [258쪽 나란히 보기](10962-hft-native/compare_258.png) · [겹쳐 보기](10962-hft-native/overlay_258.png)
- #10962 구형 수식 보정 후 WASM [130쪽 나란히 보기](10962-hft-wasm/compare_130.png) · [겹쳐 보기](10962-hft-wasm/overlay_130.png) · [258쪽 나란히 보기](10962-hft-wasm/compare_258.png) · [겹쳐 보기](10962-hft-wasm/overlay_258.png)
- #10953 별지 Native [130쪽 나란히 보기](10953-native/compare_130.png) · [겹쳐 보기](10953-native/overlay_130.png) · [258쪽 나란히 보기](10953-native/compare_258.png) · [겹쳐 보기](10953-native/overlay_258.png)
- #10958 표·분할 Native [130쪽 나란히 보기](10958-native/compare_130.png) · [겹쳐 보기](10958-native/overlay_130.png) · [258쪽 나란히 보기](10958-native/compare_258.png) · [겹쳐 보기](10958-native/overlay_258.png)
- #10922 편집·접근성 Native [130쪽 나란히 보기](10922-native/compare_130.png) · [겹쳐 보기](10922-native/overlay_130.png) · [258쪽 나란히 보기](10922-native/compare_258.png) · [겹쳐 보기](10922-native/overlay_258.png)

## 검사 조건과 재현 방법

원본은 저장소의 `samples/2025 행정업무운영 편람(최종).hwpx`이다. 같은 저장소의 한컴 2024 인쇄본 `pdf/2025 행정업무운영 편람(최종)-hwpx-kopub-2024.pdf`에 맞춰 2024 호환 모드와 Print 프로필을 적용했다. 입력·기준 PDF·보호 기준의 SHA-256은 코드의 고정값과 대조했다. [검사 환경](environment.json)과 각 결과의 `conditions.json`에서 비교 모듈·글꼴·PDFium 버전과 해시를 확인할 수 있다.

- [측정 스크립트](measure.py)는 저장소의 `visual_sweep.render_target`으로 문서 전체를 한 번에 출력하고 `visual_sweep_handbook.compare`로 383쪽을 판정한다. 빠진 쪽과 중복, 제외 영역, 결과와 인쇄본의 쪽수 불일치를 허용하지 않는다. 별도로 각 페이지의 두 PNG 해시와 내보낸 렌더 트리 383건을 확인한다.
- 판정값은 96dpi, 반경 2px의 내용 실루엣 일치율이다. 공식 `mydocs/pr/assets/visual-protected-baseline/final.tsv`와 동일한 두 자리 표시값을 쪽별로 비교했다. `pages.tsv`에는 원시 점수, 미일치 화소 수와 쪽별 PNG 해시를 함께 기록했다. 실루엣 점수가 100.00%로 표시되어도 모든 RGB 화소가 같다는 뜻은 아니다.
- Native는 설치된 글꼴과 저장소의 고정 공개 공급 경로를 사용한다. 지원 웹글꼴 공급 내역은 각 `gate.json`을 참고한다. WASM은 해당 리비전의 CI 패키지를 사용하며 압축 파일과 실제 소비한 `rhwp.js`, `rhwp_bg.wasm`을 별도로 대조했다.

각 커밋의 깨끗한 작업 트리 루트에서 실행한다. 저장소의 Visual Sweep용 Python 패키지와 웹 의존성, Chromium 실행 파일을 준비한다. WASM은 `VISUAL_SWEEP_CHROME`에 Chromium 경로를 지정한다. 별도 빌드 경로를 쓸 때는 해당 바이너리의 경로로 `--rhwp-bin`을 바꾼다. 마지막 줄은 WASM 측정에만 필요하며 `pkg`는 해당 커밋의 CI 패키지 경로다.

```sh
# CLI 분리 전에는 패키지 이름으로 rhwp를 사용한다.
export CARGO_INCREMENTAL=0 CARGO_PROFILE_DEV_DEBUG=0
cargo +1.93.1 build --locked -p rhwp-cli --no-default-features --features wasm-api,native-skia,native-webfont-download --bin rhwp
python3 measure.py --rhwp-bin target/debug/rhwp
python3 measure.py --rhwp-bin target/debug/rhwp --wasm-pkg pkg
```

측정 결과는 `output/pr-review/handbook-<커밋 앞 11자리>/<렌더러>/`에 저장된다. 편람 대조는 기존 문서의 회귀를 확인한다. 다른 문서의 편집 후 출력이나 구형 수식의 정확성은 해당 입력과 일치하는 인쇄본으로 따로 판단한다.

#10953의 Native 실행 파일은 해당 커밋과 `src` 트리가 같은 빌드에서 확보했다. 컴파일 때 적용한 소스 변경분과 실행 파일의 SHA-256을 확인했다. 실행 파일 해시는 각 판정 파일에, 쪽별 PNG 해시는 각 `pages.tsv`에 기록했다.

프로세스가 종료되어 출력이 중단됐을 때는 기존 설정과 입력 해시를 확인한 다음 전체 문서를 다시 출력했다. 점수는 내보내기를 완료한 실행에서만 집계했다. 보호 기준보다 낮은 쪽이 있으면 모든 쪽의 대조를 마친 뒤에도 측정 명령은 종료 코드 1과 `re_review_required`를 반환한다.

표에는 각 검사를 실제로 수행한 커밋을 적었다. #10958은 `1ad1638ceae`의 편람 원본을 대조했다. 재열기 후속 변경은 이 결과의 검증 범위에 포함되지 않는다.

#10922의 `bf03b349543`과 #10962의 `f7055a9cc36`도 측정 커밋과 비교했다. [파일별 차이](test-changes.json)는 해당 리비전까지 `tests/cases/`의 회귀 검사에 한정된다.

[화소 위치 계산 스크립트](pixels.py)는 측정 때 쓴 PNG의 해시와 미일치 화소 수를 확인하고 같은 2px 허용 반경을 적용한다. `manifest`는 해당 출력 디렉터리의 `silhouette_manifest.json`이다. 글자 상자와 이미지 상자 좌표는 PDF 좌표를 96dpi 이미지의 왼쪽 위를 원점으로 바꾼 값이다. 이미지 경계가 중첩되면 해당 화소를 포함하는 면적이 가장 작은 이미지를 표시한다.

```sh
python3 pixels.py "$manifest" 130 --image-bounds > diagram.tsv
python3 pixels.py "$manifest" 14 22 168 169 272 368 > offsets.tsv
```

두 번째 명령은 WASM의 여섯 쪽에 적용한다.

### 측정에 사용한 WASM 패키지

- #10962 구형 수식 보정 전 [CI 52214907250](https://github.com/seo-rii/rhwp/actions/runs/52214907250) · [패키지 해시](10962-wasm/artifact.json)
- #10962 구형 수식 보정 후 [CI 52233009838](https://github.com/seo-rii/rhwp/actions/runs/52233009838) · [패키지 해시](10962-hft-wasm/artifact.json)

첫 WASM 실행이 142쪽에서 중단되어 같은 패키지와 단일 작업자로 문서 전체를 다시 내보냈다. 재실행은 브라우저 통신 제한 시간을 30분으로 설정했다. 중단 전 생성된 142쪽의 PNG 해시가 재실행과 일치하는지 확인했다. 쪽별 점수와 판정은 전쪽 실행 결과에서 얻었다.
