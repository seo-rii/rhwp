# #8701 WinUI 타일 소비 4단계 · 제품 소스 확인

[앱 소스](https://github.com/seo-rii/rhwp/commit/c93f45fc97a3cc867e122ec51ba48449de0dc337)로
앱과 회귀 검사의 입력 해시를 갱신한다. 코어는 제품의 기존 커밋을 유지한다.
저장소 최상위에서 다음과 같이 확인한다. `L`은 비어 있는 출력 경로다.

```sh
python3 -B workbench-tools/product-sources.py verify --revision HEAD
git diff --check a20cc0b076b8d99fdbb13660260e5c8356b2b933...HEAD
cargo rustc --locked --offline --lib -p rhwp-native-ffi --features native-skia --crate-type cdylib
export LD_LIBRARY_PATH="$CARGO_TARGET_DIR/debug"
export RHWP_FONT_PATH="$PWD/ttfs/opensource" RHWP_WEBFONT_OFFLINE=1
mkdir -p "$L/nuget10"
dotnet build apps/WinUI.Smoke/Rhwp.WinUI.Smoke.csproj --artifacts-path "$L/verify-dotout" \
  --configuration Release -p:NuGetAudit=false -p:RestoreSources="$L/nuget10" --disable-build-servers
app="$L/verify-dotout/bin/Rhwp.WinUI.Smoke/release/Rhwp.WinUI.Smoke.dll"
for check in d3d-tile pinch-zoom selection-formatting memory-pressure print-pixels \
    startup-capability document-backup document-recovery presentation-metrics; do
  dotnet "$app" --"$check"-contract-only || exit 1
done
```

Linux x86-64에서 제품 #95와 같은 코어를 사용했다. 기존 빌드 산출물
`librhwp_native_ffi.so`의 SHA-256은
`f39e650b974071fb489a5082710f79b342c908c68a1a0799958a5210b2476147`다.
개발 검사에서 .NET SDK 10.0.404 Release 경고와 오류가 각각 0건이며
아홉 명령의 종료 코드는 모두 0이었다. C# 참조 검사와 모의 시험의 범위는
[3단계](task_m100_8701_viewport_stage3.md)에 적었다. 제출 커밋의 별도
체크아웃에서도 입력 해시와 검사를 대조한다.
