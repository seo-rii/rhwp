# #8701 WinUI의 인쇄·메모리·자동 저장

## 결과

- [인쇄](../working/task_m100_8701_lifecycle_stage1.md) 시 RGBA 채널 변환과
  흰 종이 합성을 한 번에 수행한다. SIMD를 켜고 끈 두 경우 모두 1,993,728개
  픽셀에서 기존 두 순회와 같은 결과를 확인했다. 미리보기는 알파를 유지한다.
- [메모리 압박](../working/task_m100_8701_lifecycle_stage2.md) 시 열린 탭에서
  임시 버퍼를 해제하고 래스터 예산을 24MiB에서 8MiB로 줄인다.
  `workerClearCaches`를 지원하면 추가 정리를 요청한다. 실제 알림은 미측정이다.
- [자동 저장](../working/task_m100_8701_lifecycle_stage3.md) 시 코어가
  `workerBackgroundSave`를 지원할 때만 직렬화와 편집을 겹친다. 원본 확인과
  백업·게시·승인 순서는 유지한다. 제품 코어에서는 기존 순차 경로를 사용한다.
- [재현 명령과 결과](../working/task_m100_8701_lifecycle_stage4.md)에
  두 코어의 복구 사본 검사와 처음에 발견한 명령 차이를 기록했다. 제품이
  사용하는 코어 버전은 바꾸지 않았다.

Windows XAML 실행과 실기기의 메모리 사용량, 실제 프린터, GPU 리소스 소비량,
입력 지연은 미측정이다. CPU 화면 경로에는 할당된 GPU 슬롯이 없다.
