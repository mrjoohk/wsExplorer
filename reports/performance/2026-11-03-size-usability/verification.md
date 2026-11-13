# 용량 탐색 사용성 검증

2026-11-03 · `0.1.0-preview.6` · Windows x64 자체 포함 배포본.

## 결과

- 빌드 성공, 오류 0개와 기존 분석기 경고 6개. [빌드](build.log)
- Core 36 + Windows 99 + STA UI 23 = **158개 통과**, 실패/건너뜀 0개. [전체 테스트](tests.log)
- 실제 WPF 배포본에서 내부 분석, 용량순 체크박스, 정렬 설정 저장, 숨겨진 항목의 구성 합계, 펼침 유지, 깊은 파일 선택을 확인했다. [원시 결과](smoke.json), [화면](smoke.png)
- 배포 폴더의 coreclr.dll을 직접 로드했으며 런타임은 10.0.14다. 별도 .NET/SQLite 설치 없이 실행한다.

## 우선 처리와 구성 합산

자동 DFS의 묶음 휴식 지점에서 선택 분석을 같은 메타데이터 작업자로 실행한 뒤, 같은 세대·열거 위치·소계로 돌아온다. 선택 분석끼리는 FIFO이며 중첩 선점하지 않는다. 자동 묶음당 한 요청을 처리하고 선택 분석 시간을 자동 실행 시계에서 제외한다. 막힌 OS 호출은 반환 전까지 선점하지 못한다.

깊은 경로 fixture에서 두 선택 분석의 FIFO, 자동 결과 650개 파일/777개 확인 항목, 동일 물리 작업자·동일 세대·각 인덱스 Begin 1회·루트 최종 통지 1회를 검사했다. 개별 DFS 최대 128 프레임과 두 DFS의 합계 최대 256 프레임을 검증했다. 실제 최대 중첩 개수는 선점 순간에 따라 달라진다. 전경 양보·계산 해제·취소·소유 프로젝트 무효화와 늦은 결과 폐기도 포함한다.

기존 순회에서 다음 세 구성을 상호 배타적으로 합산하며 추가 순회하지 않는다.

- 일반 직계 폴더: 내부의 지원 파일 전체를 포함한다. 내부 숨김 항목도 이 폴더 안에 둔다.
- 일반 직접 파일: 해당 폴더에 직접 있는 비숨김 파일이다.
- 숨김 직계 항목: 숨김 폴더의 전체 재귀 합계 또는 숨김 파일 크기다. Windows Hidden 속성을 기준으로 하며 점 이름만으로 숨김으로 판단하지 않는다.

세 구성의 합은 같은 관측의 논리 바이트 합계다. 부분 관측은 하한으로 표시하고 확정 비율을 보류한다. 자동 프로젝트가 끝나기 전에 저장된 자식 폴더 구성이 노출되지 않는 것도 검사했다. 실제 UI fixture는 폴더 79 B + 직접 파일 21 B + 숨김 11 B = **111 B**이며, 숨김 표시를 끈 상태에서도 구성 요약에 숨김 11 B가 표시된다.

SQLite 스키마 1→2 이전은 기존 행을 보존하고 nullable JSON 구성 열을 추가한다. 구성의 재개방·세대 보호·기존 행 보존·손상 JSON·미래 스키마 거절을 검사했다. 시험 중 드러난 진단 로그 정리 경합은 명시적 DrainAsync 후 읽기/삭제하도록 고쳤으며 앱 종료의 기존 2초 대기 상한은 유지한다.

## 정렬과 성능

정렬은 현재 트리에 표시된 형제 항목에만 적용한다. 완료 수치 우선 내림차순, 동률 이름순, 미완료/부분은 뒤, 제한 안내는 맨 아래다. 부모별 80ms 타이머로 정렬 요청을 묶고 기존 노드를 Move한다. 1,000개 폴더와 표시 제한 안내, 선택/확장/노드 동일성, 토글 시 추가 조회·열거·계산이 없음을 검사했다. 실제 체크박스와 UI 상태 파일 저장도 확인했다.

실제 WPF, 50개 프로젝트, **자동 계산과 용량순 정렬 모두 켬**, 1200×800 DIP에서 각 3회 워밍업 후 30회 측정했다. [원시 데이터](performance.json)

| 항목 수 | 첫 레이아웃 P95 | 전체 레이아웃 P95 |
|---:|---:|---:|
| 1,000 | 86.937 ms | 276.642 ms |
| 10,000 | 344.056 ms | 2,742.605 ms |

Dispatcher 지연 P95 25.428 ms, 최대 157.763 ms. private bytes 181,456,896바이트(약 173.1 MiB). 초기 측정 기준을 통과했다. 목록 레이아웃 준비 시간이며 전체 용량 계산이나 우선 요청의 응답 시간 측정값은 아니다. 창은 화면 밖에서 렌더했고 OS 캐시는 비우지 않았다. 이번 회차에는 외부 프로세스 IO 영향 시험을 다시 실행하지 않았으며, 모든 장치·다른 앱에서 무영향을 보장하지 않는다.

## 배포와 재현

- [실행 ZIP](../../../artifacts/PWE-0.1.0-preview.6-win-x64.zip): 66,683,031바이트.
- SHA-256: `12AADAA253BFF6D2ABDC09B13D130967305E6F924A934D9CC4D6BA1E60A617FD`.
- [소스 지문](source-manifest.json): 소스·테스트·프로젝트 설정 96개. [게시 로그](publish.log)

```powershell
pwsh -File tools/dotnet.ps1 build ProjectWorkspaceExplorer.slnx --no-restore --verbosity quiet
pwsh -File tools/dotnet.ps1 test ProjectWorkspaceExplorer.slnx --no-build --no-restore --verbosity quiet
pwsh -File tools/dotnet.ps1 publish src/PWE.App/PWE.App.csproj --configuration Release --runtime win-x64 --self-contained true --no-restore --output artifacts/publish/win-x64-preview6 --verbosity quiet
pwsh -File tools/verify-release.ps1 -Performance -PublishDirectory artifacts/publish/win-x64-preview6
```

기존 앱을 종료한 뒤 새 ZIP을 풀어 실행한다. 사용자 프로젝트에는 쓰지 않고 시험용 GUID 임시 폴더와 별도 검증 상태를 사용했다. 폴더 1,000개/파일 128개의 표시 상한은 유지하므로 정렬은 전체 항목의 전역 상위 목록을 뜻하지 않는다. 모든 Phase 0/1 인수가 끝난 MVP로 표시하지 않는다.
