using System.Collections.ObjectModel;
using System.Windows.Input;
using PWE.Core.Abstractions;
using PWE.Core.Application.Deployment;
using PWE.Core.Domain;
using PWE.Windows.Deployment;

namespace PWE.App.ViewModels;

/// <summary>
/// What the account editor returns. <see cref="Password"/> is null to keep the stored password; the view model clears the
/// array after encrypting it. <see cref="ClearPassword"/> removes a stored password (connect with the user name only).
/// </summary>
public sealed record DeployAccountInput(string Label, string UserName, char[]? Password, bool ClearPassword = false);

public interface IDeployAccountDialogs
{
    /// <summary>Shows the editor for a new account (existing = null) or an existing one. Null when cancelled.</summary>
    DeployAccountInput? EditAccount(DeployAccount? existing, DeployPasswordState passwordState);
    bool Confirm(string title, string summary, IEnumerable<string> details, string accept);
    void Report(string title, string summary, IEnumerable<string> details);
}

/// <summary>
/// Account manager (design section 5): add, rename, replace or clear the password, delete. Stored passwords are never shown,
/// only their state; plain passwords exist only in the char[] handed over by the editor and are cleared after encryption.
/// </summary>
public sealed class DeployAccountsViewModel : ObservableObject
{
    private readonly DeployAccountStore store;
    private readonly IDeploySecretProtector protector;
    private readonly IDeployAccountDialogs dialogs;
    private readonly Func<Guid, IReadOnlyList<string>> usage;
    private DeployAccountsDocument document = DeployAccountsDocument.Empty;
    private string? sha;
    private DeployDocumentStatus documentStatus = DeployDocumentStatus.Missing;
    private DeployAccountRow? selected;
    private string status = "";
    private IReadOnlyList<string> notices = [];
    private bool busy;

    private readonly DeployAccountIniFile? ini;
    private readonly Action<string> openFile;
    private IReadOnlyList<string> iniLines = [];
    private string iniSummary = "";

    /// <param name="usage">Where an account is used (profile names and hosts), shown before it is deleted.</param>
    /// <param name="ini">account.ini shown read-only here; null hides that section.</param>
    /// <param name="openFile">Opens a file in the user's editor.</param>
    public DeployAccountsViewModel(DeployAccountStore store, IDeploySecretProtector protector, IDeployAccountDialogs dialogs, Func<Guid, IReadOnlyList<string>> usage,
        DeployAccountIniFile? ini = null, Action<string>? openFile = null)
    {
        this.store = store; this.protector = protector; this.dialogs = dialogs; this.usage = usage;
        this.ini = ini; this.openFile = openFile ?? (_ => { });
        AddCommand = Command(AddAsync, () => CanWrite);
        EditCommand = Command(EditAsync, () => CanWrite && Selected is not null);
        DeleteCommand = Command(DeleteAsync, () => CanWrite && Selected is not null);
        SetAsideCommand = Command(SetAsideAsync, () => !busy && documentStatus == DeployDocumentStatus.Corrupt);
        OpenIniCommand = Command(OpenIniAsync, () => this.ini is not null);
        ReloadIniCommand = Command(LoadIniAsync, () => this.ini is not null);
    }

    public bool HasIni => ini is not null;
    public string IniPath => ini?.FilePath ?? "";
    public string IniSummary { get => iniSummary; private set { iniSummary = value; Changed(); } }
    /// <summary>One line per host section ("host → user, 비밀번호 있음") and the problems found, never password values.</summary>
    public IReadOnlyList<string> IniLines { get => iniLines; private set { iniLines = value; Changed(); } }
    public ICommand OpenIniCommand { get; }
    public ICommand ReloadIniCommand { get; }

    private async Task LoadIniAsync()
    {
        if (ini is null) return;
        var read = await ini.ReadAsync();
        IniSummary = !read.Exists ? "account.ini 없음 — '열기'를 누르면 예시가 든 파일을 만듭니다."
            : $"account.ini: 대상 {read.ByHost.Count}개 · 비밀번호는 이 파일에 평문으로 있습니다. 대상의 계정이 '(account.ini/로그온)'일 때 씁니다.";
        IniLines = [.. read.ByHost.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
                .Select(p => $"{p.Key} → {p.Value.UserName} ({(p.Value.ProtectedPassword is null ? "비밀번호 없음" : "비밀번호 있음")})"),
            .. read.Problems.Concat(read.Warnings).Select(p => "[확인] " + p)];
    }

    private async Task OpenIniAsync()
    {
        if (ini is null) return;
        if (ini.CreateTemplate()) Status = "account.ini를 예시와 함께 만들었습니다. 비밀번호를 적고 저장한 뒤 '다시 읽기'를 누르세요.";
        openFile(ini.FilePath);
        await LoadIniAsync();
    }

    public ObservableCollection<DeployAccountRow> Accounts { get; } = [];
    public DeployAccountRow? Selected { get => selected; set { selected = value; Changed(); CommandManager.InvalidateRequerySuggested(); } }
    public string Status { get => status; private set { status = value; Changed(); } }
    public IReadOnlyList<string> Notices { get => notices; private set { notices = value; Changed(); Changed(nameof(HasNotices)); } }
    public bool HasNotices => Notices.Count > 0;
    public bool CanWrite => !busy && documentStatus is DeployDocumentStatus.Missing or DeployDocumentStatus.Loaded;
    public bool CanSetAside => documentStatus == DeployDocumentStatus.Corrupt;
    public string FilePath => store.FilePath;
    public ICommand AddCommand { get; }
    public ICommand EditCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand SetAsideCommand { get; }

    public async Task LoadAsync()
    {
        await LoadIniAsync();
        var load = await store.LoadAsync();
        if (!load.IsSuccess) { documentStatus = DeployDocumentStatus.Corrupt; sha = null; Notices = [load.Error!.UserMessage]; Apply(DeployAccountsDocument.Empty); return; }
        Apply(load.Value!);
    }

    private void Apply(DeployDocumentLoad<DeployAccountsDocument> load)
    {
        documentStatus = load.Status;
        sha = load.ContentSha256;
        Notices = load.Status switch
        {
            DeployDocumentStatus.Corrupt => ["계정 파일(accounts.json)이 손상돼 읽지 못했습니다. '손상된 파일 옮기기' 뒤 계정을 다시 등록하세요.", .. load.Warnings],
            DeployDocumentStatus.FutureSchema => ["계정 파일이 더 새 버전 형식이라 읽기만 합니다.", .. load.Warnings],
            _ => load.Warnings
        };
        Apply(load.Value);
        Changed(nameof(CanWrite)); Changed(nameof(CanSetAside));
        CommandManager.InvalidateRequerySuggested();
    }

    private void Apply(DeployAccountsDocument value)
    {
        document = value;
        var id = Selected?.Account.Id;
        Accounts.Clear();
        foreach (var account in value.Accounts.OrderBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase))
            Accounts.Add(new(account, protector.Inspect(account.ProtectedPassword), usage(account.Id).Count));
        Selected = Accounts.FirstOrDefault(a => a.Account.Id == id) ?? Accounts.FirstOrDefault();
    }

    private async Task AddAsync()
    {
        var input = dialogs.EditAccount(null, DeployPasswordState.None);
        if (input is null) return;
        var account = Encrypt(new DeployAccount(Guid.NewGuid(), input.Label.Trim(), input.UserName.Trim(), null), input);
        if (account is null) return;
        if (await SaveAsync(document with { Accounts = [.. document.Accounts, account] }, "계정 추가"))
        {
            Selected = Accounts.FirstOrDefault(a => a.Account.Id == account.Id);
            Status = $"'{account.Label}' 계정을 추가했습니다.";
        }
    }

    private async Task EditAsync()
    {
        if (Selected is not { } row) return;
        var input = dialogs.EditAccount(row.Account, row.PasswordState);
        if (input is null) return;
        var account = Encrypt(row.Account with { Label = input.Label.Trim(), UserName = input.UserName.Trim() }, input);
        if (account is null) return;
        if (await SaveAsync(document with { Accounts = document.Accounts.Select(a => a.Id == account.Id ? account : a).ToArray() }, "계정 편집"))
            Status = $"'{account.Label}' 계정을 저장했습니다.";
    }

    private async Task DeleteAsync()
    {
        if (Selected is not { } row) return;
        var used = usage(row.Account.Id);
        var details = used.Count == 0 ? new List<string> { "이 계정을 쓰는 대상이 없습니다." }
            : ["이 계정을 쓰는 대상은 계정을 다시 고르기 전까지 배포되지 않습니다:", .. used];
        if (!dialogs.Confirm("계정 삭제", $"'{row.Account.Label}' 계정과 저장된 비밀번호를 지웁니다.", details, "삭제")) return;
        if (await SaveAsync(document with { Accounts = document.Accounts.Where(a => a.Id != row.Account.Id).ToArray() }, "계정 삭제"))
            Status = $"'{row.Account.Label}' 계정을 지웠습니다.";
    }

    private async Task SetAsideAsync()
    {
        if (sha is null) return;
        if (!dialogs.Confirm("손상된 계정 파일 옮기기", "손상된 accounts.json을 deploy\\recovery 폴더로 옮기고 빈 계정 목록으로 시작합니다.",
                ["이전에 정상 저장된 사본은 deploy\\backups에 남아 있습니다. 비밀번호는 이 PC·이 사용자에서만 풀립니다."], "옮기기")) return;
        var result = await store.SetAsideCorruptAsync(sha);
        if (!result.IsSuccess) { dialogs.Report("손상된 계정 파일 옮기기", result.Error!.UserMessage, []); return; }
        Apply(result.Value!);
        Status = "손상된 계정 파일을 옮겼습니다.";
    }

    /// <summary>Applies the editor's password choice. The plain password array is always cleared before returning.</summary>
    private DeployAccount? Encrypt(DeployAccount account, DeployAccountInput input)
    {
        try
        {
            if (input.ClearPassword) return account with { ProtectedPassword = null };
            if (input.Password is null || input.Password.Length == 0) return account;
            if (input.Password.Length > DpapiSecretProtector.SecretLengthLimit)
            {
                dialogs.Report("비밀번호", $"비밀번호는 {DpapiSecretProtector.SecretLengthLimit}자까지입니다.", []);
                return null;
            }
            return account with { ProtectedPassword = protector.Protect(input.Password) };
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or PlatformNotSupportedException)
        {
            dialogs.Report("비밀번호", "비밀번호를 암호화하지 못했습니다: " + e.Message, []);
            return null;
        }
        finally { if (input.Password is not null) Array.Clear(input.Password); }
    }

    private async Task<bool> SaveAsync(DeployAccountsDocument next, string title)
    {
        busy = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            var result = await store.SaveAsync(next, sha);
            if (!result.IsSuccess)
            {
                dialogs.Report(title, "저장하지 못했습니다.", [result.Error!.UserMessage]);
                if (result.Error.Code == ErrorCode.Conflict) await LoadAsync();
                return false;
            }
            Apply(result.Value!);
            return true;
        }
        finally { busy = false; Changed(nameof(CanWrite)); CommandManager.InvalidateRequerySuggested(); }
    }

    private static ICommand Command(Func<Task> action, Func<bool> canExecute) => new RelayCommand(async _ =>
    {
        try { await action(); }
        catch (Exception e) { System.Windows.MessageBox.Show(e.Message, "계정 관리 오류"); }
    }, _ => canExecute());
}

public sealed class DeployAccountRow(DeployAccount account, DeployPasswordState passwordState, int usedBy)
{
    public DeployAccount Account { get; } = account;
    public DeployPasswordState PasswordState { get; } = passwordState;
    public string Label => Account.Label;
    public string UserName => Account.UserName;
    public string PasswordText => PasswordState switch
    {
        DeployPasswordState.Stored => "저장됨",
        DeployPasswordState.NeedsReentry => "다시 입력 필요",
        _ => "없음"
    };
    public bool NeedsReentry => PasswordState == DeployPasswordState.NeedsReentry;
    public string UsageText => usedBy == 0 ? "—" : $"프로필 {usedBy}개에서 사용";
}
