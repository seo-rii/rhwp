# 한글 차트 삽입 MCP

Node.js 22 이상과 rhwp 0.9.1에서 현재 HWP5 또는 HWPX 문서에 데이터 편집이 가능한 묶은 세로 막대, 표식이 있는 꺾은선, 원형, 가로 막대, 막대·선의 누적 및 100% 누적, 분리된 원형 차트를 추가한다. `runtime.tgz`를 전용 디렉터리에 풀고 `node server.mjs`를 MCP stdio 서버로 실행한다. 서버는 PATH에 있는 `rhwp`를 사용한다. 다른 경로를 사용하려면 `RHWP_BIN`에 실행 파일의 절대 경로를 지정한다.

`hwp_insert_chart`는 `path`에서 입력 문서를 읽고 존재하지 않는 `output`에 같은 형식으로 결과를 쓴다. `section`, `paragraph`, `offset`은 0부터 시작하며 기본값은 0이다. `width`와 `height`는 HWPUNIT(1/7200인치)이다. `labels`의 순서는 각 계열의 `values`와 같다. 숫자가 있는 계열은 최대 16개, 레이블은 최대 256개이며 원형 차트는 한 계열을 받는다.

```json
{
  "path": "사업보고서.hwpx",
  "output": "사업보고서-차트.hwpx",
  "kind": "column",
  "paragraph": 2,
  "labels": ["1분기", "2분기"],
  "series": [{"name": "매출", "values": [120, 170]}]
}
```

반환값의 `chart`는 1부터 시작한다. `rhwp charts`에서 위치를 확인하고 `hwp_set_chart_data`로 데이터를 계속 수정할 수 있다. 서버는 새 파일을 게시하기 전에 원본 차트들의 숫자와 새 차트의 레이블·계열·값을 네이티브 판독기로 다시 읽는다.

기존 템플릿 세 개는 이 저장소의 한컴 2022 테스트 문서인 `samples/chart/세로막대형/묶은세로막대형.hwpx`, `samples/chart/라인/표식이있는꺽은선형.hwpx`, `samples/chart/원형/2차원원형.hwpx`의 복사본이다. 추가 형식의 표본 경로는 variants.mjs에 기록한다. 차트 구조와 내장 OLE 자원만 꺼내 쓰며 요청받은 데이터를 OOXML과 중첩 OLE에 함께 적용한다. HWP5는 네이티브 그림 삽입 위치의 레코드와 BinData를 차트로 바꾸고, HWPX는 네이티브 텍스트 삽입 위치의 런에 차트와 OLE 대체 개체를 등록한다.

소스에서 빌드할 때는 이 디렉터리에서 `npm ci`, `npm run build`, `npm test`를 실행한다. 빌드에는 Python 3, 통합 테스트에는 tar와 rhwp가 필요하다. 배포용 압축 파일은 Node.js 번들, 템플릿과 라이선스를 포함한다.
