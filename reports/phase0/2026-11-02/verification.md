# 실행 검증 결과 — 2026-11-02

현재 산출물은 `0.1.0-preview.1` 개발 프리뷰다. 전체 Phase 0 또는 Phase 1 MVP 완료로 판정하지 않는다.

## 빌드와 시험

| 검사 | 결과 | 증거 |
|---|---|---|
| .NET 10 Release 솔루션 빌드 | 오류 0개 | [빌드 기록](build.log) |
| Core 회귀 | 36/36 통과 | [실행 기록](core-tests.log) |
| Windows 회귀·native fixture | 55/55 통과 | [실행 기록](windows-tests.log) |
| STA UI ViewModel 경쟁·빈 Workspace 복원 | 4/4 통과 | [실행 기록](ui-tests.log) |
| WPF 실행·등록·하위 이동·Back·상태 분리 | 통과 | [JSON](ui-smoke.json), [렌더 이미지](ui-smoke.png) |
| 자체 포함 배포 | 배포 폴더의 coreclr.dll 로드 관찰. DOTNET_ROOT를 없는 경로로 지정 | [실행 메타데이터](standalone-run.json) |
| Git 상태와 파일 보존 | 생성한 Git fixture의 tracked/untracked 상태 및 내용 hash 불변 | Windows ProjectIsolationTests |

합계 **95개 테스트 통과**, 실패·건너뜀 0개. UI 테스트 4개는 STA Dispatcher와 fake 서비스를 사용하는 회귀이며, 전체 마우스·키보드 E2E를 대신하지 않는다. 일부 native 시험의 정리/보고 경로는 테스트 취소에도 끝나야 하므로 테스트 analyzer의 취소 토큰 권고가 남을 수 있다. 제품 빌드 오류는 없다.

재현한 명령:

```powershell
powershell -ExecutionPolicy Bypass -File tools/dotnet.ps1 build ProjectWorkspaceExplorer.slnx -c Release
powershell -ExecutionPolicy Bypass -File tools/dotnet.ps1 run --project tests/PWE.Core.Tests -c Release --no-build
powershell -ExecutionPolicy Bypass -File tools/dotnet.ps1 run --project tests/PWE.Windows.Tests -c Release --no-build
powershell -ExecutionPolicy Bypass -File tools/dotnet.ps1 run --project tests/PWE.UiTests -c Release --no-build
pwsh -ExecutionPolicy Bypass -File tools/verify-release.ps1 -Performance
```

SDK 10.0.403, runtime/Desktop 10.0.14, xUnit v3 4.0.2. 실제 빌드에서는 보호된 Windows SDK 참조를 읽을 수 있는 승인된 실행 환경을 사용했다. CI 실행 결과가 아니다. 소스 기준은 [SHA-256 목록](source-manifest.json)이다.

## 실제 Shell 파일 작업

생성한 전용 fixture에서 IFileOperation을 직접 호출했다. 원본 보존/이동 결과·실제 대상·개별 HRESULT와 SHA-256을 대조했다. 사용자 프로젝트 파일과 휴지통은 시험 대상으로 사용하지 않았다.

- 동일 볼륨 폴더 생성·파일 복사·이동·이름 변경: [native 기록](../2026-11-02-shell/native-fixture-result.json).
- C:(NTFS) → K:(exFAT) 파일 복사·이동 및 K: 대상 이름 변경: [cross-volume 기록](../2026-11-02-shell/cross-volume-fixture-result.json). 반대 방향은 이 fixture에서 시험하지 않았다.
- 초기 Move/Rename의 양수 성공 상태를 미확정으로 처리하던 문제와 exFAT 검사 오류를 재현·교정했다. 이전 실패 증거는 보존했다.
- 휴지통 요청은 변경 전에 거부하고 원본이 남는지만 확인했다. 실제 삭제/복원 시험이 아니다.

## 실제 WPF 성능

실제 제품 템플릿, 50개 등록 프로젝트, 1200×800 DIP 화면, 로컬 Temp의 1 KiB 파일/폴더 fixture다. 데이터셋마다 3회 워밍업 뒤 30회 측정했으며, 두 폴더를 교대로 탐색했다. 당시 논리 CPU는 16개였다.

| 항목 | p95 또는 관찰값 |
|---|---|
| 1,000개 첫 layout 준비 | 102.1 ms |
| 1,000개 전체 layout 준비 | 297.9 ms |
| 10,000개 첫 layout 준비 | 99.4 ms |
| 10,000개 전체 layout 준비 | 2756.9 ms |
| 50ms Dispatcher probe 지연 | p95 22.9 ms / 최대 109.1 ms |
| 살아 있는 목록/트리 컨테이너 | 22 / 113 |
| 프로세스 Private Bytes | 136.1 MiB |

초기 **측정한 범위의 게이트 통과**. [전체 샘플](wpf-performance.json)에 원시 수치와 제한을 보존한다. UI 데이터 반영과 layout 준비 시간을 측정했으며 물리 화면 presentation/FPS는 측정하지 않았다. 화면 밖 검증 창이며 OS 캐시를 비우지 않았다. Cold startup, 100회 탐색 메모리 추이, 10,000개 자식 트리와 UNC 성능은 이 결과에 포함하지 않는다.

## 남은 인수와 현재 차단

| 범위 | 현재 상태 |
|---|---|
| 휴지통·영구 삭제 | 실행 차단. 휴지통 비활성/용량 초과 등은 격리 Windows 시험 환경에서 검증 필요 |
| 폴더 복사·이동·이름 변경 | 하위 트리/reparse 안전 계약 인수 전 차단 |
| 외부 Cut·탐색기 완료 통지 | 차단. 실제 상호 운용·부분 실패 시험 미완료 |
| 파일 충돌/잠금/권한/전송 중 취소 | fake 결과 계약 일부 검증, 네이티브 전체 매트릭스 미완료 |
| 저장 단계별 강제 종료/외부 경합 | 구조·손상·hash·복구 회귀 통과, 모든 fault injection 미완료 |
| UNC | 제한 worker 구현, 실제 공유/단절 및 5/15초 안내·논리 timeout 인수 미완료 |
| 새 Windows 환경·전체 GUI E2E | 미실행 |

따라서 전체 MVP 완료로 선언하지 않는다. 재개 작업과 사용자 제한은 [구현 상태](../../../docs/implementation-status.md), [사용 안내](../../../docs/user-guide.md)를 따른다.
