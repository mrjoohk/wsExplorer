# Phase 0 → Phase 1 구현 계획

이 계획은 상세설계의 구현 인계다. 2026-11-02 현재 공통 계약·Core/Windows/WPF 연결과 개발 프리뷰 배포를 구현했으며, 135개 회귀 테스트 및 일부 실제 실행 검증을 완료했다. 아래 표는 전체 인수 범위와 의존성을 나타내며 현재 완료 판정은 [구현 상태](implementation-status.md)와 [검증 결과](../reports/phase0/2026-11-02/verification.md)를 따른다. Phase 0의 미검증 조건을 통과로 처리하거나 전체 MVP 완료로 선언하지 않는다.

GPT-6.1 Terra 병렬 구현의 파일 소유권·공통 계약·배치는 [병렬 구현 분해 검토](parallel-implementation-plan.md)를 따른다. 아래 M1 ID는 기능 인수 단위이며, 동시 writer 배정은 해당 문서의 PM 모듈 단위로 한다. 고정 포트에 대한 분리 구현과 실제 서비스 통합 완료는 구분한다.

## 1. 의존성과 진행 순서

```mermaid
flowchart TD
    P01[P0-01 실행 기반] --> P02[P0-02 Shell STA]
    P02 --> P03[P0-03 파일 작업]
    P02 --> P04[P0-04 recycle-only]
    P03 --> P05[P0-05 클립보드]
    P01 --> P06[P0-06 WPF 성능]
    P01 --> P07[P0-07 저장 복구]
    P03 --> P08[P0-08 동기화와 복구]
    P06 --> P08
    P07 --> P08
    P06 --> M01[M1-01 공통 기반]
    P07 --> M01
    M01 --> M02[M1-02 프로젝트 등록]
    M02 --> M03[M1-03 트리와 탐색]
    M03 --> M04[M1-04 파일 목록 UI]
    M04 --> M05[M1-05 기록과 상태 복원]
    M03 --> M06[M1-06 변경 감시]
    P08 --> M06
    P08 --> M03
    M04 --> M07[M1-07 Shell 파일 작업]
    P03 --> M07
    P04 --> M07
    P08 --> M07
    M07 --> M08[M1-08 클립보드]
    P05 --> M08
    M05 --> M09[M1-09 통합과 배포]
    M06 --> M09
    M08 --> M09
```

Phase 0의 실험 명세·상태·증거는 [phase-0-validation.md](phase-0-validation.md)를 따른다. 그림의 M1-07 삭제 부분은 P0-04의 안전성 검증 전 착수하지 않는다. 복사 등 이미 검증된 독립 부분은 별도로 진행할 수 있다.

초기 실행 순서는 SDK 준비 → P0-01 → Shell/성능/저장 검증 → P0-08 및 지원표 확정 → 검증된 계약을 제품에 통합하는 순서다. harness 코드를 검토 후 재사용하되 실험 전용 우회·fixture 경로를 제품에 남기지 않는다.

## 2. MVP 작업 계약

각 작업은 입력 계약이 확보된 뒤 시작한다. 하나의 공유 파일에는 한 명의 writer를 지정한다. 독립 작업을 나누더라도 public DTO·설정 schema 변경은 통합 담당자가 조정한다.

| 작업 | 입력·의존성 | 수정 범위/출력 | 완료 조건과 검증 |
|---|---|---|---|
| M1-01 공통 기반·저장·경로 정책 | P0-01/06/07, 확정된 DTO | Core 모델/Result/경로 정책, Windows JSON 저장, App DI, 단일 인스턴스 | 스키마/경계/backup/복구/revision 테스트, 제품 빌드. Core에 WPF/COM 의존 없음 |
| M1-02 프로젝트 관리 | M1-01 | ProjectRegistry, 등록/편집/해제/다시 연결 대화상자, 순서·팔레트 | AT-001~005/010/027. 등록 관리 서비스가 파일 변경 포트를 호출하지 않음 |
| M1-03 지연 트리·탐색 controller | M1-02, P0-06, P0-08의 취소 계약 | DirectoryReader, FolderNode VM, generation, 경계/reparse 처리 | AT-003/011/012/015/016. 빠른 전환에서 헤더/목록 소속 불일치 0건 |
| M1-04 목록·필터·열기·입력 | M1-03, P0-02의 Shell launcher 기반 | ListView/GridView, 정렬/필터, 선택/상태바, 속성/열기/경로 복사 | AT-015/021/023. 텍스트 편집 단축키 우선, 실제 템플릿 가상화 재확인 |
| M1-05 기록·프로젝트 전환·상태 복원 | M1-04 | NavigationSession, history, Breadcrumb, 마지막/펼침 상태 저장 | AT-010/022. 첫 배치 전 실패한 이동은 기록에 추가하지 않고 루트 밖 Up 차단 |
| M1-06 파일시스템 변경 감시 | M1-03, P0-08 | WatcherManager, LRU/상한, 디바운스, dirty 재조회, 오프라인/상위 fallback | AT-005/009/017. 감시 실패 안내, overflow 후 수렴, watcher 상한 준수 |
| M1-07 Shell 파일 작업·결과 UI | M1-04, P0-02/03/04, P0-08 중단 기록 계약 | IFileOperation adapter, validation, serial queue, progress, journal | AT-006~008/013/018/020. 데이터 hash, 개별 결과, recycle-only 지원표, 취소 후 미확정 처리 |
| M1-08 클립보드 상호 운용 | M1-07, P0-05 | ClipboardBridge/IDataObject lifetime, paste destination freeze | AT-019. 탐색기 양방향 시험, 부분 이동 성공 통지/이중 삭제 방지 |
| M1-09 통합·배포·사용 안내 | 모든 필수 M1 작업 | 실행 패키지, 사용자 매뉴얼, test report, 지원표, known issues | AT-001~023/026/027 전체 판정, 설치된 SDK 없는 별도 환경 실행, 회귀·오프라인 검증 |

표의 범위 표기는 작업 분해용이다. 테스트 원본 식별자와 판정은 [requirements.md](requirements.md)를 정본으로 삼는다. P0-08 결과가 M1-03에 필요하므로, fake 기반 탐색 개발은 가능하나 해당 실험 전 통합 완료로 표시하지 않는다.

## 3. 구현 시 공통 완료 조건

- 해당 요구사항의 정상/오류 경로를 실제 결과로 확인한다. 경로·세대·부분 성공·저장 손상 등 오류를 재현할 수 있는 테스트를 우선한다.
- 수정 후 맞는 범위의 build/test를 실행한다. 문서만 바뀐 작업에는 불필요한 제품 테스트를 추가하지 않는다.
- 파일 작업 통합 테스트는 생성 fixture와 격리한 앱 데이터에서 실행한다. 사용자 프로젝트 파일을 테스트 대상으로 선택하지 않는다.
- 테스트 double로 검증한 로직과 실제 Windows Shell/volume에서 확인한 동작을 보고서에서 구분한다.
- 실패·미실행·제한 지원을 분리하여 기록한다. 기능을 비활성화했다면 인수 충족 여부도 함께 밝힌다.
- 구현 중 설계 변경은 현재 문서와 결정 기록을 함께 갱신한다. 의미 없는 매 교환 로그나 별도의 추적 대장을 자동 도입하지 않는다.

예정 솔루션이 생성된 뒤 사용할 기본 검증 명령은 다음과 같다. 현재 실행 가능한 제품 명령으로 보고하지 않는다.

```powershell
dotnet --info
dotnet restore ProjectWorkspaceExplorer.slnx
dotnet build ProjectWorkspaceExplorer.slnx -c Release --no-restore
dotnet test tests/PWE.Core.Tests/PWE.Core.Tests.csproj -c Release
dotnet test tests/PWE.Windows.Tests/PWE.Windows.Tests.csproj -c Release
dotnet test tests/PWE.UiTests/PWE.UiTests.csproj -c Release
dotnet publish src/PWE.App/PWE.App.csproj -c Release -r win-x64 --self-contained true -o artifacts/publish/win-x64
```

자동 검사와 배포(2026-12-14):

- **CI**(`.github/workflows/ci.yml`): main push와 PR마다 GitHub의 `windows-latest`에서 위 restore → Release build → 전체 test를 돌린다(Core·Windows Shell·STA UI). 테스트는 `tools/ci-test.ps1`로 돌린다. 실패한 테스트가 있으면 전체를 한 번 더 돌리고, 첫 실행의 실패는 경고 주석으로 남긴다(GitHub 실행기에서 시간 제한 시험이 4번 중 2번 간헐 실패, 2026-12-14). 두 번째 실행의 실패와 테스트 호스트 중단만 작업을 실패시킨다. 첫 실행 경고가 반복되면 해당 시험의 시간 의존성을 고친다.
- **릴리스**(`.github/workflows/release.yml`): `v<Version>` 태그를 push하면 같은 검사 뒤 self-contained win-x64를 게시하고, `tools/verify-release.ps1`(전역 .NET을 막고 스모크 시험, 패키지 안 런타임 확인)을 통과해야 ZIP과 `.sha256`을 GitHub Release에 올린다. 버전에 `-`가 있으면 사전 릴리스로 표시한다.
- 순서: `Directory.Build.props`의 `<Version>`을 올려 커밋·push → CI 통과 확인 → `git tag v<Version>` 후 `git push origin v<Version>`. 태그와 `<Version>`이 다르면 릴리스 작업이 실패한다.
- 로컬 확인: Windows PowerShell 5.1에서도 `powershell -ExecutionPolicy Bypass -File tools/verify-release.ps1 -PublishDirectory <게시 폴더>`로 같은 검증을 돌린다.

GUI/STA/사용자 입력이 필요한 테스트와 VM 전용 파괴 조건 시험은 실행 방법·필요 환경을 별도로 제공한다. 일반 단위 테스트 실행만으로 그 항목들이 통과했다고 간주하지 않는다.

## 4. Phase 1 최종 인수와 전달물

MVP는 최소 두 개 로컬 볼륨의 프로젝트 탐색과 기본 파일 작업을 실제로 수행하고, 프로젝트 메타데이터 비침습성·오류 격리·재실행 복원을 확인한 상태여야 한다.

| 전달물 | 수용 기준 |
|---|---|
| 소스·솔루션 | .NET 10 SDK로 복원/Release 빌드 재현, package/SDK 버전 고정 |
| 실행 패키지 | 우선 후보는 self-contained win-x64 폴더 ZIP. P0에서 확정하고 깨끗한 Windows 사용자 환경에서 확인 |
| 사용자 매뉴얼 | 등록/해제와 실제 삭제 차이, 프로젝트 전환, 기본 작업, 복구/제한 안내 |
| 설정·아키텍처 문서 | 실제 구현과 동기화된 현재 문서, schema 및 migration 정책 |
| 테스트 보고서 | 환경·버전·시나리오·결과·성능 분포, 실패/NotRun/지원 제한 포함 |
| 알려진 문제 | 재현 조건, 영향, 우회 방법, 미해결 안전 조건 |
| 후속 백로그 | 사용 빈도와 불편 사례를 바탕으로 우선순위 결정 |

Phase 0의 초기 성능 임계값이 실측에 따라 바뀌었으면 최초 값·변경 이유와 승인된 제품 기준을 함께 전달한다. ‘파일 작업 가능’이라는 단일 문구로 UNC/휴지통/클립보드 제한을 대체하지 않는다.

## 5. 이후 확장 순서

실사용에서 가장 반복되는 전환·탐색 동작을 먼저 개선한다. 다음 순서는 초기 가설이며 사용 관찰 후 조정한다.

| 작업 | 기능 | 기존 설계 접점/범위 |
|---|---|---|
| B2-01 | 같은 상대 경로로 프로젝트 전환 | Location+PathPolicy 재사용, 없는 경로 안내 — **구현됨**(2026-12-07, 사용자 요청으로 선행): **⇄ 프로젝트 ▾**·Alt+PageDown/PageUp·트리 루트 메뉴, 없으면 가장 가까운 상위 폴더/루트/취소 선택. AT-024 중 즐겨찾기 부분은 B2-05 |
| B2-02 | 탭과 프로젝트 빠른 전환 | NavigationSession 분리, 탭별 history/filter/generation — **탭 구현됨**(2026-12-07, 사용자 요청으로 선행): 탭별 `NavigationController`, 파일 목록 왼쪽 세로 탭 목록, 저장·복원 |
| B2-03 | 프로젝트/전체 이름 검색·확장자·취소 | 별도 SearchService, 소속 ID와 상대 경로 결과 — **구현됨**(2026-12-07, 사용자 요청으로 선행): `FileSearchService`, 찾기 창. AT-025는 자동 테스트로 확인, 큰 실제 저장소·네트워크 프로젝트 속도는 미측정 |
| B2-04 | 프로젝트 정렬 드래그·파일 드롭 | 기존 Shell/Clipboard 정책을 사용, 별도 작업 엔진 금지 — **구현됨**(2026-12-08): 목록·트리 끌어 놓기(왼쪽 버튼 복사, 오른쪽 버튼 복사/이동 메뉴), 밖으로는 복사만, 프로젝트 행 끌어 순서 변경. ADR-018 |
| B2-05 | 즐겨찾기·정렬 옵션·격자 뷰 | versioned UI/settings 모델, 가상화 재검증 — **즐겨찾기 구현됨**(2026-12-08): `ui-state.json`의 `favorites`, **★ 즐겨찾기 ▾**·Ctrl+D·트리/목록 우클릭, 없으면 상위 폴더/루트/취소. **정렬 옵션·아이콘 보기 구현됨**(2026-12-08): 보기 메뉴, 폴더 먼저·숫자 순서, 가상화 타일 패널 |
| B2-06 | 양쪽 패널 | 두 NavigationSession, 단일 파일 작업 큐 — **구현됨**(2026-12-07, 사용자 요청으로 선행): 오른쪽 `SecondPaneViewModel`, 패널 간 파일 복사·이동, 폴더 복사(하위 트리 검사 뒤, 이동은 제외) |
| B2-07 | 네트워크 배포(SMB 우선) | 별도 DeploymentService·배포 큐, 탐색 원격 슬롯과 분리. 단계 D1~D5는 [네트워크 배포 설계](network-deployment-design.md) |
| Phase 3 | VS Code/Codex/Terminal/Git 등 도구 연동 | 실제 CLI 버전 확인 후 명시적 실행 어댑터 — **터미널 열기·Git 상태 구현됨**(2026-12-14, ADR-019): 우클릭·더 보기의 터미널 열기(Windows Terminal → PowerShell 7 → Windows PowerShell), 트리 프로젝트 행의 브랜치·변경 수. Codex 등 다른 도구는 남음 |
| Phase 4 | 내용 색인·차이 비교·다중 Workspace | 실제 수요/데이터 규모와 인덱스 위치 정책부터 검토 |

MVP에 현재 폴더 필터가 있으므로 Phase 2의 검색은 범위가 다른 기능이다. 검색·탭을 위해 Phase 0의 안전성 또는 성능 게이트를 생략하지 않는다.
