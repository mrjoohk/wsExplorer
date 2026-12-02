using System.Net.Sockets;
using PWE.Core.Domain;

namespace PWE.Windows.Deployment;

/// <summary>Maps Win32 and socket errors seen while reaching an SMB share to the deployment status colours and messages.</summary>
public static class SmbErrors
{
    public const int AccessDenied = 5, SharingViolation = 32, LockViolation = 33, BadNetPath = 53, NetworkBusy = 54, UnexpectedNetError = 59,
        BadNetName = 67, InvalidPassword = 86, InvalidParameter = 87, DiskFull = 112, SemaphoreTimeout = 121, NetNameDeleted = 64, DirectoryNameInvalid = 267,
        WriteProtect = 19, SessionCredentialConflict = 1219, NetworkUnreachable = 1231, HostUnreachable = 1232, LogonFailure = 1326,
        AccountRestriction = 1327, InvalidLogonHours = 1328, InvalidWorkstation = 1329, PasswordExpired = 1330, AccountDisabled = 1331,
        AccountLockedOut = 1909, NoLogonServers = 1311, BadNetResponse = 58, NetworkAccessDenied = 65, DiskFullAlt = 39;

    /// <summary>Win32 code from an exception HResult (0x8007xxxx) or the raw code.</summary>
    public static int Win32Code(int hresult) => (hresult & 0xFFFF0000) == 0x80070000 ? hresult & 0xFFFF : hresult;

    /// <summary>Result of connecting to "\\host\share" (WNetAddConnection2) or of first touching it.</summary>
    public static DeployTargetCheck ConnectionCheck(int code) => code switch
    {
        BadNetPath or NetworkUnreachable or HostUnreachable or SemaphoreTimeout or BadNetResponse =>
            new(DeployTargetState.Unreachable, "응답 없음(SMB)", code),
        BadNetName => new(DeployTargetState.Blocked, "공유 없음", code),
        LogonFailure or InvalidPassword => new(DeployTargetState.Blocked, "인증 실패", code),
        AccountLockedOut => new(DeployTargetState.Blocked, "인증 실패(계정 잠김)", code),
        AccountDisabled => new(DeployTargetState.Blocked, "인증 실패(계정 사용 안 함)", code),
        PasswordExpired => new(DeployTargetState.Blocked, "인증 실패(비밀번호 만료)", code),
        AccountRestriction or InvalidLogonHours or InvalidWorkstation => new(DeployTargetState.Blocked, "인증 실패(계정 제한)", code),
        NoLogonServers => new(DeployTargetState.Blocked, "인증 실패(로그온 서버 없음)", code),
        SessionCredentialConflict => new(DeployTargetState.Blocked, "이미 다른 계정으로 연결됨(1219)", code),
        AccessDenied or NetworkAccessDenied => new(DeployTargetState.Blocked, "권한 없음", code),
        _ => new(DeployTargetState.Blocked, $"연결 실패(오류 {code})", code)
    };

    public static DeployTargetCheck SocketCheck(SocketException e) => e.SocketErrorCode switch
    {
        SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => new(DeployTargetState.Unreachable, "이름을 찾을 수 없음", e.ErrorCode),
        _ => new(DeployTargetState.Unreachable, "응답 없음(SMB 445)", e.ErrorCode)
    };

    /// <summary>File write failure. Transient network errors are retryable; they and timeouts mean the target may be lost.</summary>
    public static AppError WriteError(Exception e)
    {
        int code = Win32Code(e.HResult);
        return e switch
        {
            UnauthorizedAccessException => new(ErrorCode.AccessDenied, "권한이 없거나 대상 파일이 읽기 전용입니다.", false, e.HResult),
            _ => code switch
            {
                SharingViolation or LockViolation => new(ErrorCode.FileInUse, "대상 파일을 다른 프로그램이 사용 중입니다.", false, e.HResult),
                AccessDenied or NetworkAccessDenied => new(ErrorCode.AccessDenied, "권한이 없거나 대상 파일이 읽기 전용입니다.", false, e.HResult),
                WriteProtect => new(ErrorCode.AccessDenied, "대상이 쓰기 금지 상태입니다.", false, e.HResult),
                DiskFull or DiskFullAlt => new(ErrorCode.Unknown, "대상 디스크 공간이 부족합니다.", false, e.HResult),
                NetNameDeleted or UnexpectedNetError or SemaphoreTimeout or NetworkBusy or BadNetResponse =>
                    new(ErrorCode.Offline, "네트워크 연결이 끊겼습니다.", true, e.HResult),
                BadNetPath or NetworkUnreachable or HostUnreachable => new(ErrorCode.Offline, "대상에 연결할 수 없습니다.", false, e.HResult),
                _ => new(ErrorCode.Unknown, e.Message, false, e.HResult)
            }
        };
    }
}
