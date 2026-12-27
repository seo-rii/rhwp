# RHWP WinUI 3 편집기

처음 실행하면 빈 문서가 열립니다. **Ctrl+O**로 HWP, HWPX, PDF 파일을 열거나 탐색기에서 파일을 끌어 놓으세요.
기본 설정에서는 현재 탭이 저장한 적 없는 빈 문서이면 그 탭에 파일을 엽니다. 다른 문서가 열려 있으면
새 탭을 사용합니다. 다음에 실행할 때는 마지막으로 사용한 창과 탭을 복원합니다.

쪽 사이를 스크롤로 연속해서 이동할 수 있습니다. 특정 쪽이나 구역으로 이동하려면 하단 상태 표시줄의
쪽 또는 구역 번호를 누르세요. 배율을 누르면 50%에서 400% 사이의 값을 직접 입력할 수 있습니다.
[WinUI 3 로드맵](https://github.com/edwardkim/rhwp/issues/8701)

## PDF 열기와 편집

**파일 → 열기**는 PDF의 원래 쪽 배치를 우선합니다. **파일 → PDF 편집용으로 열기…**를 선택하면
인식한 본문을 문단으로 가져와 찾기, 바꾸기와 편집을 할 수 있습니다. 탭 제목에서 열기 방식을
확인할 수 있습니다. 스캔한 쪽은 이미지로 남고, 글꼴이나 줄바꿈과 쪽 경계는 달라질 수 있습니다.

**Ctrl+S**로 새 HWPX 또는 HWP 파일을 만들거나 **파일 → 내보내기 → PDF…**로 현재 편집 내용을
새 PDF에 저장하세요. PDF를 열어 작업하는 동안 원본 파일을 덮어쓰지 않습니다.
전자서명과 암호는 내보낸 파일에 이어지지 않습니다.

## Windows에서 빌드하고 실행하기

Windows x64에 .NET 10 SDK, Visual Studio의 WinUI 및 C++ 빌드 도구,
Windows App SDK 2.7 x64 런타임을 설치합니다. Rust는 MSVC x64 도구 체인을 사용합니다.
[WinUI 도구 설치](https://learn.microsoft.com/en-us/windows/apps/get-started/start-here) ·
[Windows App SDK 다운로드](https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/downloads)

저장소 최상위에서 다음 PowerShell 명령을 실행합니다.

```powershell
rustup target add x86_64-pc-windows-msvc
$nativeTarget = Join-Path $PWD "target\winui-x64"
$env:CARGO_TARGET_DIR = $nativeTarget
cargo build --locked --release -p rhwp-native-ffi --features native-skia --target x86_64-pc-windows-msvc

$dll = Join-Path $nativeTarget "x86_64-pc-windows-msvc\release\rhwp_native_ffi.dll"
$out = Join-Path $PWD "apps\WinUI\bin\rhwp-x64"
dotnet build apps/WinUI/Rhwp.WinUI.csproj -c Release -p:Platform=x64 "-p:RhwpNativeDll=$dll" -o $out
& (Join-Path $out "Rhwp.WinUI.exe")
```

`RhwpNativeDll`은 빌드 결과에 DLL을 포함합니다. 기존 x64 Skia 빌드가 있으면 그 DLL의 절대
경로를 지정할 수 있습니다. 앱은 unpackaged이고 설치된 Windows App SDK 런타임을 사용합니다.
[Unpackaged 배포](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/unpackage-winui-app)

앱 창은 파일 선택과 프레임 표시를 맡습니다. 기존 C# 바인딩으로 worker를 만들고 요청, 폴링,
버퍼 복사·해제를 전용 C# 스레드에서 수행합니다. Rust worker가 문서를 열고 Skia CPU 타일을
그립니다. 화면에서는 512×512 타일에 최대 2픽셀씩 경계를 덧붙입니다.
타일은 8K 화면까지 표시 배율 그대로 그리고, 그보다 넓은 영역에서만 한 쪽의
가시 영역을 최대 170타일에 맞춰 배율을 낮춥니다. 스크롤을 멈추면 가시 타일을 먼저 채우고 최대 8개를
추가 요청합니다. 단일 프레임의 상한은 2048×2048입니다. 디스패처는 문서
ID·revision·글꼴 세대와 픽셀 원점을 확인한 후 RGBA를 BGRA premultiplied 비트맵으로 전달합니다.
파일 교체·쪽 이동·확대·스크롤 중 새 요청이 생기면 이전 요청의 결과를 적용하지 않습니다.
창을 닫을 때는 native worker 종료를 확인하고 handle을 해제합니다.
[WinUI 비트맵 형식](https://learn.microsoft.com/en-us/windows/apps/develop/media-authoring-processing/imaging)

### 선택 사항 · Windows D3D12 타일 시험

기본 빌드는 CPU 타일을 표시합니다. D3D12 시험은 위의 변수와 x64 개발 환경을
사용해 별도 폴더에서 실행하세요. DLL 기능, 앱 빌드 옵션, 실행 환경 변수
세 가지가 모두 필요합니다.

```powershell
cargo build --locked --release -p rhwp-native-ffi --features native-skia-d3d --target x86_64-pc-windows-msvc
$gpuOut = Join-Path $PWD "apps\WinUI\bin\rhwp-d3d-test"
dotnet build apps/WinUI/Rhwp.WinUI.csproj -c Release -p:Platform=x64 -p:RhwpD3dTiles=true "-p:RhwpNativeDll=$dll" -o $gpuOut
$env:RHWP_WINUI_D3D_TILES = '1'
try { & (Join-Path $gpuOut "Rhwp.WinUI.exe") } finally { Remove-Item Env:RHWP_WINUI_D3D_TILES }
```

치수를 확인한 가시 타일에 한해 D3D12가 공유 텍스처에 그립니다. 생산자 완료를
확인하고 GPU에서 합성용 스왑 체인으로 한 번 복사한 뒤 완료 신호를 기다립니다.
UI 스레드는 문서, 글꼴, 화면과 장치 세대를 다시 확인한 뒤
[SwapChainPanel에 연결](https://learn.microsoft.com/en-us/windows/win32/api/windows.ui.xaml.media.dxinterop/nf-windows-ui-xaml-media-dxinterop-iswapchainpanelnative-setswapchain)합니다.
여러 창과 탭에서 대기·표시·확대 중인 패널을 합해 최대 4개, 생산자는 최대 2개입니다.
이전 배율의 화면은 현재 배율의 가시 타일이 모두 준비되면 제거합니다.

쪽 치수를 처음 확인할 때와 화면 밖 미리 읽기, 슬롯 부족, 래스터 배율 16 초과,
메모리 부족, 비활성 창에서는 CPU를 사용합니다. 장치가 응답하지 않거나 표시가
실패하면 해당 편집기에서 CPU로 돌아갑니다. 창을 닫거나 탭을 바꿀 때, 문서를
편집할 때, 확대 중에 모니터를 바꿀 때 빈 타일이나 이전 내용이 남지 않는지
실기기에서 확인하세요. 물리 GPU 성능과 한국어 입력 지연은 미측정입니다.

### 문서 열기와 편집

앱 창에 HWP/HWPX 파일을 놓거나 실행 파일에 경로를 인수로 넘겨도 같은 열기 경로를 사용합니다.
파일 연결을 이미 설정한 Windows에서는 전달받은 파일 활성화도 처리합니다.
[Windows 파일 활성화](https://learn.microsoft.com/en-us/windows/apps/develop/launch/app-lifecycle)

```powershell
& (Join-Path $out "Rhwp.WinUI.exe") (Resolve-Path ".\문서.hwpx").Path
```

## 로컬 맞춤법 검사 엔진 연결

WinUI는 다른 .NET 앱과 같은 `Rhwp.Proofreading` 라이브러리를 참조합니다. 앱 호출 코드에서
`Proofreader`에 로컬 라이브러리 구현이나 `ProcessProofreadingEngine`을 넘깁니다.
[공용 API와 로컬 실행 파일 규약](../../bindings/proofreading.md)

## 파일 탐색기 미리 보기

**설정 → 파일 → 파일 탐색기에서 한글 문서 미리 보기**를 켭니다. 탐색기에서 HWP 또는 HWPX를 선택하면 세부 정보 창에 첫 쪽 축소판이 표시됩니다. **Alt+P**로 미리 보기 창을 열면 같은 쪽을 크게 볼 수 있습니다. 이전 버전에서 켜 둔 경우 앱이 시작될 때 축소판을 함께 등록합니다. 파일을 두 번 클릭하면 Windows에서 선택한 기본 앱으로 열립니다. [파일 탐색기 단축키](https://support.microsoft.com/ko-kr/accessibility/windows/keyboard-shortcuts-in-windows)

이 옵션은 기본으로 꺼져 있고 현재 Windows 사용자에게 적용됩니다. 해제하면 RHWP가 맡았던 연결을 이전 미리 보기 제공자로 복원합니다. 실행 파일을 교체한 뒤 설정에 **현재 버전으로 미리 보기 복구**가 표시되면 눌러서 새 버전의 Skia 렌더러를 사용할 수 있습니다.

## MSIX 설치와 업데이트

Windows SDK의 MakeAppx와 SignTool을 사용해 서명된 x64 설치 패키지를 만들 수 있습니다.
위에서 빌드한 네이티브 DLL과 RHWP 아이콘을 포함합니다. 서명에는 현재 사용자의 개인 인증서
저장소에 있는 코드 서명 인증서와 그 인증서의 게시자 이름을 사용합니다.

```powershell
$publish = Join-Path $PWD "output\winui-publish"
dotnet publish apps/WinUI/Rhwp.WinUI.csproj -c Release -r win-x64 --self-contained true `
    -p:Platform=x64 -p:WindowsAppSDKSelfContained=true -p:EnableMsixTooling=true -p:PublishSingleFile=false `
    "-p:RhwpNativeDll=$dll" -o $publish
$package = & .\apps\WinUI\Packaging\Build-Msix.ps1 -PublishDirectory $publish `
    -OutputDirectory .\output\packages -Publisher $certificate.Subject -Version 1.0.0.1 `
    -CertificateThumbprint $certificate.Thumbprint
& (Join-Path (Split-Path $package.Package) "Install-Rhwp.ps1") -Launch
```

`$certificate`에는 `Cert:\CurrentUser\My`에 있는 발급된 인증서를 지정합니다.
설치기는 SHA-256, Windows 서명 신뢰, 게시자, 앱 식별자와 버전을 검사합니다.
인증서가 없는 빌드 환경에서는 `-Unsigned`로 패키지 구성을 검사할 수 있습니다.
그 결과에는 `.unsigned.msix` 확장자가 붙습니다.

공식 GitHub 릴리스에 서명된 `.msix`와 같은 이름의 `.msix.sha256` 파일을 함께 게시하면
설치판의 **설정 → 업데이트**에서 확인하고 받을 수 있습니다. **다시 시작하여 설치**를
누르면 열린 창마다 문서를 저장할지 확인합니다. 설치가 실패하면 Windows가 유지한 버전으로
다시 열리며, 설정에서 결과를 확인할 수 있습니다.

## 문서 위에서 편집하기

본문이나 편집할 수 있는 표 셀을 클릭하면 문서에 커서가 놓입니다. 키보드로는 문서에 초점을
놓고 **F2**를 누릅니다. Windows 입력기로 바로 입력하고, 본문과 표 셀에서 드래그해
텍스트를 선택합니다. 지원하는 Native 라이브러리에서는 같은 표 셀 안에서 여러 문단에
걸쳐 선택할 수 있습니다. 본문에서는 방향키와 Shift+방향키, Home·End,
Backspace·Delete, Enter를 사용할 수 있습니다. 실행 취소와 다시 실행은 Rust 편집 기록을
사용합니다.

**Ctrl+←/→**는 낱말 단위로 옮기고 Shift를 함께 누르면 선택합니다. **Ctrl+Backspace**와
**Ctrl+Delete**는 낱말 하나를 지웁니다. **Ctrl+Home/End**는 문서의 처음과 끝으로 갑니다.
**Shift+Enter**는 문단을 나누지 않고 줄만 바꿉니다. 본문에서 **Tab**은 탭을 넣고 **Shift+Tab**은 커서 자리에 내어쓰기를 맞춥니다. 표 안에서는 칸을
옮기며, 마지막 칸에서 Tab을 누르면 줄이 하나 늘어납니다. **Insert**를 누르면 덮어쓰기로
바뀌고 상태 표시줄에 나타납니다. 묶음 빈칸과 고정폭 빈칸은 **입력** 메뉴에 있습니다.

입력기의 조합 미리보기는 Skia에 표시됩니다. 조합을 취소하면 원래 텍스트가 복원되고,
확정하면 실행 취소할 수 있는 변경으로 기록됩니다. 저장·찾기·PDF는 대기 중인 편집과
조합이 끝난 문서에서 동작합니다.

**편집** 메뉴에서 실제 문서 선택을 복사하거나 잘라내고, Windows 클립보드에서 붙여넣습니다.
rhwp 창 사이에서는 문단 서식·표·그림을 함께 옮길 수 있습니다. 본문이나 같은 셀 안에서
글을 선택하거나, 표 전체 또는 그림을 선택한 뒤 복사합니다. 붙여넣을 때에는 선택한
내용이 사용하는 서식과 그림을 대상 문서로 옮기며, 한 번에 실행 취소할 수 있습니다.
다른 앱과는 일반 텍스트와 본문 HTML을 주고받습니다. 웹이나 Excel에서 복사한 표와 그림도
붙여넣을 수 있으며, 서식을 빼고 글자만 넣으려면 **Ctrl+Shift+V**를 누릅니다. 표 칸에 여러 줄을
붙여넣으면 줄마다 문단이 됩니다. 표나 그림이 낀 범위를 선택해 지우거나 덮어쓸 수도 있습니다.

암호가 걸린 HWP·HWPX·PDF를 열면 암호를 묻습니다.

머리말·꼬리말은 해당 영역을 두 번 누르거나 **쪽** 메뉴의 **머리말 편집…**·**꼬리말 편집…**으로 열어 문서
위에서 편집합니다. 각주와 미주는 **입력** 메뉴에서 넣으면 바로 내용을 입력할 수 있고, 이미 있는
주석은 주석 글이나 본문의 주석 번호를 두 번 눌러 엽니다. 편집하는 동안 나타나는 도구
모음에서 앞뒤 머리말이나 주석으로 옮기고, 쪽 번호·전체 쪽수·파일 이름을 넣거나 지울 수 있습니다.
**Esc**를 누르거나 본문을 클릭하면 본문으로 돌아갑니다. 특정 쪽에서 머리말·꼬리말·쪽 번호·
테두리·바탕쪽을 숨기려면 **쪽 → 감추기…**를 사용합니다.

**입력** 메뉴의 링크·책갈피·누름틀은 표 칸과 글상자 안에도 넣을 수 있습니다. 링크는 글을 선택한 뒤
넣거나, 커서만 둔 채 표시할 글까지 입력해 넣습니다. 이미 있는 링크와 누름틀은 우클릭해 고치거나
지웁니다. 링크를 **Ctrl+클릭**하면 웹과 메일 주소는 기본 앱에서 열리고 책갈피는 문서 안에서 그
자리로 옮깁니다. 문서에 적힌 파일이나 프로그램 주소는 실행하지 않습니다. **책갈피 목록…**에서는
책갈피로 이동하거나 이름을 바꾸고 지울 수 있고, **누름틀 채우기…**에서는 문서의 누름틀을 한꺼번에
채웁니다.

수식은 커서가 있는 문장 안에 들어갑니다. **도형 삽입…**에서는 글상자, 삼각형·마름모·오각형·육각형,
호와 연결선도 고를 수 있습니다. 글상자를 넣으면 커서가 그 안으로 들어가 바로 입력할 수 있습니다.

**입력 → 메모 넣기…**는 고른 글에 메모를 답니다. **메모 목록…**에서는 메모를 단 글로 이동하고, 메모
글을 바꾸거나 지우고, 댓글을 답니다. 작성자 칸은 비어 있는 채로 열리며 컴퓨터의 사용자 이름을 문서에
저절로 넣지 않습니다. 상자의 너비와 색은 **메모 모양…**에서 정합니다.

**쪽 → 구역 설정…**에서는 시작 쪽 번호, 그림·표·수식의 시작 번호, 첫 쪽에서 감출 것, 단 사이와 기본
탭 간격을 정합니다. **각주 모양…**과 **미주 모양…**에서는 번호 모양과 장식 문자, 구분선, 여백, 번호
매기는 방법과 놓을 자리를 정합니다. 바꾼 값만 현재 구역이나 문서 전체에 적용합니다.

문서의 표 셀을 우클릭해 **표 전체 선택**, **표 크기…**, **표 속성…**을 열 수 있습니다.
표를 선택하면 화면에 보이는 쪽마다 표 둘레가 표시됩니다. **Esc** 또는 **F2**를 누르면
셀의 텍스트 편집으로 돌아갑니다. 크기는 밀리미터 단위로 편집할 수 있고 표 속성에는
쪽 나눔, 제목 줄 반복, 셀 간격과 여백이 있습니다. 표나 셀이 보호된 경우 속성을 읽을 수
있습니다. 크기 편집은 절대 크기로 저장된 최상위 정규 격자 표에서 제공됩니다.

그림이나 도형을 **Shift+클릭**하면 여러 개를 함께 고릅니다. 우클릭해 **개체 묶기**, **개체 풀기**,
**순서**를 고르고, 표·그림·도형에 **캡션 넣기**로 캡션을 단 뒤 그 자리에서 바로 입력합니다. 이미 있는
캡션은 클릭하면 고칠 수 있습니다. 고른 그림·도형·수식·차트는 **Delete**로 지웁니다. 차트를 우클릭해
**차트 데이터…**를 고르면 항목과 계열, 값을 표에서 바꿉니다.

본문 수식을 두 번 클릭하거나 수식을 선택한 뒤 **F2** 또는 **수식 편집…**을 누르면 기존 스크립트와 글자 크기가 열립니다.
**적용**은 같은 수식 개체를 변경하며 원래 색상을 보존합니다. 한 번의 실행 취소로 되돌릴 수 있습니다.
재편집을 지원하는 Native 라이브러리에서 보호되지 않은 절대 크기 본문 수식을 편집할 수 있습니다.

문서의 표 셀을 우클릭해 **표 전체 선택**, **표 크기…**, **표 속성…**을 열 수 있습니다.
표를 선택하면 화면에 보이는 쪽마다 표 둘레가 표시됩니다. **Esc** 또는 **F2**를 누르면
셀의 텍스트 편집으로 돌아갑니다. 크기는 밀리미터 단위로 편집할 수 있고 표 속성에는
쪽 나눔, 제목 줄 반복, 셀 간격과 여백이 있습니다. 표나 셀이 보호된 경우 속성을 읽을 수
있습니다. 크기 편집은 절대 크기로 저장된 최상위 정규 격자 표에서 제공됩니다.

## Studio 기능과 도구 모음

서식 도구 모음은 본문과 한 셀 안의 텍스트 선택에 굵게와 글자 크기를 적용합니다.
문단 정렬은 캐럿이나 한 문단 안의 선택에 적용하며, 지원하는 Native 라이브러리에서 표시됩니다.

**서식 → 스타일 관리…**에서 스타일을 만들고 고치고 지웁니다. 스타일의 글자나 문단 모양을 바꾸면 그
스타일을 쓰는 글이 함께 바뀝니다. **번호와 글머리표**에서는 문단 번호와 글머리표의 모양을 정하고,
번호를 새로 시작하고, 개요와 번호의 수준을 올리거나 내립니다. **모양 복사**(**Alt+C**)는 커서 자리의
글자·문단 모양을 기억합니다. 바꿀 글을 고르고 **Alt+C**를 한 번 더 누르면 그 모양을 입힙니다. 표
셀에서 복사한 뒤 셀을 고르면 셀의 여백·선·배경을 입힙니다.

표 안에 커서를 두면 **표 도구**와 **계산**이 나타납니다. 표 도구에서는 표 나누기와 이어 붙이기, 셀
너비와 높이를 같게 하기, 행과 열 바꾸기를 합니다. 계산에서는 계산식을 넣거나 고른 셀의 합계·평균·
곱을 구하고, 세 자리 쉼표와 소수 자리를 바꿉니다. 셀을 고른 동안에는 **W**·**H**로 너비와 높이를
같게 하고, **Ctrl+Shift+S**·**A**·**P**로 합계·평균·곱을 구합니다.

표 안에 들어 있는 표에서도 **표** 도구 모음으로 행·열을 추가하거나 지우고 셀을 병합·분할할 수 있습니다.
로컬 AI 채팅에서 수정안의 **실제 쪽 전후 비교**를 누르면 원본과 수정안을 Skia로 그려
나란히 보여 줍니다. 여러 본문·서식·셀 변경은 **함께 승인**으로 적용하고 한 번에
실행 취소할 수 있습니다. 대화 기록에서 이전 작업을 이어 가면 현재 문서를 다시 읽습니다.
같은 문서의 표 셀을 지정해 안쪽에 새 표나 그림을 넣도록 요청할 수 있습니다.
빈 셀은 `read_context`가 돌려준 `targetId`로 지정합니다. 그림 제안을 승인하면 Windows 파일 선택기가 열립니다.
**표 전체 삭제**는 지정한 셀이 직접 속한 표를 삭제합니다. 안쪽 표를 지정하면 바깥 표와 이웃 표가 보존됩니다.
보호된 표나 셀을 포함한 표는 삭제할 수 없으며, 승인한 삭제는 **Ctrl+Z** 한 번으로 되돌릴 수 있습니다.
표 한 개를 만들고 모든 셀에 값을 채운 작업은 **Ctrl+Z** 한 번으로 취소할 수 있습니다.

로컬 AI 채팅에서 “2쪽 오른쪽 위 도장을 확대해서 읽어 줘”라고 요청하면
`read_page_image`로 열린 문서의 해당 영역을 PNG로 조회할 수 있습니다. 도구의 `region`은
쪽 왼쪽 위를 원점으로 하는 0~1 비율 좌표입니다. 생략하면 쪽 전체를 읽습니다.

`list_tables`와 `read_table_structure`는 `count`로 한 번에 받을 표 또는 셀 수를 정합니다.
`read_cell_paragraph`는 `read_context`가 반환한 셀 문단 ID와 `sha256`으로 중첩 셀의 긴 문단도
나누어 읽습니다. 같은 셀의 다른 문단은 0부터 시작하는 `paragraph`로 지정합니다.
세 도구 모두 다음 호출에 그대로 쓸 수 있는 `next`를 반환하며, 마지막 응답에서는 `null`입니다.
문서를 수정한 뒤에는 새로 조회해 이어갈 위치를 확인하세요.

목표는 Studio에서 제공하는 문서 편집·메뉴·도구 모음을 WinUI에 연결하는 것입니다.
파일·편집·보기, 입력·서식·쪽·표·도구 명령의 적용 조건과 결과를 공통 Rust 계약으로
관리합니다. 세부 기능 및 실제 HWP/HWPX 인수 항목은 로드맵에서 추적합니다.
[Studio 기능 및 Native 로드맵](https://github.com/edwardkim/rhwp/issues/8701)

## 문서 찾기와 바꾸기

**편집 → 찾기** 또는 **Ctrl+F**로 검색창을 엽니다. 본문과 표뿐 아니라 머리말·꼬리말,
각주·미주, 글상자까지 찾고 바꿉니다. 검색어를 입력하고 Enter나 아래쪽 화살표를
누르면 검색합니다. 위쪽 및 아래쪽 화살표로 항목을 이동하면 해당 쪽과 위치를 표시합니다.
검색 범위가 제한되거나 읽을 수 없는 내용이 있으면 검색창에 안내가 표시됩니다.

**편집 → 바꾸기** 또는 **Ctrl+H**로 바꿀 내용을 입력합니다. **현재 항목 바꾸기**로 선택한 범위만
바꾸고, 문서나 검색어가 바뀌면 새로 검색합니다. 변경은 **실행 취소**하거나 **다시 실행**할 수 있습니다.
**Esc**로 검색창을 닫습니다.

## 화면 읽기

UI Automation은 현재 쪽에 배치된 본문과 표 셀을 읽습니다. 쪽을 넘기면 그 쪽의 트리로 바뀝니다.
중첩 표와 셀은 그룹으로, 문단은 텍스트로 제공하며 유효한 셀의 행·열과 병합 범위를 포함합니다.
문단과 그룹의 화면 좌표는 현재 확대율과 스크롤 위치를 반영합니다. 편집 중인 입력 상자는
WinUI의 기본 접근성 기능을 사용합니다. 각 쪽은 본문·표 텍스트 최대 512개 문단과 512 KiB,
중첩 여덟 단계까지 읽으며, 일부만 제공되는 경우 문서의 도움말에서 알립니다.

## 저장과 복구

**파일 → 최근 문서**에서 이 PC에서 열거나 다른 이름으로 저장한 HWP/HWPX를 다시 엽니다.
첫 8개는 메뉴에 바로 표시하며, **더 보기**에서 최대 20개까지 확인할 수 있습니다.
**최근 문서 목록 지우기**는 이 PC에 기록된 목록을 지웁니다.

**파일 → 저장** 또는 **Ctrl+S**는 열 때 읽은 HWP/HWPX 파일의 내용 지문을 확인하고 같은
형식으로 저장합니다. 외부에서 파일 내용이 바뀌거나 변환 손실이 보고되면 편집본을 유지합니다.
**다른 이름으로 저장** 또는 **Ctrl+Shift+S**로 새 파일을 만들 수 있습니다. 변환 손실은
목록을 보여 주고 확인을 받으며, 저장에 성공하면 새 파일이 이후 저장 대상이 됩니다.

앱은 임시 파일을 작성하고 같은 위치에서 교체한 뒤 저장 바이트를 확인합니다. 교체 직전
경합이나 교체 결과 확인 실패가 발생하면 확보한 교체 전 파일을 백업으로 남깁니다.
파일 게시를 확인한 뒤 Native 저장 토큰을 승인합니다. 게시 실패나 취소 시 편집본을 유지합니다.

원본 자동 저장을 켜면 마지막으로 연 파일이나 저장한 파일을 같은 형식으로 교체합니다.
직전 버전은 `.bak`에 남습니다. 저장 중 추가한 글자는 다음 저장에 포함됩니다.
게시 전에 원본이 달라지면 외부 변경을 덮어쓰지 않습니다.

`workerBackgroundSave`가 있는 코어에서는 스냅샷을 직렬화하는 동안에도 타일을
요청하고 편집할 수 있습니다. 화면에 16MiB를 남기므로 이 경로의 결과는 최대 112MiB입니다.
한도를 초과하면 현재 편집을 유지하고 실패를 알립니다. 수동 저장은 최대 128MiB입니다.
이 기능이 없는 제품 코어에서는 기존 순차 저장 방식을 사용합니다.

확정된 편집이나 실행 취소·다시 실행 뒤 입력이 잠시 멈추면 미저장 상태를 사용자 로컬의 복구
사본에 기록합니다.
문서 형식의 손실 보고가 없는 사본만 저장하며, 실패하면 마지막으로 저장한 복구 사본을 유지합니다.
예기치 않게 종료한 다음 앱을 시작하면 복구할지 묻습니다. 복구본은 미저장 문서로 열리고
첫 저장에서 새 경로를 선택합니다. 정상 저장이나 편집 폐기를 확인하면 해당 복구 사본을 정리합니다.
입력기에서 조합을 확정하면 그 변경을 복구 사본에 기록할 수 있습니다.

## 파일 내보내기

**파일 → 내보내기 → Word 문서(.docx)…**를 선택하면 현재 편집 내용을 Office Open XML
문서로 저장합니다. 변환 중에는 같은 메뉴에서 취소할 수 있습니다. Native 라이브러리가
`documentDocxExport`를 제공할 때 이 메뉴를 표시합니다.

Native 라이브러리가 문서 마크업 출력을 제공하면 **파일 → 내보내기**의 **Word 호환 문서(.doc)…**와
**HTML 문서…**에서 현재 편집본을 새 파일에 내보낼 수 있습니다. Word 호환 파일은
Studio와 같은 HTML 기반 형식입니다. 고급 개체와 쪽 배치가 다르게 보일 수 있습니다. 내보내기는
현재 HWP/HWPX 문서의 저장 경로나 미저장 상태를 갱신하지 않습니다.

**파일 → 한글 형식으로 저장**에서는 HWP 또는 HWPX를 고른 새 문서 저장 대화상자가 열리고,
**파일 → 편집 용지…**는 **쪽 → 쪽 설정…**과 같은 대화상자를 엽니다.

## 현재 쪽 PDF 미리보기와 저장

PDF 출력을 지원하는 Native 라이브러리에서는 **현재 쪽 PDF 미리보기**로 미저장 편집을
포함한 한 쪽을 확인합니다. 앱은 Native Print 출력의 문서 ID·revision·글꼴 세대와 쪽
번호를 확인한 뒤, Windows의 PDF 렌더러로 한 쪽을 미리보기 이미지로 만듭니다. 미리보기
이미지는 축당 최대 1536픽셀입니다.
[Windows PDF 렌더러](https://learn.microsoft.com/en-us/uwp/api/windows.data.pdf.pdfpage.rendertostreamasync)

미리보기에서 **PDF 저장…**을 선택하면 미리 본 쪽을 저장합니다. 같은 이름의 파일이 있으면
덮어쓸지 묻습니다. 내보내는 동안 파일이 바뀌면 새 버전에 대해 다시 확인합니다.

**파일 → 내보내기 → PDF…**은 현재 편집 내용을 포함한 문서의 모든 쪽을 한 PDF로 저장합니다.
`documentPdfExport`를 제공하는 Native Skia 라이브러리가 필요합니다. PDF에서 본문을 선택하고
검색할 수 있으며, 출력은 최대 128 MiB까지 지원합니다.

`workerBackgroundPdf`를 지원하는 라이브러리는 미리보기와 전체 문서의 PDF를 만드는 동안에도
본문에 입력하거나 화면을 스크롤할 수 있습니다. 문서를 수정하면 이전 버전의 PDF는 저장되지
않습니다. 입력을 마친 뒤 다시 내보내세요. 전체 문서가 백그라운드 출력 한도(32 MiB)나
스냅샷 용량을 넘으면 기존 전체 문서 출력 방식으로 다시 시도합니다.

**PDF 작업 취소**는 대기 작업을 취소하거나 파일 게시가 시작되기 전에 작업을 중단합니다.
Native 또는 Windows 렌더러가 이미 실행 중이라면 작업이 끝난 뒤 취소를 처리합니다.

**파일 → 인쇄 미리보기** 또는 **Ctrl+P**로 인쇄할 쪽을 확인합니다. 미리보기에서 Windows에
설치된 프린터와 인쇄 범위를 선택하고, 필요한 경우 **프린터 속성**을 연 뒤 인쇄합니다.

## 검증

### 입력과 스크롤 시간 기록

성능 비교 전에는 문서, 앱 버전, 화면 재생률, 배율과 입력기를 기록한다. 같은
설정으로 두 빌드를 번갈아 실행한다. 스크롤은 같은 구간을 같은 방향과 속도로
반복한다. 첫 실행과 이미 타일이 있는 상태는 따로 집계한다.

Windows에서 앱을 모두 닫고 아래처럼 계측을 켠 새 프로세스를 시작한다.
`dotnet-trace`로 연결한 뒤 입력을 시작하고 측정이 끝나면 수집을 종료한다.

```powershell
$env:RHWP_WINUI_PRESENTATION_METRICS = '1'
try {
    $editor = Start-Process -FilePath .\Rhwp.WinUI.exe -PassThru
} finally {
    Remove-Item Env:\RHWP_WINUI_PRESENTATION_METRICS
}
dotnet-trace collect --process-id $editor.Id --providers 'Rhwp-WinUI-Presentation:0xFFFFFFFF:4' --output .\presentation.nettrace
```

수집한 이벤트에서 한 종류씩 `microseconds`를 정렬한다. 표본 수와 함께
50%, 95% 지점의 순위를 올림해 기록한다. 밀리초로 표시할 때는 1,000으로 나눈다.

| 이벤트 | 측정 구간 |
| --- | --- |
| `PreeditTile` | 조합 변경을 편집 대기열에 넣은 시점부터 해당 캐럿 타일을 게시할 때까지 |
| `CommitTile` | 조합 종료를 편집 대기열에 넣은 시점부터 확정 내용이 있는 캐럿 타일을 게시할 때까지 |
| `ScrollFrame` | 스크롤 중 연속된 `CompositionTarget.Rendering` 콜백 사이 |

새 입력으로 대체된 요청, 문서 교체, 이미 화면에 게시된 조합을 바꾸지 않는 확정, 일반 `TextChanging`
입력은 지연 표본에 들어가지 않는다. 조합 타일이 아직 대기 중이면 같은 revision으로
확정할 때도 게시 시각을 기록한다. 스크롤은 `IsIntermediate` 구간에만 기록하고
마지막 이동에서 250ms가 지나면 중단한다. 스크롤 중에는
모니터의 실제 한 프레임 시간과 긴 간격의 빈도를 함께 비교한다. 이 이벤트만으로
모니터에 픽셀이 나타난 시점이나 GPU 시간을 알 수 없다.

내부 계측의 순서와 이벤트 필드는 .NET 10에서 다음 명령으로 확인한다.

```sh
dotnet run --project apps/WinUI.Smoke -c Release -- --presentation-metrics-contract-only
```

실제 픽셀 지연은 별도 실행에서 기존 화면 검사로 비교한다. 60Hz 대화형 Windows
세션에서 한국어 두벌식 한글 모드를 켜고, 입력 프로필은 하나만 사용한다.
`windows-probes`에는 배포판과 같은 버전의 측정 도구를 준비한다.

```powershell
foreach ($context in 'Body', 'NestedCell') {
    .\apps\WinUI.Smoke\Measure-KoreanImePaint.ps1 -AppPath .\Rhwp.WinUI.exe -ProbeTools .\windows-probes -Fixture .\samples\issue5599_oracle\3191107_leave_request_form.hwpx -Context $context -Trials 20 -Evidence ".\paint-$context.json"
}
```

100%와 150% 배율 각각에서 Microsoft 한국어 IME와 한컴 입력기를 나누어 기록한다.
내레이터의 선택·셀 이동 안내, WebView2가 없는 PC에서 편집과 저장·다시 열기,
실제 프린터에서 혼합 쪽 크기·그림·글꼴 출력도 별도로 확인한다. GPUView의
프레임 간격과 전용 GPU 메모리 최고값에 디스플레이·드라이버 정보를 붙인다.
앱에 사용한 EXE 크기와 압축 패키지 크기는 바이트 단위로 따로 기록한다.

### 디스패처와 기능 확인

기존 Skia 공유 라이브러리 경로를 지정해 관리 디스패처를 검사할 수 있습니다. 예시는 Linux입니다.

```sh
LD_LIBRARY_PATH=/path/to/skia-library-dir dotnet run --project apps/WinUI.Smoke -- \
  samples/basic/issue2007_nested_cell_pagination_42065.hwp \
  samples/issue5599_oracle/3191107_leave_request_form.hwpx
```

PDF 기능을 제공하지 않는 라이브러리의 capability 및 검증기만 검사할 수 있습니다.

```sh
LD_LIBRARY_PATH=/path/to/library-dir dotnet run --project apps/WinUI.Smoke -- --pdf-contract-only
```

`livePdfExport`를 제공하는 같은 리비전의 Native Skia 라이브러리를 사용한다면 두 문서 경로
뒤에 `--live-pdf`를 추가합니다. 현재 둘째 쪽의 출력, 잘못된 revision·글꼴 세대·출력 한도 거부,
PDF 사본 게시, 미저장 편집과 기존 문서 저장 토큰의 보존을 함께 검사합니다.
`workerBackgroundPdf`가 있으면 출력 중 타일 요청, 중복 출력 거절, 취소 후 재사용,
편집으로 바뀐 버전의 처리도 확인합니다.

Windows 데스크톱에서는 EXE의 파일 활성화와 첫 쪽 렌더링, UI Automation 본문 노출을 검사할 수
있습니다. 이미 저장하지 않은 복구 사본이 있는 프로필에서는 복구 선택을 먼저 끝냅니다.
입력 문서는 각 형식의 본문 텍스트를 포함해야 합니다.

```powershell
powershell.exe -NoProfile -File apps/WinUI.Smoke/Verify-Windows.ps1 `
    -AppPath .\Rhwp.WinUI.exe `
    -Hwp samples/basic/issue2007_nested_cell_pagination_42065.hwp `
    -Hwpx samples/issue5599_oracle/3191107_leave_request_form.hwpx
```

Windows 창에서 다음 동작도 확인합니다.

- 한글 파일명의 여러 쪽 HWP와 HWPX를 교차로 엽니다. 1·2쪽 이동, 확대·축소 및 스크롤 중
  이전 문서나 다른 쪽 픽셀이 나타나지 않는지 확인합니다.
- 파일 선택기를 취소하면 기존 쪽을 유지합니다. 읽을 수 없는 파일에서 오류가 표시된 뒤
  다른 파일을 열 수 있습니다.
- Windows 배율 100%와 150%에서 Native CPU 타일의 내용·색상·알파를 표시 결과와 대조합니다.
- **문서 닫기**를 누르면 화면이 비워지고 새 파일을 열 수 있습니다. 렌더 요청 중 앱도 닫을 수 있습니다.
- 본문과 공개 신청서 이름 칸에 커서를 놓고 Windows 한국어 입력기로 입력합니다.
  100%·150% 배율에서 조합 표시와 입력기 후보 위치를 비교하고, Esc로 조합을 취소했을 때
  원문이 복원되는지 확인합니다. 확정된 조합은 실행 취소 한 번으로 되돌립니다.
  본문에서 드래그·Shift+방향키로 선택하고 삭제·다시 실행한 뒤 저장·재열기합니다.
- 공개 신청서를 열고 Ctrl+F로 **생년월일**을 찾습니다. 이전/다음으로 신청인과 자녀의 중첩 표를
  이동하면서 위치 표시와 Narrator의 결과 안내를 확인합니다. Ctrl+H로 한 항목을 바꾸고
  실행 취소했을 때 원래 두 항목이 복원되는지 확인합니다.
- Narrator 또는 Accessibility Insights로 본문과 신청인의 중첩 셀을 읽습니다. 스크롤·확대 후
  보이는 본문의 좌표를 확인하고, 긴 문서의 후반 쪽에서도 그 쪽 내용을 읽습니다. 편집 중 입력
  컨트롤의 초점이 노출되고, 입력·실행 취소·문서 교체 뒤 트리가 갱신되는지 확인합니다.
- 테스트용 HWP와 HWPX 사본을 편집하고 **Ctrl+S**로 저장한 뒤 다시 엽니다. 열어 둔 동안 다른
  프로그램이 파일을 수정한 경우 저장이 거절되고, 다른 이름으로 편집본을 저장할 수 있는지 확인합니다.
- 편집을 확정하고 복구 사본이 기록된 상태에서 테스트용 앱 프로세스를 강제 종료합니다. 다음 실행에서 미저장
  복구본을 열고, 새 이름으로 저장한 파일을 다시 열어 내용과 서식을 확인합니다.
- 편집한 상태에서 현재 쪽의 PDF 미리보기와 저장한 PDF의 내용을 비교합니다. 미리보기 닫기,
  저장 위치 선택 취소, 기존 파일의 덮어쓰기를 취소했을 때 원본이 보존되는지, 승인했을 때 미리 본 내용으로 교체되는지 확인합니다.

관리 디스패처, UTF-16 변환, 중첩 셀 위치와 접근성 데이터는 Linux의 실제 Skia 라이브러리로
검증할 수 있습니다. Windows에서는 XAML 빌드, WinUI 창, 한국어 입력기, 화면 배율별 렌더링,
UI Automation 탐색을 확인합니다.
