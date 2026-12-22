# #8701 제품 앱 수명주기 1단계 — WinUI 인쇄용 픽셀 합성

## 분석

기준 커밋은 `fe922761249`다. [구현 계획](../plans/task_m100_8701_lifecycle_impl.md)의
첫 단계에서 [변환 코드](../../apps/WinUI/NativeWorkerDispatcher.cs)와
[인쇄 코드](../../apps/WinUI/WindowsPrintJob.cs)의 호출 순서를 대조했다.

- `Render`는 네이티브 버퍼의 RGBA 형식과 행 간격을 검사하고 픽셀을 복사한 뒤
  `ToBgra`로 모든 픽셀의 빨강·파랑 순서를 바꾼다.
- `Print` → `RenderPageAsync` → `SpoolPage`는 같은 배열을 다시 처음부터 끝까지 읽어
  알파를 사용하지 않는 GDI의 `BI_RGB`에 맞게 흰 종이를 합성한다.
  불투명 픽셀도 두 번째 순회에서 알파 값을 읽는다.
- [미리보기](../../apps/WinUI/PrintPreviewDialog.cs)는 같은 `RenderPageAsync`를 호출하지만
  알파를 보존한 상태로 `WriteableBitmap`에 복사한다. 프린터를 선택해 용지 정보가 있는
  미리보기와 실제 스풀 전송을 구분해야 한다.

실제 전송 경로에서 색 순서를 바꿀 때 흰 종이를 함께 합성한다. 기존 두 단계와 같은
바이트가 나오는지, 행 패딩이나 여분의 배열 영역을 픽셀로 처리하지 않는지 확인한다.

## 구현

`Print`에서만 `whitePaper: true`를 전달한다. `ToPrintBgra`는 미리 알파를 곱한 RGBA에서
채널 순서를 BGRA로 바꾸며 각 채널에 `255 - A`를 더한다. 색 채널이 알파를 넘지
않으므로 결과는 255 이하이고, 알파는 정확히 255가 된다. SIMD는 네 픽셀씩 처리하고
행 끝과 SIMD 미지원 환경은 한 픽셀씩 처리한다. 행이 연속이면 기존 배열에서 변환하고
패딩이 있으면 각 행의 유효한 픽셀만 출력 배열에 쓴다. `SpoolPage`는 이 배열을
그대로 `StretchDIBits`에 전달한다.

이에 따라 관리 메모리에 복사한 뒤의 픽셀 변환은 쪽당 두 번에서 한 번의 순회로 줄었다.
네이티브 버퍼 복사와 GDI 전송은 그대로 유지했다. 화면과 미리보기에는 기존 변환을 사용한다.

## 검증

2026-12-15에 Linux x86-64와 .NET SDK 10.0.404에서 이 단계의 변경 소스로 확인했다.
[검증 프로젝트](../../apps/WinUI.Smoke/Rhwp.WinUI.Smoke.csproj)에 실제 인쇄 코드를 연결했다.
`L`은 이 검사 전용 출력 폴더이고, `dotnet`은 해당 SDK를 가리킨다.

```sh
mkdir -p "$L/nuget10"
dotnet build apps/WinUI.Smoke/Rhwp.WinUI.Smoke.csproj --artifacts-path "$L/outputs" \
  --configuration Release -p:NuGetAudit=false -p:RestoreSources="$L/nuget10" --disable-build-servers
out="$L/outputs/bin/Rhwp.WinUI.Smoke/release/Rhwp.WinUI.Smoke.dll"
dotnet "$out" --print-pixels-contract-only
DOTNET_EnableHWIntrinsic=0 dotnet "$out" --print-pixels-contract-only
```

- Release 빌드가 경고 0건, 오류 0건으로 통과했다.
- [픽셀 검사](../../apps/WinUI.Smoke/PrintPixelsSmoke.cs)는 폭 9종과 행 패딩 3종의 27개 조합을 사용했다.
  각 열에 알파 0부터 255까지를 적용했다. 기존 미리보기의 채널 순서와 알파를 원본과 비교하고
  기존 인쇄 합성식을 적용한 배열과 새 인쇄 경로의 결과를 바이트 단위로 대조했다.
- SIMD 활성·비활성 각각 1,993,728픽셀이 일치했다. 패딩 없는 입력의 배열 재사용과
  유효 영역 뒤 19바이트 보존도 확인했다. 시간 임계값을 두지 않았다.
- Windows XAML 화면, 실제 프린터 출력과 인쇄 소요 시간은 미측정이다.
