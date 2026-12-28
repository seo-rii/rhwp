# #8701 WinUI 타일 소비 2단계 · 선택 서식

## 기존 동작

제품 소스 `45975da92678`의 [서식 표시](../../apps/WinUI/DocumentEditor.FormattingState.cs)는
유휴 상태에서 첫 선택이 바뀌어도 `Task.Delay`에 120ms를 요청했다. 별도 .NET 10
검사에서 원래 선택 갱신·조회 메서드의 지연 호출을 직접 해제하는 대기로 대체했다.
안정된 선택 한 건에서 요청 지연은 120ms, 대기 해제 전 조회는 0회, 해제 후 조회는
1회였다. 이는 코드가 요청한 지연이며 Windows에서 측정한 응답 시간은 아니다.

## 변경과 확인

[예약 로직](../../apps/WinUI/SelectionFormattingSchedule.cs)은 유휴 선택의 첫 요청을
낮은 우선순위의 UI 큐로 보낸다. 이미 대기 중인 콜백이 있으면 마지막 선택만
조회한다. 선택이 바뀌거나 조회를 시작한 뒤 120ms 안에 또 바뀌면 마지막 변경
시각에서 120ms가 될 때까지 남은 시간만 기다린다. 조회 직전과 결과 반영 직전에
취소 여부, 편집·조합·드래그 상태, 문서 리비전, 글꼴 세대, 텍스트 위치와 선택한
셀 블록이 유효한지 확인한다.

기준 커밋을 별도로 풀고 이 단계의 변경만 복사해 Linux x86-64에서
.NET SDK 10.0.404 Release 빌드를 실행했다. 경고와 오류는 각각 0건이었다.
`L`은 별도 검사 폴더다.

```sh
mkdir -p "$L/nuget10"
dotnet build apps/WinUI.Smoke/Rhwp.WinUI.Smoke.csproj --artifacts-path "$L/outputs" \
  --configuration Release --disable-build-servers -p:NuGetAudit=false -p:RestoreSources="$L/nuget10"
out="$L/outputs/bin/Rhwp.WinUI.Smoke/release/Rhwp.WinUI.Smoke.dll"
dotnet "$out" --selection-formatting-contract-only
```

- [회귀 검사](../../apps/WinUI.Smoke/SelectionFormattingScheduleSmoke.cs)는 시각을
  직접 전달한다. 첫 유휴 요청의 지연은 0ms였고, 한 UI 차례 전의 선택 변경
  20건은 콜백 한 건으로 합쳐졌다. 25ms 간격으로 31회 바꿀 때 즉시 조회는
  0회였다. 콜백 등록 실패와 재시도, 이미 지난 대기 시한도 검사했다.
- 메서드 본문에 모의 UI 큐와 응답을 연결한 별도 검사에서 첫 큐 처리 시
  조회 1회, 연속 변경 후 마지막 대기 해제 시 추가 조회 1회였다. 취소된
  이전 결과는 표시되지 않았다. 조합·입력·드래그를 각각 조회 전과 응답 전에
  시작한 경우 및 선택 해제도 확인했다.
- 같은 빌드에서 시작 순서, 인쇄 픽셀 및 메모리 압박 검사가 통과했다.
  Windows 실기기의 XAML 갱신 시간과 입력 지연은 미측정이다.
- 전체 앱 C# 소스 검사에서 이전 지연 상수를 참조하는 표 도구 모음이
  확인되어, 셀 구조 메타데이터의 기존 120ms 대기만 해당 경로에 남겼다.
