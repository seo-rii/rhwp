# #8701 데스크톱 미리 보기의 코어 동기화

포크 [#96](https://github.com/seo-rii/rhwp/pull/96)의 앱을 유지하면서
[업스트림 devel의 24b460ac686](https://github.com/edwardkim/rhwp/commit/24b460ac686e2a589c2578eca3c636b857eeba3b)까지 검토된 공용 엔진 변경을 반영한다.
WinUI가 이미 감지하는 `workerBackgroundSave`와 `workerClearCaches`를 실제 제품 라이브러리에서 검증한다.

- 새 쪽 크기 조회, 부분 조판, 백그라운드 저장·PDF, 검색과 화면 캐시를 기존 worker 명령에 추가한다.
- 중첩 표 및 인라인 개체 편집, 머리말·꼬리말과 워터마크, PDF 가져오기, 문서 복구, 작업 취소 계약을 보존한다.
- `apps/`와 Windows 셸 확장, 앱용 release 설정을 그대로 사용한다. Studio 배포와 CI 설정은 이 동기화 범위에서 제외한다.
- 변경 전후 입력을 Git 객체로 구별하고 제품 소스 고정 파일을 마지막에 다시 생성한다.

실제 IME 입력 지연, 화면 합성, 인쇄 장치 검증은 기기별로 기록한다.
