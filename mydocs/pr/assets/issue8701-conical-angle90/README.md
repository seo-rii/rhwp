# 한컴 Print 원뿔형 채우기 전쪽 대조

검증 제품 소스는 `ec0dd9424d7b3058813355258704345c3fd7c352`다. 실제 Native Skia
Print PNG와 Chromium에서 최적화 WASM이 생성한 Direct WebCanvas Print PNG를 각
원본의 실제 한컴 Print PDF와 96 DPI로 대조했다. PDF 자체를 저장소의
`pdfium_smooth_rgb_exact_dpi_v2` 경로로 래스터화했다. Chromium이
실제로 받은 WASM SHA-256과 후보 해시 일치를 확인했다.

| 범위 | Native Skia 전쪽 TSV | Fresh WASM WebCanvas 전쪽 TSV |
| --- | --- | --- |
| 90° 새 입력 | [6쪽 전부](angle90-native-silhouette.tsv), 최저 raw **99.95014%** | [6쪽 전부](angle90-fresh-wasm-silhouette.tsv), 최저 raw **99.95014%** |
| 0° 대조 입력 | [6쪽 전부](angle0-native-silhouette.tsv), 최저 raw **99.98205%** | [6쪽 전부](angle0-fresh-wasm-silhouette.tsv), 최저 raw **99.98207%** |

원본과 후보/기준 래스터 조건은 [출처 및 해시](provenance.json)에 있다. 제외 마스크는
없다. 표의 수치는 2픽셀 이웃만 허용한 raw 실루엣이며 RGB 경계 보정값이 아니다.
일반 TSV 파일은 정본 포맷에 따라 소수 둘째 자리로 표시하고, 출처의 쪽별 원래
값은 다섯 자리로 기록한다. 이 자료는 후보와 독립 Print의 비교이며 최신 devel의
별도 기준 TSV를 대신하지 않는다.

| 90° 대표 쪽 | Native Skia | Fresh WASM WebCanvas |
| --- | --- | --- |
| 1쪽, 중앙 채우기의 방향 | [나란히·겹침](angle90-native-review-001.png) · [겹침](angle90-native-overlay-001.png) | [나란히·겹침](angle90-fresh-wasm-review-001.png) · [겹침](angle90-fresh-wasm-overlay-001.png) |
| 6쪽, 윗변에 닿는 중심 | [나란히·겹침](angle90-native-review-006.png) · [겹침](angle90-native-overlay-006.png) | [나란히·겹침](angle90-fresh-wasm-review-006.png) · [겹침](angle90-fresh-wasm-overlay-006.png) |

나란히·겹침 그림의 왼쪽은 후보 RHWP, 가운데는 독립 한컴 Print, 오른쪽은 겹침이다.
공개 가능한 합성 fixture 두 개만 사용했다. 별도의 서울시 공개 실문서나 그 PDF는
이 자료에 포함하지 않았다.
