# Project Workspace Explorer 상세설계 v1.0

- 기준일: 2026-10-31
- 입력: [설계안 초안 v0.1](../reference/설계안%20초안.md), 사용자 추가 판단 3가지
- 상태: 구현 중 설계. Phase 0 일부 실행 검증과 개발 프리뷰 구현을 완료했으며 전체 Phase 0·MVP 인수는 미완료. 현재 결과는 [구현 상태](implementation-status.md)와 [검증 보고서](../reports/phase0/2026-11-02/verification.md)를 따른다.
- 대상: Windows 11 x64, C# / WPF / .NET 10 LTS

## 1. 설계 기준과 문서 관계

PWE는 서로 다른 위치의 프로젝트를 하나의 논리적 Workspace에 등록하여 탐색하는 데스크톱 앱이다. 등록·탐색만으로 사용자 프로젝트의 Git 상태나 디렉터리 구조가 바뀌지 않아야 한다. 사용자가 명시적으로 요청한 파일 작업은 해당 파일을 변경한다.

다음 세 가지를 설계 불변식으로 채택한다.

| 판단 | 구현 규칙 | 검증 지점 |
|---|---|---|
| 프로젝트 등록 정보를 프로젝트 밖에 보관 | OS의 LocalApplicationData 아래 저장. 등록/해제 경로에 파일 변경 서비스 주입 금지 | 등록·해제·상태 저장 전후 fixture의 파일·디렉터리·Git 상태 비교 |
| Windows Shell 파일 작업 우선 | 복사·이동·이름 변경·폴더 생성·삭제를 IFileOperation 어댑터로 통합 | STA, 충돌, 취소, 부분 성공, 휴지통 불가 시나리오 |
| 트리·목록 성능을 초기 검증 | 지연 로딩 + UI 가상화 + 컨테이너 재활용 + 제한된 백그라운드 열거 | Phase 0에서 50개 프로젝트·10,000개 항목·깊은 트리 측정 |

문서별 정본은 아래와 같다. 초안과 충돌하면 이 문서 세트의 명시적 조정이 우선한다. 구현 이후 변경은 [결정 기록](decisions.md)에 추가한다.

| 문서 | 책임 |
|---|---|
| [requirements.md](requirements.md) | 기존 요구사항 ID, 범위, 인수 검증 연결 |
| 본 문서 | 계층, 서비스 계약, 상태 전이, UI, 파일 작업, 오류 정책 |
| [data-schema.md](data-schema.md) | 설정 모델, 검증, 저장·복구·마이그레이션 |
| [phase-0-validation.md](phase-0-validation.md) | 기술 가설, 실험, 성능 목표, Go/No-Go |
| [implementation-plan.md](implementation-plan.md) | Phase 0 → Phase 1 작업 순서와 완료 조건 |
| [parallel-implementation-plan.md](parallel-implementation-plan.md) | Terra 병렬 구현 모듈·파일 소유권·공통 계약·배치 |
| [decisions.md](decisions.md) | 결정 근거, 조건부 채택과 미확정 사항 |

이 작업에서 문서의 구조·연결과 요구사항 대응을 확인한다. UI 성능, Shell의 실제 동작, 데이터 무손상은 이후 실행 증거가 필요한 사항이다.

## 2. 범위와 초안의 모순 해소

MVP는 하나의 Workspace, 프로젝트별 폴더 트리, 상세 목록, 탐색 기록, 기본 파일 작업, 현재 폴더 필터, 설정 복원, 제한된 변경 감시를 제공한다.

- 프로젝트 별칭과 식별 색상은 Phase 1에 포함한다. 색상은 기본 팔레트 선택으로 제한하며 사용자 테마 편집은 후속 작업이다. 초안 3·4장의 필수 기능과 11장의 Phase 2 색상 항목 충돌을 이 기준으로 해소한다.
- 프로젝트 순서는 위/아래 이동 명령으로 Phase 1에 제공한다. 드래그 정렬은 Phase 2다(2026-12-08 구현, 10절 B2-04).
- MVP의 이름 필터는 현재 폴더의 직계 파일·폴더에만 적용한다. 재귀 검색이 아니다. 재귀 검색은 같은 구문을 쓰는 별도 찾기 창이다(10절).
- UNC/매핑 네트워크 드라이브는 등록·제한적 탐색 대상이다. 지연 시간, 감시, 파일 쓰기는 작업별 검증 결과를 표시한다. 로컬 SSD 성능 기준을 적용하지 않는다.
- 중첩 프로젝트는 경고를 확인한 뒤 등록할 수 있다. 동일 실체 중복은 거부한다. 탐색 컨텍스트는 사용자가 선택한 프로젝트 ID를 유지한다.
- 탭, 같은 상대 경로 전환, 즐겨찾기, 전체 프로젝트 검색, 분할 패널, 드래그 앤 드롭은 Phase 2다. 이번 설계에서는 확장 접점만 둔다. (2026-12-07: 전체 검색·탭·양쪽 패널·같은 상대 경로 전환은 사용자 요청으로 먼저 구현, 2026-12-08: 드래그 앤 드롭 구현, 10절)
- 애플리케이션의 Ctrl+Z와 자체 Undo 스택, 영구 삭제, Shell 확장 메뉴 전체 호스팅은 MVP에 포함하지 않는다. 표준 속성 창과 앱이 정의한 메뉴는 포함한다.

.NET 10은 공식 지원 정책에서 LTS로 확인했다. 실제 구현 시작 시 설치된 지원 패치와 SDK를 확인하고 `global.json`에 검증한 SDK를 고정한다. 최신 패치 번호를 이 설계에 고정하지 않는다. [공식 지원 정책](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core)

## 3. 솔루션과 책임 경계

논리 계층은 네 개로 유지하되 MVP 어셈블리는 세 개로 시작한다.

```text
ProjectWorkspaceExplorer.slnx                 # Phase 0에서 생성
src/
  PWE.App/                                  # net10.0-windows, WPF, composition root
    Views/ ViewModels/ Behaviors/
  PWE.Core/                                 # net10.0, OS 비종속
    Domain/ Application/ Abstractions/
  PWE.Windows/                              # net10.0-windows
    FileSystem/ Shell/ Persistence/ Watching/
tests/
  PWE.Core.Tests/                            # 경로·상태·정책·저장 계약
  PWE.Windows.Tests/                         # Windows/STA/fixture 통합
  PWE.UiTests/                               # 핵심 사용자 흐름
tools/phase0/                               # 검증 harness, Phase 0에서 생성
docs/                                      # 설계 정본
```

위 트리는 예정 구조다. 현재 해당 코드가 생성되었다는 뜻이 아니다. 테스트 도구·NuGet 버전은 P0-01에서 호환성·라이선스 확인 후 고정한다.

```mermaid
flowchart LR
    View[WPF Views] --> VM[ViewModels]
    VM --> Core[Core Application Services]
    Core --> Port[Core Abstractions]
    Windows[Windows Adapters] -. implements .-> Port
    Windows --> FS[File system / JSON]
    Windows --> Shell[Windows Shell COM]
    App[App composition root] --> Core
    App --> Windows
```

- `PWE.Core`는 WPF, COM, `Dispatcher`, 실제 `FileSystemWatcher`를 참조하지 않는다.
- `PWE.Windows`는 `PWE.Core`를 참조한다. `PWE.App`은 둘을 조립한다. ViewModel에는 추상 서비스만 전달한다.
- MVVM은 CommunityToolkit.Mvvm을 우선 후보로 사용한다. View의 코드 비하인드는 포커스·키 입력 전달·창 소유 핸들 등 UI 기능으로 제한한다.
- `IProjectRegistry`는 설정 저장과 읽기 전용 경로 검사만 사용한다. `IFileOperationService`와 의존 관계가 없어야 한다.
- 탐색, 변경 감시, 파일 작업, 설정 저장은 별도 큐를 사용한다. 느린 네트워크 요청 하나가 로컬 탐색이나 설정 저장을 막지 않아야 한다.

## 4. 모델과 서비스 계약

### 4.1 공통 모델

| 모델 | 필드와 불변식 |
|---|---|
| `ProjectRegistration` | `Guid Id`, `DisplayName`, `RootPath`, `SourceAtRegistration`, `Color`, `Order`. ID는 경로·별칭 변경에도 보존 |
| `ProjectRuntimeState` | `Availability` = Unknown/Checking/Online/Offline/AccessDenied/Degraded. 설정에 영구 저장하지 않음 |
| `Location` | `ProjectId`, `RelativePath`. 루트는 빈 문자열. 절대 경로는 사용 시 경로 정책을 거쳐 계산 |
| `FolderDescriptor` | Core의 불변 직계 폴더 데이터. Location, Name, Attributes, Error?를 가지며 WPF 표시 상태를 포함하지 않음 |
| `FolderNodeViewModel` | App의 LoadState, IsExpanded, IsSelected, Children, Error, LoadGeneration. 불변 폴더 데이터를 바인딩하고 UI 스레드에서만 표시 상태 변경 |
| `FileEntry` | Location, Name, Kind, Nullable SizeBytes/LastWriteUtc, Attributes, EntryKey. 폴더 크기는 계산하지 않음 |
| `NavigationSnapshot` | Location, Generation, Entries, IsComplete, TotalCount?, Error?. 화면의 프로젝트·Breadcrumb·목록이 같은 스냅샷 참조 |
| `FileItemRef` | 절대 경로, 선택 시 종류·기본 메타데이터, 선택적 ProjectId. 클립보드 외부 원본은 ProjectId가 없을 수 있음 |
| `OperationItemResult` | 원본, 실제 대상?, Status, HRESULT?, ErrorCode?, Message. 폴더 내부 상세 실패는 별도 진단 목록으로 연결 |

`EntryKey`는 현재 탐색 내 경로 기반 표시 키다. 영속 파일 ID나 변경되지 않는 파일 실체 식별자로 취급하지 않는다. 크기는 byte, 시각은 UTC로 보관하고 표시 시 사용자 로컬 시각으로 변환한다.

### 4.2 포트 정의

다음은 구현 계약을 보여 주는 발췌다. 선언에서 사용한 DTO/enum은 위 표 및 아래 규칙에 따라 구현한다.

```csharp
public interface IProjectRegistry
{
    Task<Result<ProjectRegistration>> RegisterAsync(
        RegisterProjectRequest request, CancellationToken cancellationToken);
    Task<Result<Unit>> UnregisterAsync(Guid projectId, CancellationToken cancellationToken);
    Task<Result<Unit>> UpdateAsync(ProjectUpdate request, CancellationToken cancellationToken);
    Task<Result<WorkspaceDocument>> LoadAsync(CancellationToken cancellationToken);
}

public interface IDirectoryReader
{
    IAsyncEnumerable<DirectoryBatch> EnumerateAsync(
        DirectoryQuery query, CancellationToken cancellationToken);
}

public interface IPathPolicy
{
    Task<Result<ResolvedLocation>> ResolveAsync(
        ProjectRegistration project, string relativePath, PathIntent intent, CancellationToken cancellationToken);
    Task<Result<ValidatedOperation>> ValidateOperationAsync(
        FileOperationRequest request, IReadOnlyList<ProjectRegistration> projects, CancellationToken cancellationToken);
}

public interface IFileOperationService
{
    Task<FileOperationResult> ExecuteAsync(
        FileOperationRequest request,
        IProgress<FileOperationProgress>? progress,
        CancellationToken cancellationToken);
}

public interface IStateStore<T>
{
    Task<Result<LoadedState<T>>> LoadAsync(CancellationToken cancellationToken);
    Task<Result<SaveReceipt>> SaveAsync(
        T value, StateVersion expectedVersion, CancellationToken cancellationToken);
    Task<Result<SaveReceipt>> RestoreAsync(
        RecoverySelection selection, CancellationToken cancellationToken);
}
```

- `Result<T>`는 Success 또는 `AppError(Code, UserMessage, Retryable, HResult?, ContextId)`를 갖는다. 예상 가능한 IO 오류는 결과로 반환한다. 프로그래밍 오류는 숨기지 않고 최상위 오류 처리기에 전달한다.
- `LoadedState<T>`는 ReadState, Value?, Version?, RecoveryCandidates, CanWrite, Diagnostics를 반환한다. ReadState는 Missing/Loaded/NeedsRecovery/UnsupportedSchema다. Missing은 빈 설정 생성 가능 상태와 StateVersion.Missing, Loaded는 검증된 값과 `StateVersion(Revision, ContentSha256)`, 나머지는 쓰기 금지와 복구 안내를 갖는다. Load의 Result 성공을 사용 가능한 설정 존재와 혼동하지 않는다. revision만으로 외부 편집을 감지했다고 간주하지 않는다.
- `RecoverySelection`은 조회된 후보 ID와 선택 당시 원본 fingerprint를 갖는다. Restore는 임의 외부 경로를 받지 않으며 후보 재검증·원본 보존·원본 변경 충돌 확인 후 게시한다. UI의 명시적 후보 선택 뒤에만 호출한다. Save는 NeedsRecovery/UnsupportedSchema 상태에서 거부한다.
- `DirectoryQuery`는 Location, generation, foldersOnly, showHidden을 담는다. `DirectoryBatch`는 generation, entries(최대 256개), isFinal, terminalError를 담는다. Windows 열거가 반환하는 크기·수정 시각·속성을 각 항목에 사용한다. 부분 열거 뒤 실패해도 마지막 배치로 오류를 알린다.
- `FileOperationRequest`는 `OperationId`, Kind(CreateDirectory/Rename/Copy/Move/Recycle), Sources, DestinationDirectory?, NewLeafName?, Origin(Selection/Clipboard), ClipboardSessionId?를 갖는다. UI의 변경 가능한 선택 컬렉션을 그대로 넘기지 않는다.
- `OperationItemResult.Status`는 Succeeded/Skipped/Failed/Cancelled/NotStarted/Indeterminate 중 하나다. Shell이 보고한 실제 대상 이름·경로와 휴지통 항목 증거를 보존한다.
- `FileOperationResult`는 OverallStatus, Items, WasAborted, ReconciliationRequired를 갖는다. OverallStatus는 Succeeded/CompletedWithSkips/Partial/Cancelled/Failed/Rejected/Indeterminate 중 하나다. 전부 성공한 경우만 Succeeded, 실패 없이 건너뜀이 있으면 CompletedWithSkips, 변경 성공과 실패/취소가 섞이면 Partial이다. 미확정 항목이 하나라도 있으면 Indeterminate가 우선한다.
- 진행 중 `ExecuteAsync`는 취소 토큰만으로 완료 예외를 던져 결과를 잃지 않는다. 변경 전 취소는 Cancelled, 변경 후 취소는 개별 결과와 Partial 또는 Indeterminate를 반환한다.
- `INavigationController`는 Navigate/Back/Forward/Up/Refresh 명령과 스냅샷 이벤트를 제공한다. 파일 열기·속성은 `IShellLauncher`, 감시는 `IChangeMonitor`, 클립보드는 `IClipboardBridge`가 담당한다.

### 4.3 병렬 구현 시 공유 계약과 소유권

다음 규칙은 [병렬 구현 검토](parallel-implementation-plan.md)에서 확인된 공통 경계다. 메인이 공통 DTO·포트·enum의 실제 선언을 한 번 작성하고 빌드한 뒤 각 모듈에 기준점을 전달한다. 발췌 인터페이스만 보고 작업자가 서로 다른 DTO를 추가하지 않는다.

- Core의 FileEntry/FolderDescriptor/NavigationSnapshot/DirectoryBatch는 불변 값이다. 컬렉션은 불변 컬렉션 또는 게시 시 방어적 복사로 소유권을 분리하며, IReadOnlyList 선언만으로 원본 변경을 허용하지 않는다.
- NavigationController는 세션별 명령·배치·무효화를 직렬 처리한다. publish 이벤트는 UI 스레드 실행을 보장하지 않는다. App ViewModel이 Dispatcher에서 적용하고 적용 직전에 session ID와 generation을 다시 확인한다. Tree child loader는 불변 데이터만 반환하며 WPF Children 컬렉션을 변경하지 않는다.
- `IChangeMonitor`는 Location, WatchLeaseId, WatchEpoch, Reason을 갖는 무효화 신호만 전달한다. Controller가 활성 lease를 확인하고 dirty/재조회 generation을 소유한다. 구독 해제된 lease의 늦은 이벤트는 무시하며 새 구독 시 재조회로 상태를 맞춘다.
- `IProjectPathProbe`는 등록 경로의 읽기 전용 검사 결과(정규 경로, 실체 식별, 접근 상태, reparse/case 정보, 중복·중첩 대상)를 반환한다. RegisterProjectRequest는 중첩 경고의 확인 대상을 표현하고 변경된 probe 결과에는 다시 확인을 요구한다. 등록 서비스는 Windows 실체 검사를 중복 구현하지 않는다.
- Workspace 변경은 등록 서비스가 저장·확정한 뒤 새 snapshot으로 알린다. App Composition의 lifecycle coordinator가 UIStateSanitizer와 UI 저장을 호출한다. Workspace 해제 커밋 후 UI 저장 실패는 경고·재시도 대상으로 유지하며 등록 해제를 롤백하지 않는다. 정리는 다음 로드에서도 idempotent하게 적용한다.
- 공통 원자적 JSON 게시 포트의 구현은 설정 저장 모듈 한 곳이 소유한다. journal은 이를 재사용한다. `IOperationJournal`은 시작 게시, 완료 기록, 미확인 조회, 확인 처리만 담당하고 Shell 실행·복구 파일 변경은 담당하지 않는다.
- 앱 composition root, MainWindow, 패키지·프로젝트 설정과 공통 타입의 writer는 메인이다. 모듈 구현자는 선언·DI 변경 요청을 반환한다. 파일별 배타적 경로와 테스트 소유권은 병렬 구현 계획을 따른다.

## 5. 프로젝트 등록과 경로 정책

### 5.1 등록

1. 폴더 선택 대화상자로 일반 파일시스템 디렉터리를 선택한다. Shell 가상 폴더, 상대 경로, 장치 경로는 등록하지 않는다.
2. `Path.GetFullPath` 기반으로 구분자와 후행 구분자를 정규화한다. 드라이브 루트·UNC 공유 루트는 루트 구분자를 보존한다. 표시 문자열의 대소문자를 임의 변경하거나 Unicode 정규화하지 않는다.
3. 일반 Windows 경로는 OrdinalIgnoreCase로 중복 검사한다. 온라인 상태이면 최종 경로 및 볼륨/파일 ID를 보조 비교하여 Junction 별칭 등의 동일 실체 등록을 거부한다. 오프라인 재검증에서 중복이 발견되면 자동 병합하지 않고 안내한다. 앱 데이터 폴더와 같거나 그 상위/하위인 경로는 메타데이터 비침습성을 지킬 수 없으므로 등록하지 않는다.
4. 대소문자 구분을 활성화한 디렉터리는 MVP 쓰기 지원 밖이다. 감지 가능하면 안내하며, 감지 불가 상태에서 안전한 동일성 판단이 안 되면 쓰기를 거부한다.
5. 다른 프로젝트 내부/상위 경로이면 공유 파일을 볼 수 있음을 경고한다. 확인 후 새 GUID로 등록한다. 기본 Workspace 루트는 선택 편의 정보이며 모든 프로젝트의 공통 조상일 필요가 없다.
6. 쓰기 가능한 외부 설정 저장이 성공한 뒤 목록에 확정 반영한다. 신규 등록 시 존재를 확인할 수 없는 경로는 재시도 안내한다. 기존 등록의 오프라인 상태는 보존한다.

별칭 변경은 등록 정보만 변경한다. 실제 루트 이동/이름 변경은 앱에서 제공하지 않는다. 사용자가 밖에서 이동한 루트는 ‘경로 다시 연결’로 기존 ID를 유지하여 갱신할 수 있다. 등록 해제는 안내 후 설정에서 제거하고 UI 상태를 정리하며 실제 파일을 검사하거나 삭제하지 않는다.

### 5.2 탐색 경계

- 상대 경로의 루트는 `""`다. 입력에서 절대 경로, `.`/`..` 세그먼트, ADS의 `:`, NUL, `\\?\`/`\\.\` 장치 표기를 거부한다. 외부 입력에는 신뢰된 상대 경로 생성자를 사용한다.
- 루트와 결합한 뒤 `Path.GetRelativePath` 결과가 rooted, `..`, `..\…`이면 거부한다. 단순 문자열 StartsWith 검사는 `ProjectA`와 `ProjectAB`를 혼동하므로 금지한다. [GetRelativePath 계약](https://learn.microsoft.com/en-us/dotnet/api/system.io.path.getrelativepath)
- 문자열 경계만으로 Junction/Symbolic link의 물리 경계를 보장하지 않는다. MVP는 reparse point인 하위 폴더를 링크 표시만 하고 내부 확장·진입을 막는다. 해당 항목은 명시적 ‘탐색기에서 열기’로 연다.
- 등록 루트 자체가 링크인 경우 Phase 0에서 최종 경로 고정과 재검증이 통과한 경우에만 허용한다. 실패하면 실제 대상 경로 재선택을 안내한다. OneDrive placeholder 등 다른 reparse 종류도 검증 전에는 같은 제한을 적용한다.
- 파일 작업 전 목적 디렉터리와 부모 체인의 reparse 여부·최종 경계·루트 실체를 다시 확인한다. 검사 시점과 실행 시점 사이 외부 프로세스가 경로를 바꾸는 경쟁을 완전히 방지하는 보안 경계로 주장하지 않는다. 의심되는 변경은 작업을 거부한다.
- 프로젝트 루트와 그 루트를 포함하는 상위 항목은 Rename/Move/Recycle 대상에서 제외한다. 중첩 등록 루트를 포함하는 폴더도 동일하다. 폴더 안의 reparse point를 안전하게 처리하는 Shell 동작이 검증되지 않으면 해당 폴더의 변경 작업을 거부한다.
- 긴 경로는 탐색과 Shell 작업의 지원 범위를 별도 판단한다. 경로를 잘라 실행하거나 레지스트리를 자동 수정하지 않는다. Win32와 Shell의 경로 지원은 동일하지 않다. [Windows 경로 제한](https://learn.microsoft.com/en-us/windows/win32/fileio/maximum-file-path-limitation)

## 6. 비동기 탐색과 변경 동기화

### 6.1 탐색 상태 전이

```mermaid
stateDiagram-v2
    [*] --> Idle
    Idle --> Loading: Navigate(generation++)
    Loading --> Loading: 새 요청 / 이전 결과 무효화
    Loading --> ReadyPartial: 첫 유효 배치
    Loading --> Error: 첫 배치 전 실패
    ReadyPartial --> Ready: 완료 + 최종 정렬
    ReadyPartial --> PartialError: 중도 열거 실패
    Ready --> Loading: 이동 또는 새로고침
    PartialError --> Loading: 재시도
    Error --> Loading: 재시도
```

1. 이동 명령은 새 generation을 발급하고 이전 토큰을 취소한다. 100ms 안에 요청 대상과 로딩 상태를 표시한다.
2. 위치 검증·열거는 UI 밖에서 실행한다. 첫 배치 도착 전에는 기존 화면을 유지하되 ‘이동 중: 대상’ 배너를 표시한다. 기존 목록에 새 프로젝트 이름을 붙이지 않는다.
3. 첫 유효 배치 또는 빈 폴더의 완료를 받으면 프로젝트, 경로, Breadcrumb, 목록을 함께 커밋한다. 이때만 뒤로 기록을 한 번 추가하고 앞으로 기록을 비운다. Refresh와 Back/Forward는 새 기록을 추가하지 않는다.
4. UI Dispatcher에서 적용 직전에도 generation을 검사한다. 오래된 성공·오류·아이콘·감시 결과를 모두 폐기한다. 토큰 취소가 실제 OS IO 중단을 보장한다고 가정하지 않는다.
5. 첫 화면은 최대 256개를 임시 순서로 표시하고 ‘불러오는 중, 정렬 대기’를 알린다. 나머지는 작업 스레드에서 수집하고 최종 정렬된 스냅샷으로 교체한다. 데이터 바인딩 갱신을 항목별 무제한 Dispatcher 호출로 구현하지 않는다.
6. 중도 오류이면 받은 항목과 ‘일부 항목만 표시됨’을 유지한다. 총 개수는 완료 전까지 확정 숫자로 표시하지 않는다. 첫 배치 전 오류이면 기존 정상 스냅샷을 유지한다.

Back/Forward 스택은 세션별 최대 100개다. 프로젝트 클릭은 해당 프로젝트의 마지막 경로로 이동하고, 사라진 위치는 가장 가까운 접근 가능한 상위 경로로 복원한다. 루트도 접근 불가이면 오프라인 화면을 표시한다. 트리 확장은 독립 generation과 토큰을 사용하며 접기 시 진행 중 로딩을 취소한다.

### 6.2 작업·캐시 제한

- 초기 조정값: 로컬 열거 동시 2개, 원격 열거 동시 1개, 생산 배치 256개, 대기 채널 4배치. 소비가 늦으면 생산자가 대기한다.
- UNC 등의 동기 OS 호출이 멈추면 5초에 지연 안내, 15초에 논리적 타임아웃으로 화면 요청을 종료한다. 실제 호출이 끝나기 전에는 슬롯을 해제하거나 새 Task를 무한 생성하지 않는다. 로컬 큐는 계속 동작한다.
- 강제 종료 가능한 네트워크 IO가 필수로 판명되면 별도 프로세스 격리를 ADR로 검토한다. Task.Run/취소 토큰만으로 강제 종료를 구현했다고 주장하지 않는다.
- 비활성 폴더 목록은 캐시하지 않는다. 접힌 트리의 자식은 LRU로 제거하며 초기 상한 20,000개 데이터 노드를 두고 표시 상태와 데이터 캐시를 분리한다. 활성 경로의 직계 자식이 상한을 넘으면 잘리지 않았음을 알리는 명시적 더 불러오기/제한 상태를 제공한다.
- 10,000개 파일 목록은 현재 디렉터리의 전체 메타데이터를 메모리에 보유한다. 100,000개에서 경고 및 제한을 표시하고 별도 데이터 가상화 필요성을 판정한다. 조용히 나머지를 누락한 완료 화면은 금지한다.

### 6.3 변경 감시

`FileSystemWatcher`는 화면 캐시를 무효화하는 신호로만 사용한다. 이벤트로 성공 항목을 확정하거나 완전한 변경 이력을 만들지 않는다. 버퍼 오버플로와 중복 이벤트가 가능하다. [공식 FileSystemWatcher 설명](https://learn.microsoft.com/en-us/dotnet/api/system.io.filesystemwatcher)

- `IncludeSubdirectories=false`, 활성 폴더 우선, 이어서 활성 프로젝트의 펼친 노드에 LRU 할당한다. 초기 상한은 로컬 16개, 원격 1개다. 상한 밖 노드는 다시 펼치거나 선택할 때 재조회한다.
- 이벤트는 경로별 250ms 디바운스하고 연속 발생에도 2초 이내 한 번은 재조회한다. 파일 작업 완료 때 영향받은 원본 부모·대상 폴더를 명시적으로 무효화한다.
- 자기 작업 이벤트를 통째로 무시하지 않는다. 중복된 재조회 요청만 합친다. 열거 중 이벤트가 오면 dirty를 기록하고 종료 후 한 번 더 조회한다.
- Error/overflow 시 해당 캐시를 폐기하고 재열거한다. 감시 재설치가 안 되면 ‘자동 갱신 제한, F5 사용’을 표시한다.
- 선택 폴더 삭제 시 기존 경계 내 접근 가능한 상위 경로로 이동한다. 루트 소실은 오프라인으로 처리한다. 자동 재접속은 활성 프로젝트에 한해 5/15/60초 간격으로 제한하고 F5는 즉시 시도한다.

## 7. WPF UI 계약

### 7.1 화면과 입력

```text
상단: Workspace 이름 | 프로젝트 추가 | 현재 폴더 필터 | 설정
좌측: 프로젝트 별칭 + 색상 + 상태 / 폴더 전용 트리
우측: 프로젝트 식별 / 클릭 Breadcrumb / 물리 경로 복사
      이름 | 유형 | 크기 | 수정일 상세 목록
하단: 표시/전체/선택 개수 | 로딩·감시 상태 | 파일 작업 요약
```

기본 창 1200×800 DIP, 최소 900×600 DIP, 트리 폭 초기 300 DIP다. 창 크기·분할 폭은 화면 작업 영역으로 보정하여 복원한다. 프로젝트 구분은 색상과 별칭/경로 텍스트를 함께 제공한다.

- 트리 노드: Unloaded/Loading/Loaded/Empty/Error. 미로딩은 placeholder 하나로 펼침 가능함을 표시한다. Error를 Empty로 표시하지 않는다. 재시도 명령을 제공한다.
- 목록: `ListView + GridView`를 기본 후보로 한다. 읽기 전용 상세 컬럼, 다중 선택, 폴더 우선 정렬을 제공한다. 정렬 키는 이름/유형/크기/수정일이며 동률은 이름과 경로로 안정화한다. 알 수 없는 크기·시각은 `—`로 표시한다.
- 필터: 현재 폴더의 이름 부분 일치, OrdinalIgnoreCase, 150ms 디바운스. `;`로 나눈 조건 중 하나라도 맞으면 표시하고 `!` 조건에 맞으면 뺀다. `*`/`?`가 있는 조건은 이름 전체 와일드카드(`FileSystemName.MatchesSimpleExpression`), `ext:a,b`는 파일 확장자, 그 외는 부분 일치다. 빈·미완성 조건(`!`, `ext:`)은 무시한다. 10,000개 스냅샷 필터/정렬은 작업 스레드에서 계산하고 generation+filterRevision을 확인한다. 숨김 옵션은 트리·목록에 동일 적용한다.
- 컨텍스트 메뉴: 열기, 새 폴더, 복사, 잘라내기, 붙여넣기, 이름 변경, 휴지통으로 삭제, 경로 복사, 탐색기에서 위치 열기, 속성. 프로젝트 노드에는 등록 편집/해제 메뉴만 둔다.
- Enter는 단일 폴더 진입/선택 파일 열기, F2는 단일 항목만, Delete는 휴지통 요청, Ctrl+C/X/V/A와 Alt+좌/우/위, F5는 초안대로 제공한다. 여러 파일 열기는 개수 확인 후 실행한다. Shift+Delete와 Ctrl+Z 파일 작업은 배정하지 않는다.
- 텍스트 입력/이름 편집 중에는 편집 컨트롤의 복사·삭제 단축키를 우선한다. 필터 입력 중 Ctrl+C가 파일 복사가 되지 않아야 한다.
- 같은 세션에서 파일 작업은 하나씩 수행한다. 실행 중 새 변경 명령은 비활성화하고 탐색은 허용한다. Shell의 확인·충돌 modal 창이 열린 동안에는 소유 창의 입력이 제한될 수 있지만 렌더링 정지와 구별한다. 진행 화면은 시작 당시 원본·대상을 유지한다.

### 7.2 가상화 조건

WPF는 TreeView 가상화와 Recycling을 제공하지만, UI 가상화와 데이터 가상화는 별개다. 재활용된 컨테이너의 펼침/선택 상태는 ViewModel에 바인딩해야 한다. [TreeView 성능](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/controls/how-to-improve-the-performance-of-a-treeview), [Controls 최적화](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/optimizing-performance-controls)

```xml
<TreeView ItemsSource="{Binding Projects}"
          VirtualizingStackPanel.IsVirtualizing="True"
          VirtualizingStackPanel.VirtualizationMode="Recycling"
          ScrollViewer.CanContentScroll="True" />
<ListView ItemsSource="{Binding Entries}"
          VirtualizingStackPanel.IsVirtualizing="True"
          VirtualizingStackPanel.VirtualizationMode="Recycling"
          ScrollViewer.CanContentScroll="True" />
```

위 속성만으로 합격 처리하지 않는다. 실제 템플릿을 사용하고 트리의 하위 ItemsPanel도 확인한다. 유한 크기의 Grid 영역 안에 배치하며 외부 ScrollViewer로 감싸지 않는다. IsExpanded/IsSelected는 컨테이너 자체에만 저장하지 않는다. 화면에 보이는 컨테이너 수와 메모리 증가를 Phase 0에서 측정한다.

기본 아이콘은 폴더/확장자 기반으로 캐시하고 썸네일·파일별 Shell 확장 호출은 뒤로 미룬다. UI 스레드에서 파일별 아이콘 조회를 반복하지 않는다. 고성능 서드파티 트리는 기본 WPF의 실제 실패 근거가 있을 때 비교한다.

## 8. Windows Shell 파일 작업

### 8.1 실행 구조

`WindowsShellFileOperationAdapter`는 메시지 루프가 있는 전용 STA 스레드에서 COM을 생성·호출·해제한다. 일반 Task.Run의 MTA 스레드에서 IFileOperation을 실행하지 않는다. 소유 HWND를 지정하고 이벤트는 DTO로 변환해 UI에 전달한다. COM 객체·진행 sink를 서로 다른 스레드에서 직접 사용하지 않는다. [IFileOperation](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nn-shobjidl_core-ifileoperation)

작업 순서는 `요청 고정 → 사전 검증 → 작업 시작 기록 → Shell 항목 구성/Advise → Queue → PerformOperations → aborted+항목 결과 수집 → Unadvise/해제 → 영향 폴더 재조회 → 결과 기록`이다.

| 검증 | 처리 |
|---|---|
| 복사·이동·rename·삭제에서 선택 0개/사라진 원본/필수 목적지 없음 | 변경 전에 Rejected 또는 항목별 실패. CreateDirectory는 원본 선택 없이 목적 폴더와 leaf name을 검증 |
| 자기 자신 복사·이동, 자기 하위로 폴더 이동 | 실행 거부 |
| 부모와 자식 동시 선택 | 부모 작업으로 중복 축약, 확인 목록에 실제 대상 표시 |
| 등록 루트 또는 등록 루트를 포함하는 대상 | Rename/Move/Recycle 거부 |
| 이름 변경/생성 | leaf name만 허용. 구분자, 예약 이름, trailing dot/space, ADS 거부 |
| 목적지의 권한·연결 상태 변동 | Shell 오류를 항목별 보고, 미검증 우회 구현 금지 |
| 대소문자만 변경하는 rename | Shell 동작 검증 후 지원, 직접 임시 이름 알고리즘으로 대체하지 않음 |

COM 래퍼는 P0-02에서 선정한다. Windows SDK/CsWin32 생성 interop을 우선 후보로 두되 지원 인터페이스, HRESULT 유지, sink 콜백, 네이티브 수명, 라이선스를 검증한다. 래퍼 선정 실패는 파일 작업을 직접 재구현하는 근거가 되지 않는다.

### 8.2 충돌·취소·부분 실패

- 충돌과 폴더 병합은 Windows Shell의 사용자 대화상자를 사용한다. 앱은 덮어쓰기 일괄 허용 플래그를 기본 지정하지 않는다. Replace/Skip/이름 변경/Cancel의 실제 제공 범위는 P0-03에서 확인한다. 필요한 선택지가 없으면 작업 전 별도 목적 이름 입력만 보완한다.
- `PerformOperations` 반환값만으로 전체 성공을 판정하지 않는다. `GetAnyOperationsAborted`, PostCopy/Move/Rename/Delete/NewItem 등 개별 HRESULT, 콜백 미도착 항목을 합산한다. [PerformOperations](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nf-shobjidl_core-ifileoperation-performoperations)
- 성공한 항목과 실패·건너뛴 항목을 각각 보여 준다. 콜백이 없거나 프로세스 종료로 판정할 수 없으면 Indeterminate로 남기고 양쪽 경로를 재조회한다.
- 취소는 큐 시작 전이면 즉시 종료한다. 실행 중에는 PreCopy/Move/Rename/Delete/NewItem 등 Pre* sink에서 토큰을 확인하고 실패 HRESULT로 대기 작업 중단을 요청하며 Shell 취소 UI도 사용한다. 현재 처리 중인 큰 파일의 즉시 중단은 보장하지 않는다. 반환·실제 결과가 확인되기 전에는 ‘취소 요청 중’이며 강제 종료/완료로 표시하지 않는다. .NET 예외를 COM 경계 밖으로 던지지 않고 UpdateProgress의 오류 반환만으로 취소 성공을 판정하지 않는다.
- Shell 진행률은 작업량 추정치로 표시한다. UpdateProgress 값을 바이트 수나 정확한 남은 시간으로 해석하지 않는다. 전체 Advise 구독과 항목별 sink를 중복 연결해 결과를 두 번 세지 않는다.
- 여러 파일과 드라이브 간 이동은 트랜잭션이 아니다. 취소 시 이미 완료된 작업을 자동 롤백하거나 ‘복사 후 직접 삭제’로 보정하지 않는다.
- 앱 종료 요청 시 작업 완료 대기 또는 취소 요청을 제공한다. 강제 종료 이후에는 시작 기록이 남은 작업을 재확인 대상으로 표시하고 자동 재실행하지 않는다.

### 8.3 휴지통과 Undo

IFileOperation의 Undo/Recycle 관련 플래그는 요청 의미이며 모든 환경의 복구를 보장하지 않는다. `FOFX_ADDUNDORECORD`, `FOFX_RECYCLEONDELETE`, `FOF_WANTNUKEWARNING` 등의 정확한 조합은 P0-04에서 검증한다. 확인·오류 UI를 숨겨 영구 삭제로 넘어가는 조합은 금지한다. [SetOperationFlags](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nf-shobjidl_core-ifileoperation-setoperationflags)

- 앱 명령은 Recycle만 갖는다. 영구 Delete 명령, 휴지통 불가 시 File.Delete/Directory.Delete fallback, Shift+Delete는 제공하지 않는다.
- UNC, 검증되지 않은 이동식/네트워크 볼륨, 휴지통 정책을 확인할 수 없는 위치는 삭제를 비활성화한다. 로컬 고정 디스크도 휴지통 비활성·용량 초과·큰 파일·권한 오류를 검증해야 한다.
- PreDelete 콜백의 ‘가능하면 recycle’ 플래그나 PostDelete의 결과만으로 사전 안전성을 증명하지 않는다. 영구 삭제 확인 경고를 표시하는 것만으로도 앱의 recycle-only 보장에 충분하다고 간주하지 않는다.
- Phase 0에서 영구 삭제 전환을 확실히 차단할 수 없는 조건이 발견되면 해당 조건의 삭제 기능을 출시하지 않는다. 모든 로컬 삭제를 막아야 하는 경우 Phase 1의 삭제 요구사항은 미충족이며, 별도 정책 결정 전 MVP 완료로 보고하지 않는다.
- `FOF_NOCONFIRMATION`으로 확인에 자동 동의하지 않는다. PreDeleteItem의 거부가 대기 작업까지 중단할 수 있음을 반영한다. PostDeleteItem의 휴지통 항목은 실행 후 증거로 보관한다. [PreDeleteItem](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nf-shobjidl_core-ifileoperationprogresssink-predeleteitem), [PostDeleteItem](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nf-shobjidl_core-ifileoperationprogresssink-postdeleteitem)
- Windows가 제공하는 가능한 Undo 정보는 보존을 요청하되 앱 로그를 복구 스택으로 사용하지 않는다. 사용자에게 ‘항상 복구 가능’으로 안내하지 않는다.

### 8.4 클립보드와 외부 열기

- WPF UI STA에서 파일 드롭 데이터와 Preferred DropEffect를 읽는다. 임의 가상 항목, Outlook attachment, 텍스트 경로를 파일 이동으로 해석하지 않는다. 실제 파일시스템 항목만 대상으로 한다.
- Copy는 CF_HDROP 기반 원본 목록, Cut는 동일 목록과 move 의도를 갖는다. Cut 시점에는 디스크를 변경하지 않는다. Paste 시 목적지와 원본을 다시 검증한다.
- 외부 앱과의 cut/paste는 IDataObject 수명 및 optimized/unoptimized move 완료 통지까지 P0-05에서 검증해야 한다. PWE가 원본까지 이동한 optimized move 완료 시 `Paste Succeeded=MOVE`로 통지한다. source에 삭제를 요구하는 unoptimized move 의미의 `Performed DropEffect=MOVE`와 함께 보내지 않는다. 전체 성공 전 batch 성공 통지를 보내지 않는다. [Shell 데이터 전송](https://learn.microsoft.com/en-us/windows/win32/shell/datascenarios)
- optimized move의 `Performed DropEffect`는 NONE 또는 미설정으로 유지한다. 원 IDataObject는 UI STA의 ClipboardBridge가 완료까지 보유하고, Shell worker에는 복사한 경로 DTO만 전달한다. 완료 통지는 UI STA로 되돌려 원 객체에 수행한다. 외부 객체의 async 프로토콜은 검증 없이 선언하지 않는다.
- 부분 실패 시 원본 선택을 통째로 재실행하지 않는다. 성공한 항목과 남은 원본을 재검증하고, 앱이 소유한 클립보드이면 남은 항목만 새 세션으로 구성한다. 외부 source의 부분 완료 통지를 안전하게 구현하지 못하면 외부 Cut 수신은 제한 상태로 표시한다. 이 제한은 인수 결과에 기록한다.
- 기본 파일 열기와 탐색기/속성 호출은 Shell API를 사용한다. 동적으로 조립한 cmd/PowerShell 문자열에 파일 경로를 넣지 않는다. 기본 열기는 임의 파일을 실행할 수 있으므로 사용자의 명시적 열기 명령에서만 수행한다.

## 9. 오류·진단·지원 범위

| 오류 코드 | 화면 동작 | 재시도/보존 |
|---|---|---|
| InvalidPath / BoundaryViolation / UnsupportedReparse | 이유와 외부 탐색기 열기 표시 | 자동 재시도 안 함 |
| NotFound / Offline / NetworkTimeout | 프로젝트 상태·요청 경로 표시 | 등록 보존, 수동 재시도 |
| AccessDenied / FileInUse | 실패한 항목과 사용자 조치 표시 | 권한 자동 상승 안 함 |
| EnumerationPartial / WatcherUnavailable | 일부 결과 또는 감시 제한 표시 | F5/재조회 |
| Conflict / Cancelled / Partial / Indeterminate | 항목별 실제 결과 표시 | 자동 덮어쓰기/자동 롤백 안 함 |
| RecycleUnavailable / UnsupportedPath | 삭제/미지원 작업 비활성화 | 원본 보존 |
| ConfigurationCorrupt / FutureSchema / SaveFailed | 복구 또는 읽기 전용 상태 안내 | 원본 파일 보존, 저장 실패 숨기지 않음 |

로그는 사용자 데이터 영역에만 보관한다. 기본 진단 로그는 correlation ID, 종류, 경과 시간, 결과 수, HRESULT를 기록하고 전체 경로·파일 내용은 제외한다. 중단 작업 확인용 최소 경로 기록은 별도 로컬 operation journal에 보관하며 보존·삭제 정책은 [데이터 설계](data-schema.md)에 따른다. 원격 텔레메트리는 MVP에서 전송하지 않는다.

## 10. 후속 확장 계약

- 같은 상대 경로 전환(B2-01, 구현됨 2026-12-07): `MainViewModel.SwitchToSamePathAsync`가 현재 `Location`의 ProjectId만 바꾼 후보를 `IPathPolicy.ResolveAsync(Browse)`로 확인한다.
  - 실패하면(없음·경로 중 reparse·연결 불가·권한) 상대 경로를 한 단계씩 올라가며 열 수 있는 가장 가까운 상위 폴더를 찾고, `ConfirmSamePathFallback`(기본은 예/아니요/취소 대화상자)으로 상위 폴더·루트·취소 중 하나를 고르게 한다(FR-PROJ-007).
  - 이동은 현재 탭의 컨트롤러로 하므로 뒤로 기록에 남는다. 파일 하나가 선택돼 있었고 같은 경로로 갔으면 같은 이름 파일을 다시 선택한다(기존 `pendingTreeFile` 경로).
  - 화면: 위치 버튼 줄 앞 **⇄ 프로젝트 ▾**(다른 프로젝트 목록), Alt+PageDown/PageUp(트리 순서 다음·이전, 순환), 트리 프로젝트 루트 우클릭 **같은 경로로 열기**. 오른쪽 패널에는 아직 없다.
- 즐겨찾기(B2-05 1차, 구현됨 2026-12-08, FR-PROJ-008): `UiStateDocument.Favorites`(`UiFavorite` = ProjectId+RelativePath, 추가 순서, 최대 200)에 둔다. 검증·정리는 탭과 같은 상대 경로 규칙이고, `UiStateSanitizer`가 등록에서 빠진 프로젝트와 대소문자만 다른 중복을 버린다(시작할 때와 등록 변경 때).
  - 화면 모델: `MainViewModel.ToggleFavorite`/`ToggleCurrentFavorite`(Ctrl+D)/`IsFavorite`(대소문자 무시)/`Favorites`(트리 순서로 묶음)/`OpenFavoriteAsync`. 열기는 B2-01과 같은 `OpenableAsync`(없으면 가장 가까운 상위 폴더·루트·취소)를 거쳐 현재 탭으로 이동하므로 뒤로 기록에 남는다.
  - 화면: 위치 버튼 줄 맨 앞 **★ 즐겨찾기 ▾**(지금 폴더 추가/빼기, 프로젝트별 목록, 빼기 하위 메뉴), 트리 폴더·프로젝트 행과 파일 목록 폴더 행 우클릭 **즐겨찾기에 추가/빼기**. 위치 버튼 줄은 `WrapPanel`이라 좁은 양쪽 패널에서는 위치 버튼이 다음 줄로 내려간다. 오른쪽 패널용 메뉴는 아직 없다.
- 정렬 옵션·아이콘 보기(B2-05 2차, 구현됨 2026-12-08):
  - 정렬: `ListingProjection.Apply(..., ListingOrder)`의 `FoldersFirst`·`NaturalNames`(기본 둘 다 켬). `NaturalNameComparer`는 ASCII 숫자 연속을 값으로 비교하고(자릿수 제한 없음) 나머지는 대소문자 무시 서수 비교, 같은 값의 0 채움 차이는 짧은 쪽을 앞에 둔다. 탐색 스냅숏의 기본 정렬도 같은 규칙이라, 기본 설정·이름 오름차순·필터 없음이면 다시 정렬하지 않는다. 트리 형제 정렬도 숫자 설정을 따른다(폴더 먼저는 트리에 적용하지 않음).
  - 저장: `UiLayout.FoldersFirst`·`NaturalSort`·`ViewMode`("details"|"icons"). 기존 문서는 기본값으로 읽는다.
  - 아이콘 보기: 같은 `Files` ListView의 `View`를 null로, `ItemsPanel`을 `VirtualizingTilePanel`(고정 104×92 DIP 타일, `IScrollInfo` 세로 스크롤, 보이는 줄만 컨테이너 생성·정리, `BringIndexIntoView`)로 바꾼다. 선택·우클릭 메뉴·끌어 놓기·즐겨찾기는 같은 목록이라 그대로 동작한다. 방향키는 화면 쪽에서 칸·줄 단위로 옮긴다. 10,000개 항목에서 한 화면 분량만 만드는지 시험한다.
  - 화면: 도구줄 **보기** 메뉴(자세히/아이콘, 정렬 기준·방향, 폴더 먼저, 숫자 순서). 오른쪽 패널은 자세히 보기만 둔다.
- 도구 연동(Phase 3 일부, 구현됨 2026-12-14, ADR-019):
  - 터미널: `ExplorerAppLauncher`의 `OpenTerminal`. 감지 순서 `%LOCALAPPDATA%\Microsoft\WindowsApps\wt.exe` → `pwsh.exe`(App Paths 또는 `Program Files\PowerShell\7`) → `System32\WindowsPowerShell\v1.0\powershell.exe`. Windows Terminal은 `-d <폴더>` 인수 하나로, PowerShell은 인수 없이 작업 폴더만 정해 새 콘솔로 띄운다. 기존 경로 검사(완전 경로, `"`·`*`·`?` 거부, 링크 거부)를 그대로 쓰고 파일은 부모 폴더로 바꾼다.
  - Git 상태: `IGitStatusReader`(Core 포트) ← `GitStatusReader`(Windows). `git --no-optional-locks -c core.fsmonitor=false -c core.quotepath=false -C <폴더> status --porcelain=v2 --branch --ignore-submodules=all --untracked-files=normal`, 환경 `GIT_OPTIONAL_LOCKS=0`·`GIT_TERMINAL_PROMPT=0`·`LC_ALL=C`, 표준 입력 닫음, 5초 뒤 프로세스 트리 종료. 결과는 Core `GitStatusParser`가 `GitStatus`(브랜치·커밋·앞섬/뒤처짐·스테이징/수정/추적 안 함/충돌)로 읽는다. 저장소 아님은 성공+null, 소유자 불일치(dubious ownership)는 AccessDenied로 알린다.
  - git.exe는 PATH의 완전 경로 항목(UNC 제외)과 `Program Files\Git\cmd`에서만 찾고, 작업 폴더를 git 폴더로 둔다. 프로젝트 폴더의 git.exe를 실행하지 않는다.
  - 화면 모델: `MainViewModel.RefreshGitAsync(projects, force)`가 동시에 둘까지 읽고 결과를 캐시해 트리를 다시 만들 때도 다시 붙인다. 시작·등록 변경(새 프로젝트)·파일 작업 뒤(대상, 복사가 아니면 원본 프로젝트도)·창 활성화(15초 간격)·메뉴의 새로 고침에서 읽는다. `UiLayout.ShowGitStatus`로 끈다.
- 드래그 앤 드롭(B2-04, 구현됨 2026-12-08, ADR-018): 별도 작업 엔진 없이 놓기를 `MainViewModel.DropAsync` → 기존 `ExecuteAsync`(단일 큐·`PathPolicy`·작업 기록)로 보낸다. WPF 쪽은 `Views/FileDragDrop.cs`(`DragData`, 목록용 `FileListDragDrop`, 트리용 `ProjectTreeDragDrop`).
  - 끌어 내기: 파일 목록(양쪽 패널)의 선택 항목을 CF_HDROP + `Preferred DropEffect`=COPY + 앱 세션 표식(`PWE.FileDrag.v1`)으로 내보내고 허용 효과는 **Copy만** 준다. 다른 프로그램은 복사만 할 수 있고 원본을 옮기거나 지우지 않는다. 링크 폴더가 섞이면 끌기를 시작하지 않는다. 여러 항목 중 선택된 행을 누르면 놓을 때까지 선택을 유지한다(끌지 않고 떼면 그 행만 선택).
  - 놓기 대상: 목록 빈 곳·파일 행 → 그 목록의 현재 폴더(`CurrentPathIfWritable`, 읽는 중이면 거부), 목록 폴더 행·트리 프로젝트/폴더 행 → 그 폴더. 대상 행을 강조하고 상태 줄에 안내한다. `DropProblem`: 모두 이미 그 폴더에 있으면 아무것도 안 함, 일부만이면 안내, 폴더를 자기 안으로는 거부.
  - 효과: 왼쪽 버튼 = Copy. 오른쪽 버튼 = 놓은 뒤 복사/이동/취소 메뉴(앱 세션의 파일만 이동 가능, 폴더 이동·외부 항목 이동은 비활성). 메뉴는 끌기 루프가 끝난 뒤 연다. 원본 프로그램에는 항상 Copy를 돌려줘 원본 삭제(unoptimized move)를 요청하지 않는다.
  - 외부에서 받기: CF_HDROP의 완전한 경로만 받고 놓을 때 속성을 읽어 폴더 여부를 정한다. 없는 경로·읽기 실패·링크 폴더는 거부, 가상 항목·텍스트는 받지 않는다. 외부 항목은 Origin `DropFromOutside`로 Copy만 한다.
  - 프로젝트 정렬: 트리의 프로젝트 행을 끌면 앱 전용 형식(`PWE.ProjectDrag.v1`, 프로젝트 ID)만 담아 다른 프로그램은 받지 못한다. 다른 프로젝트 행에 놓으면 `MoveProjectToAsync` → `ProjectUpdate(Order=대상 Order)`로 그 자리에 넣는다.
  - 검증: 화면 모델 시험(복사·이동·외부 이동 거부·폴더 이동 거부·같은 폴더·자기 안), 놓기 데이터 판독 시험, 실제 앱에서 마우스 입력으로 목록→트리 복사, 오른쪽 버튼 메뉴 이동, 여러 항목→폴더 행, 프로젝트 순서 바꾸기, Windows 탐색기→목록 복사를 확인했다(2026-12-08).
- 탭(B2-02, 구현됨 2026-12-07): 탭마다 `NavigationController`를 하나씩 두어 generation·history·snapshot을 나누고, 이름 필터도 탭별로 둔다. `MainViewModel`은 활성 탭의 컨트롤러로 바꿔 끼워 기존 목록·트리 동기화·감시·파일 작업 경로를 그대로 쓴다. 파일 작업 큐, 프로젝트 등록, 정렬, 숨김 표시, 용량 계산은 공유한다.
  - 화면: 파일 목록 왼쪽의 세로 탭 목록(위에서 아래로, 새 탭은 맨 아래). 최대 20개, 마지막 탭은 닫지 않는다. Ctrl+T(지금 폴더로 새 탭)·Ctrl+W·Ctrl+Tab/Ctrl+Shift+Tab·가운데 클릭 닫기, 트리·파일 목록 폴더 우클릭 **새 탭에서 열기**, 탭 우클릭 닫기·다른 탭 모두 닫기.
  - 전환: 활성 탭만 감시하므로 탭을 고르면 가지고 있던 목록을 바로 보이고 같은 위치를 다시 읽는다(Refresh). 아직 연 적 없는 탭(새 탭·복원된 탭)은 그때 처음 읽는다(Restore: 없으면 상위 폴더). 비활성 탭의 늦은 상태 알림은 목록에 반영하지 않고 탭 제목만 갱신한다.
  - 저장: `ui-state.json`의 `tabs`(프로젝트 ID·상대 경로·필터)와 `activeTab`. 뒤로/앞으로 기록은 저장하지 않는다. 등록 해제된 프로젝트의 탭은 닫고, 별칭·색상 변경은 탭 제목·색에 반영한다.
- 양쪽 패널(B2-06, 구현됨 2026-12-07): 오른쪽 패널은 `SecondPaneViewModel`(자기 `NavigationController`·필터·정렬·감시)이고 왼쪽 패널은 기존 화면(탭·트리·파일 명령)을 그대로 쓴다. 두 패널 사이 복사·이동은 `MainViewModel.TransferAsync` → 기존 `ExecuteAsync`(단일 파일 작업 큐·`PathPolicy` 검증·작업 기록)로만 간다.
  - 규칙: 폴더는 복사만 허용하고(아래 폴더 복사) 이동은 막는다. 원본과 같은 폴더로의 전송, 폴더를 자기 안으로 복사, 링크 폴더 복사는 화면에서 먼저 거부한다. 대상 패널이 읽는 중이거나 목록이 불완전하면 보내지 않는다(`CurrentPathIfWritable`). 작업 뒤 두 패널을 다시 읽는다.
  - 폴더 복사(2026-12-07, 사용자 요청): `PathPolicy`에 `IDirectoryTreeInspector`(Windows 구현 `DirectoryTreeInspector`)를 주면 Copy 요청의 폴더 원본을 허용한다. 검사기는 하위 트리를 너비 우선으로 끝까지 읽어 reparse point(정션·심볼릭 링크·클라우드 자리 표시자), 한 폴더 안 대소문자만 다른 이름, 읽기 실패, 100,000개 초과 중 하나라도 있으면 실패하고 그 상대 경로를 알린다. 원본·대상 겹침 검사는 검사기보다 먼저 한다. Move·Rename·Recycle의 폴더 원본은 그대로 거부한다. 실제 복사는 기존 Shell `IFileOperation.CopyItem`(충돌 시 Windows 합치기 대화상자)이며 하위 항목 콜백 실패는 기존대로 결과를 "확인 필요"로 만든다. 검사와 복사 사이의 변경(TOCTOU)은 막지 못한다. 클립보드 복사·붙여넣기에도 같은 규칙을 쓰고 폴더 잘라내기는 막는다.
  - 화면: **양쪽 패널** 확인란(Ctrl+Shift+D)으로 켜고 끈다. 왼쪽 도구줄 **복사 →**·**이동 →**, 오른쪽 패널 **← 복사**·**← 이동**·뒤로·앞으로·상위·새로 고침·**왼쪽에서 열기**·위치·필터·목록(이름·크기·수정 시각, 헤더 정렬). 트리·파일 목록 폴더 우클릭 **오른쪽 패널에서 열기**, 파일 목록 우클릭 **오른쪽 패널로 복사/이동**. 오른쪽 패널에서 누른 키(Enter·Backspace·F5)는 오른쪽 패널에만 적용한다.
  - 배치: 탭 목록 | 왼쪽 목록 | 분할선 | 오른쪽 패널. 켜져 있으면 탭 목록을 124 DIP로 줄인다. 900 DIP 창에서도 두 목록이 잘리지 않지만 좁으므로 트리 폭을 줄여 쓴다.
  - 저장: `ui-state.json`의 `dualPane`과 `secondPane`(프로젝트 ID·상대 경로·필터). 꺼도 마지막 위치를 기억해 다시 켜면 그 자리에서 연다. 프로젝트 등록이 해제되면 오른쪽 패널을 비운다.
- 전체 검색(B2-03, 구현됨 2026-12-07): `IFileSearchService.SearchAsync(SearchRequest, IProgress<SearchBatch>, token)` → `SearchSummary`. 요청은 범위 목록(`SearchScope` = 프로젝트+상대 폴더)·`NameFilter` 구문 검색어·폴더 포함·숨김 포함·결과 상한(5,000). 결과 `SearchHit`은 ProjectId+프로젝트 기준 RelativePath와 전체 경로·크기·수정 시각이다. 현재 폴더 필터를 재귀 파일시스템 호출로 확장하지 않고 별도 서비스(`FileSearchService`, Windows)와 별도 창(`SearchWindow`/`SearchViewModel`)으로 둔다.
  - 순회: 범위마다 너비 우선, reparse point는 결과에만 넣고 들어가지 않음, `!` 조건에 맞는 폴더는 들어가지 않음, 숨김·시스템은 요청 시에만. 범위가 겹치면 다른 범위의 루트 폴더는 그 범위에 맡겨 결과가 한 번만, 가장 안쪽 프로젝트 소속으로 나온다. 같은 루트가 두 번 등록되면 한 번만 찾는다. 프로젝트 밖으로 벗어나는 범위는 거부한다.
  - 결과 전달: 200개 또는 150ms마다 묶어 보낸다(결과가 없어도 진행 수치를 보냄). 취소·상한·완료는 예외가 아니라 요약으로 돌려준다. 읽지 못한 폴더·건너뛴 링크·찾지 못한 프로젝트를 요약에 센다.
  - 화면: 새 검색은 이전 검색을 취소하고 세대 번호로 이전 검색의 늦은 묶음을 버린다(AT-025 stale 방지). 결과 열기는 `MainViewModel.RevealAsync`가 폴더는 그 폴더로, 파일은 부모 폴더로 이동한 뒤 선택한다(이름 필터 해제). 링크 폴더는 파일처럼 부모에서 선택한다.
- 네트워크 배포: `IDeployTransport`/`IDeploySession`(SMB 구현 하나)과 `DeploymentRunner`의 대상별 병렬 실행으로 등록 프로젝트 밖 원격 공유에 쓴다. 기존 `FileOperationService`·`PathPolicy` 경계를 넓히지 않는다. 화면은 별도 `DeploymentWindow`(한 개만 열림)와 모달 `DeployAccountsWindow`이며, 프로젝트 관리 메뉴 **네트워크 배포…**와 트리·파일 목록 우클릭 **배포 프로필에 추가…**로 연다. [네트워크 배포 설계](network-deployment-design.md).
- 도구 연동: 명시된 실행 파일과 인수 배열을 사용하는 어댑터로 추가한다. 현재 버전을 확인하지 않은 외부 CLI 규약은 미리 고정하지 않는다.

Phase 1 착수와 완료 판정은 각각 [Phase 0 게이트](phase-0-validation.md)와 [구현 계획](implementation-plan.md)을 따른다.
