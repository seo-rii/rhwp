# #8701 제품 앱 수명주기 4단계 · 제품 소스와 검증

## 범위

기준 [제품 #94](https://github.com/seo-rii/rhwp/pull/94)의
`dd435109c0389c575d1db31b37d086b222f8566f`에서 시작했다. 제품 코어는
`7da3fa0b4e5e46a1f8a1ad1cdc2a63aa1658d240`을 유지한다.
[제품 소스](../../workbench-tools/product-sources.json)의 앱 리비전은
이 문서를 포함한 커밋을 가리킨다. 소스 목록 자체는 그다음 커밋에서 변경한다.

## 재현 방법

Linux x86-64에서 제품 리비전 전용 체크아웃과 격리한 출력 경로를 사용한다.
아래에서 `L`은 작업 전용 임시 디렉터리다. .NET SDK는 10.0.404,
제품 코어는 Rust 1.93.1, skia-safe 0.157.0이다.

```bash
git diff --check dd435109c0389c575d1db31b37d086b222f8566f...HEAD
git diff --check
python3 -B workbench-tools/product-sources.py verify --revision "$(git rev-parse HEAD)"
CARGO_TARGET_DIR="$L/product" CARGO_BUILD_BUILD_DIR="$L/product" \
  cargo build --locked --offline -p rhwp-native-ffi --lib --features native-skia
mkdir -p "$L/nuget10"
dotnet build apps/WinUI.Smoke/Rhwp.WinUI.Smoke.csproj --configuration Release \
  --artifacts-path "$L/out" -p:NuGetAudit=false -p:RestoreSources="$L/nuget10" --disable-build-servers
app="$L/out/bin/Rhwp.WinUI.Smoke/release/Rhwp.WinUI.Smoke.dll"
export RHWP_WEBFONT_OFFLINE=1 RHWP_FONT_PATH="$PWD/ttfs/opensource"
export LD_LIBRARY_PATH="$L/product/debug"
for check in memory-pressure print-pixels startup-capability document-backup document-recovery presentation-metrics; do
  dotnet "$app" --"$check"-contract-only
done
DOTNET_EnableHWIntrinsic=0 dotnet "$app" --print-pixels-contract-only
```

[3단계](task_m100_8701_lifecycle_stage3.md)의 초기 U8 코어에서 저장 검사를
통과했지만 복구 검사가 `invalidArgument`로 실패했다. 읽기 전용 복구 명령이
없는 빌드였다. U8의 `1d880973bc1a9c188b52e9e6023354fa2aff37e1`에서
`exportRecoverySnapshot`을 추가하고 같은 앱으로 다시 검사했다.
해당 코어의 별도 체크아웃에서 다음 명령으로 빌드한다.

```bash
CARGO_TARGET_DIR="$L/background" CARGO_BUILD_BUILD_DIR="$L/background" \
  cargo rustc --locked --offline --lib -p rhwp-native-ffi --features native-skia --crate-type cdylib
```

제품 체크아웃에서 같은 앱 검증 프로그램을 실행한다.

```bash
export LD_LIBRARY_PATH="$L/background/debug"
for check in background-save memory-pressure document-backup document-recovery; do
  dotnet "$app" --"$check"-contract-only
done
```

두 코어를 하나의 프로세스에서 바꾸지 않는다. 파일 교체와 이전 버전,
저장 중 확정한 입력, 조합 중 취소, 저장 승인 후 복구 지점을 구분한다.
Windows XAML·실제 인쇄·GPU의 결과는 이 검사에서 판단할 수 없다.

## 확인한 결과

제품 코어의 여섯 검사, SIMD를 끈 인쇄 검사, 보완한 U8 코어의 네 검사가
모두 통과했다. 저장을 준비하는 동안에는 기존 복구 사본을 유지한다.
`OnRecoveryTick`은 `DocumentActionsAvailable`이 거짓일 때 650ms 뒤에
다시 시도하므로 112MiB 저장 예약과 128MiB 복구 예약을 동시에 요청하지 않는다.
복구 직렬화는 여전히 소유 스레드의 동기 요청이다.

| 라이브러리 | SHA-256 |
| --- | --- |
| 제품 코어 | `f39e650b974071fb489a5082710f79b342c908c68a1a0799958a5210b2476147` |
| U8 | `3938c9e1c3cc4f1cd6ad031f075f16d3d34d96e2db66b7288f20063ddc813cfa` |
