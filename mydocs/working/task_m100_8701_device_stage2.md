# #8701 2단계 · 제품 빌드와 실기기 대조

공통 바인딩의 PDF 가져오기 제외 구성은 업스트림 #10351에서 따로 검증한다.
여기서는 제품 기준 `eb62068df8761acc55e711dced534bd698957c1e`의 기존 기능을 유지했다.
Linux x86_64, Rust 1.93.1, skia-safe 0.157.0, lockfile 고정 조건에서
별도 빌드 경로로 만든 공유 라이브러리의 파일 길이를 기록한다.

| LTO / codegen-units | librhwp_native_ffi.so (B) | SHA-256 |
| --- | ---: | --- |
| thin / 16 | 83,900,400 | `5d2f88d9761195fa6e7f89bb287aaec546db8c2ede39c45110c79397c46669dd` |
| true / 1 | 71,967,720 | `3b698d621d612a46b3fb492e727cc45acdd163ee6b2089f3d603e56741dc2b18` |

```sh
CARGO_PROFILE_RELEASE_LTO=thin CARGO_PROFILE_RELEASE_CODEGEN_UNITS=16 cargo build --offline --locked --release -p rhwp-native-ffi --lib --features native-skia
CARGO_PROFILE_RELEASE_LTO=true CARGO_PROFILE_RELEASE_CODEGEN_UNITS=1 cargo build --offline --locked --release -p rhwp-native-ffi --lib --features native-skia
```

두 빌드 결과마다 다음 검사를 수행했다.

```sh
python3 -B bindings/Native/tests/native_worker_pdf_contract.py --library "$so" --native-skia enabled
python3 -B bindings/Native/tests/session_contract.py "$so" --native-skia enabled
```

두 구성 모두 33쪽 PDF와 진행·취소, 편집과 저장에 통과했다. thin 빌드는
공간 부족으로 중단된 뒤 작업용 빌드 경로를 옮겨 재개했다. 빌드 시간은
비교하지 않았다. Windows 단일 EXE와 macOS 앱 크기 및 기동 시간은 미측정이다.
제품 릴리스 설정은 변경하지 않았다.

Windows에서 100%·150%와 두 한국어 입력기, 내레이터, 실물 인쇄,
WebView2 없는 PC를 대조하는 절차를 [WinUI 안내](../../apps/WinUI/README.md)에
추가했다. [AppKit 안내](../../apps/AppKit/README.md)에 Retina, 한글, VoiceOver,
Metal 표시 대조 방법을 기록했다. 이 장치와 모바일 및 물리 GPU의 프레임 시간과
VRAM은 모두 미측정이다.
