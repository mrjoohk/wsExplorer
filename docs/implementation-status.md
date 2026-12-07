# 구현 상태와 재개 지점

기준일: 2026-11-06. 표준 모듈은 GPT-6.1 Terra, 난도가 높은 Windows Shell·클립보드·비동기 탐색·선택 분석 선점 및 경쟁 검토는 GPT-6.1 Sol에 배정했다. 메인은 공통 계약·프로젝트 설정·통합·검증의 단일 writer다.

## 현재 결과

- .NET 10 SDK 10.0.403 준비 완료. 다운로드 SDK는 SHA-512 확인했고, 사용자가 시스템 설치도 완료했다.
- Core/Windows/App 세 어셈블리, Core/Windows/STA UI 세 테스트 프로젝트, 자체 포함 win-x64 개발 프리뷰 구현.
- 실제 검사: Core 36개, Windows 99개, STA UI 30개, 합계 165개 통과. 실제 동일·교차 볼륨 파일 생성/복사/이동/이름 변경과 SHA-256 검증 포함.
- WPF 실행: 프로젝트 등록, 목록·트리 렌더, 하위 폴더/Back, 외부 상태 저장 확인. 배포 폴더의 coreclr.dll 직접 로드 확인.
- 성능: 실제 WPF 컨트롤, 50개 프로젝트, 1,000/10,000개 목록 각 3회 워밍업+30회 측정. 원시 수치는 [검증 결과](../reports/phase0/2026-11-02/verification.md)를 따른다.
- 프리뷰 .2: Breadcrumb 밑줄 표시 수정, 펼친 폴더의 숫자·색상 논리 용량 자동 계산, 전경 작업·창 전환 시 양보 및 캐시·시간·개수 제한. [부하 검토](folder-size-performance.md) · [프리뷰 .2 검증](../reports/performance/2026-11-02-folder-size/verification.md)
- 프리뷰 .3: 프로젝트 표시 순서의 단일 조사, 자식 소계 합산, 실행 구간·접기 후 진행 유지, SQLite 디렉터리 결과 인덱스, 부모 비중 색·막대. [현재 검증](../reports/performance/2026-11-02-project-size/verification.md)
- 프리뷰 .4: 결과 범위를 루트·직계 폴더/파일로 제한, 프로젝트 완료 후 비율 일괄 반영, 항목별 대기 제거와 묶음 처리, 전체 계산 완료 시간 비교. [현재 검증](../reports/performance/2026-11-02-shallow-size/verification.md)
- 프리뷰 .5: 임의 깊이 폴더의 내부 분석/취소/재분석, 같은 분석의 부모 합계 기준 비율, 완료 후 공개, 작업자 공유 및 최대 32개 범위 보관, 실제 부모 폴더로 트리 파일 선택. [현재 검증](../reports/performance/2026-11-02-selective-size/verification.md)
- 프리뷰 .6: 선택 분석의 묶음 지점 우선 처리와 자동 DFS 재개, 용량 큰 순 정렬·설정 보관, 숨김/일반 폴더/직접 파일 구성 합계, SQLite 캐시 스키마 2 이전, 1,000 형제 항목 정렬 회귀와 실제 창 검증. [현재 검증](../reports/performance/2026-11-03-size-usability/verification.md)
- 프리뷰 .7: 한 줄 트리, 선택 폴더의 하단 분석·구성 패널, 선택 상태의 테마 글자색, 선택만으로 분석을 시작하지 않는 회귀와 실제 창 검증. [현재 검증](../reports/performance/2026-11-06-compact-tree/verification.md)
- 프리뷰 .8: UI/UX Pro Max 기준의 중립 디자인·공유 색상/포커스·벡터 아이콘, 프로젝트 관리 메뉴와 파일 명령 재배치, 필터 라벨/Ctrl+F/Esc와 빈 상태, 900×600/1200×800 배치와 실제 화면 검증. [디자인](../design-system/wsexplorer/MASTER.md) · [현재 검증](../reports/performance/2026-11-06-ux-polish/verification.md)
- 현재는 개발 프리뷰다. Phase 0 전 조건 및 Phase 1 전체 인수가 끝난 MVP로 표시하지 않는다.

## 모듈과 남은 범위

| 모듈 | 현재 상태 | 남은 범위 |
|---|---|---|
| PM-01 경로·실체 | 문자열 경계, reparse 차단, NTFS/exFAT 검사, local/remote worker 제한 | 디렉터리 변경을 위한 하위 트리 안전 계약, 실제 UNC/긴 경로 매트릭스 |
| PM-02 설정·복구 | JSON 검증·보정, revision/hash, 원자 게시·backup·명시 복구·정리 | 게시 직후 외부 경합·정리 실패의 결정적 fault injection |
| PM-03 열거 | 배치256/채널4, local2/remote1, 분류 제한, partial 결과 | 실제 UNC 중단·초대형 디렉터리 상한 인수 |
| PM-04 등록 | 추가/해제/별칭/팔레트/순서/기본 루트/같은 ID 재연결 | 중첩 재연결 확인을 위한 포트 확장, 실제 오프라인 GUI 장기 사용 |
| PM-05 탐색 | generation/history/상대 경로/정렬·필터/늦은 결과 폐기 | 네트워크 5초 안내·15초 논리 타임아웃과 전체 강제 종료 시험 |
| PM-06 감시 | lease/epoch, debounce, bounded start, 오류·overflow 신호 | 네이티브 overflow/UNC 단절·여러 펼침 노드 감시 통합 |
| PM-07 journal·진단 | 시작/완료/미확인/보존, 손상 검증, 경로 없는 진단 로그 순환 | 미확인 작업 개별 확인 GUI, 전 단계 프로세스 중단 실험 |
| PM-08/09 Shell·조정 | STA/COM, 작업 고정, 결과·취소·journal, 실제 동일·교차 볼륨 파일 검증 | 휴지통·폴더 변경·충돌/권한/장시간 취소 실험 |
| PM-10 열기·표시 | 기본 열기·속성·위치, 폴더/파일 glyph | 실제 파일 종류별 Shell 아이콘, 전체 연결 프로그램 인수 |
| PM-11 WPF | 트리/목록/Breadcrumb/입력·설정·감시·결과, 잘못된 위치 쓰기 차단, 선택 경쟁 회귀 | 전체 키보드/마우스 E2E, 10,000 자식 트리·100회 메모리 추이 |
| PM-12 clipboard | 파일 drop 형식, 내부 Cut 세션, owner 검사, partial 정책 | 탐색기 양방향 실제 시험, 외부 Cut·완료 통지 검증 |

## 재개 순서

1. 현재 프리뷰와 사용자 매뉴얼로 실제 탐색 흐름을 확인한다. 필요 설치는 현재 없다.
2. 생성 fixture만으로 충돌·권한·전송 중 취소 및 강제 종료의 Phase 0 시나리오를 확장한다.
3. 휴지통 설정 변경·용량 초과·영구 삭제 전환 시험은 폐기 가능한 Windows 시험 VM에서만 수행한다. 현재 앱 삭제는 차단한다.
4. 폴더 변경의 subtree/reparse 검증 계약과 외부 Cut 상호 운용을 입증한 뒤 각각 활성화한다. 폴더 복사는 하위 트리 검사 뒤 활성화했다(2026-12-07, ADR-017). 폴더 이동·이름 변경·삭제는 차단 유지.
5. 실제 UNC, 전체 UI E2E 및 모든 FR/NFR 인수 후에 Phase 1 완료를 판정한다. 탭·전체 검색 등 Phase 2는 선행하지 않는다.

공통 계약 정본: src/PWE.Core/Domain 및 Abstractions. 에이전트는 이 파일을 직접 변경하지 않고 메인에게 요청한다.
