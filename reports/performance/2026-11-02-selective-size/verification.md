# 선택 폴더 내부 분석 검증

2026-11-02 · `0.1.0-preview.5` · Windows x64 자체 포함 배포본.

## 결과

- 빌드 성공. 기존 테스트의 분석기 경고 6개, 오류 0개. [빌드 로그](build.log)
- Core 36개 + Windows 89개 + STA UI 20개 = **145개 통과**, 실패/건너뜀 0개. [테스트 로그](tests.log)
- 배포본의 실제 WPF 창에서 분석 버튼을 AutomationPeer로 실행하고, 선택 폴더 직계 비율·깊은 파일 비율·실제 부모로 파일 선택·기존 루트 비율 유지·외부 상태 저장을 확인했다. [원시 결과](smoke.json), [화면](smoke.png)
- `coreclr.dll`을 배포 폴더에서 로드했으며 런타임은 10.0.14다. SDK는 10.0.403이다. 별도 런타임·SQLite 설치가 필요 없다.

## 검증한 동작

- 기본 자동 결과는 프로젝트 루트와 직계 항목만 유지한다. 펼치기만 해서는 내부 분석을 요청하지 않는다.
- 임의 깊이 폴더를 명시적으로 요청하면 선택 폴더와 직계 폴더/파일만 결과로 공개한다. 내부 재귀 파일 길이는 합계에 포함한다.
- 선택 결과와 기존 프로젝트 관측은 별도 ID·리비전으로 저장한다. 자식은 같은 분석의 부모 합계를 분모로 사용한다. 프로젝트 합계는 선택 재분석으로 덮어쓰지 않는다.
- 조사 중에는 자식 결과·비율을 공개하지 않는다. 일시중지·중복 요청 합치기·취소·새 리비전 재분석·프로젝트 무효화를 검사했다.
- 현재 자동 프로젝트 → 요청 FIFO → 다음 자동 프로젝트 순서와 원래 등록 프로젝트/상대 경로를 사용한 경로 검사를 확인했다.
- 기본 최대 32개 범위와 대기열 거절을 검사했다. OS 호출이 막힌 동안 400회 취소/재요청해도 이전 완료 영역의 정리가 누락되지 않는다.
- 실제 SQLite 저장과 재시작 후 이전 세션 영역의 삭제·현재 프로젝트 결과 유지를 확인했다.
- 실제 메뉴 명령 바인딩·트리 렌더를 검사했으며, 분석 버튼의 Enter와 일반 파일 열기의 키 처리를 분리했다.

## WPF 목록 성능

50개 프로젝트, 자동 용량 계산 켬, 1200×800 DIP의 실제 WPF 컨트롤에서 각 3회 워밍업 후 30회 측정했다. 이는 **목록 레이아웃 준비 시간**이며 전체 폴더 용량 계산 완료 시간은 아니다. [원시 결과](performance.json)

| 항목 수 | 첫 레이아웃 P95 | 전체 레이아웃 P95 |
|---:|---:|---:|
| 1,000 | 79.759 ms | 251.641 ms |
| 10,000 | 310.710 ms | 2,568.112 ms |

Dispatcher 지연 P95 23.486 ms, 최대 149.753 ms. 프로세스 private bytes 173,309,952바이트(약 165.3 MiB). 초기 측정 기준을 통과했다. 최종 두 줄 폴더 행 UI를 포함한다.

선택 분석도 기존 메타데이터 작업자 하나와 기존 낮은 우선순위 인덱스 작업자를 공유한다. 이번 회차에는 외부 프로세스 IO 부하 시험을 다시 실행하지 않았다. 이전 반복 전체 조사 부하 측정은 [프리뷰 .4 기록](../2026-11-02-shallow-size/verification.md)을 따른다. 모든 디스크·다른 앱 부하에서 무영향이나 동일 지연을 보장하지 않는다.

## 배포와 재현

- [실행 ZIP](../../../artifacts/PWE-0.1.0-preview.5-win-x64.zip): 66,676,503바이트, 409개 항목. 앱·Core·Windows 어셈블리, coreclr.dll, e_sqlite3.dll 포함을 확인했다.
- SHA-256: `94B396E461CD8509FF8AB913F8AFF282879F6F6E13F0FD15E628BF9ABF68197A`.
- [소스 지문](source-manifest.json): 소스·테스트·프로젝트 설정 94개 파일.
- [게시 로그](publish.log). 사용 중인 이전 앱을 종료한 뒤 새 ZIP을 풀어 실행한다.

```powershell
pwsh -File tools/dotnet.ps1 build ProjectWorkspaceExplorer.slnx --no-restore --verbosity quiet
pwsh -File tools/dotnet.ps1 test ProjectWorkspaceExplorer.slnx --no-build --no-restore --verbosity quiet
pwsh -File tools/dotnet.ps1 publish src/PWE.App/PWE.App.csproj --configuration Release --runtime win-x64 --self-contained true --no-restore --output artifacts/publish/win-x64-preview5 --verbosity quiet
pwsh -File tools/verify-release.ps1 -Performance -PublishDirectory artifacts/publish/win-x64-preview5
```

검증 데이터는 별도 GUID 임시 폴더와 프로젝트 안 검증 상태 폴더를 사용했다. 사용자 프로젝트의 파일을 수정하지 않았다. 실제 데이터 변화 중 원자적 스냅샷은 아니며, 숨김 항목·표시 제한·반올림 때문에 화면에 보이는 행의 합이 전체와 다를 수 있다.
