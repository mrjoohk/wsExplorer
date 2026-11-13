# 프리뷰 .2 실행·성능 검증 — 2026-11-02

폴더명 밑줄 표시 수정과 펼친 폴더의 논리 용량 자동 계산을 검증했다. 전체 Phase 0/MVP 완료 판정은 아니다.

## 회귀와 실제 화면

- Release 솔루션 빌드 오류 0개: [build.log](build.log).
- Core 36 + Windows 64 + STA UI 10 = **110개 통과**, 실패·건너뜀 0: [Core](core-tests.log), [Windows](windows-tests.log), [UI](ui-tests.log).
- Windows 신규 9개는 실제 하위·숨김 파일 합계, 캐시·무효화, 시간·개수·깊이 제한, 네이티브 NTFS Junction 제외, 일시중지, 취소 후 물리 작업자 유지, 대기열 상한을 포함한다.
- UI는 연속/선행/후행/한글 밑줄의 실제 WPF 버튼 렌더링, 접기·폐기·늦은 결과 폐기, 숫자·부분 결과·색상, 창 활성 상태·탐색·설정 전환을 검증한다.
- 최종 배포본에서 밑줄과 자동 `21 B`, 탐색/Back·외부 설정 저장·정상 종료를 확인했다. [스모크 JSON](ui-smoke.json), [화면](ui-smoke.png), [자체 포함 runtime 경로](standalone-run.json).
- 경로 핸들 검증 시험은 실행 제한 밖의 동일 사용자 환경에서 수행했다. 앱에 관리자 실행을 요구하는 설계는 아니다.
- 소스 기준: [SHA-256](source-manifest.json). 반복 목록 측정 이후 검증용 자식 프로세스와 동기 저장 시 창 닫기를 보완했으며 자동 계산·목록 표시 계약은 같다. 최종 소스로 빌드·UI 회귀·스모크·별도 프로세스 비교를 완료했다.

## 자동 계산을 켠 WPF 목록

50개 프로젝트, 각 3회 워밍업+30회, 1200×800 DIP 화면 밖 창. 1,000/10,000 항목의 두 루트를 실제로 펼쳐 자동 계산을 켰다. 결과는 [원시 수치](wpf-performance.json)를 따른다.

| 항목 | p95 |
|---|---|
| 1,000개 첫 layout / 전체 layout 준비 | 95.1 / 294.9 ms |
| 10,000개 첫 layout / 전체 layout 준비 | 198.9 / 2732.2 ms |
| Dispatcher 지연 | 25.7 ms (최대 71.2 ms) |

Private Bytes 145.1 MiB. 초기 측정 게이트 통과. 물리 화면 presentation/FPS, Cold cache, 초대형 트리, 전체 OS 지연을 측정한 결과는 아니다.

## 다른 프로세스에 주는 영향

동일 머신에서 6,000×1 KiB 파일을 만든 뒤, 정상 우선순위의 **별도 앱 프로세스**가 파일 메타데이터 조회와 4 KiB 열기·읽기·닫기를 측정했다. 중지/계산 모드를 번갈아 3회씩, 각 모드 총 900개 샘플이다. 자식 프로세스 시작과 50회 워밍업을 제외한 READY/GO 구간만 측정했다. [전체 샘플·CPU·메모리](process-impact.json).

| 외부 프로세스 작업 | 계산 중지 p95 | 계산 중 p95 |
|---|---|---|
| 파일 메타데이터 조회 | 0.3371 ms | 0.3396 ms |
| 4 KiB 열기·읽기·닫기 | 0.3376 ms | 0.3336 ms |

계산 중 세 구간의 앱 CPU는 전체 16개 논리 CPU 기준 최대 0.051%였다. 앱·검증 창을 포함하며, 피크 CPU 보장값은 아니다. 모든 계산 구간에서 확인 항목이 증가하고 계산 task가 끝나지 않았음을 대조했다. 별도 두 번의 일시중지에서도 카운터 불변과 재개 후 증가를 확인했다. 생성 fixture는 물리 작업자 종료 확인 후 정리했다.

이 조건에서는 뚜렷한 외부 프로세스 지연 증가를 관찰하지 않았다. 캐시된 로컬 IO, 고정된 중지→계산 순서, 단일 머신의 관찰이다. 느린 HDD/USB·백신·다른 고부하 앱·Cold cache까지 무영향을 보장하지 않는다. 제어 방식과 의미는 [설계 검토](../../../docs/folder-size-performance.md)를 따른다. 500개/초는 상한이며 실제 속도는 OS 타이머·장치에 따라 훨씬 느릴 수 있다. 큰 폴더는 30초 상한에 따라 부분 값만 표시할 수 있다.

## 재현

.NET 10 SDK로 솔루션 빌드 후 각 테스트 프로젝트 실행기를 실행한다. 실제 Windows fixture 실행 권한이 필요하다.

```powershell
pwsh -File tools/verify-release.ps1 -Performance -PublishDirectory artifacts/publish/win-x64-preview2
.\artifacts\publish\win-x64-preview2\PWE.App.exe --folder-size-test --data-root .\artifacts\size-test-state --report .\artifacts\size-impact.json
```

부하 도구는 스스로 GUID 임시 fixture만 만든다. 실제 사용자 프로젝트·설정·기존 앱 프로세스를 측정 대상으로 변경하지 않는다. 초기 외부 PowerShell 프로브 실행 제한은 [이전 실패](process-impact-before-probe-fix.json)에 보존했으며, 최종 측정은 별도 설치 없이 같은 자체 포함 앱의 자식 프로세스를 사용한다.
