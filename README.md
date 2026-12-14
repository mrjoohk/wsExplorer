# Project Workspace Explorer

[![CI](https://github.com/mrjoohk/wsExplorer/actions/workflows/ci.yml/badge.svg)](https://github.com/mrjoohk/wsExplorer/actions/workflows/ci.yml)

Windows 11에서 내부·외부 경로의 프로젝트를 한 화면으로 탐색하는 WPF 데스크톱 애플리케이션이다. 프로젝트 등록 정보는 사용자 데이터 영역에 보관하고, 파일 변경은 Windows Shell을 우선 활용한다.

현재 상태는 **Phase 0 검증을 진행하며 구현한 개발 프리뷰**다. .NET 10 SDK 10.0.403으로 Core/Windows/WPF 앱을 빌드했고, 프로젝트 등록·탐색·상태 복원과 제한된 파일 작업을 연결했다. 휴지통 삭제·폴더 변경·외부 Cut은 검증 전 차단하며 전체 MVP 완료로 표시하지 않는다.

[사용 방법](docs/user-guide.md) · [구현 상태](docs/implementation-status.md) · [초기 검증 결과](reports/phase0/2026-11-02/verification.md) · [용량 표시·부하 검토](docs/folder-size-performance.md) · [디자인 기준](design-system/wsexplorer/MASTER.md) · [현재 검증](reports/performance/2026-11-06-ux-polish/verification.md)

실행 패키지: [GitHub Releases](https://github.com/mrjoohk/wsExplorer/releases)의 `PWE-<버전>-win-x64.zip`(SHA-256 파일 함께 게시). 기존 앱을 종료한 뒤 압축을 풀고 `PWE.App.exe`를 실행한다. 별도 .NET 설치는 필요 없다. 로컬에서 만든 패키지는 `artifacts/`에 생긴다(저장소에는 올리지 않음).

소스 실행: `powershell -ExecutionPolicy Bypass -File tools/run.ps1`(.NET 10 SDK 필요).

| 문서 | 내용 |
|---|---|
| [상세설계](docs/detailed-design.md) | 계층·서비스·경로·비동기 탐색·UI·Shell 작업 계약 |
| [요구사항 추적표](docs/requirements.md) | MVP/후속 범위와 인수 기준 |
| [데이터 설계](docs/data-schema.md) | 외부 설정 저장·상태·복구·작업 중단 기록 |
| [Phase 0 검증 계획](docs/phase-0-validation.md) | 실험·성능 측정·Go/No-Go·현재 환경 |
| [구현 계획](docs/implementation-plan.md) | 검증 → MVP 의존성·완료 조건·후속 백로그 |
| [Terra 병렬 구현 계획](docs/parallel-implementation-plan.md) | 비중복 모듈·단일 writer·3개 작업자 배정·공통 계약 |
| [설계 결정](docs/decisions.md) | 주요 판단과 확정 시점 |
| [네트워크 배포 설계](docs/network-deployment-design.md) | SMB 배포 프로필·연결 확인·계정 파일·미리보기·복사 계약(설계 초안) |
| [최초 초안](reference/설계안%20초안.md) | 상세설계 입력 및 기존 요구사항 |

구현 순서는 Phase 0 기술 검증 → 검증된 계약에 따른 Phase 1 통합이다. 실제 Shell 동일·교차 볼륨 작업, WPF 화면과 성능의 실행 증거를 기록하며, 아직 시험하지 않은 휴지통·외부 Cut·UNC 조건을 통과로 간주하지 않는다.

---

## 프로젝트 시작 팩 안내

기본은 가벼운 작업 흐름이다. 사용자 요청을 완료하는 데 필요한 지침만 읽고, 추적·감사 체계는 해당 프로젝트에서 필요할 때 선택한다.

## 시작

1. 작업공간에는 ai_skills 저장소 한 벌을 두고 PC마다 아래 공용 설치를 한 번 실행한다. 새 프로젝트에는 AGENTS.md와 CLAUDE.md를 복사한다. 기존 프로젝트에는 필요한 지침을 병합하며 덮어쓰지 않는다. 공통 규칙은 작업공간의 GLOBAL_RULES.md를 읽으며, 독립 배포라면 이 팩의 GLOBAL_RULES.md도 복사한다.
2. 프로젝트 사실을 지속적으로 공유할 필요가 있으면 PROJECT_RULES.template.md를 채워 PROJECT_RULES.md로 저장한다. 모든 항목을 채우기 위한 질문부터 시작하지 않는다.
3. 작은 작업은 메인이 직접 수행한다. 독립 태스크가 유용하면 서브에이전트를 사용하고, 메인이 공유 파일·통합·검증을 책임진다.
4. 버전 관리·검사 명령은 프로젝트 환경에 맞게 사용한다. 작업을 시작하기 위해 자동으로 git init이나 새 채팅을 만들지 않는다.

## 공용 스킬 사용

기본 시작 팩에는 스킬 사본을 넣지 않는다. 공용 설치는 사용자 `.agents/skills/`(Codex)와 `.claude/skills/`(Claude Code)의 스킬별 링크를 정본에 연결한다. Windows에서는 심볼릭 링크 권한이 없을 때 정션을 사용한다. 라이브러리 루트에서 실행한다.

```powershell
python -B scripts/setup_shared_skills.py --dry-run
python -B scripts/setup_shared_skills.py
python -B scripts/setup_shared_skills.py --check
```

이 설정기는 작업공간 GLOBAL_RULES.md와 사용자 전역 지침에 표시된 공용 블록만 병합한다. 기존 지침·스킬 사본·다른 링크는 덮어쓰지 않는다. 기존 스킬 폴더가 충돌하면 아무것도 변경하지 않고 보고한다. 경로는 AI_SKILLS_HOME 또는 상위 폴더의 ai_skills/skills/pipelines.json으로 정하며, PC마다 드라이브·작업공간 이름이 달라도 된다. 프로젝트 밖 worktree에는 AI_SKILLS_HOME을 설정한다.

공용 스크립트는 실제 프로젝트에서 실행한다. 문서·SDD 도구의 --project-root 또는 AI_PROJECT_ROOT로 프로젝트를 명시할 수 있다. 스킬 위치는 산출물 저장 위치가 아니다. 도구가 사용자 설정을 읽을 수 있는 새 세션에서 공용 스킬을 확인한다.

고정 버전·독립 배포가 필요하면 설치기의 기존 프로젝트 copy 모드를 사용하거나 `python -B scripts/build_project_template.py --mode snapshot --project-root <별도_시작팩>`으로 두 런타임의 21개 스킬 사본을 만든다. 기본 모드는 skills/pipelines.json의 project_template.mode=shared다. --check는 읽기 전용이며, --prune은 이전 manifest 지문과 일치하는 생성 파일만 정리한다. 사용자 수정·추가 파일은 보존한다. 기존 프로젝트 사본과 공용 등록을 병용하면 이름이 중복될 수 있으므로 차이를 검토한 뒤 전환한다.

스킬은 필요한 태스크에서만 읽는다. 전체 설계 파이프라인과 추적 규약을 매 요청마다 실행하지 않는다. 도구 사용 권한은 현재 런타임과 태스크 범위를 따른다.

## 선택형 추적 모드

감사 근거·요청 이력이 필요한 프로젝트는 workflow_mode: tracked 또는 기존 필수 규약을 사용한다. 이때만 [TRACEABILITY.md](policies/TRACEABILITY.md)를 읽고 아래 도구를 설치한다.

| 자료 | 용도 |
|---|---|
| graph/edges.csv | 발견·결정·매핑의 빈 대장 |
| graph/checks_config.template.json | 실제 프로젝트에 맞춰 채울 검사 예제 |
| tools/graph_checks.py | 설정된 무결성 검사 |
| [tools/ledger_query.py](tools/ledger_query.md) | 기본 open·지정 ID·관련 항목만 읽기 전용 조회 |
| logs/files.jsonl, logs/prompts.jsonl | 기존 v2 호환 append-only 로그 |
| tools/worklog/ | 로그 스키마·검증기 |

검사 설정은 실제 경로로 채우거나 사용하지 않는 검사를 제거한 뒤 graph/checks_config.json으로 저장한다. 로그는 메인이 작업 단위로 모아 기록하고 마감 시 한 번 검증한다. known_open 등록은 결함 해결이나 전체 품질 통과를 뜻하지 않는다.

```powershell
python -B tools/ledger_query.py
python -B tools/ledger_query.py --id F-001 --related --format md
```

조회는 ID 발급·대장 수정을 하지 않는다. 도구 내부에서는 CSV 전체를 검증하고 해시를 계산하지만, 에이전트에는 필터·페이지 결과만 전달한다. 페이지 사이 원본 해시가 바뀌면 다시 조회한다.

## 선택형 UF 뷰

`uf.md`가 정본이며 `uf_split/`은 요청이나 프로젝트 규약이 선택했을 때만 생성한다. 필요하면 설치된 uf-designer의 `scripts/uf_views.py rd/uf.md`를 사용한다. 생성 뷰가 있으면 `--check`로 원본·뷰·소유권 메타데이터의 무결성을 확인한다. 일반 작업에서 뷰가 없으면 SKIP이며, 프로젝트가 필수로 지정한 경우만 `--check --required`를 사용한다. 자세한 계약은 설치된 uf-designer의 `references/uf_views.md`를 따른다.

기존 빈 디렉터리·로그는 선택형 시작 자원으로 유지한다. 모든 프로젝트가 이를 복사하거나 사용해야 하는 것은 아니다. rd/, reports/, review_docs/, output_docs/는 새 문서를 만들 때의 관례이며 사용자 지정·기존 정본을 옮기는 근거가 아니다.
