# WPF UI/UX 정리 검증

2026-11-06 · `0.1.0-preview.8` · UI/UX Pro Max 적용.

## 결과

- 최종 빌드 오류/경고 0개. [빌드 로그](build.log)
- Core 36 + Windows 99 + STA UI 30 = **165개 통과**, 실패/건너뜀 0개. [전체 회귀 검사](tests.log)
- 실제 배포본에서 선택 분석·정렬·숨김 구성·파일 선택·Back·밑줄 표시에 더해, 필터 결과 없음 안내와 필터 해제 후 목록 복원을 확인했다. [원시 결과](smoke.json), [실제 화면](smoke.png)
- 배포 폴더의 coreclr.dll을 직접 로드했다. 런타임 10.0.14이며 추가 패키지나 폰트 다운로드가 필요 없다.

## 디자인 판단

[디자인 기준](../../../design-system/wsexplorer/MASTER.md)에 로컬 스킬 검색의 확인 결과와 실제 WPF 적용 범위를 정리했다. File Manager & Transfer의 Flat/Minimalism과 트리 중심 배치를 사용했다. 광범위 검색에서 나온 마케팅 hero/동영상 패턴은 버리고, 설치된 Segoe UI/Malgun Gothic을 사용했다. 모바일·웹 전용 규칙은 WPF 데스크톱에 그대로 적용하지 않았다.

- 프로젝트 추가를 눈에 띄는 주요 버튼으로 두고 등록 해제·재연결·별칭·색상·순서 등은 프로젝트 관리 메뉴로 모았다. 기존 명령 바인딩을 유지한다.
- 탐색 아이콘과 자주 쓰는 파일 명령, 부차 작업 메뉴, breadcrumb/현재 경로, 보이는 필터 라벨을 분리했다. 현재 경로 복사는 선택 항목 경로 복사와 구분한다.
- 한 줄 트리와 최대 240 DIP 선택 폴더 패널을 유지한다. 프로젝트 색상은 루트 표식으로, 선택 글자/아이콘은 컨테이너 전경색으로 표시한다.
- 본문 13/보조 12 DIP, 32 DIP 명령 버튼과 공유 색상·포커스 스타일을 사용한다. 벡터 그림은 frozen 객체로 캐시해 재사용한다. 네비게이션 아이콘에는 접근 이름을 제공한다.
- 주요 버튼의 흰색 글자는 기본/호버/누름 배경과 각각 약 5.17/6.70/8.72:1 대비다. 활성 상태를 opacity로 밝히는 대신 명시적 색상으로 표현한다. 키보드 포커스와 비활성 의미를 유지하며 장식 애니메이션은 추가하지 않았다.
- Ctrl+F로 이름 필터에 포커스를 두고 Escape로 지우는 처리를 연결했다. 로딩·빈 폴더·결과 없음은 해당 위치에서 안내한다.

UI 검사는 900×600 및 1200×800에서 배치된 컨트롤의 경계·크기, 라벨/접근 이름, 메뉴 명령 실행, 일반/보조/주요 색상 대비, 포커스, 아이콘 종류/캐시를 확인했다. 기존 글자 glyph 검사는 파일 벡터와 비율 검사로 갱신했다. 비동기 파일 선택 시험은 Dispatcher의 idle만으로 완료를 판단하지 않고 실제 선택을 기다린다.

여러 독립 STA에서 동시에 WPF BAML/pack 리소스를 로드하는 시험 구성에서 PackagePart 스트림 경합을 관찰했다. 실제 앱의 단일 UI 구성에 맞춰 UI 어셈블리만 xUnit `ParallelMode.None`으로 순차 실행한다. Core/Windows 어셈블리의 병렬 설정은 바꾸지 않았다.

## 성능

실제 WPF, 50개 프로젝트, 자동 용량/용량순 정렬 켬, 1200×800 DIP에서 각 3회 워밍업 후 30회 측정했다. [원시 데이터](performance.json)

| 항목 수 | 첫 레이아웃 P95 | 전체 레이아웃 P95 |
|---:|---:|---:|
| 1,000 | 80.157 ms | 252.919 ms |
| 10,000 | 297.214 ms | 2,542.282 ms |

Dispatcher 지연 P95 25.842 ms, 최대 168.537 ms. private bytes 175,816,704바이트(약 167.7 MiB). 초기 측정 기준을 통과했다. 목록 준비 시간이며 전체 폴더 용량 계산 시간은 아니다. 화면 밖 렌더와 따뜻한 OS 캐시 조건이고 외부 프로세스 부하는 재측정하지 않았다. 모바일·다크 모드·전체 보조기술 인증을 뜻하지 않는다.

## 배포

- [ZIP](../../../artifacts/PWE-0.1.0-preview.8-win-x64.zip): 66,690,066바이트.
- SHA-256: `06E66776E9668320B476A3A0DD78E8B92693F37365C1C70089FAE875205AEBDC`.
- [소스 지문](source-manifest.json): 101개 소스·테스트·프로젝트 설정. [게시 로그](publish.log)

```powershell
pwsh -File tools/dotnet.ps1 build ProjectWorkspaceExplorer.slnx --no-restore --verbosity quiet
pwsh -File tools/dotnet.ps1 test ProjectWorkspaceExplorer.slnx --no-build --no-restore --verbosity quiet
pwsh -File tools/dotnet.ps1 publish src/PWE.App/PWE.App.csproj --configuration Release --runtime win-x64 --self-contained true --no-restore --output artifacts/publish/win-x64-preview8 --verbosity quiet
pwsh -File tools/verify-release.ps1 -Performance -PublishDirectory artifacts/publish/win-x64-preview8
```

기존 앱을 종료하고 새 ZIP을 풀어 실행한다. 생성한 GUID 시험 데이터와 별도 상태 경로를 사용했으며 사용자 프로젝트의 파일을 변경하지 않았다.
