# GPT-6.1 Terra 병렬 구현 분해 검토

- 기준일: 2026-10-31
- 상태: 구현 분해 검토 완료 후 구현 착수. 정형적인 저장·경로·감시·화면은 GPT-6.1 Terra, 난도가 높은 Shell·클립보드·비동기 탐색·실제 Windows 검증은 GPT-6.1 Sol에 배정했다. 최신 실적은 [구현 상태](implementation-status.md)를 따른다.
- 기준 문서: [상세설계](detailed-design.md), [데이터 설계](data-schema.md), [Phase 0 검증](phase-0-validation.md), [MVP 구현 계획](implementation-plan.md)

## 1. 검토 결론

공통 계약을 먼저 고정한 뒤, 정형적인 모듈을 여러 GPT-6.1 Terra 작업자에게 나눠 구현하는 방식이 적합하다. 기존 M1 작업은 사용자 기능과 통합 완료를 기준으로 묶여 있으므로 그대로 동시 배정하지 않는다. 한 M1 작업 안에 있는 저장·경로·UI·Shell의 파일 소유권을 아래 모듈 단위로 분리한다.

판단 축은 두 개다. 새로운 설계가 필요한지와, 기존 계약만으로 안전하게 구현 가능한지는 다르다. Shell은 표준 API를 사용하지만 삭제·부분 실패·클립보드 완료 효과는 실험이 필요한 영역이다. 새로운 알고리즘을 발명할 필요가 없다는 이유로 검증을 생략하지 않는다.

| 구분 | 대상 | 담당 방식 |
|---|---|---|
| 규칙이 정해진 구현 | schema 검증, JSON 저장, 등록 CRUD, 정렬/필터, history, watcher debounce, 기본 View | 계약 수락 후 Terra 독립 구현 |
| 명세는 있지만 실행 검증 필요 | Windows 실체 검사, 열거의 IO 제한, Shell COM/결과, WPF 가상화 | Terra가 전용 harness와 구현을 담당하고 메인이 실측·통합 판정 |
| 비교와 설계 결정 필요 | COM 래퍼 선정, recycle-only 지원 범위, UNC 프로세스 격리, 다른 트리 컨트롤 채택 | 메인이 결정을 소유. Terra에는 입력·대조 조건을 고정한 조사/실험을 위임 |
| 공유 통합 지점 | DTO·포트·오류 enum·프로젝트/패키지 설정·DI·MainWindow | 메인 단일 writer |

현재 런타임의 동시 실행 한도는 메인 포함 4개이므로 **메인 1개 + Terra/Sol 작업자 합계 최대 3개**를 사용한다. 작업 모듈이 12개여도 12개를 한꺼번에 실행하지 않는다. 작업자는 추가 에이전트를 생성하지 않는다.

## 2. 병렬 착수 전 공통 기반 C0

C0는 메인이 소유하는 공통 기반이며 현재 DTO·포트·프로젝트의 실제 C# 선언과 빌드를 완료했다. 아래 표는 이후 계약 변경 및 재개 시에도 유지할 수락 조건이다. 모듈별 구현·실행 검증 상태는 구현 상태 문서를 따른다.

| 고정 대상 | 수락 조건 |
|---|---|
| SDK·솔루션 | .NET 10 SDK 준비, P0-01 실행 기반 확인. .slnx/.csproj/global.json/패키지 버전 단일 소유 |
| 공통 DTO | Location, Project/Workspace/UI 상태, StateVersion, FolderDescriptor, DirectoryQuery/Batch, NavigationSnapshot, 파일 작업·journal DTO의 전체 선언이 컴파일됨 |
| 오류·상태 | AppError/Result, load 상태, 항목 결과와 전체 결과 우선순위, 취소/미확정의 차이 명시 |
| 저장 포트 | IStateStore, validator/sanitizer, 복구 후보 조회·적용, 공통 원자적 JSON 게시 기능의 계약 확정 |
| 경로 포트 | 순수 경로 규칙, 읽기 전용 Windows 실체 probe, IPathPolicy 조합 책임 분리. 중첩 경고 확인 요청도 DTO로 표현 |
| 탐색 포트 | IDirectoryReader, INavigationController, 트리 자식 로더, 목록 투영, 감시 lease/무효화 이벤트의 타입·스레드·수명 확정 |
| 파일 작업 포트 | Shell 실행 어댑터, 작업 coordinator, IOperationJournal, IShellLauncher, IClipboardBridge의 경계 확정 |
| fixture·테스트 기반 | fake reader/store/probe/Shell executor, 임시 루트/시계 helper를 공통 테스트 담당자가 작성. 모듈마다 다른 의미의 fake를 중복 정의하지 않음 |

`PWE.Core/Domain/` 및 `PWE.Core/Abstractions/`의 공통 타입은 메인만 수정한다. 하위 에이전트는 없는 타입을 임의로 생성하거나 동일한 Result/Location/enum을 자기 폴더에 복제하지 않는다. 포트 변경이 필요하면 변경 이유·호출자 영향을 메인에게 반환한다. 메인이 변경하고 의존 작업자에게 새 기준점을 전달한다.

탐색 스냅샷은 불변 값이며 Core에 Dispatcher·WPF 컨테이너가 들어가지 않는다. `FolderDescriptor`는 Core 데이터, `FolderNodeViewModel`은 App의 펼침·선택·바인딩 상태다. 감시는 lease가 붙은 위치 무효화만 내보내고 화면 컬렉션을 직접 수정하지 않는다. 자세한 계약은 상세설계 4.3절을 따른다.

## 3. 비중복 구현 모듈

아래 경로는 프로젝트 루트 기준 예정 경로다. 모듈 소유권은 하위 파일 전체에 적용하되 공통 타입·프로젝트 설정·App 통합 파일은 제외한다. 제품 어셈블리는 기존 세 개를 유지하며, 병렬화를 위해 모듈마다 DLL을 만들지 않는다.

| 모듈 | 구현 책임·소유 경로 | 고정 입력 / 필수 검증 |
|---|---|---|
| PM-01 경로 정책 | `src/PWE.Core/Application/Paths/`, `src/PWE.Windows/FileSystem/Identity/` | 경로·probe 포트 → 정규화/경계/실체 검사. 탈출·중복·중첩·AppData 겹침·reparse·오프라인 검증 |
| PM-02 상태 검증·JSON 저장 | `src/PWE.Core/Application/StateValidation/`, `src/PWE.Windows/Persistence/Configuration/`, `src/PWE.Windows/Persistence/Atomic/` | DTO·순수 경로 규칙 포트·validator/store/복구 계약 → schema 검증, UI sanitizer, 게시/backup/recovery. 상대 경로 검증은 PM-01 규칙을 호출하며 경로의 Windows 실체 조회는 하지 않음. 외부 수정 hash·손상·높은 버전·저장 중단 검증 |
| PM-03 디렉터리 열거 | `src/PWE.Windows/FileSystem/Enumeration/` | DirectoryQuery/Batch·경로 포트 → 직계 항목 스트림·로컬/원격 제한 큐. 부분 오류·backpressure·취소 무시 IO의 슬롯 보존 검증 |
| PM-04 프로젝트 등록 | `src/PWE.Core/Application/Projects/` | registry·store·읽기 전용 probe → 등록/별칭/순서/해제/재연결. 저장 실패 시 상태 불변, 파일 변경 포트 호출 0건 |
| PM-05 탐색·목록 투영 | `src/PWE.Core/Application/Navigation/`, `src/PWE.Core/Application/Listing/` | reader·tree loader·snapshot → generation/history/트리 데이터 캐시/필터·정렬. 늦은 성공·오류·부분 실패·stale filter 검증 |
| PM-06 변경 감시 | `src/PWE.Windows/Watching/` | monitor·lease·invalidation 계약 → 제한 watcher·debounce/dirty. overflow·열거 중 변경·상한·구독 해제 검증. Controller 파일은 수정하지 않음 |
| PM-07 작업 기록·진단 | `src/PWE.Windows/Persistence/Journal/`, `src/PWE.Windows/Diagnostics/` | journal DTO·공통 게시 포트·시계 → Started/완료/미확인·보존. 시작 기록 실패·결과 기록 실패·순환·민감 경로 검증 |
| PM-08 Shell 실행 | `src/PWE.Windows/Shell/Runtime/`, `src/PWE.Windows/Shell/Interop/`, `src/PWE.Windows/Shell/FileOperations/` | 고정 요청·진행/개별 결과 → 전용 STA/COM·Shell queue/콜백. P0-02~04 실측 필수. coordinator와 clipboard는 작성하지 않음 |
| PM-09 파일 작업 조정 | `src/PWE.Core/Application/Operations/` | path policy·journal·Shell executor → 요청 고정/직렬화/결과 집계/재조회 신호. 혼합 결과·미확정 우선·중도 취소·journal 실패 검증 |
| PM-10 Shell 열기·아이콘 | `src/PWE.Windows/Shell/Launch/`, `src/PWE.Windows/Shell/Icons/` | launcher·아이콘 DTO·검증된 STA runtime → 기본 열기/위치/속성/아이콘 캐시. 특수 문자·오류·핸들 수명 검증 |
| PM-11 WPF 표현 | `src/PWE.App/Views/`, `src/PWE.App/ViewModels/`, `src/PWE.App/Behaviors/` | registry/nav/monitor/operations 포트 → 기능 View·VM·입력 전달. FolderNodeViewModel 소유. MainWindow/App/DI는 제외. 실제 템플릿·단축키·컨텍스트 일치 검증 |
| PM-12 클립보드 | `src/PWE.Windows/Shell/Clipboard/` | clipboard DTO·UI STA 수명·작업 결과 → CF_HDROP/의도/완료 통지. P0-05 양방향·부분 실패·이중 삭제·owner 교체 검증 |

PM-02만 원자적 JSON 게시를 구현하고 PM-07은 그 포트를 사용한다. PM-07이 별도 파일 교체 엔진을 만들지 않는다. PM-01이 경로 판단을 소유하고 PM-04/03/09는 그 포트를 호출한다. PM-08만 Shell 네이티브 실행을 구현하고 PM-09는 실제 파일을 직접 복사·삭제하지 않는다.

UI를 트리 담당/목록 담당으로 즉시 쪼개지 않는다. 현재 화면은 하나의 snapshot, 선택 상태, 명령 라우팅을 공유하므로 PM-11 한 명이 기능 View/VM을 소유하는 편이 충돌 비용이 작다. 이후 View 간 계약이 안정되고 작업량이 충분할 때 별도 파일 집합으로 나눌 수 있다.

테스트 수정 범위는 아래처럼 고정한다. 테스트 프로젝트 파일·공통 fixture는 메인 소유다. 두 에이전트가 같은 테스트 파일을 수정하지 않는다.

| 모듈 | 배타적 테스트 경로 |
|---|---|
| PM-01 | `tests/PWE.Core.Tests/Paths/`, `tests/PWE.Windows.Tests/Identity/` |
| PM-02 | `tests/PWE.Core.Tests/StateValidation/`, `tests/PWE.Windows.Tests/Configuration/`, `tests/PWE.Windows.Tests/Atomic/` |
| PM-03 | `tests/PWE.Windows.Tests/Enumeration/` |
| PM-04 | `tests/PWE.Core.Tests/Projects/` |
| PM-05 | `tests/PWE.Core.Tests/Navigation/`, `tests/PWE.Core.Tests/Listing/` |
| PM-06 | `tests/PWE.Windows.Tests/Watching/` |
| PM-07 | `tests/PWE.Windows.Tests/Journal/`, `tests/PWE.Windows.Tests/Diagnostics/` |
| PM-08 | `tests/PWE.Windows.Tests/ShellExecution/` |
| PM-09 | `tests/PWE.Core.Tests/Operations/` |
| PM-10 | `tests/PWE.Windows.Tests/ShellLaunch/`, `tests/PWE.Windows.Tests/Icons/` |
| PM-11 | `tests/PWE.UiTests/Presentation/` |
| PM-12 | `tests/PWE.Windows.Tests/Clipboard/` |

모듈 간 통합·전체 인수 테스트는 메인 또는 별도 지정한 검토자 한 명이 `tests/PWE.Windows.Tests/Integration/`, `tests/PWE.UiTests/Acceptance/`를 소유한다.

## 4. 실행 배정과 의존 조건

### 4.1 Phase 0의 첫 병렬 배정

최초 착수 당시에는 .NET 10 SDK와 솔루션이 없었으며 현재는 준비를 완료했다. 다음 표는 P0-01 이후의 독립 실험 배정 기준이다. 현재 수락된 결과는 재사용하고 미검증 시나리오만 이어서 수행한다.

| 슬롯 | 배정 작업 | 배타적 작업 경로 |
|---|---|---|
| A | GPT-6.1 Sol: P0-02 Shell interop/STA 실험 | `tools/phase0/shell/`, 관련 전용 테스트 |
| B | Terra/메인: P0-06 WPF 실제 템플릿·가상화 실험 | 실제 App의 Composition/PerformanceRunner 및 전용 실행 기록 |
| C | GPT-6.1 Terra: P0-07 외부 설정 저장·중단·복구 실험 | Persistence 및 관련 전용 테스트 |
| 메인 | 공통 계약·fixture, 판단 수집·빌드·통합 | 솔루션/프로젝트 설정·공통 DTO·보고서 정본 |

그 뒤 P0-03은 Shell 기반 수락 후, P0-04는 격리 환경과 삭제 계약 준비 후, P0-05는 P0-03 후 진행한다. P0-08은 P0-03/06/07 결과를 받아 수행한다. Shell 실험 산출물의 writer는 한 명으로 유지하고 다른 실험자는 별도 scenario 파일만 작성한다.

P0-06/08의 fake와 harness는 제품 Navigator가 완성되지 않아도 동작을 검증할 수 있어야 한다. harness를 위해 제품 전체를 선행 구현하는 순환 의존을 만들지 않는다. 실제 제품 통합 후에는 같은 계약·템플릿이 유지되는지 필요한 범위로 재확인한다.

### 4.2 MVP 모듈의 초기 배정안

아래 배치는 C0와 각 모듈에 필요한 Phase 0 결과가 수락된 뒤의 예시다. 동일 배치 안에 있는 작업도 고정 포트에 대해서만 독립 구현한다. 구체 의존 구현이 아직 없으면 fake로 검증하며 실제 연결은 제공자 모듈 수락 후 수행한다.

| 배치 | 작업자 A | 작업자 B | 작업자 C | 메인 |
|---|---|---|---|---|
| W1 | PM-01 경로 정책 | PM-02 상태·저장 | PM-03 열거 | 공통 계약 준수·단위 결과 수집 |
| W2 | PM-04 등록 | PM-05 탐색·투영 | PM-07 journal·진단 | workspace/UI lifecycle 조립, W1 통합 |
| W3 | PM-06 감시 | PM-08 Shell 실행 | PM-11 표현 | App/MainWindow·DI·상태 복원 조립 |
| W4 | PM-09 작업 조정 | PM-10 열기·아이콘 | PM-12 클립보드 | 작업·UI 연결, 실제 Windows 통합 |
| 마감 | 독립 검토 또는 필요한 수정 | 독립 검토 또는 필요한 수정 | 독립 검토 또는 필요한 수정 | 인수·배포·지원표·문서 갱신 |

핵심 의존성은 PM-02 ← PM-01의 순수 규칙 포트, PM-03 ← PM-01의 경로 포트, PM-04 ← PM-01/02, PM-05 ← PM-01/03, PM-07 ← PM-02, PM-06 ← PM-05의 무효화 계약, PM-09 ← PM-01/07/08, PM-10 ← PM-08의 공용 STA 기반, PM-12 ← PM-09의 실제 결과 계약이다. PM-11은 수락된 서비스부터 연결한다.

W1의 PM-02/03이 PM-01의 고정 포트를 fake로 사용하거나 W4의 PM-12가 PM-09의 fake 결과로 작업할 수는 있다. 이 경우 상태는 **분리 구현·단위 검증 완료**이며, 아직 없는 구현에 대해 통합 완료라고 보고하지 않는다. 계약 변경이 필요해지면 영향받은 작업만 대기·재배정한다.

기존 M1 ID는 기능 인수 단위로 유지한다. PM은 파일 소유권 단위다. 예를 들어 M1-03은 PM-01/03/05/11, M1-07은 PM-01/07/08/09/11의 실제 연결을 확인해야 완료된다. PM 하나가 끝났다고 그 M1 기능 전체를 완료로 바꾸지 않는다.

## 5. 중복·충돌 방지 규칙

1. 정형 모듈에는 `gpt-6.1-terra`, 고난도 모듈에는 사용자 지시에 따라 `gpt-6.1-sol`을 명시하고 독립 task context로 생성한다. 해당 모듈 입력, 현재 계약 기준점, 허용 파일 목록, 금지 파일, 테스트, Phase 0 제약을 전달한다.
2. 메인이 .slnx, .csproj, Directory.Build.*, global.json, package/interop 생성 설정, 공통 Domain/Abstractions, App.xaml/App.xaml.cs/MainWindow/DI를 소유한다. 필요한 패키지·서비스 등록은 요청 목록으로 반환받는다.
3. 작업자는 자기 경로 밖의 수정, 공통 타입 복사, placeholder로 실제 서비스 대체, 파일 작업 우회 구현, 실제 사용자 데이터 변경을 하지 않는다.
4. 에이전트별 fixture 루트와 run ID를 사용한다. 다른 작업자의 임시 파일·산출물을 삭제하지 않는다. interop generated code는 단일 소유 설정에서 재생성한다.
5. 같은 프로젝트의 obj/bin을 쓰는 restore/build/test는 메인이 순서와 시점을 조정한다. 기본적으로 배치 경계에서 공유 writer를 잠시 멈추고 메인이 빌드·검증한다. 작업자 단독 빌드가 필요하면 해당 프로젝트 writer를 정지하거나 별도 출력/중간 경로를 준비한다.
6. 서로 다른 소스 파일이라도 구현 계약에 의존하면 공급자의 결과를 확인한다. 독립 작성 가능성과 실제 통합 가능성을 구분한다.
7. 완료 반환은 status, 수정 파일, 사용한 계약 기준점, 실행한 명령·결과, 미실행 항목, 남은 문제, 필요한 통합 변경을 포함한다. ‘완료’ 선언만으로 다음 의존 작업을 시작하지 않는다.
8. 메인은 worker 결과를 코드·테스트·실제 동작 기준으로 확인한다. 위험한 동작을 작성한 에이전트의 자기 판정만으로 인수하지 않는다. 필요하면 다른 Terra에 읽기 전용 검토를 배정한다.

현재 프로젝트가 Git 저장소가 아니므로 worktree 기반 분리는 아직 사용할 수 없다. 향후 Git이 준비된 경우에도 공유 인터페이스 변경을 여러 브랜치에서 독립 확정하지 않는다. 지금의 검토를 위해 git init이나 추가 채팅을 만들지 않았다.

## 6. 실제 배정에 사용할 최소 작업 계약

```text
작업 ID / 모듈:
모델: gpt-6.1-terra / 고난도 gpt-6.1-sol
목표와 연결된 FR/NFR/AT:
입력 문서·공통 계약 기준점:
수락된 선행 모듈·Phase 0 결과:
읽을 수 있는 범위:
수정할 파일/폴더:
수정 금지: 공통 DTO·프로젝트 설정·다른 모듈·사용자 실제 데이터
완료 조건·필수 테스트·실제 Windows 검증 여부:
빌드 조정 방식·fixture 루트:
반환: status / outputs / checks / limitations / integration requests
```

이 문서는 병렬 구현 방침과 담당 경계를 정한다. 실제 C0·Phase 0·제품 구현 완료는 각각 실행 증거로 판정한다. .NET 10 SDK 준비와 초기 실행 기반은 완료됐으며, Shell·네트워크의 미검증 지원 조건과 전체 인수는 [검증 결과](../reports/phase0/2026-11-02/verification.md)에 구분한다.
