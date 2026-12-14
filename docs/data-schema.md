# 설정 및 상태 데이터 설계

기준: [상세설계](detailed-design.md). 아래 JSON은 schemaVersion 1의 예시이며 실제 사용자 설정을 생성한 것이 아니다. 초안의 문자열 ID 예시는 제품이 저장한 기존 데이터가 아니므로 마이그레이션 대상으로 간주하지 않는다.

## 1. 저장 위치와 소유권

프로덕션은 `Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)`로 경로를 구하고 그 아래 `ProjectWorkspaceExplorer`를 사용한다. 환경 변수 문자열이나 개발 PC의 절대 경로를 하드코딩하지 않는다.

```text
<LocalApplicationData>/ProjectWorkspaceExplorer/
  workspace.json
  ui-state.json
  canonical-sync.json        # 정본 비교 창: 직접 지정한 ai_skills 폴더, 프로젝트별 추가 스킬 폴더
  backups/
  logs/
  operations/
  recovery/
  folder-sizes/index.sqlite3  # 디렉터리 용량 결과 캐시, SQLite/WAL
  deploy/profiles.json        # 네트워크 배포 프로필(7절)
  deploy/accounts.json        # 배포 대상 계정, 비밀번호는 DPAPI 암호문만(7절)
  deploy/account.ini          # 사용자가 직접 쓰는 IP별 계정·평문 비밀번호(선택, 앱은 읽기만, 7절)
  deploy/runs/<runId>.json    # 배포 실행 기록, 최근 100건(7절)
```

- `workspace.json`: 사용자 등록 정보와 Workspace 기본 설정. 사용자 명령이 성공할 때 저장한다.
- `ui-state.json`: 폐기 가능한 UI 복원 정보. 750ms 디바운스, 종료 시 최대 2초 flush를 시도한다.
  - 탭(2026-12-07): `"tabs":[{"projectId":"…","relativePath":"src\\ui","filter":"*.cs"}, …]`(위에서 아래 순서, 최대 20개, 필터 1,000자·제어 문자 없음)와 `"activeTab":<인덱스>`. 없는 이전 문서는 빈 목록으로 읽고 선택 위치 하나를 탭으로 연다. 등록에서 빠진 프로젝트의 탭은 읽을 때 버리고 `activeTab`은 원래 가리키던 탭을 따라간다(그 탭이 없으면 0). schemaVersion은 1 그대로다(선택 필드 추가).
  - 양쪽 패널(2026-12-07): `"dualPane":true|false`와 `"secondPane":{"projectId":"…","relativePath":"…","filter":"…"}|null`(탭과 같은 검증). 등록에서 빠진 프로젝트를 가리키면 `secondPane`만 버리고 켜짐 여부는 둔다(다시 열 때 왼쪽 폴더에서 시작).
  - 즐겨찾기(2026-12-08): `"favorites":[{"projectId":"…","relativePath":"docs"}, …]`(추가한 순서, 최대 200개, 상대 경로는 탭과 같은 검증). 없는 이전 문서는 빈 목록으로 읽는다. 읽을 때와 프로젝트 등록이 바뀔 때 등록에서 빠진 프로젝트, 잘못된 경로, 정규화 후 대소문자만 다른 중복을 버린다. schemaVersion은 1 그대로다.
- `canonical-sync.json`: `{"schemaVersion":1,"libraryRoot":"<절대 경로>|null","extraSkillFolders":{"<프로젝트 ID>":["<절대 경로>", ...]}}`. 정본 비교 창에서 바꿀 때만 임시 파일을 거쳐 저장한다. 읽지 못하면 기본값(자동 탐색, 추가 폴더 없음)으로 비교하고 창에 알린다. 프로젝트당 추가 폴더는 20개까지다.
- `operations/<operationId>.json`: 변경 전 요청과 완료 결과. 앱 종료로 결과가 불명확한 작업을 찾는 용도다. 복구/Undo 엔진이 아니다.
- 개발·통합 테스트는 주입한 전용 임시 AppData 루트를 사용한다. 실제 사용자의 앱 데이터와 fixture를 공유하지 않는다.
- 포터블 실행도 사용자 데이터는 이 위치에 저장한다. 실행 파일 폴더나 등록 프로젝트 안에 portable 설정을 자동 생성하지 않는다.
- 저장 폴더 자체 또는 그 상위/하위와 겹치는 경로는 프로젝트로 등록하지 않는다. 그렇지 않으면 외부 메타데이터 불변식을 지킬 수 없으므로 ‘앱 데이터와 겹치는 경로’ 오류를 표시한다.

## 2. Workspace 문서

```json
{
  "schemaVersion": 1,
  "revision": 1,
  "workspace": {
    "id": "1523f51e-dc88-421d-9bbc-8238f6aff009",
    "name": "Main Workspace",
    "defaultRoot": "D:\\Workspace"
  },
  "projects": [
    {
      "id": "8ddfa301-c203-41d2-a794-5273251e542f",
      "displayName": "hfSim",
      "path": "D:\\Workspace\\hfSim",
      "source": "workspace-root",
      "color": "#3B82F6",
      "order": 0
    },
    {
      "id": "d421bf41-a747-4ccc-a103-38d438f569ce",
      "displayName": "World Model",
      "path": "E:\\Research\\WorldModel",
      "source": "external",
      "color": "#F59E0B",
      "order": 1
    }
  ]
}
```

| 필드 | 제약 |
|---|---|
| schemaVersion | 필수 정수, 현재 1. 더 높은 버전은 읽기 전용 복구 모드 |
| revision | 필수 64비트 정수, 1 이상. 성공 저장마다 1 증가 |
| workspace.id | 필수 GUID, 새 Workspace 생성 때 발급 후 유지 |
| workspace.name | trim 후 1~120자, 제어 문자 금지 |
| workspace.defaultRoot | null 또는 정규화한 절대 디렉터리 경로. 존재하지 않아도 저장 정보 보존 |
| projects | 배열, 초기 운영 검증 50개. 저장 안전 상한 1,000개이며 성능 보장을 뜻하지 않음 |
| projects[].id | 필수·중복 불가 GUID |
| displayName | trim 후 1~120자, 제어 문자 금지. 이름 중복은 허용하되 전체 경로로 구분 |
| path | 필수 절대 일반 파일시스템 경로, 경로 정책 적용. 오프라인은 유효 설정 |
| source | `workspace-root` 또는 `external`, 등록 당시 분류. 현재 위치 판정에 사용하지 않음 |
| color | `#[0-9A-Fa-f]{6}`. 접근성 대비는 UI 토큰에서 조정 |
| order | 0 이상 정수. 저장 시 연속 순서로 정규화. 읽기 시 동률은 id로 안정화 |

필수 필드 누락, 잘못된 enum, 중복 ID/경로는 구조 오류다. 로드 시 경로 존재 여부와 JSON 구조 검증을 분리한다. 루트 연결 실패로 등록을 삭제하거나 schema 오류로 처리하지 않는다. 최종 경로·파일 ID는 런타임 검사 값이므로 이 문서에 영속 식별자로 저장하지 않는다.

## 3. UI 상태 문서

```json
{
  "schemaVersion": 1,
  "revision": 1,
  "workspaceId": "1523f51e-dc88-421d-9bbc-8238f6aff009",
  "selectedProjectId": "8ddfa301-c203-41d2-a794-5273251e542f",
  "selectedRelativePath": "reference",
  "expandedPathsByProject": {
    "8ddfa301-c203-41d2-a794-5273251e542f": ["", "reference", "src"]
  },
  "lastPathsByProject": {
    "8ddfa301-c203-41d2-a794-5273251e542f": "reference",
    "d421bf41-a747-4ccc-a103-38d438f569ce": ""
  },
  "layout": {
    "windowWidthDip": 1200,
    "windowHeightDip": 800,
    "isMaximized": false,
    "leftPanelWidthDip": 300,
    "viewMode": "details",
    "showHidden": false,
    "autoFolderSize": true,
    "sortColumn": "name",
    "sortDescending": false,
    "foldersFirst": true,
    "naturalSort": true,
    "showGitStatus": true
  }
}
```

- `workspaceId`가 현재 Workspace와 다르면 UI 상태만 초기화한다. 삭제된 프로젝트 ID의 상태는 무시한다.
- `selectedProjectId`는 GUID 또는 null이다. null이면 `selectedRelativePath`는 빈 문자열이다. 비어 있는 Workspace는 프로젝트 추가 안내를 표시한다.
- 상대 경로는 루트 `""`, 그 외 `reference\papers` 형태다. 절대 경로, 빈 중간 세그먼트, `.`/`..`, 금지 문자를 거부한다. 물리 경로를 조합한 뒤 경계 재검증도 수행한다.
- 경로마다 최대 32,000 UTF-16 code unit의 파싱 상한을 두되 실제 작업의 지원 길이를 뜻하지 않는다. Shell 지원 여부는 별도 capability다.
- 프로젝트별 펼침 경로는 최대 200개, 전체 최대 2,000개만 저장한다. 활성 경로의 조상과 최근 사용 순으로 선택한다. 복원은 활성 경로 우선으로 최대 20개 노드씩 나누고 사용자의 새 이동이 오면 중단한다.
- 창 크기는 유한 양수 DIP, 트리 폭은 180~600 DIP 범위로 보정한다. sortColumn은 name/type/size/modified, viewMode는 details 또는 icons(2026-12-08, 아이콘 보기)만 허용하고 다른 값은 details로 보정한다. foldersFirst·naturalSort(2026-12-08)와 showGitStatus(2026-12-14)는 없으면 true다.
- 필터 문자열, 선택 파일, Back/Forward 기록, 진행 중 탐색 generation, 파일 메타데이터 캐시, 감시 핸들은 영구 저장하지 않는다. 재실행은 마지막 위치의 완전한 재조회로 시작한다.

## 4. 안전한 저장과 동시 실행

1. 현재 사용자별 단일 인스턴스 mutex로 설정 writer를 하나로 제한한다. 두 번째 실행은 기존 창 활성화만 요청한다. IPC가 불가능하면 안내 후 종료하며 별도 writer를 열지 않는다.
2. 파일별 `SemaphoreSlim`으로 저장을 직렬화한다. 로드 당시 revision과 원본 UTF-8 바이트의 SHA-256을 `StateVersion`으로 보관하고, 저장 준비 및 게시 직전에 현재 파일과 비교한다. revision을 올리지 않은 외부 수정도 충돌로 처리한다. 충돌 시 게시하지 않고 원본 보존·재로드를 제안한다.
3. 메모리 DTO의 구조·참조를 검증하고 UTF-8 JSON을 같은 디렉터리의 고유 임시 파일로 직렬화한다. 최대 파일 크기는 workspace 4 MiB, UI 상태 2 MiB로 제한한다.
4. 임시 파일을 flush한 뒤 닫고 다시 읽어 파싱·구조를 검사한다. 기존 파일이 있으면 같은 볼륨의 `File.Replace`와 backup 경로를 사용한다. 최초 생성은 같은 디렉터리의 rename/move로 게시한다. ‘기존 파일 삭제 후 새 파일 복사’는 사용하지 않는다.
5. 게시가 성공한 경우에만 revision과 UI의 저장 완료 상태를 갱신한다. Workspace 저장 실패면 등록/해제 명령도 실패로 반환하고 기존 목록을 유지한다. UI 상태 저장 실패는 탐색을 유지하되 복원되지 않을 수 있음을 알린다.
6. 교체 직후 backup fingerprint가 예상 원본과 다른지 확인한다. 다르면 검사/교체 사이의 외부 수정 가능성이 있으므로 backup을 recovery에 보존하고 추가 저장을 중단하여 충돌을 알린다. 실행 중 외부 편집기 같은 비협조 writer와의 경쟁을 완전히 배제한다고 보장하지 않는다. 자동 복원으로 다시 덮어쓰지 않는다.
7. 정상 backup은 파일별 최근 5세대만 보관한다. 충돌 recovery 원본은 일반 backup 순환에서 제외한다. 다음 시작에서 남은 임시 파일은 정상 설정으로 채택하지 않고 복구 후보로 격리한다.

`File.Replace`는 기존 내용을 교체하고 백업을 만드는 API다. 이 저장 프로토콜의 프로세스 중단 동작은 Phase 0에서 검증한다. 두 파일 간 트랜잭션이나 모든 저장장치의 전원 손실 내구성을 보장하지 않는다. [File.Replace](https://learn.microsoft.com/en-us/dotnet/api/system.io.file.replace)

Workspace를 먼저 커밋한 뒤 UI 상태를 저장한다. 중간 종료로 UI가 오래되어도 참조 정리 규칙으로 회복한다. 파일시스템 원본과 설정 저장 사이의 원자적 트랜잭션은 제공하지 않는다.

등록 서비스는 Workspace 저장과 변경 snapshot 통지만 소유한다. App lifecycle coordinator가 상태 검증 모듈의 UIStateSanitizer를 호출하고 UI 상태를 저장한다. Workspace 커밋 뒤 UI 저장 실패는 경고·재시도 대상이며 성공한 등록 해제를 실패로 되돌리지 않는다. 재실행 시 같은 sanitizer로 오래된 참조를 다시 정리한다.

## 5. 로드·복구·마이그레이션

| 상태 | 처리 |
|---|---|
| 최초 실행, 설정 없음 | 디스크를 수정하지 않는 빈 Workspace 화면. 최초 설정 저장 명령 시 생성 |
| 정상 workspace, 손상 UI | workspace 유지, UI 원본은 recovery에 보존 후 기본 상태 사용 |
| 손상 workspace | 원본을 recovery에 보존하고 최근 유효 backup 후보와 시각·프로젝트 수 제시 |
| 모든 workspace 후보 손상 | ‘등록 정보 복구 필요’ 화면. 빈 설정으로 원본을 자동 덮어쓰지 않음 |
| 더 높은 schemaVersion | 파일 보존, 쓰기 금지, 호환 앱 또는 복구 안내 |
| 지원하는 구버전 | 원본 백업 → 메모리 변환 → 검증 → 명시된 버전으로 게시 |
| 경로 오프라인/접근 거부 | 등록 정보 정상 로드, 런타임 상태만 변경 |
| ui-state의 잘못된 경로/범위 | 해당 UI 필드만 기본값으로 보정하고 경계 밖 탐색 금지 |

초기 릴리스는 version 1만 읽고 쓴다. 다음 버전부터 `IStateMigration(fromVersion, toVersion)`을 한 단계씩 적용한다. ‘버전 숫자만 바꾸는 변환’은 금지한다. 동일 버전의 알 수 없는 필드는 동작에 관여하지 않는 확장 데이터로 round-trip한다. 알 수 없는 필드를 경로나 명령으로 해석하지 않는다. 동작·안전성 의미가 바뀌는 형식은 schemaVersion을 올려 구버전이 쓰기를 중단하게 한다. 중복 JSON property는 유효성 검사에서 거부한다.

스토어의 로드 결과는 Missing/Loaded/NeedsRecovery/UnsupportedSchema를 구별한다. 복구 후보는 ID·시각·검증 결과·문서 요약으로 반환하며 자동 선택하지 않는다. 명시적 복구는 선택 당시 원본 fingerprint와 후보 내용을 다시 검증하고 원본을 보존한 뒤 게시한다. IStateStore의 상세 반환·복구 계약은 [상세설계 4절](detailed-design.md)을 따른다.

설정은 사용자가 수정할 수 있는 로컬 데이터지만 탐색·파일 작업 명령으로 신뢰하지 않는다. 복원된 경로도 매번 동일한 경로 정책을 거친다.

## 6. 파일 작업 중단 기록과 진단

operation journal의 최소 필드는 operationId, kind, startedAtUtc, sourcePaths, destinationDirectory, requestedName, status, completedAtUtc?, itemResults, reconciliationAcknowledged다. 전체 경로를 포함하므로 진단 로그와 분리하고 운영체제 사용자 데이터 폴더의 접근 권한을 상속한다. 암호화 저장으로 주장하지 않는다.

status는 Started 또는 파일 작업 전체 결과의 Succeeded/CompletedWithSkips/Partial/Cancelled/Failed/Rejected/Indeterminate다. Started에는 완료 시각이 없으며, 비정상 종료 뒤에는 성공으로 추정하지 않고 미확인 작업으로 조회한다. 확인 처리는 journal에만 기록하고 원본 파일을 변경하지 않는다. 항목 결과 enum·실제 대상·HRESULT는 공통 FileOperationResult 계약을 그대로 사용한다.

- Shell 실행 전에 Started 기록을 안전하게 게시한다. 게시 실패 시 변경 작업을 시작하지 않는다.
- 완료 후 실제 결과를 저장한다. 결과 저장 실패면 원본/대상을 재조회하고 ‘작업 결과 기록 실패’를 표시한다. 파일 작업 성공을 설정 저장 실패와 혼동하지 않는다.
- 시작 기록만 남았으면 재실행 시 재확인 목록을 표시한다. 자동 재시도·원본 삭제·자동 롤백을 수행하지 않는다. 파일 존재 여부만으로 복사 데이터의 완전성을 판정하지 않는다.
- 완료한 journal은 완료 시각이 7일 이상 지났거나 보존 대상 완료 기록이 1,000건을 초과하면 완료 시각·ID 순으로 오래된 것부터 정리한다. Started/Indeterminate의 미확인 기록은 이 개수와 자동 정리에서 제외하고 사용자 확인 전 보존한다. journal 게시는 설정 저장 모듈의 공통 원자적 JSON 게시 기능을 사용한다.
- 일반 진단 로그는 파일 내용·전체 경로를 기본 제외하고 10 MiB × 5개로 순환한다. 사용자가 상세 진단을 켠 경우 경로 포함 여부를 안내하며 공유/내보내기는 별도 명령으로만 수행한다.
- crash 복구용 경로 기록과 UI 상태가 모두 프로젝트 밖에 있는지 시험한다. 앱 로그는 Windows Undo 정보를 재현하지 않는다.

## 7. 네트워크 배포 데이터

D2에서 저장 형식을 구현했다(`DeploymentStoreRules`, `PWE.Windows.Deployment`). 화면 연결은 D4다. [네트워크 배포 설계](network-deployment-design.md).

- 저장: `AtomicJsonPublisher`로 임시 파일을 거쳐 교체하고 `deploy/backups/`에 직전 5개를 남긴다. 불러올 때의 SHA-256과 지금 파일이 다르면 저장을 거부한다(다른 창의 저장을 덮지 않음).
- revision: 문서 `revision`은 저장마다 1 증가. 프로필별 `revision`은 새 프로필 1, 내용이 바뀐 프로필만 1 증가하며 실행 기록이 이 값을 인용한다.
- 손상 파일: JSON 오류·필수 값 누락·검증 실패는 "손상"으로 읽고 덮어쓰지 않는다. 사용자가 확인하면 `deploy/recovery/<파일>.<시각>.<id>.corrupt`로 옮긴 뒤 새로 저장한다.
- 상위 버전: 더 높은 `schemaVersion`은 읽기 전용이며 저장·옮기기 모두 거부한다.
- 미완성 프로필: 항목·대상·대상 경로가 비어 있어도 저장할 수 있다. 들어 있는 값은 형식을 검사한다(대상 주소는 정규화된 값, 같은 대상·경로 중복 금지, 동시 배포 1~4).

`deploy/profiles.json`:

```json
{
  "schemaVersion": 1,
  "revision": 3,
  "profiles": [
    {
      "id": "0b6f6a3e-5d1c-4f1e-9a51-8d0f3c6b2a10",
      "name": "시험장 PC",
      "revision": 2,
      "protocol": "smb",
      "items": [
        { "id": "5c1e…", "sourcePath": "D:\\work\\app\\bin\\Release", "kind": "directory", "contentsOnly": true },
        { "id": "9a2b…", "sourcePath": "D:\\work\\app\\config.json", "kind": "file" }
      ],
      "fileFilter": "!*.pdb;!*.tmp",
      "destinationPath": "deploy\\app",
      "targets": [
        { "id": "e3d1…", "host": "192.168.0.10", "accountId": "a71c…", "enabled": true, "destinationOverride": null }
      ],
      "options": { "createDestination": false, "verifyHash": false, "maxParallelTargets": 2 }
    }
  ]
}
```

`deploy/accounts.json`:

```json
{
  "schemaVersion": 1,
  "revision": 1,
  "accounts": [
    { "id": "a71c…", "label": "시험장", "userName": ".\\deploy", "protectedPassword": "<DPAPI CurrentUser 암호문 Base64>" }
  ]
}
```

- `protectedPassword`는 같은 Windows 사용자·PC에서만 복호화된다(DPAPI CurrentUser, 앱 고유 entropy). 복호화에 실패하면 계정을 지우지 않고 "비밀번호 다시 입력 필요"로 표시한다. 값은 DPAPI 암호문 머리를 가진 Base64만 허용하므로 평문은 저장되지 않는다. `null`은 비밀번호 없음이다.
- 평문 필드는 두지 않는다. 읽을 때 `password`·`pwd`·`secret` 같은 이름의 필드가 있으면 값은 무시하고 필드 이름만 경고하며, 다음 저장 때 파일에서 사라진다.
- `deploy/account.ini`(선택, ADR-016 보완): 사용자가 쓰는 평문 파일. 앱은 없을 때 예시(주석만)를 만드는 것 외에는 쓰지 않는다. 섹션 이름은 대상 IP·호스트(`DeploymentRules.ValidateHost`로 정규화), 키는 `user`(필수), `password`(비면 비밀번호 없음), `label`(선택). `;`·`#`로 시작하는 줄은 주석이고 줄 중간 주석은 없다. 값 앞뒤 공백은 잘리며 큰따옴표로 감싸면 보존한다. 같은 호스트가 두 번 나오면 뒤의 것은 쓰지 않는다. 계정 ID는 호스트에서 만든 고정 GUID라 프로필에 저장되지 않는다.

```ini
[192.168.0.10]
user=.\deployuser
password=<사용자가 직접 입력>
label=시험 PC 1
```
- `deploy/runs/<runId>.json`(runId는 하이픈 없는 GUID): 시작 때 쓰고 끝날 때 같은 파일을 다시 쓴다. 최근 100건(파일 수정 시각 기준)을 넘으면 오래된 기록부터 지운다. 비밀번호·원본 전체 경로는 기록하지 않으며, 항목 경로가 드라이브·UNC·`..`를 포함하면 저장을 거부한다. `Same`으로 건너뛴 파일은 개수만 남기고 목록에 넣지 않는다.

```json
{
  "schemaVersion": 1,
  "runId": "7c0e…",
  "profileId": "0b6f6a3e-5d1c-4f1e-9a51-8d0f3c6b2a10",
  "profileRevision": 2,
  "profileName": "시험장 PC",
  "startedUtc": "2026-12-01T09:00:00+00:00",
  "finishedUtc": "2026-12-01T09:01:12+00:00",
  "targets": [
    {
      "targetId": "e3d1…", "host": "192.168.0.10", "destination": "deploy\\app",
      "outcome": "partiallyFailed", "copied": 12, "skipped": 340, "failed": 1, "bytesCopied": 5242880,
      "items": [
        { "relativePath": "bin\\app.exe", "status": "failed", "hResult": -2147024864, "message": "다른 프로세스가 사용 중" }
      ],
      "message": null, "hResult": null
    }
  ]
}
```

`outcome`: `succeeded`·`partiallyFailed`·`failed`·`cancelled`·`notStarted`. 항목 `status`: `copied`·`skipped`·`failed`·`cancelled`·`notStarted`.
