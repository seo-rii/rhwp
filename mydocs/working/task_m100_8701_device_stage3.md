# #8701 3단계 · 제품 소스 고정

제품 기준의 core와 릴리스 설정은 그대로 둔다. 앱 코드를 담은 직전 커밋을
`product-sources.py generate`의 app으로 지정하고, 같은 리비전으로 verify를
실행했다. 이전 값과 비교해 app과 appTree 및 inputs만 달라졌다. 하위 입력에서
달라진 것은 WinUI, WinUI.Smoke, AppKit 세 디렉터리다. 1단계 합성 검사에 썼던
코드 및 프로젝트 8개 파일의 SHA-256도 재확인했다.

최종 리비전은 독립 체크아웃을 사용해 제품 소스 고정과 .NET 10 빌드,
계측 스모크를 재검사한다. 최종 SHA와 실행 결과는 PR에서 함께 식별한다.
