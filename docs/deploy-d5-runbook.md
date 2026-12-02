# 네트워크 배포 D5 실기 검증 절차

상태: 준비됨(2026-12-02), 실행 전. 시험용 PC가 준비되면 이 순서대로 실행하고 결과를 `reports/deploy-d5/<날짜>/`에 남긴다. 판정 기준은 [요구사항](requirements.md)의 AT-028~033, 동작 설명은 [네트워크 배포 설계](network-deployment-design.md)다.

## 1. 준비물

| 항목 | 내용 |
|---|---|
| 배포 PC | 이 앱을 실행하는 PC. 저장소 체크아웃과 빌드된 앱 |
| 대상 PC | Windows 10/11 PC 3대 이상(AT-033). 2대면 AT-033은 "2대만 확인"으로 기록 |
| 네트워크 | 배포 PC에서 대상 PC의 TCP 445에 닿을 것 |
| 계정 | 대상마다 공유에 쓸 수 있는 계정. 워크그룹이면 로컬 계정(`.\deployuser`), 도메인이면 `DOMAIN\user` |
| 스크립트 | `tools/deploy-d5/d5-target.ps1`(대상 PC), `d5-source.ps1`·`d5-evidence.ps1`(배포 PC) |

대상 PC에는 `d5-target.ps1`만 복사하면 된다(USB·공유 등).

## 2. 대상 PC 준비 (각 대상 PC, 관리자 PowerShell)

```powershell
Set-ExecutionPolicy -Scope Process Bypass
.\d5-target.ps1 -Action Setup -User deployuser -CreateUser -OpenFirewall
```

- `C:\pwe-d5\share`를 `pwe-d5`(쓰기)로, `C:\pwe-d5\share-ro`를 `pwe-d5-ro`(읽기 전용)로 공유하고 시험 파일을 놓는다.
- `-CreateUser`는 로컬 사용자를 만들며 비밀번호는 화면에 보이지 않게 직접 입력한다. 이미 계정이 있으면 빼고 `-User`만 준다.
- 끝에 표시되는 IP를 적어 둔다.
- 워크그룹 PC에서 `C$` 같은 관리 공유는 원격 UAC 제한 때문에 막힐 수 있다. 이 시험은 일반 공유 `pwe-d5`만 쓴다.

## 3. 배포 PC 준비

1. 원본 만들기: `.\tools\deploy-d5\d5-source.ps1 -Action Create` (기본 `%USERPROFILE%\pwe-d5-source\app`, big.bin 256MB)
2. 앱 → 배포 창 → **계정 관리…** → **account.ini 열기**. 처음이면 예시 파일이 생긴다. 대상마다 섹션을 적고 저장한 뒤 **다시 읽기**:

   ```ini
   [192.168.0.10]
   user=.\deployuser
   password=(직접 입력)
   label=시험 PC 1
   ```

   - 파일 위치: `%LOCALAPPDATA%\ProjectWorkspaceExplorer\deploy\account.ini`. 비밀번호는 평문이므로 이 폴더 권한을 넓히지 않는다(앱이 Everyone·Users 읽기 권한을 발견하면 경고한다).
   - 섹션 오류는 행 번호로 표시되며 값은 표시하지 않는다.
3. 배포 창 → **새 프로필**(예: `D5`) → **폴더 추가**로 `pwe-d5-source\app`, **내용만** 켜기 → 파일 필터 `!*.pdb` → 대상 경로 `pwe-d5\app` → 대상 3대 추가(계정은 `(account.ini/로그온)` 그대로).
4. 증거 폴더: `reports\deploy-d5\<날짜>\` (스크립트가 만든다). 화면 캡처는 `screens\`에 둔다.

## 4. 시험 순서와 기대 결과

각 단계 결과를 7절 표에 적는다. "확인" 열의 항목은 사람이 화면에서 본다.

### AT-028 프로필 저장·복원
1. 프로필 저장(Ctrl+S) → 앱 종료 → 다시 실행 → 배포 창. 기대: 항목·내용만·필터·대상·경로·옵션이 그대로.
2. 앱 종료 후 `deploy\profiles.json` 끝에 `xx`를 붙여 손상 → 실행. 기대: "손상" 알림, 읽기만, 파일 그대로(무단 초기화 없음). **손상된 프로필 파일 옮기기** 뒤 `deploy\recovery`에 원본 보존. 시험 후 `deploy\backups`의 최신 사본으로 되돌린다.
3. `schemaVersion`을 99로 바꾼 사본으로 실행. 기대: "더 새 버전" 알림, 저장 불가. 원래대로 되돌린다.

### AT-029 연결 상태
| 조건 | 만드는 방법 | 기대 |
|---|---|---|
| 정상 | 준비한 대상 | 초록 "배포 가능" |
| 꺼진 PC / 445 차단 | 대상 하나 끄기 또는 방화벽 SMB-In 끄기 | 빨강 "응답 없음(SMB 445)", 2초 안팎 |
| 잘못된 비밀번호 | account.ini 비밀번호 한 글자 바꾸고 F5 | 주황 "인증 실패" |
| 없는 공유 | 대상 경로 `nope\app` | 주황 "공유 없음" |
| 없는 폴더 | 대상 경로 `pwe-d5\missing` | 주황 "대상 폴더 없음", "없으면 만들기" 켜면 초록 "배포 가능(대상 폴더는 배포 시 생성)" |
| 읽기 전용 공유 | 대상 경로 `pwe-d5-ro` | 주황 "쓰기 권한 없음" |
| 1219 | 대상 PC에 다른 계정으로 먼저 연결(`net use \\IP\IPC$ /user:다른계정`) 후 F5 | 주황 "이미 다른 계정으로 연결됨(1219)". 끝나면 `net use \\IP\IPC$ /delete` |
| 탐색 지연 없음 | 확인 중에 메인 창에서 폴더 이동 | 탐색이 멈추지 않음 |

### AT-030 비밀번호 보관
1. 계정 관리 창에서 저장 계정 하나를 비밀번호와 함께 추가하고, 그 계정으로 한 대상에 배포.
2. `.\tools\deploy-d5\d5-evidence.ps1 -ExtraSecret` 실행, 방금 입력한 비밀번호를 다시 입력(화면에 안 보임). 기대: `secret-scan.json`의 `filesWithPlainPassword`가 빈 목록, `accountsJsonOnlyDpapi: true`.
3. 다른 Windows 사용자로 로그온해 같은 `accounts.json`을 그 사용자의 데이터 폴더에 복사하고 앱 실행. 기대: 계정 관리에 "다시 입력 필요". (account.ini는 평문이라 이 시험 대상이 아니다.)

### AT-031 미리보기와 배포
1. 미리보기. 기대(대상마다): 새 파일 3(new.txt, bin\a.dll, big.bin), 바뀜 3(changed.txt, readonly.txt, locked.dll), 대상이 최신 1(newer.txt), 같음 1(same.txt), 충돌 1(conflict.txt) → **배포 막음**. 필터로 제외 1(bin\b.pdb).
2. 각 대상에서 `.\d5-target.ps1 -Action NoConflict` → 미리보기 다시 → 충돌 없음.
3. 배포. 확인 창에 "대상이 더 최신인 파일 1개도 덮어씁니다" 표시. 기대: readonly.txt만 실패("읽기 전용"), 나머지 복사.
4. 각 대상에서 `.\d5-target.ps1 -Action Report` → JSON을 배포 PC의 `reports\deploy-d5\<날짜>\targets\`로 옮김. 배포 PC에서 `.\tools\deploy-d5\d5-source.ps1 -Action Report` 후
   `.\tools\deploy-d5\d5-evidence.ps1 -SourceReport <원본 JSON> -TargetReports .\reports\deploy-d5\<날짜>\targets\*.json`.
   기대(`compare-<PC>.json`): new·changed·newer·locked·a.dll·big.bin `identical`, same.txt `identical`이고 수정 시각 2026-01-01 그대로, readonly.txt `different`, b.pdb `missing`, target-only.txt `target-only`, `leftover-temp` 없음.
5. "해시로 확인"을 켜고 `Reset` 뒤 한 번 더 배포. 기대: 같은 결과, 더 오래 걸림.

### AT-032 실패·취소·단절
1. 대상 A에서 `Reset` → `.\d5-target.ps1 -Action Lock`(창 유지) → 배포. 기대: A의 locked.dll "사용 중"·readonly.txt "읽기 전용" 실패, 다른 파일과 다른 대상은 계속. Lock 창에서 Enter.
2. `Reset` 후 배포 시작, big.bin 복사 중 **취소**. 기대: 결과 "취소", "이미 교체한 파일은 되돌리지 않습니다", 대상 Report에 `leftover-temp` 없음.
3. `Reset` 후 배포 시작, big.bin 복사 중 대상 A의 랜선을 뽑거나 네트워크 어댑터 끄기(20초 이상). 기대: A는 재시도(3초 간격 2회) 뒤 "연결이 끊겨 나머지 파일을 배포하지 않았습니다", 다른 대상은 성공. 다시 연결 후 A의 Report에서 남은 임시 파일 확인(다음 배포 때 1시간 지난 것만 정리됨 — 결과에 적는다).

### AT-033 여러 대와 재배포
1. 3대 모두 `Reset`·`NoConflict`, 동시 대상 3 → 배포. 기대: 대상별 행에 진행률, 3대 결과가 각각 맞음.
2. 한 대를 꺼 둔 채 배포 → 그 대상 "시작 안 함". 다시 켜고 **실패한 대상 다시 배포**. 기대: 꺼졌던 대상만 미리보기·배포(다른 대상의 실행 기록에 새 항목 없음).

## 5. 증거 모으기

모든 단계 뒤 배포 PC에서:

```powershell
.\tools\deploy-d5\d5-evidence.ps1 -SourceReport <원본 JSON> -TargetReports .\reports\deploy-d5\<날짜>\targets\*.json
```

- 복사되는 것: 실행 기록(`runs\*.json`), `profiles.json`, `secret-scan.json`, `compare-<PC>.json`.
- 복사하지 않는 것: `accounts.json`(암호문), `account.ini`(평문 비밀번호).
- 커밋 전 `reports\deploy-d5\<날짜>`에 비밀번호·개인 정보가 없는지 한 번 더 본다.

## 6. 정리

각 대상 PC: `.\d5-target.ps1 -Action Remove` (관리자). 만든 로컬 사용자는 `Remove-LocalUser deployuser`. 배포 PC: account.ini에서 시험 계정 섹션을 지운다.

## 7. 결과 표 (reports/deploy-d5/<날짜>/results.md에 복사해 채움)

| AT | 단계 | 대상 | 결과(통과/실패/미실행) | 증거 파일·캡처 | 메모 |
|---|---|---|---|---|---|
| 028 | 저장·복원 / 손상 / 상위 버전 | — | | | |
| 029 | 초록·445·인증·공유·폴더·읽기 전용·1219·지연 | | | | |
| 030 | 평문 검사·다른 사용자 | — | | secret-scan.json | |
| 031 | 판정·충돌·배포·해시 비교 | | | compare-*.json | |
| 032 | 잠금·읽기 전용·취소·단절 | | | runs/*.json | |
| 033 | 3대 동시·실패 대상만 재배포 | | | runs/*.json | |
