# #10357 화면 및 인쇄 자료

검사한 커밋 `70448b3204df4a81154a4148799c620500008672`. Linux x86-64, Rust 1.93.1, Node 24, Chromium. 한컴 2024 해치 두 입력은 2024 호환, 한컴 2020 수식과 그라데이션 일곱 입력은 2022 호환으로 렌더했다. 96dpi에서 색상 경계 조정 전 2px 내용 실루엣을 비교했다. 원뿔형 두 입력은 각각 6쪽, 나머지 일곱 입력은 각 1쪽이다. 경로마다 19쪽을 검사했다. 표는 각 입력의 최저 일치율과 해당 쪽을 보여 준다.

| 문서 | Native | fresh WASM |
| --- | --- | --- |
| [hatch](https://github.com/seo-rii/rhwp/blob/70448b3204df4a81154a4148799c620500008672/samples/issue8978/fill-patterns-0-6.hwp) · [Print](https://github.com/seo-rii/rhwp/blob/70448b3204df4a81154a4148799c620500008672/pdf/issue8978/hancom-print/fill-patterns-0-6-2024.pdf) | [100.00%](native/hatch.tsv) · [1쪽 비교](native/hatch/review_001.png) · [겹침](native/hatch/overlay_001.png) | [100.00%](wasm/hatch.tsv) · [1쪽 비교](wasm/hatch/review_001.png) · [겹침](wasm/hatch/overlay_001.png) |
| [hatch-x](https://github.com/seo-rii/rhwp/blob/70448b3204df4a81154a4148799c620500008672/samples/issue8978/fill-patterns-0-6.hancom2024.hwpx) · [Print](https://github.com/seo-rii/rhwp/blob/70448b3204df4a81154a4148799c620500008672/pdf/issue8978/hancom-print/fill-patterns-0-6.hancom2024-2024.pdf) | [100.00%](native/hatch-x.tsv) · [1쪽 비교](native/hatch-x/review_001.png) · [겹침](native/hatch-x/overlay_001.png) | [100.00%](wasm/hatch-x.tsv) · [1쪽 비교](wasm/hatch-x/review_001.png) · [겹침](wasm/hatch-x/overlay_001.png) |
| [angle0](https://github.com/seo-rii/rhwp/blob/70448b3204df4a81154a4148799c620500008672/tests/fixtures/gradient/conical-center-contract.hwpx) · [Print](https://github.com/seo-rii/rhwp/blob/70448b3204df4a81154a4148799c620500008672/pdf/issue536/conical-center-contract-2020.pdf) | [99.98%](native/angle0.tsv) · [3쪽 비교](native/angle0/review_003.png) · [겹침](native/angle0/overlay_003.png) | [99.98%](wasm/angle0.tsv) · [3쪽 비교](wasm/angle0/review_003.png) · [겹침](wasm/angle0/overlay_003.png) |
| [angle90](https://github.com/seo-rii/rhwp/blob/70448b3204df4a81154a4148799c620500008672/tests/fixtures/gradient/conical-center-angle90-diagnostic.hwpx) · [Print](https://github.com/seo-rii/rhwp/blob/70448b3204df4a81154a4148799c620500008672/pdf/issue536/conical-center-angle90-diagnostic-2020.pdf) | [99.95%](native/angle90.tsv) · [5쪽 비교](native/angle90/review_005.png) · [겹침](native/angle90/overlay_005.png) | [99.95%](wasm/angle90.tsv) · [5쪽 비교](wasm/angle90/review_005.png) · [겹침](wasm/angle90/overlay_005.png) |
| [dyad](https://github.com/seo-rii/rhwp/blob/70448b3204df4a81154a4148799c620500008672/samples/issue7593/repro-dyad-min-no-script.hwpx) · [Print](https://github.com/seo-rii/rhwp/blob/70448b3204df4a81154a4148799c620500008672/pdf/issue7593/repro-dyad-min-no-script-hwpx-2020.pdf) | [98.80%](native/dyad.tsv) · [1쪽 비교](native/dyad/review_001.png) · [겹침](native/dyad/overlay_001.png) | [99.24%](wasm/dyad.tsv) · [1쪽 비교](wasm/dyad/review_001.png) · [겹침](wasm/dyad/overlay_001.png) |
| [check](https://github.com/seo-rii/rhwp/blob/70448b3204df4a81154a4148799c620500008672/tests/fixtures/issue10357/check.hwpx) · [Print](https://github.com/seo-rii/rhwp/blob/70448b3204df4a81154a4148799c620500008672/tests/fixtures/issue10357/check-hwpx-2020.pdf) | [100.00%](native/check.tsv) · [1쪽 비교](native/check/review_001.png) · [겹침](native/check/overlay_001.png) | [100.00%](wasm/check.tsv) · [1쪽 비교](wasm/check/review_001.png) · [겹침](wasm/check/overlay_001.png) |
| [acute](https://github.com/seo-rii/rhwp/blob/70448b3204df4a81154a4148799c620500008672/tests/fixtures/issue10357/acute.hwpx) · [Print](https://github.com/seo-rii/rhwp/blob/70448b3204df4a81154a4148799c620500008672/tests/fixtures/issue10357/acute-hwpx-2020.pdf) | [100.00%](native/acute.tsv) · [1쪽 비교](native/acute/review_001.png) · [겹침](native/acute/overlay_001.png) | [100.00%](wasm/acute.tsv) · [1쪽 비교](wasm/acute/review_001.png) · [겹침](wasm/acute/overlay_001.png) |
| [grave](https://github.com/seo-rii/rhwp/blob/70448b3204df4a81154a4148799c620500008672/tests/fixtures/issue10357/grave.hwpx) · [Print](https://github.com/seo-rii/rhwp/blob/70448b3204df4a81154a4148799c620500008672/tests/fixtures/issue10357/grave-hwpx-2020.pdf) | [100.00%](native/grave.tsv) · [1쪽 비교](native/grave/review_001.png) · [겹침](native/grave/overlay_001.png) | [100.00%](wasm/grave.tsv) · [1쪽 비교](wasm/grave/review_001.png) · [겹침](wasm/grave/overlay_001.png) |
| [arch](https://github.com/seo-rii/rhwp/blob/70448b3204df4a81154a4148799c620500008672/tests/fixtures/issue10357/arch.hwpx) · [Print](https://github.com/seo-rii/rhwp/blob/70448b3204df4a81154a4148799c620500008672/tests/fixtures/issue10357/arch-hwpx-2020.pdf) | [99.98%](native/arch.tsv) · [1쪽 비교](native/arch/review_001.png) · [겹침](native/arch/overlay_001.png) | [99.98%](wasm/arch.tsv) · [1쪽 비교](wasm/arch/review_001.png) · [겹침](wasm/arch/overlay_001.png) |

입력과 기준 PDF, 렌더 PNG 및 비교 이미지의 해시는 [목록](manifest.tsv)에 있다. [빌드 자료](artifacts.json)에 실행 파일과 새 WASM의 해시를 기록했다. 전쪽 TSV는 비교에 사용한 PNG 두 디렉터리를 다시 읽어 만들었다.

저장소 루트에서 PR의 빌드 명령을 실행하고 `bin`에 Native CLI 경로, `pkg`에 새 web 패키지 디렉터리를 지정한다. WASM의 build.json은 해당 빌드의 `RHWP_WASM_BUILD_MANIFEST`로 지정한다.

```bash
for mode in native wasm; do
  args=()
  if [ "$mode" = wasm ]; then args=(--wasm-pkg "$pkg"); fi
  python3 -B scripts/visual_sweep.py --rasterizer png --dpi 96 --compat 2024 --page-workers 1 --rhwp-bin "$bin" "${args[@]}" --file-target hatch samples/issue8978/fill-patterns-0-6.hwp pdf/issue8978/hancom-print/fill-patterns-0-6-2024.pdf --out "output/$mode-2024"
  d="output/$mode-2024/hatch"
  python3 -B scripts/visual_sweep.py --silhouette-only --png-pair "$d/rhwp_png" "$d/pdf_png" --key hatch --dpi 96 --page-workers 1 --out "$d/evidence"
  python3 -B scripts/visual_sweep.py --rasterizer png --dpi 96 --compat 2024 --page-workers 1 --rhwp-bin "$bin" "${args[@]}" --file-target hatch-x samples/issue8978/fill-patterns-0-6.hancom2024.hwpx pdf/issue8978/hancom-print/fill-patterns-0-6.hancom2024-2024.pdf --out "output/$mode-2024"
  d="output/$mode-2024/hatch-x"
  python3 -B scripts/visual_sweep.py --silhouette-only --png-pair "$d/rhwp_png" "$d/pdf_png" --key hatch-x --dpi 96 --page-workers 1 --out "$d/evidence"
  python3 -B scripts/visual_sweep.py --rasterizer png --dpi 96 --compat 2022 --page-workers 1 --rhwp-bin "$bin" "${args[@]}" --file-target angle0 tests/fixtures/gradient/conical-center-contract.hwpx pdf/issue536/conical-center-contract-2020.pdf --out "output/$mode-2022"
  d="output/$mode-2022/angle0"
  python3 -B scripts/visual_sweep.py --silhouette-only --png-pair "$d/rhwp_png" "$d/pdf_png" --key angle0 --dpi 96 --page-workers 1 --out "$d/evidence"
  python3 -B scripts/visual_sweep.py --rasterizer png --dpi 96 --compat 2022 --page-workers 1 --rhwp-bin "$bin" "${args[@]}" --file-target angle90 tests/fixtures/gradient/conical-center-angle90-diagnostic.hwpx pdf/issue536/conical-center-angle90-diagnostic-2020.pdf --out "output/$mode-2022"
  d="output/$mode-2022/angle90"
  python3 -B scripts/visual_sweep.py --silhouette-only --png-pair "$d/rhwp_png" "$d/pdf_png" --key angle90 --dpi 96 --page-workers 1 --out "$d/evidence"
  python3 -B scripts/visual_sweep.py --rasterizer png --dpi 96 --compat 2022 --page-workers 1 --rhwp-bin "$bin" "${args[@]}" --file-target dyad samples/issue7593/repro-dyad-min-no-script.hwpx pdf/issue7593/repro-dyad-min-no-script-hwpx-2020.pdf --out "output/$mode-2022"
  d="output/$mode-2022/dyad"
  python3 -B scripts/visual_sweep.py --silhouette-only --png-pair "$d/rhwp_png" "$d/pdf_png" --key dyad --dpi 96 --page-workers 1 --out "$d/evidence"
  python3 -B scripts/visual_sweep.py --rasterizer png --dpi 96 --compat 2022 --page-workers 1 --rhwp-bin "$bin" "${args[@]}" --file-target check tests/fixtures/issue10357/check.hwpx tests/fixtures/issue10357/check-hwpx-2020.pdf --out "output/$mode-2022"
  d="output/$mode-2022/check"
  python3 -B scripts/visual_sweep.py --silhouette-only --png-pair "$d/rhwp_png" "$d/pdf_png" --key check --dpi 96 --page-workers 1 --out "$d/evidence"
  python3 -B scripts/visual_sweep.py --rasterizer png --dpi 96 --compat 2022 --page-workers 1 --rhwp-bin "$bin" "${args[@]}" --file-target acute tests/fixtures/issue10357/acute.hwpx tests/fixtures/issue10357/acute-hwpx-2020.pdf --out "output/$mode-2022"
  d="output/$mode-2022/acute"
  python3 -B scripts/visual_sweep.py --silhouette-only --png-pair "$d/rhwp_png" "$d/pdf_png" --key acute --dpi 96 --page-workers 1 --out "$d/evidence"
  python3 -B scripts/visual_sweep.py --rasterizer png --dpi 96 --compat 2022 --page-workers 1 --rhwp-bin "$bin" "${args[@]}" --file-target grave tests/fixtures/issue10357/grave.hwpx tests/fixtures/issue10357/grave-hwpx-2020.pdf --out "output/$mode-2022"
  d="output/$mode-2022/grave"
  python3 -B scripts/visual_sweep.py --silhouette-only --png-pair "$d/rhwp_png" "$d/pdf_png" --key grave --dpi 96 --page-workers 1 --out "$d/evidence"
  python3 -B scripts/visual_sweep.py --rasterizer png --dpi 96 --compat 2022 --page-workers 1 --rhwp-bin "$bin" "${args[@]}" --file-target arch tests/fixtures/issue10357/arch.hwpx tests/fixtures/issue10357/arch-hwpx-2020.pdf --out "output/$mode-2022"
  d="output/$mode-2022/arch"
  python3 -B scripts/visual_sweep.py --silhouette-only --png-pair "$d/rhwp_png" "$d/pdf_png" --key arch --dpi 96 --page-workers 1 --out "$d/evidence"
done
node scripts/check-canvas-accents.mjs "$pkg" output/accents
```
