# #10350 정적 그림의 인쇄 및 화면 비교

검증 대상은 [e759875cbac55a5851e6b7ae91244a4818892b26](https://github.com/seo-rii/rhwp/commit/e759875cbac55a5851e6b7ae91244a4818892b26)다.
이 디렉터리는 검증 후 생성한 원본 TSV와 대표 이미지로만 구성했다.
인쇄 입력 세 개와 한컴 Print PDF는 검증 커밋에 포함되어 있다.

| 문서와 한컴 PDF | 쪽 | Native TSV | fresh WASM TSV |
| --- | ---: | --- | --- |
| [SVG](https://raw.githubusercontent.com/seo-rii/rhwp/e759875cbac55a5851e6b7ae91244a4818892b26/samples/issue3460/svg_picture_repro.hwpx) · [2024](https://raw.githubusercontent.com/seo-rii/rhwp/e759875cbac55a5851e6b7ae91244a4818892b26/pdf/issue3460/svg_picture_repro-hwpx-2024.pdf) | 1–3 | [원본](native/svg.tsv) | [원본](wasm/svg.tsv) |
| [WMF](https://raw.githubusercontent.com/seo-rii/rhwp/e759875cbac55a5851e6b7ae91244a4818892b26/samples/issue6469/wmf_fill_shapes.hwpx) · [2020](https://raw.githubusercontent.com/seo-rii/rhwp/e759875cbac55a5851e6b7ae91244a4818892b26/pdf/issue6469/wmf_fill_shapes-2020.pdf) | 1–15 | [원본](native/wmf.tsv) | [원본](wasm/wmf.tsv) |
| [OLE](https://raw.githubusercontent.com/seo-rii/rhwp/e759875cbac55a5851e6b7ae91244a4818892b26/samples/issue5637/2817919_emfplus_ole_preview.hwpx) · [2020](https://raw.githubusercontent.com/seo-rii/rhwp/e759875cbac55a5851e6b7ae91244a4818892b26/pdf/pr7267/2817919_emfplus_ole_preview-2020.pdf) | 1 | [원본](native/ole.tsv) | [원본](wasm/ole.tsv) |

## 인쇄 비교

고정한 CLI와 WASM 패키지로 `scripts/visual_sweep.py`를 실행했다. 각 쪽의
한컴 PDF와 렌더 결과를 96dpi로 대조했다. 아래는 `silhouette_raw_match_percent`다.
`tolerant_content_match_percent`나 경계 조정 점수를 대신 사용하지 않았다.
두 경로 각각 19쪽 중 WMF 4쪽만 기준판과 픽셀이 달랐다.

| WMF 쪽 | Native 전후(%) | fresh WASM 전후(%) | 변경 원인 |
| --- | --- | --- | --- |
| 1 | 96.35 → 99.95 | 96.41 → 99.82 | 양축을 넘는 인쇄 그림의 잘림 |
| 2 | 87.46 → 99.96 | 87.12 → 99.96 | WMF의 회색 마스크 |
| 3 | 93.44 → 99.97 | 93.47 → 99.98 | WMF의 회색 마스크 |
| 12 | 97.55 → 98.91 | 97.75 → 99.31 | 그림 하단의 잘림 |

WMF 6·8–11·13–15쪽, OLE 1쪽은 98% 미만이다. 이 쪽들은 기준판과
렌더 픽셀이 동일하다. 휴먼명조·한컴바탕·Arial Unicode MS의 대체와 글자 위치
차이, 글자 밖에 남은 불일치 픽셀을 [3단계 기록](https://github.com/seo-rii/rhwp/blob/e759875cbac55a5851e6b7ae91244a4818892b26/mydocs/working/task_m100_10350_stage3.md)에서
구분했다. WMF 8쪽은 특히 뒷부분 글자 간격 차이가 크다. OLE의 미리보기와
윤곽은 유지됐고 표 안의 영문 글자 위치에 차이가 남는다. 모든 쪽의 원점수는
90% 이상이며 90% 미만에 적용하는 글꼴 예외를 사용하지 않았다.

| 판독 위치 | Native | fresh WASM |
| --- | --- | --- |
| SVG 1쪽 | [비교](native/svg/review_001.png) · [겹침](native/svg/overlay_001.png) | [비교](wasm/svg/review_001.png) · [겹침](wasm/svg/overlay_001.png) |
| WMF 2쪽 | [비교](native/wmf/review_002.png) · [겹침](native/wmf/overlay_002.png) | [비교](wasm/wmf/review_002.png) · [겹침](wasm/wmf/overlay_002.png) |
| WMF 8쪽 | [비교](native/wmf/review_008.png) · [겹침](native/wmf/overlay_008.png) | [비교](wasm/wmf/review_008.png) · [겹침](wasm/wmf/overlay_008.png) |
| WMF 12쪽 | [비교](native/wmf/review_012.png) · [겹침](native/wmf/overlay_012.png) | [비교](wasm/wmf/review_012.png) · [겹침](wasm/wmf/overlay_012.png) |
| OLE 1쪽 | [비교](native/ole/review_001.png) · [겹침](native/ole/overlay_001.png) | [비교](wasm/ole/review_001.png) · [겹침](wasm/ole/overlay_001.png) |

## 화면 비교

[19쪽 화면 해시](wasm-screen.tsv)는 Node 24.22.1에서 HWPX를 열어 쪽마다
`getPageLayerTreeWithProfile(page, "screen", false, false)`와
`renderPageSvgWithProfile(page, "screen")`의 UTF-8 바이트를 SHA-256으로
계산한 것이다. 입력의 1쪽은 API의 0쪽이다. 두 실행의 TSV가 동일했다.
브라우저에서 GPU 합성이 끝난 화면의 픽셀이나 고배율 SVG 재생과는 별개다.

| 항목 | SHA 또는 SHA-256 |
| --- | --- |
| 기준 devel | `39e7ec4f1ec7d7fc591b7f1cd3bc10ffb152b0db` |
| 기준 WASM | `af2d47505485276691075511f1a7cfd3f3f84fd333a540c6a69a0ee65072e683` |
| 제출 WASM | `752edc61b332a4e6987d5ccdeac43791a885de2ef0b4f128231dfd2df2e2e9fd` |
| 제출 CLI | `0bd638be508e8fe17e043547bbd7ade57f22ad96f3d81b76840435c9040781c0` |
| 화면 TSV | `7906646299eb886ff5aec8c3fecc6fa1e6de8684a13989c0bcb6e38948aa40e4` |

### 인쇄 재현

`CLI`는 고정한 Native Skia 바이너리, `PKG`는 새 WASM 패키지, `OUT`은
검증 출력 경로다. 각 명령은 종료 코드 0이었다. 대표 이미지는 같은 실행의
PNG를 저장소의 `make_compares`, `make_overlay_page`, `make_review_panels`로
조립했다. 픽셀 차이의 RGB 허용값은 기본값 32다.

```bash
for mode in native wasm; do
  flags=()
  if [ "$mode" = wasm ]; then flags+=(--wasm-pkg "$PKG"); fi
  python3 -B scripts/visual_sweep.py --silhouette-only --rasterizer png --rhwp-bin "$CLI" \
    --dpi 96 --compat 2024 --page-workers 1 "${flags[@]}" --out "$OUT/$mode-2024" \
    --file-target svg samples/issue3460/svg_picture_repro.hwpx pdf/issue3460/svg_picture_repro-hwpx-2024.pdf
  python3 -B scripts/visual_sweep.py --silhouette-only --rasterizer png --rhwp-bin "$CLI" \
    --dpi 96 --compat 2022 --page-workers 1 "${flags[@]}" --out "$OUT/$mode-2022" \
    --file-target wmf samples/issue6469/wmf_fill_shapes.hwpx pdf/issue6469/wmf_fill_shapes-2020.pdf \
    --file-target ole samples/issue5637/2817919_emfplus_ole_preview.hwpx pdf/pr7267/2817919_emfplus_ole_preview-2020.pdf
done
```
