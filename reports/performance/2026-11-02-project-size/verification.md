# 프리뷰 .3 실행·성능 검증 — 2026-11-02

프로젝트 목록 순서의 단일 조사, 하위 소계 합산, 저장된 하위 폴더 용량·부모 비중 표시를 구현·검증했다. 전체 Phase 0 또는 Phase 1 MVP 완료 판정과는 구분한다.

## 빌드와 회귀

- .NET 10.0.403 Release 빌드 오류 0. 기존 테스트 analyzer 권고가 남을 수 있다. [빌드 기록](build.log)
- Core **36**, Windows **78**, STA UI **16**, 합계 **130개 통과**. 실패·건너뜀 0. [Core](core-tests.log), [Windows](windows-tests.log), [UI](ui-tests.log)
- Windows: A→B 순서, 직접 파일+자식+손자·빈 폴더 합계, 중복 합산 방지, 접힌 하위 결과 조회와 경로 검사 호출 불변, 시간/항목 구간 뒤 같은 세대 재개, 비활성·전경 pause, 제거·순서 변경·재연결·무효화의 이전 결과 거부, 캐시/프레임/배치 상한을 검증했다.
- 인덱스: SQLite 600행 저장·재열기·덮어쓰기·대소문자/한글 경로·세대/루트 검증·외부 쓰기 잠금 뒤 대기 취소를 시험했다. 인덱스 오류의 모든 프로젝트 종료 통지와 정지 중 불필요한 쓰기 없음도 회귀에 포함한다.
- UI: 부모 미완료·부분·0 B 비율, 늦은 조회/배치 병합, 구독 폐기, 설정/프로젝트 순서 연결, 실제 트리 헤더와 ProgressBar 단방향 바인딩을 검증했다. 실제 렌더 단계에서 읽기 전용 비율에 대한 기본 양방향 바인딩 문제를 찾아 고쳤다.
- 실행 스모크: **루트 100 B → 자식 70 B·70% → 손자 70 B·100%**, 숫자·색·막대, 밑줄, Back 및 외부 상태 저장·정상 종료 확인. 실제 DI의 SQLite 인덱스를 사용했다. [JSON](ui-smoke.json), [화면](ui-smoke.png)
- 자체 포함 배포의 coreclr.dll 로드를 관찰했다. [런타임](standalone-run.json), [소스 SHA-256](source-manifest.json), [라이브러리 버전](dependency-versions.json)

Windows SDK/네이티브 경로 핸들 시험은 실행 제한 밖의 같은 사용자 환경에서 수행했다. 앱이 관리자 실행을 요구한다는 의미는 아니다. 실제 사용자 프로젝트 대신 생성한 GUID 임시 fixture를 사용했다. 부분 검증을 전체 GUI/OS/UNC 인수로 확대 해석하지 않는다.

## 실제 WPF 목록

50개 프로젝트, 1,000/10,000개 목록, 1200×800 DIP 화면 밖 창, 각각 3회 워밍업+30회 측정. 자동 프로젝트 용량 조사를 켠 상태다. [원시 샘플](wpf-performance.json)

| 항목 | p95 |
|---|---|
| 1,000개 첫 layout / 전체 layout 준비 | 83.8 / 286.1 ms |
| 10,000개 첫 layout / 전체 layout 준비 | 191.7 / 2572.9 ms |
| Dispatcher 지연 | 26.5 ms, 최대 79.1 ms |

Private Bytes 157.5 MiB. 초기 측정 게이트 통과. 표시는 layout 준비 시간이며 물리 화면 presentation/FPS는 아니다. 모든 프로젝트의 전체 조사가 끝날 때까지의 처리량/완료시간을 측정한 시험은 아니다. Cold cache·100회 탐색 메모리 추이·초대형 트리·실제 UNC는 포함하지 않는다.

## 별도 프로세스 영향

6,000×1 KiB 임시 파일을 만든 뒤 동일 실행 파일의 **별도 정상 우선순위 프로세스**에서 메타데이터 조회와 4 KiB 열기·읽기·닫기를 측정했다. 중지→계산을 3번 반복해 각 모드 900개 샘플을 수집했다. 시작·JIT·50회 워밍업은 READY/GO 이전이다. [원시 샘플·CPU·메모리](process-impact.json), [정상 종료](process-exit.json)

| 작업 | 중지 p95 | 계산 p95 |
|---|---|---|
| 파일 메타데이터 조회 | 0.3542 ms | 0.3687 ms |
| 4 KiB 열기·읽기·닫기 | 0.3430 ms | 0.3323 ms |

모든 계산 구간에서 확인 항목 증가와 아직 실행 중인 조사 task를 확인했다. 두 번의 일시중지에서 카운터 불변, 재개 후 증가를 확인했고 물리 작업자 종료를 기다린 뒤 fixture를 정리했다. 전체 16개 논리 CPU로 정규화한 앱 CPU는 계산 구간 최대 0.183%였다. 이 수치는 검증 창도 포함한 관찰 구간 값이며 피크 보장값은 아니다.

이 캐시된 로컬 IO 조건에서 큰 외부 프로세스 지연 증가는 관찰하지 않았다. 한 머신·고정된 중지→계산 순서이며 캐시를 비우지 않았다. 다른 앱의 고부하·느린 HDD/USB·백신·전반적인 OS 지연까지 무영향을 보장하지 않는다. 전체 프로젝트를 조사하므로 펼친 일부 범위만 읽던 방식보다 총 IO와 대기 시간이 늘 수 있다.

## 동작과 남은 한계

- 첫 프로젝트가 크면 뒤 프로젝트가 기다린다. 현재 조사 이름·순번·완료 폴더 수를 표시한다.
- 30초/50,000항목은 실행 구간이며 소계를 버리지 않고 쉬었다 이어간다. 앱 종료 후 열거 위치 복원은 제공하지 않는다.
- 파일 변경은 해당 프로젝트 새 세대로 다시 조사한다. 하위 분기만의 증분 갱신은 아니다. 잠긴 OS 호출을 즉시 강제 취소할 수는 없다.
- 논리 용량이며 하드 링크는 경로마다 합산한다. 링크·cloud·네트워크 지원 제외와 부분 합계의 의미를 유지한다.
- SQLite는 앱 데이터 안의 폐기 가능한 결과 인덱스다. 저장소 오류에서도 탐색은 유지하며 디렉터리 결과 사용 불가를 표시한다. 런타임 라이브러리를 포함해 별도 DB 설치가 필요 없다.
- 삭제·폴더 변경·외부 Cut 등 기존 MVP 제한은 유지한다. [전체 사용 안내](../../../docs/user-guide.md), [현재 설계](../../../docs/folder-size-performance.md)

## 재현

```powershell
powershell -ExecutionPolicy Bypass -File tools/dotnet.ps1 build ProjectWorkspaceExplorer.slnx -c Release
pwsh -File tools/verify-release.ps1 -Performance -PublishDirectory artifacts/publish/win-x64-preview3
.\artifacts\publish\win-x64-preview3\PWE.App.exe --folder-size-test --data-root .\artifacts\size-test-state --report .\artifacts\size-impact.json
```

Core/Windows/UI 테스트는 각각의 테스트 실행기를 Release로 실행했다. 이 기록은 로컬 실행 결과이며 CI 결과가 아니다.
