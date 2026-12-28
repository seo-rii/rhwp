# 맞춤법 검사 API

앱이 검사할 문단을 전달하면 엔진이 오류 범위와 교정 후보를 돌려줍니다. WinUI를 비롯한 .NET
앱은 공용 라이브러리를 직접 호출합니다. 다른 언어의 앱은 동일한 JSON 규약으로 로컬 실행
파일이나 HTTP 서비스를 호출합니다. 웹은 로컬 JavaScript·WASM 엔진 또는 HTTP 엔진을 연결합니다.

## 버전 1 JSON 규약

요청의 `text`에는 검사할 원문 그대로를, `language`에는 `ko-KR` 같은 언어 태그를 넣습니다.

```json
{"schemaVersion":1,"language":"ko-KR","text":"🙂 확인할수 있읍니다."}
```

응답의 `[start, end)`는 원문 기준 유니코드 스칼라 범위입니다. 이모지 `🙂`는 한 칸이며
`start == end`는 삽입 위치입니다. `original`에는 해당 범위의 원문을, `replacements`에는
우선순위대로 교정 후보를 넣습니다. 삭제 후보는 빈 문자열이며 검사 결과가 없으면
`diagnostics`에 빈 배열을 반환합니다. `ruleId`와 `message`는 선택 필드입니다.

```json
{
  "schemaVersion": 1,
  "diagnostics": [
    {"start":5,"end":5,"original":"","replacements":[" "]},
    {"start":7,"end":11,"original":"있읍니다","replacements":["있습니다"]}
  ]
}
```

앱에서 후보를 적용하는 시점에는 현재 문서의 리비전과 문단을 다시 확인합니다.

## .NET 앱과 로컬 실행 파일

앱 프로젝트에 [Rhwp.Proofreading.csproj](csharp/Proofreading/Rhwp.Proofreading.csproj)를
`ProjectReference`로 추가합니다. 라이브러리 엔진은 `IProofreadingEngine`을 구현합니다.
별도 엔진 프로그램은 호출자가 지정한 절대 경로에서 실행합니다.

```csharp
using Rhwp.Proofreading;

var checker = new Proofreader(new ProcessProofreadingEngine(engineExecutablePath));
var result = await checker.CheckAsync(paragraphText, "ko-KR", cancellationToken);
```

로컬 실행 파일은 검사마다 표준 입력에서 UTF-8 JSON 요청 하나를 EOF까지 읽고 표준 출력에
UTF-8 JSON 응답 하나를 쓴 뒤 종료 코드 0으로 끝냅니다. .NET 어댑터의 기본 제한 시간은 30초,
표준 출력 한도는 1 MiB, 표준 오류 한도는 64 KiB입니다. 원문을 전달할 실행 파일은 호출자가 선택합니다.

## HTTP 서비스와 웹

ASP.NET Core 서비스는 [Rhwp.Proofreading.Http.csproj](csharp/Proofreading.Http/Rhwp.Proofreading.Http.csproj)를
참조하고 원하는 경로에 엔진을 연결합니다.

```csharp
using Rhwp.Proofreading;
using Rhwp.Proofreading.Http;

app.MapRhwpProofreading("/api/proofreading", new ProcessProofreadingEngine(engineExecutablePath));
```

이 경로는 `Content-Type: application/json`인 POST를 받고 같은 버전 1 JSON을 반환합니다.
전체 요청은 256 KiB까지 받습니다. 입력 오류에는 400, 요청 한도 초과에는 413, 미지원 미디어
형식에는 415, 엔진 통신 또는 응답 오류에는 502, 엔진 시간 초과에는 504를 반환합니다.
서비스를 운영하는 앱에서 접근 권한과 교차 출처 정책을 구성합니다. 엔드포인트는 같은 엔진
인스턴스를 여러 요청에 사용하므로, 엔진에서 동시 호출을 지원하거나 순차 처리합니다.

브라우저나 Node.js에서 HTTP 엔진을 호출할 수 있습니다. Node.js에서는 엔드포인트의 절대 URL을 사용합니다.

```javascript
import { checkProofreading, createHttpProofreadingEngine } from '@rhwp/editor/proofreading.js';

const engine = createHttpProofreadingEngine('/api/proofreading');
const result = await checkProofreading(engine, paragraphText, { signal });
```

브라우저 안에서 실행하는 엔진도 `(request, { signal }) => response` 형식으로
`checkProofreading`에 전달합니다. 동기 또는 비동기 응답을 반환할 수 있습니다.

## 계약 검사

```sh
dotnet run --project bindings/csharp/Proofreading.Http.Smoke -c Release
dotnet run --project apps/WinUI.Smoke -c Release -- --proofreading-contract-only
npm --prefix npm/editor test
```
