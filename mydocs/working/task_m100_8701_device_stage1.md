# #8701 1단계 · 화면에 낼 타일을 게시하는 시간

직접 입력 대기열에 넣은 시각부터 화면에 보이는 캐럿 타일을 게시한 시각까지
측정한다. 화면이 바뀌지 않으면 표본을 만들지 않는다. 조합 타일이 아직 게시되지
않은 채 같은 revision으로 확정되면 그 타일의 게시를 확정 표본에 포함한다.
줄이 바뀌어 새 캐럿 위치를 뒤늦게 알게 되더라도 처음 게시한 시각을 사용한다.
다른 입력과 창 정리 시에는 이전 측정을 폐기한다.

스크롤 중 XAML의 Rendering 콜백 간격을 측정한다. 끝 동작이나 창 비활성화 시
구독을 끊는다. 250ms 동안 스크롤 이벤트가 없어도 추적을 종료한다.
기본 설정에서는 계측기와 이벤트 공급자를 만들지 않는다.

Linux x86_64에서 .NET SDK 10.0.404로 다음 검사를 실행했다.

```sh
dotnet build apps/WinUI.Smoke/Rhwp.WinUI.Smoke.csproj -c Release
dotnet run --project apps/WinUI.Smoke -c Release --no-build -- --presentation-metrics-contract-only
```

빌드 경고와 오류는 0건이다. 실제 계산부에 합성 시각을 넣어 늦은 응답과 중복,
대기 중인 확정, 줄이 바뀐 캐럿, 다른 글꼴·배율·배치, 유휴·역행 시각을 검증했다.
EventListener에서 세 이벤트의 번호, 이름과 유일한 64비트 시간 필드를 확인했다.
Windows XAML 빌드와 실제 화면 측정은 이 테스트에 포함되지 않는다.
