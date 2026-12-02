using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using PWE.Core.Abstractions;
using PWE.Core.Application.Deployment;
using PWE.Core.Domain;
using PWE.Windows.Deployment;

namespace PWE.App.ViewModels;

/// <summary>Modal questions the deployment window asks. The window supplies dialogs; tests supply answers.</summary>
public interface IDeploymentDialogs
{
    bool Confirm(string title, string summary, IEnumerable<string> details, string accept);
    void Report(string title, string summary, IEnumerable<string> details);
    string? AskText(string title, string initial);
    /// <summary>true = save, false = discard, null = stay.</summary>
    bool? AskSave(string profileName);
    IReadOnlyList<string> PickFiles();
    IReadOnlyList<string> PickFolders();
    /// <summary>Shows the account manager modally.</summary>
    void ManageAccounts();
}

/// <summary>Stores and network access used by the deployment window (design section 10).</summary>
/// <param name="AccountIni">account.ini with per-host plain-text accounts (user's choice), read before every check, preview and deploy.</param>
public sealed record DeploymentDependencies(DeployProfileStore Profiles, DeployAccountStore Accounts, DeployRunLog Runs,
    IDeploySecretProtector Protector, IDeployTransport Transport, IDeploySourceReader Reader, DeployAccountIniFile AccountIni)
{
    public static DeploymentDependencies Create(string dataRoot)
    {
        var root = DeployStorage.DeployRoot(dataRoot);
        var publisher = new PWE.Windows.Persistence.Atomic.AtomicJsonPublisher();
        var protector = new DpapiSecretProtector();
        return new(new(root, publisher), new(root, publisher), new(root), protector, new SmbDeployTransport(protector), new LocalDeploySourceReader(),
            new DeployAccountIniFile(root, protector));
    }
}

/// <summary>
/// Deployment window (design sections 2, 4, 8 and 9): profiles on the left; items, targets with live connection checks,
/// destination and options on the right; preview, deploy, cancel and redeploy-failed at the bottom.
/// Edits stay in the window until saved; preview and deploy save first so run records cite the saved revision.
/// </summary>
public sealed class DeploymentViewModel : ObservableObject, IDisposable
{
    public static readonly TimeSpan CheckDelay = TimeSpan.FromMilliseconds(600);
    public const int CheckParallel = 4;
    private readonly DeploymentDependencies deps;
    private readonly IDeploymentDialogs dialogs;
    private readonly DeploymentRunner runner;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly SemaphoreSlim checkSlots = new(CheckParallel);
    private DeployProfilesDocument profilesDoc = DeployProfilesDocument.Empty;
    private string? profilesSha;
    private DeployDocumentStatus profilesStatus = DeployDocumentStatus.Missing;
    private IReadOnlyList<string> profileWarnings = [], accountWarnings = [], extraNotices = [];
    private Dictionary<Guid, DeployAccount> accounts = [];
    private long accountsRevision = -1;
    private DeployIniAccounts ini = DeployIniAccounts.None;
    private IReadOnlyList<string> iniNotices = [];
    private DeployProfileRow? selectedProfile;
    private DeployItemRow? selectedItem;
    private DeployTargetRow? selectedTarget;
    private bool loadingFields, createDestination, verifyHash, isBusy, isRunning, disposed;
    private string destinationPath = "", fileFilter = "", status = "", summary = "";
    private int maxParallel = 2;
    private CancellationTokenSource? operation;
    private PreviewState? preview;
    private DeployRunRecord? lastRun;

    public DeploymentViewModel(DeploymentDependencies deps, IDeploymentDialogs dialogs, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        this.deps = deps;
        this.dialogs = dialogs;
        this.delay = delay ?? Task.Delay;
        runner = new(deps.Transport, this.delay);
        NewProfileCommand = Command(NewProfileAsync, () => CanEditDocument);
        RenameProfileCommand = Command(RenameProfileAsync, () => CanEditDocument && SelectedProfile is not null);
        DeleteProfileCommand = Command(DeleteProfileAsync, () => CanEditDocument && SelectedProfile is not null);
        SaveCommand = Command(async () => await SaveAsync(), () => CanEdit && IsDirty);
        ReloadCommand = Command(ReloadAsync, () => IsIdle);
        SetAsideProfilesCommand = Command(SetAsideProfilesAsync, () => IsIdle && profilesStatus == DeployDocumentStatus.Corrupt);
        AddFilesCommand = Command(() => { AddPaths(dialogs.PickFiles()); return Task.CompletedTask; }, () => CanEdit);
        AddFolderCommand = Command(() => { AddPaths(dialogs.PickFolders()); return Task.CompletedTask; }, () => CanEdit);
        RemoveItemCommand = Command(() => { RemoveItem(SelectedItem); return Task.CompletedTask; }, () => CanEdit && SelectedItem is not null);
        AddTargetCommand = Command(() => { AddTarget(); return Task.CompletedTask; }, () => CanEdit);
        RemoveTargetCommand = new RelayCommand(p => RemoveTarget(p as DeployTargetRow ?? SelectedTarget), p => CanEdit && (p as DeployTargetRow ?? SelectedTarget) is not null);
        RecheckCommand = Command(async () => { await LoadIniAsync(); RecheckAll(); }, () => CanEdit && Targets.Count > 0);
        RecheckTargetCommand = new RelayCommand(p => { if ((p as DeployTargetRow ?? SelectedTarget) is { } row) _ = CheckTargetAsync(row, false); }, _ => CanEdit);
        ManageAccountsCommand = Command(ManageAccountsAsync, () => IsIdle);
        PreviewCommand = Command(async () => await PreviewAsync(null), () => CanEdit);
        DeployCommand = Command(() => DeployAsync(null), () => CanEdit);
        RetryFailedCommand = Command(() => DeployAsync(FailedTargetIds()), () => CanEdit && FailedTargetIds().Count > 0);
        CancelCommand = Command(() => { operation?.Cancel(); Status = "취소하는 중…"; return Task.CompletedTask; }, () => operation is { IsCancellationRequested: false });
    }

    public ObservableCollection<DeployProfileRow> Profiles { get; } = [];
    public ObservableCollection<DeployItemRow> Items { get; } = [];
    public ObservableCollection<DeployTargetRow> Targets { get; } = [];
    public ObservableCollection<DeployDetailRow> Details { get; } = [];
    public IReadOnlyList<DeployAccountChoice> AccountChoices { get; private set; } = [DeployAccountChoice.CurrentLogon];
    public IReadOnlyList<int> ParallelChoices { get; } = Enumerable.Range(1, DeployOptions.MaxParallelTargetsLimit).ToArray();

    public DeployProfileRow? SelectedProfile
    {
        get => selectedProfile;
        set
        {
            if (value == selectedProfile) return;
            // Ctrl+click deselects a ListBox row; the editor keeps its profile instead of going blank.
            if (value is null && selectedProfile is not null && Profiles.Contains(selectedProfile)) { _ = RestoreSelectionAsync(); return; }
            _ = ChangeProfileAsync(value);
        }
    }
    public DeployItemRow? SelectedItem { get => selectedItem; set { selectedItem = value; Changed(); CommandManager.InvalidateRequerySuggested(); } }
    public DeployTargetRow? SelectedTarget { get => selectedTarget; set { selectedTarget = value; Changed(); RefreshDetails(); CommandManager.InvalidateRequerySuggested(); } }

    public string DestinationPath
    {
        get => destinationPath;
        set { if (value == destinationPath) return; destinationPath = value; Changed(); Changed(nameof(DestinationHint)); Changed(nameof(DestinationIsInvalid)); OnProfileFieldChanged(checkTargets: true, debounce: true); }
    }
    public string FileFilter { get => fileFilter; set { if (value == fileFilter) return; fileFilter = value; Changed(); OnProfileFieldChanged(false, false); } }
    public bool CreateDestination { get => createDestination; set { if (value == createDestination) return; createDestination = value; Changed(); OnProfileFieldChanged(true, false); } }
    public bool VerifyHash { get => verifyHash; set { if (value == verifyHash) return; verifyHash = value; Changed(); OnProfileFieldChanged(false, false); } }
    public int MaxParallelTargets { get => maxParallel; set { value = DeploymentRules.ClampParallelTargets(value); if (value == maxParallel) return; maxParallel = value; Changed(); OnProfileFieldChanged(false, false); } }

    public bool DestinationIsInvalid => SelectedProfile is not null && !DeploymentRules.ValidateDestination(destinationPath).IsSuccess;
    /// <summary>The full path for the first target, or why the destination is not usable.</summary>
    public string DestinationHint
    {
        get
        {
            if (destinationPath.Trim().Length == 0) return "공유이름\\하위경로 형식으로 입력하세요. 예: deploy\\app";
            var destination = DeploymentRules.ValidateDestination(destinationPath);
            if (!destination.IsSuccess) return destination.Error!.UserMessage;
            var host = Targets.Select(t => DeploymentRules.ValidateHost(t.Host)).FirstOrDefault(h => h.IsSuccess)?.Value ?? "대상";
            var admin = destination.Value!.IsAdminShare ? "  (관리 공유: 대상 PC 관리자 계정 필요)" : "";
            return "→ " + DeploymentRules.DestinationUnc(host, destination.Value) + admin;
        }
    }

    public string Status { get => status; private set { status = value; Changed(); } }
    public string Summary { get => summary; private set { summary = value; Changed(); } }
    public IReadOnlyList<string> Notices => [.. profileWarnings, .. accountWarnings, .. iniNotices, .. extraNotices];
    public bool HasNotices => Notices.Count > 0;
    public bool CanSetAsideProfiles => profilesStatus == DeployDocumentStatus.Corrupt;
    public bool IsBusy { get => isBusy; private set { isBusy = value; StateChanged(); } }
    public bool IsRunning { get => isRunning; private set { isRunning = value; StateChanged(); } }
    public bool IsIdle => !IsBusy && !IsRunning;
    public bool CanEditDocument => IsIdle && profilesStatus is DeployDocumentStatus.Missing or DeployDocumentStatus.Loaded;
    public bool CanEdit => CanEditDocument && SelectedProfile is not null;
    public bool HasProfile => SelectedProfile is not null;
    public bool IsDirty => SelectedProfile is { } row && !DeploymentStoreRules.SameContent(BuildProfile()!, row.Profile);
    public string DirtyText => IsDirty ? "저장하지 않은 변경 있음" : "";
    public string DetailsTitle { get; private set; } = "대상을 고르면 미리보기·결과의 파일 목록이 여기에 보입니다.";
    public DeployRunRecord? LastRun => lastRun;

    public ICommand NewProfileCommand { get; }
    public ICommand RenameProfileCommand { get; }
    public ICommand DeleteProfileCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand ReloadCommand { get; }
    public ICommand SetAsideProfilesCommand { get; }
    public ICommand AddFilesCommand { get; }
    public ICommand AddFolderCommand { get; }
    public ICommand RemoveItemCommand { get; }
    public ICommand AddTargetCommand { get; }
    public ICommand RemoveTargetCommand { get; }
    public ICommand RecheckCommand { get; }
    public ICommand RecheckTargetCommand { get; }
    public ICommand ManageAccountsCommand { get; }
    public ICommand PreviewCommand { get; }
    public ICommand DeployCommand { get; }
    public ICommand RetryFailedCommand { get; }
    public ICommand CancelCommand { get; }

    // ── Loading ────────────────────────────────────────────────────────────────

    /// <summary>Reads accounts and profiles and selects <paramref name="profileId"/> (or the first profile).</summary>
    public async Task LoadAsync(Guid? profileId = null)
    {
        await LoadAccountsAsync();
        await LoadIniAsync();
        var load = await deps.Profiles.LoadAsync();
        if (!load.IsSuccess)
        {
            profilesStatus = DeployDocumentStatus.Corrupt;
            profileWarnings = [load.Error!.UserMessage];
            NoticesChanged();
            Status = load.Error.UserMessage;
            return;
        }
        ApplyProfiles(load.Value!);
        var pick = Profiles.FirstOrDefault(p => p.Profile.Id == profileId) ?? Profiles.FirstOrDefault();
        SelectProfile(pick);
        Status = profilesStatus switch
        {
            DeployDocumentStatus.Corrupt => "배포 프로필 파일이 손상돼 읽기만 합니다. 손상된 파일을 옮기면 새로 저장할 수 있습니다.",
            DeployDocumentStatus.FutureSchema => "더 새 버전의 앱이 만든 프로필 파일이라 읽기만 합니다.",
            _ => Profiles.Count == 0 ? "새 프로필을 만들어 배포 항목과 대상을 등록하세요." : ""
        };
    }

    private async Task LoadAccountsAsync()
    {
        var load = await deps.Accounts.LoadAsync();
        if (!load.IsSuccess) { accounts = []; accountWarnings = [load.Error!.UserMessage]; }
        else
        {
            var value = load.Value!;
            accounts = value.Value.Accounts.ToDictionary(a => a.Id);
            accountWarnings = value.Status switch
            {
                DeployDocumentStatus.Corrupt => ["계정 파일이 손상돼 계정을 쓸 수 없습니다. 계정 관리에서 손상된 파일을 옮기세요.", .. value.Warnings],
                DeployDocumentStatus.FutureSchema => ["계정 파일이 더 새 버전 형식이라 쓸 수 없습니다.", .. value.Warnings],
                _ => value.Warnings
            };
            if (value.Value.Revision != accountsRevision) preview = null;
            accountsRevision = value.Value.Revision;
        }
        RebuildAccountChoices();
        NoticesChanged();
    }

    /// <summary>Reads account.ini again. A changed file makes the current preview stale.</summary>
    private async Task LoadIniAsync()
    {
        var next = await deps.AccountIni.ReadAsync();
        if (next.Version != ini.Version) preview = null;
        ini = next;
        iniNotices = [.. next.Problems.Concat(next.Warnings).Select(p => "account.ini: " + p)];
        foreach (var row in Targets) RefreshAccountNote(row);
        NoticesChanged();
    }

    /// <summary>
    /// The target as it connects: one left on "(account.ini/현재 로그온)" takes the account.ini section of its host, if any.
    /// An explicitly chosen saved account always wins. The profile itself is not changed.
    /// </summary>
    private DeployTarget EffectiveTarget(DeployTarget target) =>
        target.AccountId is null && DeploymentRules.ValidateHost(target.Host) is { IsSuccess: true } host && ini.For(host.Value!) is { } account
            ? target with { AccountId = account.Id } : target;

    private IReadOnlyDictionary<Guid, DeployAccount> EffectiveAccounts()
    {
        var all = new Dictionary<Guid, DeployAccount>(accounts);
        foreach (var account in ini.ByHost.Values) all[account.Id] = account;
        return all;
    }

    private void RefreshAccountNote(DeployTargetRow row)
    {
        var host = DeploymentRules.ValidateHost(row.Host);
        var fromIni = host.IsSuccess ? ini.For(host.Value!) : null;
        row.SetAccountNote(fromIni is null ? null
            : row.AccountId is not null ? "저장된 계정 사용(account.ini 항목 무시)"
            : "account.ini: " + fromIni.UserName + (fromIni.ProtectedPassword is null ? " (비밀번호 없음)" : ""));
    }

    private void ApplyProfiles(DeployDocumentLoad<DeployProfilesDocument> load)
    {
        profilesDoc = load.Value;
        profilesSha = load.ContentSha256;
        profilesStatus = load.Status;
        profileWarnings = load.Status is DeployDocumentStatus.Corrupt or DeployDocumentStatus.FutureSchema
            ? ["배포 프로필 파일(profiles.json)을 쓸 수 없습니다:", .. load.Warnings] : load.Warnings;
        // Rows are updated in place so a save does not reset the window's selection or target checks.
        var rows = Profiles.ToDictionary(r => r.Profile.Id);
        var ordered = profilesDoc.Profiles.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        for (int i = Profiles.Count - 1; i >= 0; i--)
            if (!ordered.Any(p => p.Id == Profiles[i].Profile.Id)) Profiles.RemoveAt(i);
        for (int i = 0; i < ordered.Length; i++)
        {
            if (rows.TryGetValue(ordered[i].Id, out var row)) { row.Profile = ordered[i]; Profiles.Move(Profiles.IndexOf(row), i); }
            else Profiles.Insert(i, new DeployProfileRow(ordered[i]));
        }
        if (selectedProfile is not null && !Profiles.Contains(selectedProfile)) SelectProfile(Profiles.FirstOrDefault());
        NoticesChanged();
        StateChanged();
    }

    private async Task ReloadAsync()
    {
        if (!await LeaveProfileAsync()) return;
        var id = selectedProfile?.Profile.Id;
        selectedProfile = null;
        await LoadAsync(id);
    }

    private async Task SetAsideProfilesAsync()
    {
        if (profilesSha is null) return;
        if (!dialogs.Confirm("손상된 프로필 파일 옮기기", "손상된 profiles.json을 deploy\\recovery 폴더로 옮기고 빈 프로필 목록으로 시작합니다.",
                ["이전에 정상 저장된 사본은 deploy\\backups에 남아 있습니다."], "옮기기")) return;
        var result = await deps.Profiles.SetAsideCorruptAsync(profilesSha);
        if (!result.IsSuccess) { dialogs.Report("손상된 프로필 파일 옮기기", result.Error!.UserMessage, []); return; }
        selectedProfile = null;
        await LoadAsync();
    }

    // ── Profiles ───────────────────────────────────────────────────────────────

    private async Task ChangeProfileAsync(DeployProfileRow? next)
    {
        if (!IsIdle || !await LeaveProfileAsync()) { await RestoreSelectionAsync(); return; }
        SelectProfile(next);
    }

    /// <summary>Puts the list selection back on the profile being edited, after the list finishes its own change.</summary>
    private async Task RestoreSelectionAsync()
    {
        await Task.Yield();
        Changed(nameof(SelectedProfile));
    }

    /// <summary>Asks about unsaved edits before leaving the profile: save, discard or stay (false).</summary>
    private async Task<bool> LeaveProfileAsync()
    {
        if (!IsDirty) return true;
        var answer = dialogs.AskSave(selectedProfile!.Name);
        if (answer is null) return false;
        return answer == false || await SaveAsync();
    }

    private void SelectProfile(DeployProfileRow? row)
    {
        CancelChecks();
        selectedProfile = row;
        LoadFields(row?.Profile);
        Changed(nameof(SelectedProfile));
        StateChanged();
        RecheckAll(immediate: true);
    }

    private void LoadFields(DeployProfile? profile)
    {
        loadingFields = true;
        try
        {
            Items.Clear();
            Targets.Clear();
            preview = null; lastRun = null;
            extraNotices = [];
            destinationPath = profile?.DestinationPath ?? "";
            fileFilter = profile?.FileFilter ?? "";
            createDestination = profile?.Options.CreateDestination ?? false;
            verifyHash = profile?.Options.VerifyHash ?? false;
            maxParallel = DeploymentRules.ClampParallelTargets(profile?.Options.MaxParallelTargets ?? 2);
            foreach (var item in profile?.Items ?? []) Items.Add(new DeployItemRow(item, OnItemChanged));
            foreach (var target in profile?.Targets ?? []) Targets.Add(NewTargetRow(target));
            SelectedItem = null; SelectedTarget = null;
            Summary = "";
        }
        finally { loadingFields = false; }
        RebuildAccountChoices();
        foreach (var name in new[] { nameof(DestinationPath), nameof(FileFilter), nameof(CreateDestination), nameof(VerifyHash), nameof(MaxParallelTargets), nameof(DestinationHint), nameof(DestinationIsInvalid) })
            Changed(name);
        NoticesChanged();
        RefreshDetails();
    }

    /// <summary>The profile as edited in the window (null when none is selected).</summary>
    public DeployProfile? BuildProfile() => selectedProfile?.Profile is not { } stored ? null : stored with
    {
        Items = Items.Select(i => i.ToModel()).ToArray(),
        Targets = Targets.Select(t => t.ToModel()).ToArray(),
        DestinationPath = destinationPath.Trim(),
        FileFilter = fileFilter,
        Options = new(createDestination, verifyHash, maxParallel)
    };

    private async Task NewProfileAsync()
    {
        var name = AskName("새 배포 프로필", NextProfileName(), null);
        if (name is null || !await LeaveProfileAsync()) return;
        await CreateProfileAsync(name);
    }

    private async Task<bool> CreateProfileAsync(string name)
    {
        var profile = new DeployProfile(Guid.NewGuid(), name, 0, DeployProfile.SmbProtocol, [], [], "", "", new());
        if (!await SaveDocumentAsync(profilesDoc with { Profiles = [.. profilesDoc.Profiles, profile] })) return false;
        SelectProfile(Profiles.FirstOrDefault(p => p.Profile.Id == profile.Id));
        return true;
    }

    private string NextProfileName()
    {
        for (int i = 1; ; i++)
        {
            var name = i == 1 ? "새 배포 프로필" : $"새 배포 프로필 {i}";
            if (!profilesDoc.Profiles.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) return name;
        }
    }

    /// <summary>
    /// Entry point of the explorer's "배포 프로필에 추가…": adds paths to the selected profile, creating one first when there is
    /// none. Returns the number added (0 when the window cannot edit right now).
    /// </summary>
    public async Task<int> AddPathsFromExplorerAsync(IReadOnlyList<string> paths)
    {
        if (!CanEditDocument) { Status = IsIdle ? "프로필 파일을 바꿀 수 없는 상태라 추가하지 않았습니다." : "작업이 끝난 뒤 다시 추가하세요."; return 0; }
        if (SelectedProfile is null && !await CreateProfileAsync(NextProfileName())) return 0;
        return AddPaths(paths);
    }

    private async Task RenameProfileAsync()
    {
        if (selectedProfile is not { } row) return;
        var name = AskName("프로필 이름 변경", row.Name, row.Profile.Id);
        if (name is null || name == row.Name) return;
        // Only the name is saved here; other unsaved edits stay pending.
        var renamed = row.Profile with { Name = name };
        await SaveDocumentAsync(profilesDoc with { Profiles = profilesDoc.Profiles.Select(p => p.Id == renamed.Id ? renamed : p).ToArray() });
    }

    private async Task DeleteProfileAsync()
    {
        if (selectedProfile is not { } row) return;
        if (!dialogs.Confirm("프로필 삭제", $"'{row.Name}' 프로필을 삭제합니다.",
                ["배포 항목·대상 목록만 지웁니다. 로컬 파일과 대상 PC의 파일은 건드리지 않습니다.", "계정은 계정 관리에 그대로 남습니다."], "삭제")) return;
        var id = row.Profile.Id;
        // Saving drops the row; ApplyProfiles then moves the selection to the first remaining profile.
        await SaveDocumentAsync(profilesDoc with { Profiles = profilesDoc.Profiles.Where(p => p.Id != id).ToArray() });
    }

    private string? AskName(string title, string initial, Guid? self)
    {
        var name = dialogs.AskText(title, initial)?.Trim();
        if (string.IsNullOrEmpty(name)) return null;
        string? problem = name.Length > DeploymentStoreRules.NameLimit ? $"이름은 {DeploymentStoreRules.NameLimit}자까지입니다."
            : profilesDoc.Profiles.Any(p => p.Id != self && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ? "같은 이름의 프로필이 있습니다." : null;
        if (problem is null) return name;
        dialogs.Report(title, problem, []);
        return null;
    }

    /// <summary>Saves the edited profile. Returns false and reports why when it could not be saved.</summary>
    public async Task<bool> SaveAsync()
    {
        if (BuildProfile() is not { } edited) return false;
        return await SaveProfileAsync(edited, keepSelection: true);
    }

    private async Task<bool> SaveProfileAsync(DeployProfile edited, bool keepSelection)
    {
        var next = profilesDoc with { Profiles = profilesDoc.Profiles.Select(p => p.Id == edited.Id ? edited : p).ToArray() };
        var ok = await SaveDocumentAsync(next);
        if (ok && keepSelection) Status = $"'{edited.Name}' 저장함";
        // A failed save leaves the edits in the window and reports why; nothing is lost.
        return ok;
    }

    private async Task<bool> SaveDocumentAsync(DeployProfilesDocument next)
    {
        if (profilesStatus is not (DeployDocumentStatus.Missing or DeployDocumentStatus.Loaded))
        {
            dialogs.Report("배포 프로필 저장", "프로필 파일을 바꿀 수 없는 상태입니다.", Notices);
            return false;
        }
        var result = await deps.Profiles.SaveAsync(next, profilesSha);
        if (!result.IsSuccess)
        {
            Status = "저장하지 못했습니다: " + result.Error!.UserMessage;
            dialogs.Report("배포 프로필 저장", result.Error.UserMessage,
                result.Error.Code == ErrorCode.Conflict ? ["다시 불러오기를 누르면 저장된 내용을 읽습니다. 이 창의 변경은 사라집니다."] : []);
            return false;
        }
        ApplyProfiles(result.Value!);
        return true;
    }

    // ── Items ──────────────────────────────────────────────────────────────────

    /// <summary>Adds local files and folders to the selected profile; duplicates and missing paths are skipped. Returns the count added.</summary>
    public int AddPaths(IEnumerable<string> paths)
    {
        if (!CanEdit) return 0;
        int added = 0;
        var skipped = new List<string>();
        foreach (var raw in paths)
        {
            string path;
            try { path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw)); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { skipped.Add(raw + " — 경로 형식 오류"); continue; }
            if (Items.Any(i => i.SourcePath.Equals(path, StringComparison.OrdinalIgnoreCase))) { skipped.Add(path + " — 이미 있음"); continue; }
            if (Items.Count >= DeploymentStoreRules.ItemLimit) { skipped.Add(path + $" — 항목은 {DeploymentStoreRules.ItemLimit}개까지"); continue; }
            DeployItemKind kind;
            if (Directory.Exists(path)) kind = DeployItemKind.Directory;
            else if (File.Exists(path)) kind = DeployItemKind.File;
            else { skipped.Add(path + " — 찾을 수 없음"); continue; }
            Items.Add(new DeployItemRow(new(Guid.NewGuid(), path, kind), OnItemChanged));
            added++;
        }
        if (added > 0) Touch();
        Status = $"배포 항목 {added}개 추가" + (skipped.Count > 0 ? $", {skipped.Count}개 건너뜀" : "") + (added > 0 ? " — 저장하거나 미리보기하면 프로필에 반영됩니다." : "");
        if (skipped.Count > 0) dialogs.Report("배포 항목 추가", $"{skipped.Count}개는 추가하지 않았습니다.", skipped);
        return added;
    }

    private void RemoveItem(DeployItemRow? row)
    {
        if (row is null) return;
        int index = Items.IndexOf(row);
        Items.Remove(row);
        SelectedItem = Items.Count == 0 ? null : Items[Math.Min(index, Items.Count - 1)];
        Touch();
    }

    private void OnItemChanged(DeployItemRow row) { if (!loadingFields) Touch(); }

    // ── Targets and connection checks ──────────────────────────────────────────

    private DeployTargetRow NewTargetRow(DeployTarget target)
    {
        var row = new DeployTargetRow(target, OnTargetChanged);
        row.RefreshUnc(destinationPath);
        RefreshAccountNote(row);
        return row;
    }

    private void AddTarget()
    {
        if (Targets.Count >= DeploymentStoreRules.TargetLimit) { Status = $"대상은 {DeploymentStoreRules.TargetLimit}개까지입니다."; return; }
        // A new row starts with the account of the row above, which is usually the same test bench.
        var row = NewTargetRow(new(Guid.NewGuid(), "", Targets.LastOrDefault()?.AccountId));
        Targets.Add(row);
        SelectedTarget = row;
        Touch();
    }

    private void RemoveTarget(DeployTargetRow? row)
    {
        if (row is null) return;
        var name = row.Host.Trim().Length == 0 ? "(주소 없음)" : row.Host.Trim();
        if (!dialogs.Confirm("대상 빼기", $"{name}을(를) 이 프로필의 대상 목록에서 뺍니다.", ["대상 PC의 파일은 지우거나 바꾸지 않습니다."], "빼기")) return;
        row.CheckCts?.Cancel();
        int index = Targets.IndexOf(row);
        Targets.Remove(row);
        SelectedTarget = Targets.Count == 0 ? null : Targets[Math.Min(index, Targets.Count - 1)];
        Touch();
    }

    private void OnTargetChanged(DeployTargetRow row, string property)
    {
        if (loadingFields) return;
        Touch();
        if (property == nameof(DeployTargetRow.Host)) { row.RefreshUnc(destinationPath); Changed(nameof(DestinationHint)); }
        RefreshAccountNote(row);
        _ = CheckTargetAsync(row, debounce: property == nameof(DeployTargetRow.Host));
    }

    private void OnProfileFieldChanged(bool checkTargets, bool debounce)
    {
        if (loadingFields) return;
        Touch();
        foreach (var row in Targets) row.RefreshUnc(destinationPath);
        if (checkTargets) foreach (var row in Targets.ToArray()) _ = CheckTargetAsync(row, debounce);
    }

    private void RecheckAll(bool immediate = true)
    {
        foreach (var row in Targets.ToArray()) _ = CheckTargetAsync(row, !immediate);
    }

    private void CancelChecks()
    {
        foreach (var row in Targets) row.CheckCts?.Cancel();
    }

    /// <summary>Connection check for one row (design section 4). A newer check of the same row supersedes this one.</summary>
    public async Task CheckTargetAsync(DeployTargetRow row, bool debounce)
    {
        row.CheckCts?.Cancel();
        var cts = new CancellationTokenSource();
        row.CheckCts = cts;
        if (!row.Enabled) { row.SetCheck(new(DeployTargetState.Unknown, "사용 안 함")); return; }
        if (row.Host.Trim().Length == 0) { row.SetCheck(new(DeployTargetState.Unknown, "주소를 입력하세요")); return; }
        row.SetCheck(new(DeployTargetState.Checking, "확인 중…"));
        try
        {
            if (debounce) await delay(CheckDelay, cts.Token);
            await checkSlots.WaitAsync(cts.Token);
            try
            {
                if (disposed || BuildProfile() is not { } profile || !Targets.Contains(row)) return;
                var check = await CheckAsync(profile, row.ToModel(), cts.Token);
                if (row.CheckCts == cts && !cts.IsCancellationRequested) row.SetCheck(check);
            }
            finally { checkSlots.Release(); }
        }
        catch (OperationCanceledException) { }
    }

    private async Task<DeployTargetCheck> CheckAsync(DeployProfile profile, DeployTarget target, CancellationToken token)
    {
        target = EffectiveTarget(target);
        var connection = DeploymentRunner.ConnectionFor(Guid.NewGuid(), profile, target, EffectiveAccounts());
        if (!connection.IsSuccess) return DeploymentRunner.InputCheck(target, connection.Error!);
        try
        {
            var session = await Task.Run(() => deps.Transport.ConnectAsync(connection.Value!, token), token);
            await using (session) return session.Check;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new(DeployTargetState.Blocked, "확인 실패: " + e.Message, e.HResult);
        }
    }

    // ── Accounts ───────────────────────────────────────────────────────────────

    private async Task ManageAccountsAsync()
    {
        dialogs.ManageAccounts();
        long before = accountsRevision;
        var iniBefore = ini.Version;
        await LoadAccountsAsync();
        await LoadIniAsync();
        if (accountsRevision != before || ini.Version != iniBefore) RecheckAll();
    }

    private void RebuildAccountChoices()
    {
        var choices = new List<DeployAccountChoice> { DeployAccountChoice.CurrentLogon };
        choices.AddRange(accounts.Values.OrderBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase)
            .Select(a => new DeployAccountChoice(a.Id, a.Label + " (" + a.UserName + ")" + (deps.Protector.Inspect(a.ProtectedPassword) == DeployPasswordState.NeedsReentry ? " — 비밀번호 다시 입력 필요" : ""))));
        foreach (var missing in Targets.Select(t => t.AccountId).OfType<Guid>().Distinct().Where(id => !accounts.ContainsKey(id)))
            choices.Add(new(missing, "(계정 목록에 없음)"));
        AccountChoices = choices;
        Changed(nameof(AccountChoices));
        foreach (var row in Targets) row.RefreshAccount();
    }

    /// <summary>Where an account is used, for the account manager's delete warning.</summary>
    public IReadOnlyList<string> AccountUsage(Guid accountId) =>
        profilesDoc.Profiles.Select(p => (p.Name, Hosts: p.Targets.Where(t => t.AccountId == accountId).Select(t => t.Host).ToArray()))
            .Where(x => x.Hosts.Length > 0).Select(x => $"프로필 '{x.Name}': {string.Join(", ", x.Hosts)}").ToArray();

    // ── Preview and deploy ─────────────────────────────────────────────────────

    /// <summary>Saves, reads the sources once and compares each enabled target (all, or only <paramref name="only"/>). Writes nothing.</summary>
    public async Task<bool> PreviewAsync(IReadOnlySet<Guid>? only) => await PreviewCoreAsync(only) is not null;

    private async Task<PreviewState?> PreviewCoreAsync(IReadOnlySet<Guid>? only)
    {
        if (!CanEdit) return null;
        if (IsDirty && !await SaveAsync()) return null;
        await LoadIniAsync();
        var profile = selectedProfile!.Profile;
        if (profile.Items.Count == 0) { Status = "배포 항목을 먼저 추가하세요."; return null; }
        var targets = profile.Targets.Where(t => t.Enabled && (only is null || only.Contains(t.Id))).Select(EffectiveTarget).ToArray();
        var runAccounts = EffectiveAccounts();
        if (targets.Length == 0) { Status = "사용하는 대상이 없습니다. 대상을 추가하거나 '사용'을 켜세요."; return null; }
        CancelChecks();
        IsBusy = true;
        using var cts = BeginOperation();
        try
        {
            Status = "원본 파일을 읽는 중…";
            var snapshots = new List<DeploySourceSnapshot>();
            foreach (var item in profile.Items)
                snapshots.Add(await Task.Run(() => deps.Reader.ReadAsync(item, profile.FileFilter, cts.Token), cts.Token));
            var layout = await Task.Run(() => DeploymentPlanner.Layout(snapshots, profile.FileFilter), cts.Token);
            if (!layout.IsSuccess) { Status = layout.Error!.UserMessage; dialogs.Report("미리보기", layout.Error.UserMessage, []); return null; }
            ShowLayout(layout.Value!);

            Status = "대상과 비교하는 중…";
            foreach (var t in targets) Row(t.Id)?.BeginPreview();
            var slots = new SemaphoreSlim(CheckParallel);
            var previews = await Task.WhenAll(targets.Select(async t =>
            {
                await slots.WaitAsync(cts.Token);
                try
                {
                    DeployTargetPreview result;
                    try { result = await Task.Run(() => runner.PreviewAsync(profile, t, layout.Value!, runAccounts, cts.Token), cts.Token); }
                    catch (Exception e) when (e is not OperationCanceledException) { result = new(t, new(DeployTargetState.Blocked, "확인 실패: " + e.Message, e.HResult), null); }
                    Row(t.Id)?.ApplyPreview(result);
                    return result;
                }
                finally { slots.Release(); }
            }));
            preview = new(profile, layout.Value!, previews, only is not null, runAccounts);
            int ready = previews.Count(p => p.Plan is { IsBlocked: false } && p.Check.State == DeployTargetState.Ready);
            Status = $"미리보기 완료: 배포 가능 대상 {ready}/{previews.Length}대 · 복사할 파일 {previews.Where(p => p.Plan is not null).Sum(p => p.Plan!.Entries.Count(e => e.WillCopy))}개";
            RefreshDetails();
            return preview;
        }
        catch (OperationCanceledException)
        {
            foreach (var t in targets) Row(t.Id)?.CancelPreview();
            Status = "미리보기를 취소했습니다.";
            return null;
        }
        finally { EndOperation(cts); IsBusy = false; }
    }

    private void ShowLayout(DeployLayout layout)
    {
        Summary = $"원본 파일 {layout.Files.Count:N0}개 ({FormatBytes(layout.Files.Sum(f => f.Size))})"
            + (layout.Excluded.Count > 0 ? $" · 필터로 제외 {layout.Excluded.Count:N0}" : "")
            + (layout.SkippedLinks.Count > 0 ? $" · 링크 건너뜀 {layout.SkippedLinks.Count:N0}" : "");
        extraNotices = layout.ItemErrors.Select(e => $"[읽기 실패] {e.Item.SourcePath} — {e.Error?.UserMessage}")
            .Concat(layout.Files.Where(f => f.ConflictReason is not null).Take(20).Select(f => $"[충돌] {f.RelativePath} — {f.ConflictReason}"))
            .ToArray();
        NoticesChanged();
    }

    /// <summary>
    /// Deploys after a confirmation. Uses the current preview when it covers every enabled target and nothing changed since;
    /// otherwise previews first. <paramref name="only"/> limits the run to some targets (redeploy failed).
    /// </summary>
    public async Task DeployAsync(IReadOnlySet<Guid>? only)
    {
        if (!CanEdit) return;
        await LoadIniAsync(); // a changed account.ini drops the preview, so the deploy previews again
        var state = only is null && !IsDirty && preview is { Partial: false } current && current.Profile == selectedProfile!.Profile ? current : await PreviewCoreAsync(only);
        if (state is null) return;
        var chosen = state.Previews.Where(p => only is null || only.Contains(p.Target.Id)).ToArray();
        var ready = chosen.Where(p => p.Check.State == DeployTargetState.Ready && p.Plan is { IsBlocked: false }).ToArray();
        var details = chosen.Select(DescribePreview).ToList();
        if (ready.Length == 0) { dialogs.Report("네트워크 배포", "배포할 수 있는 대상이 없습니다.", details); return; }
        int files = ready.Sum(p => p.Plan!.Entries.Count(e => e.WillCopy));
        if (files == 0) { Status = "바뀐 파일이 없어 배포하지 않았습니다."; dialogs.Report("네트워크 배포", "배포 가능한 대상 모두 이미 같은 파일을 갖고 있습니다.", details); return; }
        long bytes = ready.Sum(p => p.Plan!.BytesToCopy);
        int newer = ready.Sum(p => p.Plan!.Count(DeployPlanAction.TargetNewer));
        var message = $"대상 {ready.Length}대에 파일 {files:N0}개({FormatBytes(bytes)})를 복사합니다."
            + (newer > 0 ? $"\n대상 쪽이 더 최신인 파일 {newer}개도 덮어씁니다." : "")
            + (chosen.Length > ready.Length ? $"\n배포할 수 없는 대상 {chosen.Length - ready.Length}대는 건너뜁니다." : "")
            + "\n대상에만 있는 파일은 지우지 않고, 덮어쓴 파일은 되돌리지 않습니다.";
        if (!dialogs.Confirm("네트워크 배포", message, details, "배포")) return;

        IsRunning = true;
        using var cts = BeginOperation();
        DeployRunRecord record;
        var runId = Guid.NewGuid();
        try
        {
            foreach (var p in ready) Row(p.Target.Id)?.BeginRun();
            Status = $"배포 중… 대상 {ready.Length}대";
            var request = new DeployRunRequest(runId, state.Profile, state.Layout, ready.Select(p => p.Target).ToArray(), state.Accounts);
            var progress = new Progress<DeployRunProgress>(p => Row(p.TargetId)?.ApplyProgress(p));
            record = await Task.Run(() => runner.RunAsync(request, progress, cts.Token));
            // Targets left out after the preview are part of the run record too, so "redeploy failed" can find them.
            var skipped = chosen.Except(ready).Select(p => new DeployRunTargetRecord(p.Target.Id, p.Target.Host,
                DeploymentRules.DestinationFor(state.Profile, p.Target) is { IsSuccess: true } d ? d.Value!.RelativePath : state.Profile.DestinationPath,
                DeployRunTargetOutcome.NotStarted, 0, 0, 0, 0, [], p.ListError?.UserMessage ?? p.Check.Message, p.Check.HResult)).ToArray();
            record = record with { Targets = [.. record.Targets, .. skipped] };
        }
        finally { EndOperation(cts); IsRunning = false; }

        preview = null;
        lastRun = record;
        foreach (var target in record.Targets) Row(target.TargetId)?.ApplyResult(target);
        var saved = await deps.Runs.WriteAsync(record);
        int ok = record.Targets.Count(t => t.Outcome == DeployRunTargetOutcome.Succeeded);
        Status = $"배포 끝: 성공 {ok} · 일부 실패 {Count(DeployRunTargetOutcome.PartiallyFailed)} · 실패 {Count(DeployRunTargetOutcome.Failed)} · 취소 {Count(DeployRunTargetOutcome.Cancelled)} · 시작 안 함 {Count(DeployRunTargetOutcome.NotStarted)}"
            + (saved.IsSuccess ? "" : " (실행 기록 저장 실패: " + saved.Error!.UserMessage + ")");
        RefreshDetails();
        CommandManager.InvalidateRequerySuggested();
        if (ok < record.Targets.Count)
            dialogs.Report("네트워크 배포 결과", Status, record.Targets.Where(t => t.Outcome != DeployRunTargetOutcome.Succeeded)
                .Select(t => $"[{OutcomeText(t.Outcome)}] {t.Host} — {t.Message}"));

        int Count(DeployRunTargetOutcome outcome) => record.Targets.Count(t => t.Outcome == outcome);
    }

    /// <summary>Enabled targets the last run did not finish successfully (redeploy failed).</summary>
    internal IReadOnlySet<Guid> FailedTargetIds()
    {
        if (lastRun is null) return new HashSet<Guid>();
        var enabled = Targets.Where(t => t.Enabled).Select(t => t.Id).ToHashSet();
        return lastRun.Targets.Where(t => t.Outcome != DeployRunTargetOutcome.Succeeded && enabled.Contains(t.TargetId)).Select(t => t.TargetId).ToHashSet();
    }

    private static string DescribePreview(DeployTargetPreview p)
    {
        if (p.Check.State != DeployTargetState.Ready) return $"[건너뜀] {p.Target.Host} — {p.Check.Message}";
        if (p.Plan is null) return $"[건너뜀] {p.Target.Host} — {p.ListError?.UserMessage ?? "대상 파일을 읽지 못했습니다."}";
        if (p.Plan.IsBlocked) return $"[건너뜀] {p.Target.Host} — 충돌 {p.Plan.Count(DeployPlanAction.Conflict)}개";
        return $"[배포] {p.Target.Host} — {DeployTargetRow.PlanText(p.Plan)}";
    }

    private CancellationTokenSource BeginOperation()
    {
        var cts = new CancellationTokenSource();
        operation = cts;
        CommandManager.InvalidateRequerySuggested();
        return cts;
    }

    private void EndOperation(CancellationTokenSource cts)
    {
        if (operation == cts) operation = null;
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Called before the window closes. Returns false to keep it open (a run is cancelled first, or the user stayed).</summary>
    public async Task<bool> CanCloseAsync()
    {
        if (IsRunning || IsBusy)
        {
            if (dialogs.Confirm("배포 진행 중", "진행 중인 작업을 취소할까요? 취소가 끝난 뒤 다시 닫아 주세요.", ["이미 교체한 파일은 되돌리지 않습니다."], "취소 요청"))
                operation?.Cancel();
            return false;
        }
        return await LeaveProfileAsync();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CancelChecks();
        operation?.Cancel();
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    private DeployTargetRow? Row(Guid id) => Targets.FirstOrDefault(t => t.Id == id);

    private void Touch()
    {
        if (loadingFields) return;
        preview = null;
        foreach (var row in Targets) row.ClearPreview();
        Changed(nameof(IsDirty)); Changed(nameof(DirtyText));
        RefreshDetails();
        CommandManager.InvalidateRequerySuggested();
    }

    private void StateChanged()
    {
        foreach (var name in new[] { nameof(IsBusy), nameof(IsRunning), nameof(IsIdle), nameof(CanEdit), nameof(CanEditDocument), nameof(HasProfile), nameof(IsDirty), nameof(DirtyText), nameof(CanSetAsideProfiles) })
            Changed(name);
        CommandManager.InvalidateRequerySuggested();
    }

    private void NoticesChanged() { Changed(nameof(Notices)); Changed(nameof(HasNotices)); Changed(nameof(CanSetAsideProfiles)); }

    private void RefreshDetails()
    {
        Details.Clear();
        if (SelectedTarget is not { } row)
        {
            DetailsTitle = "대상을 고르면 미리보기·결과의 파일 목록이 여기에 보입니다.";
        }
        else if (row.Result is { } result)
        {
            DetailsTitle = $"{result.Host} — 배포 결과: {OutcomeText(result.Outcome)} · 복사 {result.Copied} · 같음 {result.Skipped} · 실패 {result.Failed}";
            foreach (var item in result.Items.Where(i => i.Status != DeployItemStatus.Copied))
                Details.Add(new(item.RelativePath, ItemStatusText(item.Status), "", item.Message ?? ""));
            foreach (var item in result.Items.Where(i => i.Status == DeployItemStatus.Copied))
                Details.Add(new(item.RelativePath, ItemStatusText(item.Status), "", ""));
        }
        else if (row.Plan is { } plan)
        {
            DetailsTitle = $"{row.Host} — 미리보기: {DeployTargetRow.PlanText(plan)}";
            foreach (var entry in plan.Entries.Where(e => e.Action != DeployPlanAction.Same).OrderBy(e => e.Action).ThenBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase))
                Details.Add(new(entry.RelativePath, ActionText(entry.Action), FormatBytes(entry.SourceSize), entry.Reason ?? ""));
        }
        else DetailsTitle = $"{(row.Host.Trim().Length == 0 ? "(주소 없음)" : row.Host)} — 미리보기를 하면 복사할 파일이 보입니다.";
        Changed(nameof(DetailsTitle));
    }

    public static string ActionText(DeployPlanAction action) => action switch
    {
        DeployPlanAction.New => "새 파일",
        DeployPlanAction.Changed => "바뀜",
        DeployPlanAction.TargetNewer => "대상이 더 최신(덮어씀)",
        DeployPlanAction.Conflict => "충돌(배포 막음)",
        _ => "같음"
    };

    public static string ItemStatusText(DeployItemStatus status) => status switch
    {
        DeployItemStatus.Copied => "복사함",
        DeployItemStatus.Skipped => "건너뜀",
        DeployItemStatus.Failed => "실패",
        DeployItemStatus.Cancelled => "취소",
        _ => "시작 안 함"
    };

    public static string OutcomeText(DeployRunTargetOutcome outcome) => outcome switch
    {
        DeployRunTargetOutcome.Succeeded => "성공",
        DeployRunTargetOutcome.PartiallyFailed => "일부 실패",
        DeployRunTargetOutcome.Failed => "실패",
        DeployRunTargetOutcome.Cancelled => "취소",
        _ => "시작 안 함"
    };

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes; int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{bytes:N0} B" : value.ToString(value < 10 ? "0.0" : "0", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    private static ICommand Command(Func<Task> action, Func<bool> canExecute) => new RelayCommand(async _ =>
    {
        try { await action(); }
        catch (Exception e) { System.Windows.MessageBox.Show(e.Message, "배포 작업 오류"); }
    }, _ => canExecute());

    /// <param name="Accounts">Saved and account.ini accounts the preview connected with; the run uses the same ones.</param>
    private sealed record PreviewState(DeployProfile Profile, DeployLayout Layout, IReadOnlyList<DeployTargetPreview> Previews, bool Partial,
        IReadOnlyDictionary<Guid, DeployAccount> Accounts);
}

public sealed class DeployProfileRow(DeployProfile profile) : ObservableObject
{
    private DeployProfile profile = profile;
    /// <summary>The saved profile.</summary>
    public DeployProfile Profile { get => profile; set { profile = value; Changed(); Changed(nameof(Name)); Changed(nameof(Description)); } }
    public string Name => Profile.Name;
    public string Description => $"항목 {Profile.Items.Count} · 대상 {Profile.Targets.Count}";
}

/// <summary>Account picker entry. <see cref="Guid.Empty"/> stands for the current Windows logon (no saved account).</summary>
public sealed record DeployAccountChoice(Guid Id, string Text)
{
    public static DeployAccountChoice CurrentLogon { get; } = new(Guid.Empty, "(account.ini/로그온)");
    public override string ToString() => Text;
}

public sealed class DeployItemRow : ObservableObject
{
    private readonly DeployItem item;
    private readonly Action<DeployItemRow> changed;
    private bool contentsOnly;

    public DeployItemRow(DeployItem item, Action<DeployItemRow> changed)
    {
        this.item = item; this.changed = changed; contentsOnly = item.ContentsOnly;
    }

    public Guid Id => item.Id;
    public string SourcePath => item.SourcePath;
    public DeployItemKind Kind => item.Kind;
    public bool IsDirectory => Kind == DeployItemKind.Directory;
    public string KindText => IsDirectory ? "폴더" : "파일";
    public string PlacementText => !IsDirectory ? "대상\\" + Path.GetFileName(SourcePath)
        : ContentsOnly ? "대상\\(폴더 안의 내용)" : "대상\\" + Path.GetFileName(SourcePath) + "\\…";
    public bool ContentsOnly
    {
        get => contentsOnly;
        set { if (!IsDirectory || value == contentsOnly) return; contentsOnly = value; Changed(); Changed(nameof(PlacementText)); changed(this); }
    }
    public DeployItem ToModel() => item with { ContentsOnly = IsDirectory && contentsOnly };
}

public sealed class DeployTargetRow : ObservableObject
{
    private readonly DeployTarget target;
    private readonly Action<DeployTargetRow, string> changed;
    private string host, stateText = "확인 전", info = "", unc = "";
    private Guid? accountId;
    private bool enabled, infoIsProblem;
    private DeployTargetState state = DeployTargetState.Unknown;
    private double progress;
    private bool showProgress;

    public DeployTargetRow(DeployTarget target, Action<DeployTargetRow, string> changed)
    {
        this.target = target; this.changed = changed;
        host = target.Host; accountId = target.AccountId; enabled = target.Enabled;
    }

    public Guid Id => target.Id;
    public string Host { get => host; set { if (value == host) return; host = value; Changed(); changed(this, nameof(Host)); } }
    public Guid? AccountId => accountId;
    /// <summary>
    /// Bound to the account picker; <see cref="Guid.Empty"/> is the current logon. Null is what the picker writes while its list
    /// is being replaced, so it is ignored.
    /// </summary>
    public Guid? AccountChoice
    {
        get => accountId ?? Guid.Empty;
        set
        {
            if (value is not { } id) return;
            Guid? next = id == Guid.Empty ? null : id;
            if (next == accountId) return;
            accountId = next; Changed(); changed(this, nameof(AccountChoice));
        }
    }
    public bool Enabled { get => enabled; set { if (value == enabled) return; enabled = value; Changed(); changed(this, nameof(Enabled)); } }
    public DeployTargetState State { get => state; private set { state = value; Changed(); } }
    public string StateText { get => stateText; private set { stateText = value; Changed(); } }
    public string UncText { get => unc; private set { unc = value; Changed(); Changed(nameof(PathLine)); } }
    /// <summary>Where account.ini comes in for this row (null when it has no section for the host).</summary>
    public string? AccountNote { get; private set; }
    /// <summary>Full path plus the account.ini note, shown on the first line of the result column.</summary>
    public string PathLine => AccountNote is null ? UncText : UncText.Length == 0 ? AccountNote : UncText + "  · " + AccountNote;

    public void SetAccountNote(string? note)
    {
        if (note == AccountNote) return;
        AccountNote = note;
        Changed(nameof(AccountNote)); Changed(nameof(PathLine));
    }
    /// <summary>Preview counts, run progress or run outcome.</summary>
    public string InfoText { get => info; private set { info = value; Changed(); } }
    public bool InfoIsProblem { get => infoIsProblem; private set { infoIsProblem = value; Changed(); } }
    public double Progress { get => progress; private set { progress = value; Changed(); } }
    public bool ShowProgress { get => showProgress; private set { showProgress = value; Changed(); } }
    public DeployPlan? Plan { get; private set; }
    public DeployRunTargetRecord? Result { get; private set; }
    internal CancellationTokenSource? CheckCts { get; set; }

    public DeployTarget ToModel() => target with { Host = host.Trim(), AccountId = accountId, Enabled = enabled };

    public void RefreshAccount() => Changed(nameof(AccountChoice));

    public void RefreshUnc(string destinationPath)
    {
        var validHost = DeploymentRules.ValidateHost(host);
        var destination = DeploymentRules.ValidateDestination(string.IsNullOrWhiteSpace(target.DestinationOverride) ? destinationPath : target.DestinationOverride);
        UncText = validHost.IsSuccess && destination.IsSuccess ? DeploymentRules.DestinationUnc(validHost.Value!, destination.Value!) : "";
    }

    public void SetCheck(DeployTargetCheck check)
    {
        State = check.State;
        StateText = check.Message;
    }

    public void ClearPreview()
    {
        if (Plan is null && Result is null && !ShowProgress && InfoText.Length == 0) return;
        Plan = null; Result = null; InfoText = ""; InfoIsProblem = false; ShowProgress = false;
    }

    internal void BeginPreview()
    {
        Plan = null; Result = null; InfoIsProblem = false; ShowProgress = false;
        SetCheck(new(DeployTargetState.Checking, "확인 중…"));
        InfoText = "비교 대기";
    }

    internal void CancelPreview()
    {
        if (State == DeployTargetState.Checking) SetCheck(new(DeployTargetState.Unknown, "확인 취소"));
        InfoText = "";
    }

    internal void ApplyPreview(DeployTargetPreview preview)
    {
        SetCheck(preview.Check);
        Plan = preview.Plan;
        if (preview.Plan is { } plan)
        {
            InfoText = PlanText(plan);
            InfoIsProblem = plan.IsBlocked;
        }
        else
        {
            InfoText = preview.ListError is { } error ? "대상 파일을 읽지 못함: " + error.UserMessage : "";
            InfoIsProblem = preview.ListError is not null;
        }
        Changed(nameof(Plan));
    }

    public static string PlanText(DeployPlan plan)
    {
        if (plan.ItemErrors.Count > 0) return $"읽지 못한 항목 {plan.ItemErrors.Count}개 — 배포 막음";
        var parts = new List<string>();
        void Add(DeployPlanAction action, string label) { int n = plan.Count(action); if (n > 0) parts.Add($"{label} {n:N0}"); }
        Add(DeployPlanAction.New, "새 파일");
        Add(DeployPlanAction.Changed, "바뀜");
        Add(DeployPlanAction.TargetNewer, "대상이 최신");
        Add(DeployPlanAction.Conflict, "충돌");
        Add(DeployPlanAction.Same, "같음");
        var text = parts.Count == 0 ? "배포할 파일 없음" : string.Join(" · ", parts);
        return plan.IsBlocked ? text + " — 배포 막음" : plan.BytesToCopy > 0 ? text + $" ({DeploymentViewModel.FormatBytes(plan.BytesToCopy)})" : text;
    }

    internal void BeginRun()
    {
        Result = null; InfoIsProblem = false; ShowProgress = true; Progress = 0;
        InfoText = "대기 중";
    }

    internal void ApplyProgress(DeployRunProgress p)
    {
        if (p.Phase == DeployTargetPhase.Checking) SetCheck(new(DeployTargetState.Checking, "확인 중…"));
        else if ((p.Phase is DeployTargetPhase.Comparing or DeployTargetPhase.Copying) && State == DeployTargetState.Checking) SetCheck(new(DeployTargetState.Ready, "배포 가능"));
        InfoText = p.Phase switch
        {
            DeployTargetPhase.Waiting => "대기 중",
            DeployTargetPhase.Checking => "연결 확인 중",
            DeployTargetPhase.Comparing => "대상 파일 비교 중",
            DeployTargetPhase.Copying when p.FilesToCopy > 0 =>
                $"복사 {p.FilesDone:N0}/{p.FilesToCopy:N0} · {DeploymentViewModel.FormatBytes(p.BytesDone)}/{DeploymentViewModel.FormatBytes(p.BytesToCopy)}",
            _ => p.Message
        };
        Progress = p.BytesToCopy > 0 ? Math.Clamp(100.0 * p.BytesDone / p.BytesToCopy, 0, 100) : p.Phase == DeployTargetPhase.Finished ? 100 : 0;
    }

    internal void ApplyResult(DeployRunTargetRecord result)
    {
        Result = result;
        ShowProgress = false;
        InfoIsProblem = result.Outcome != DeployRunTargetOutcome.Succeeded;
        InfoText = result.Outcome switch
        {
            DeployRunTargetOutcome.Succeeded => $"성공 · 복사 {result.Copied:N0} · 같음 {result.Skipped:N0}",
            DeployRunTargetOutcome.PartiallyFailed => $"일부 실패 · 복사 {result.Copied:N0} · 실패 {result.Failed:N0}",
            _ => DeploymentViewModel.OutcomeText(result.Outcome) + (string.IsNullOrEmpty(result.Message) ? "" : ": " + result.Message)
        };
        Changed(nameof(Result));
    }
}

public sealed record DeployDetailRow(string Path, string StatusText, string SizeText, string Note);
