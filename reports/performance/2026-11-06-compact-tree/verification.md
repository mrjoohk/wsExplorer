# 한 줄 트리와 선택 폴더 패널 검증

2026-11-06 · `0.1.0-preview.7` · Windows x64 자체 포함 배포본.

## 결과

- 빌드 성공, 보고된 오류/경고 0개. [이번 빌드 로그](build.log)
- Core 36 + Windows 99 + STA UI 25 = **160개 통과**, 실패/건너뜀 0개. [전체 회귀 검사](tests.log)
- 배포본의 실제 WPF 창에서 한 줄 트리, 선택 폴더 패널, 선택한 글자색 일치, 선택만으로 분석을 요청하지 않음, 명시적 버튼 실행을 확인했다. 기존 비율·숨김 합계·정렬과 저장·하위 파일 선택·Back도 통과했다. [원시 결과](smoke.json), [실제 화면](smoke.png)
- 런타임 10.0.14의 coreclr.dll을 배포 폴더에서 직접 로드했다.

## 변경과 확인 범위

트리의 각 행에는 glyph·이름·용량·비율 막대·온라인 상태만 둔다. 분석 버튼과 구성 Expander는 행에서 제거하고 선택한 폴더를 따르는 왼쪽 하단 패널로 옮겼다. 패널은 최대 240 DIP에서 스크롤하며, 파일/링크 또는 선택 없음에서는 숨긴다. 폴더를 선택하는 동작과 내부 분석 실행은 분리했다.

선택된 용량·보조 글자·glyph는 TreeViewItem.Foreground를 따른다. 선택 해제 시 용량의 비중 색상으로 돌아간다. 숫자와 이름의 실제 선택 글자색 일치도 검사했으며, 화면의 파란 선택 배경에서 흰색 글자가 표시됨을 확인했다. 색 막대는 비중 색상을 유지한다. 상태·구성의 세부 글자는 밝은 패널에서 읽는다.

새 STA UI 회귀는 선택/미선택 행에 Button·Expander가 없는 것, 단일 패널의 선택 연결, 선택 중 요청 수 0과 버튼 실행 후 요청 1, 컨테이너 전경색 변경 반영 및 정상 비중 색 복원을 확인한다. 버튼 AutomationPeer의 실행은 Dispatcher에서 처리되므로 완료를 기다린 뒤 관찰한다.

## 목록 성능

실제 WPF, 50개 프로젝트, 자동 계산/용량순 정렬 켬, 1200×800 DIP. 각 3회 워밍업 후 30회 측정했다. [원시 데이터](performance.json)

| 항목 수 | 첫 레이아웃 P95 | 전체 레이아웃 P95 |
|---:|---:|---:|
| 1,000 | 97.507 ms | 297.870 ms |
| 10,000 | 354.530 ms | 2,933.177 ms |

Dispatcher 지연 P95 26.594 ms, 최대 177.588 ms. private bytes 176,361,472바이트(약 168.2 MiB). 초기 측정 기준을 통과했다. 이는 목록 준비 시간이며 전체 용량 계산 시간은 아니다. 화면 밖 렌더와 캐시가 따뜻한 조건이고 외부 프로세스 영향은 이번 회차에 재측정하지 않았다.

## 배포

- [ZIP](../../../artifacts/PWE-0.1.0-preview.7-win-x64.zip): 66,684,869바이트.
- SHA-256: `9291E29881F8D86B61693F11EC8EFC63FEEE6881CBB056AD4B0D6C56D778BD78`.
- [소스 지문](source-manifest.json): 소스·테스트·프로젝트 설정 97개. [게시 로그](publish.log)
- 기존 앱을 종료하고 새 ZIP을 풀어 실행한다. 별도 .NET/SQLite 설치가 필요 없다.

```powershell
pwsh -File tools/dotnet.ps1 build ProjectWorkspaceExplorer.slnx --no-restore --verbosity quiet
pwsh -File tools/dotnet.ps1 test ProjectWorkspaceExplorer.slnx --no-build --no-restore --verbosity quiet
pwsh -File tools/dotnet.ps1 publish src/PWE.App/PWE.App.csproj --configuration Release --runtime win-x64 --self-contained true --no-restore --output artifacts/publish/win-x64-preview7 --verbosity quiet
pwsh -File tools/verify-release.ps1 -Performance -PublishDirectory artifacts/publish/win-x64-preview7
```

계산 엔진·인덱스·파일 작업 계약은 이번 UI 변경에서 수정하지 않았다. 검증은 생성한 GUID 임시 데이터와 별도 검증 상태를 사용했다.
