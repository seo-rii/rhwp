# 글줄이 다음 쪽으로 이어지는 재난 서식

[PR #10958](https://github.com/edwardkim/rhwp/pull/10958)의 [쪽수 복원 후 남은 차이](https://github.com/seo-rii/rhwp/tree/f68e29e3a084aa8797b1bf3c95845db75cfdbe54/mydocs/pr/assets/issue_536/review-20261228-followup/reopen)를 검증했다. 제목을 늘려 저장한 HWPX를 한컴 2020 11.0.0.9172에서 전처리 없이 별도 인쇄했다. 2026-12-28 KST에 a6ad593fa33의 Native Skia와 [같은 커밋의 새 WASM Canvas2D](https://github.com/seo-rii/rhwp/actions/runs/52245566833)로 재개봉했다. 2022 호환, Print, PDFium 96 DPI, 반경 2px의 보정 전 실루엣 일치율이다. 제외 영역과 누락 쪽은 없다.

| 편집본 | 쪽 | Native 최저 | WASM 최저 |
|---|---:|---:|---:|
| 121-title1-hwpx | 3 | 98.22046% | 98.20670% |
| 121-title3-hwpx | 3 | 94.60473% | 94.49409% |
| 121-law-hwpx | 30 | 99.69055% | 99.66261% |

제목을 한 번 연장하면 첫 조각의 12행 오른쪽 칸에서 3번째 줄이 표를 닫는 선을 침범한다. 앞선 병합 칸이 이어지고 저장한 행의 선언 높이가 남은 공간을 넘을 때 종료선에 맞춰 다시 자른다. 이때 ‘주택과, 상수도과, 생활하수과’가 둘째 쪽으로 넘어간다. 제목을 세 번 연장한 표도 같은 기준으로 확인했다.

[산출 근거](analysis.md)와 [쪽 경계](bounds.tsv), [12행의 양쪽 칸 높이](geometry.tsv), [글줄이 속한 쪽](owners.tsv)을 참조한다. Native의 10개 글줄은 모두 인쇄본과 같은 쪽에 있다. [입력](inputs.tsv), [빌드](builds.json), [쪽별 원점수와 이미지 해시](pages.tsv)도 보존했다. 제목 편집본은 3f9fb219ce1을 비교 기준으로 썼다. 첨부한 첫 두 쪽 이미지에서 before는 해당 기준, print는 독립 인쇄본이다.

법안 30쪽은 1ad1638ceae에서 대조한 동일 입력과 인쇄본을 사용했다.
