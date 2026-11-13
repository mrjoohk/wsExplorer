# Windows Shell 실제 검증 — 2026-11-02

최종 시험은 동일 볼륨 작업과 C:(NTFS)→K:(exFAT) 파일 복사·이동 및 K: 대상 이름 변경을 통과했다. 반대 방향은 이 fixture에서 시험하지 않았다. 최신 전체 빌드·테스트 판정은 [검증 보고서](../2026-11-02/verification.md)를 따른다.

- [동일 볼륨 실제 결과](native-fixture-result.json): 폴더 생성, 파일 복사·이동·이름 변경과 SHA-256 확인.
- [교차 볼륨 실제 결과](cross-volume-fixture-result.json): 실제 경로 정책 수락, 파일 복사·이동·K 대상 이름 변경 확인.
- [볼륨 정보](volume-information.json), [exFAT 교정](exfat-probe-fix.md).
- 초기 오류의 증거는 native-fixture-before-mapping.json과 cross-volume-before-exfat-fix.json에 보존했다. revalidation.md는 수정 중의 중간 기록이다.

Native 실행은 생성된 GUID fixture만 대상으로 했고 정리 여부를 JSON에 기록했다. 휴지통은 거부 경로만 확인했으며 실제 삭제·복원 시험이 아니다. UNC, 충돌 대화상자, 전송 중 취소 및 Undo 전체 시험은 미실행이다.
