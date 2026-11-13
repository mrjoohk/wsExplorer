using System.Collections.ObjectModel;
using System.Windows.Input;
using PWE.Core.Domain;
using PWE.Windows.FileSystem.Canonical;
using PWE.Windows.Shell.Launch;

namespace PWE.App.ViewModels;

/// <summary>Compare a project with ai_skills and deploy selected canonical files (overwrite, no backup).</summary>
public sealed class CanonicalSyncViewModel : ObservableObject
{
    private readonly CanonicalSyncService service;
    private readonly MeldLauncher meld;
    private readonly Func<string, string, IEnumerable<string>, string, bool> confirm;
    private readonly Action<string, string, IEnumerable<string>> report;
    private CanonicalComparison? comparison;
    private List<CanonicalGroupRow> allGroups = [];
    private CanonicalGroupRow? selectedGroup;
    private CanonicalFileRow? selectedFile;
    private bool showOnlyDifferences = true, isBusy;
    private string summary = "", status = "", libraryText = "정본 확인 중…";
    private string[] notices = [];
    private readonly Guid projectId;
    private readonly CanonicalSyncSettingsStore? settings;
    private readonly Func<string, string?, string?> pickFolder;
    private string? libraryOverride, settingsProblem;

    /// <param name="settings">Where the chosen ai_skills root and extra skill folders are kept; null keeps them for this window only.</param>
    /// <param name="pickFolder">Shows a folder picker (title, initial folder) and returns the chosen folder or null.</param>
    public CanonicalSyncViewModel(string projectName, string projectRoot, Guid projectId, CanonicalSyncService service, MeldLauncher meld,
        Func<string, string, IEnumerable<string>, string, bool> confirm, Action<string, string, IEnumerable<string>> report,
        CanonicalSyncSettingsStore? settings, Func<string, string?, string?> pickFolder)
    {
        ProjectName = projectName; ProjectRoot = projectRoot; this.projectId = projectId;
        this.service = service; this.meld = meld; this.confirm = confirm; this.report = report;
        this.settings = settings; this.pickFolder = pickFolder;
        if (settings is not null)
        {
            var (saved, problem) = settings.Load();
            libraryOverride = saved.LibraryRoot; settingsProblem = problem;
            foreach (var folder in saved.FoldersFor(projectId)) SkillFolders.Add(folder);
        }
        ChooseLibraryCommand = new RelayCommand(async _ => { try { await ChooseLibraryAsync(); } catch (Exception e) { Status = e.Message; } }, _ => IsIdle);
        ResetLibraryCommand = new RelayCommand(async _ => { try { await SetLibraryAsync(null); } catch (Exception e) { Status = e.Message; } }, _ => IsIdle && libraryOverride is not null);
        AddSkillFolderCommand = new RelayCommand(async _ => { try { await AddSkillFolderAsync(); } catch (Exception e) { Status = e.Message; } }, _ => IsIdle);
        RemoveSkillFolderCommand = new RelayCommand(async p => { try { await RemoveSkillFolderAsync(p as string); } catch (Exception e) { Status = e.Message; } }, p => IsIdle && p is string);
        RefreshCommand = MainViewModel.Cmd(RefreshAsync);
        MeldGroupCommand = new RelayCommand(_ => OpenMeld(SelectedGroup?.CanonicalDirectory, SelectedGroup?.ProjectDirectory),
            _ => meld.IsAvailable && SelectedGroup is { Comparable: true, Group.Kind: CanonicalGroupKind.Skill, CanonicalDirectory: not null });
        MeldFileCommand = new RelayCommand(_ => OpenMeld(SelectedFile?.Entry.CanonicalPath, SelectedFile?.Entry.ProjectPath),
            _ => meld.IsAvailable && SelectedFile is { Entry.Status: CanonicalFileStatus.Changed or CanonicalFileStatus.Same });
        DeployCommand = MainViewModel.Cmd(DeployAsync);
        StageDraftCommand = new RelayCommand(async _ => { try { await StageDraftAsync(); } catch (Exception e) { Status = e.Message; } },
            _ => IsIdle && SelectedGroup is { Group.ProjectOnly: true });
        SelectGroupCommand = new RelayCommand(_ => { if (SelectedGroup is { } g) foreach (var f in g.Files.Where(f => f.CanDeploy)) f.IsChecked = true; }, _ => SelectedGroup is not null);
        ClearGroupCommand = new RelayCommand(_ => { if (SelectedGroup is { } g) foreach (var f in g.Files) f.IsChecked = false; }, _ => SelectedGroup is not null);
    }

    public string ProjectName { get; }
    public string ProjectRoot { get; }
    public string MeldText => meld.IsAvailable ? "Meld: " + meld.ExecutablePath : "Meld 없음 — 비교 창 대신 상태 표만 사용합니다";
    public string LibraryText { get => libraryText; private set { libraryText = value; Changed(); } }
    public string Summary { get => summary; private set { summary = value; Changed(); } }
    public string Status { get => status; private set { status = value; Changed(); } }
    public string[] Notices { get => notices; private set { notices = value; Changed(); Changed(nameof(HasNotices)); } }
    public bool HasNotices => Notices.Length > 0;
    public bool IsBusy { get => isBusy; private set { isBusy = value; Changed(); Changed(nameof(IsIdle)); } }
    public bool IsIdle => !IsBusy;
    public ObservableCollection<CanonicalGroupRow> Groups { get; } = [];
    public CanonicalGroupRow? SelectedGroup { get => selectedGroup; set { selectedGroup = value; Changed(); Changed(nameof(VisibleFiles)); SelectedFile = null; CommandManager.InvalidateRequerySuggested(); } }
    public IReadOnlyList<CanonicalFileRow> VisibleFiles => SelectedGroup?.Files.Where(f => !ShowOnlyDifferences || f.Entry.Status != CanonicalFileStatus.Same).ToArray() ?? [];
    public CanonicalFileRow? SelectedFile { get => selectedFile; set { selectedFile = value; Changed(); CommandManager.InvalidateRequerySuggested(); } }
    public bool ShowOnlyDifferences { get => showOnlyDifferences; set { showOnlyDifferences = value; Changed(); ApplyFilter(); Changed(nameof(VisibleFiles)); } }
    public int CheckedCount => allGroups.SelectMany(g => g.Files).Count(f => f.IsChecked);
    public ICommand RefreshCommand { get; }
    public ICommand MeldGroupCommand { get; }
    public ICommand MeldFileCommand { get; }
    public ICommand DeployCommand { get; }
    public ICommand StageDraftCommand { get; }
    public ICommand SelectGroupCommand { get; }
    public ICommand ClearGroupCommand { get; }
    public ICommand ChooseLibraryCommand { get; }
    public ICommand ResetLibraryCommand { get; }
    public ICommand AddSkillFolderCommand { get; }
    public ICommand RemoveSkillFolderCommand { get; }
    /// <summary>The ai_skills root chosen in this window; null means AI_SKILLS_HOME or the ancestor search.</summary>
    public string? LibraryOverride => libraryOverride;
    /// <summary>Extra folders whose child skill folders are compared for this project.</summary>
    public ObservableCollection<string> SkillFolders { get; } = [];
    public bool HasSkillFolders => SkillFolders.Count > 0;
    public string LibrarySourceText => libraryOverride is not null ? "직접 지정"
        : !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(CanonicalLibraryLocator.EnvironmentVariable)) ? CanonicalLibraryLocator.EnvironmentVariable
        : "상위 폴더 자동 탐색";

    private async Task ChooseLibraryAsync()
    {
        var picked = pickFolder("ai_skills 정본 폴더 선택", libraryOverride ?? comparison?.Library.Root);
        if (picked is null) return;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picked));
        // Choosing ai_skills/skills by mistake is accepted as its parent library.
        if (!File.Exists(Path.Combine(root, "skills", "pipelines.json")) && File.Exists(Path.Combine(root, "pipelines.json"))
            && Path.GetDirectoryName(root) is { } parent && File.Exists(Path.Combine(parent, "skills", "pipelines.json")))
            root = parent;
        var check = await Task.Run(() => CanonicalLibraryLocator.Load(root));
        if (!check.IsSuccess)
        {
            report("정본 폴더 지정", "ai_skills 정본 폴더가 아닙니다.", [check.Error!.UserMessage, "", "skills/pipelines.json이 있는 ai_skills 폴더를 고르세요."]);
            return;
        }
        await SetLibraryAsync(root);
    }

    private async Task SetLibraryAsync(string? root)
    {
        if (settings?.SaveLibraryRoot(root) is { } error) { report("정본 폴더 지정", error, []); return; }
        libraryOverride = root;
        Changed(nameof(LibraryOverride)); Changed(nameof(LibrarySourceText));
        CommandManager.InvalidateRequerySuggested();
        await RefreshAsync();
    }

    private async Task AddSkillFolderAsync()
    {
        var picked = pickFolder("비교할 스킬 폴더 선택 (스킬 폴더들이 들어 있는 상위 폴더)", SkillFolders.LastOrDefault() ?? ProjectRoot);
        if (picked is null) return;
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picked));
        if (SkillFolders.Contains(folder, StringComparer.OrdinalIgnoreCase)) { Status = "이미 추가한 폴더입니다."; return; }
        if (SkillFolders.Count >= CanonicalSyncSettingsStore.FolderLimitPerProject)
        { Status = $"추가 스킬 폴더는 프로젝트마다 {CanonicalSyncSettingsStore.FolderLimitPerProject}개까지입니다."; return; }
        if (File.Exists(Path.Combine(folder, "SKILL.md")) && Path.GetDirectoryName(folder) is { } parent
            && confirm("스킬 폴더 추가", "고른 폴더가 스킬 하나입니다. 그 상위 폴더를 추가할까요? 취소하면 고른 폴더를 그대로 추가합니다.",
                ["고른 폴더: " + folder, "상위 폴더: " + parent], "상위 폴더 추가"))
            folder = parent;
        await SaveSkillFoldersAsync(SkillFolders.Append(folder).ToArray());
    }

    private async Task RemoveSkillFolderAsync(string? folder)
    {
        if (folder is null) return;
        await SaveSkillFoldersAsync(SkillFolders.Where(f => !f.Equals(folder, StringComparison.OrdinalIgnoreCase)).ToArray());
    }

    private async Task SaveSkillFoldersAsync(string[] folders)
    {
        folders = CanonicalSyncSettingsStore.Normalize(folders);
        if (settings?.SaveExtraSkillFolders(projectId, folders) is { } error) { report("추가 스킬 폴더", error, []); return; }
        SkillFolders.Clear();
        foreach (var f in folders) SkillFolders.Add(f);
        Changed(nameof(HasSkillFolders));
        await RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        if (IsBusy) return;
        IsBusy = true; Status = "정본과 비교하는 중…";
        try
        {
            var previous = SelectedGroup?.Group.Id;
            Result<CanonicalComparison> result;
            var library = libraryOverride; var folders = SkillFolders.ToArray();
            try { result = await Task.Run(() => service.Compare(ProjectRoot, library, default, folders)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { result = Result<CanonicalComparison>.Failure(new(ErrorCode.AccessDenied, "비교 중 파일을 읽지 못했습니다: " + e.Message)); }
            var settingsNotices = settingsProblem is null ? Array.Empty<string>() : [settingsProblem];
            if (!result.IsSuccess)
            {
                comparison = null; allGroups = []; Groups.Clear(); Notices = settingsNotices;
                LibraryText = $"정본 없음 ({LibrarySourceText})" + (library is null ? "" : ": " + library);
                Summary = ""; Status = result.Error!.UserMessage;
                Changed(nameof(CheckedCount)); Changed(nameof(VisibleFiles));
                return;
            }
            comparison = result.Value!;
            LibraryText = $"정본 ({LibrarySourceText}): " + comparison.Library.Root;
            Notices = settingsNotices.Concat(comparison.Notices).Distinct().ToArray();
            allGroups = comparison.Groups.Select(g => new CanonicalGroupRow(g, comparison.DeploymentAllowed)).ToList();
            foreach (var file in allGroups.SelectMany(g => g.Files)) file.PropertyChanged += (_, _) => Changed(nameof(CheckedCount));
            Changed(nameof(CheckedCount));
            ApplyFilter();
            SelectedGroup = Groups.FirstOrDefault(g => g.Group.Id == previous) ?? Groups.FirstOrDefault();
            UpdateSummary();
            Status = $"{comparison.ObservedAtUtc.ToLocalTime():HH:mm:ss} 비교 완료";
        }
        finally { IsBusy = false; }
    }

    private void ApplyFilter()
    {
        var selected = SelectedGroup;
        Groups.Clear();
        // Links and folders without SKILL.md need no action, so the difference filter hides them.
        foreach (var g in allGroups.Where(g => !ShowOnlyDifferences || g.HasDifferences || g.NeedsAttention))
            Groups.Add(g);
        SelectedGroup = selected is not null && Groups.Contains(selected) ? selected : Groups.FirstOrDefault();
    }

    private void UpdateSummary()
    {
        var skills = allGroups.Where(g => g.Group.Kind == CanonicalGroupKind.Skill).ToArray();
        var template = allGroups.FirstOrDefault(g => g.Group.Kind == CanonicalGroupKind.Template);
        var skillText = skills.Length == 0 ? "스킬 사본 없음"
            : $"스킬 사본 {skills.Count(g => g.Comparable)}개 (동일 {skills.Count(g => g.Comparable && !g.HasDifferences)} · 차이 {skills.Count(g => g.HasDifferences)}) · 프로젝트 전용·이전 이름 {skills.Count(g => g.NeedsAttention)}";
        var templateText = template is null ? "" : $"템플릿 차이 {template.Files.Count(f => f.Entry.Status != CanonicalFileStatus.Same)}개 · ";
        int links = skills.Count(g => g.Group.Exclusion == CanonicalExclusion.Link);
        int empty = skills.Count(g => g.Group.Exclusion == CanonicalExclusion.NoSkillFile);
        var quietText = links + empty == 0 ? "" : $" · 공용 링크 {links} · SKILL.md 없음 {empty}";
        Summary = templateText + skillText + quietText;
    }

    private void OpenMeld(string? left, string? right)
    {
        if (left is null || right is null) return;
        var result = meld.Compare(left, right);
        Status = result.IsSuccess ? "Meld를 열었습니다. Meld에서 저장하면 그 파일이 바로 바뀝니다(정본 포함)." : result.Error!.UserMessage;
    }

    private async Task StageDraftAsync()
    {
        if (comparison is null || IsBusy || SelectedGroup is not { Group.ProjectOnly: true } row) return;
        var snapshot = comparison; var group = row.Group;
        var preview = await Task.Run(() => service.StageDraft(snapshot, group, dryRun: true));
        if (!preview.IsSuccess) { report("drafts로 보내기", preview.Error!.UserMessage, []); Status = preview.Error.UserMessage; return; }
        var plan = preview.Value!;
        var details = new List<string> { "원본: " + group.ProjectDirectory, "대상: " + plan.DraftDirectory, "" };
        details.AddRange(plan.Warnings.Count == 0 ? ["자동 검사 경고: 없음"] : plan.Warnings.Select(w => "[경고] " + w));
        if (!confirm("drafts로 보내기",
                $"프로젝트 전용 스킬을 ai_skills/drafts에 검토용으로 복사합니다(파일 {plan.FileCount}개, {plan.TotalBytes:N0}바이트).\n" +
                "pipelines.json 등록·설치는 하지 않으며 프로젝트 파일은 바꾸지 않습니다.", details, "보내기"))
            return;
        IsBusy = true; Status = "drafts로 복사하는 중…";
        Result<DraftStageResult> result;
        try { result = await Task.Run(() => service.StageDraft(snapshot, group)); }
        finally { IsBusy = false; }
        if (!result.IsSuccess) { report("drafts로 보내기", result.Error!.UserMessage, []); Status = result.Error.UserMessage; return; }
        Status = $"drafts로 보냈습니다: {result.Value!.DraftDirectory}";
        report("drafts로 보내기", $"복사 완료: 파일 {result.Value.FileCount}개", ["위치: " + result.Value.DraftDirectory,
            "출처·승격 전 확인 목록: " + CanonicalSyncService.DraftSourceFile, "", "정본 승격은 ai_skills에서 검토 후 직접 진행합니다."]);
    }

    private async Task DeployAsync()
    {
        if (comparison is null || IsBusy) return;
        var items = allGroups.SelectMany(g => g.Files).Where(f => f.IsChecked && f.CanDeploy).Select(f => f.Entry).ToArray();
        if (items.Length == 0) { Status = "배포할 파일을 선택하세요."; return; }
        int created = items.Count(x => x.Status == CanonicalFileStatus.MissingInProject);
        int replaced = items.Length - created;
        var details = items.Select(x => (x.Status == CanonicalFileStatus.MissingInProject ? "[새 파일] " : "[덮어쓰기] ") + x.ProjectRelativePath);
        if (!confirm("정본 배포",
                $"{ProjectName}에 정본 파일 {items.Length}개를 씁니다. 새 파일 {created}개, 덮어쓰기 {replaced}개입니다.\n" +
                "덮어쓴 파일은 백업하지 않습니다. 프로젝트 파일은 삭제하지 않습니다.", details, "배포"))
            return;
        IsBusy = true; Status = "배포하는 중…";
        CanonicalDeployResult result;
        try { var snapshot = comparison; result = await Task.Run(() => service.Deploy(snapshot, items)); }
        finally { IsBusy = false; }
        var lines = result.Items.Where(x => x.Status != CanonicalDeployItemStatus.Copied)
            .Select(x => (x.Status == CanonicalDeployItemStatus.SkippedStale ? "[건너뜀] " : "[실패] ") + x.ProjectRelativePath + " — " + x.Message);
        report("정본 배포 결과", $"복사 {result.Copied}개 · 건너뜀 {result.Stale}개 · 실패 {result.Failed}개", lines.DefaultIfEmpty("모든 파일을 복사했습니다."));
        await RefreshAsync();
        Status = $"배포: 복사 {result.Copied} · 건너뜀 {result.Stale} · 실패 {result.Failed}";
    }
}

public sealed class CanonicalGroupRow
{
    public CanonicalGroupRow(CanonicalGroup group, bool deploymentAllowed)
    {
        Group = group;
        Files = group.Files
            .OrderBy(f => f.Status == CanonicalFileStatus.Same).ThenBy(f => f.RelativePath, StringComparer.Ordinal)
            .Select(f => new CanonicalFileRow(f, deploymentAllowed && group.Comparable)).ToArray();
    }
    public CanonicalGroup Group { get; }
    public IReadOnlyList<CanonicalFileRow> Files { get; }
    public bool Comparable => Group.Comparable;
    public string Title => Group.Title;
    public string? CanonicalDirectory => Group.CanonicalDirectory;
    public string ProjectDirectory => Group.ProjectDirectory;
    public string? Note => Group.Note;
    public bool HasDifferences => Comparable && Group.Files.Any(f => f.Status != CanonicalFileStatus.Same);
    /// <summary>Excluded but actionable: an old (alias) name to rename, or a project-only skill to send to drafts.</summary>
    public bool NeedsAttention => Group.Exclusion is CanonicalExclusion.Alias or CanonicalExclusion.NotInCatalog;
    public string StateText
    {
        get
        {
            if (Group.ProjectOnly) return "프로젝트 전용";
            if (!Comparable) return Group.Exclusion switch
            {
                CanonicalExclusion.Link => "공용 링크",
                CanonicalExclusion.Alias => "이전 이름",
                CanonicalExclusion.NoSkillFile => "SKILL.md 없음",
                _ => "비교 제외"
            };
            int changed = Group.Files.Count(f => f.Status == CanonicalFileStatus.Changed);
            int missing = Group.Files.Count(f => f.Status == CanonicalFileStatus.MissingInProject);
            int extra = Group.Files.Count(f => f.Status == CanonicalFileStatus.ProjectOnly);
            if (changed + missing + extra == 0) return "동일";
            return string.Join(" · ", new[] { changed > 0 ? $"변경 {changed}" : null, missing > 0 ? $"없음 {missing}" : null, extra > 0 ? $"프로젝트만 {extra}" : null }.Where(x => x is not null));
        }
    }
}

public sealed class CanonicalFileRow(CanonicalFileEntry entry, bool deployable) : ObservableObject
{
    // Nothing is preselected: deployment overwrites without backup, so the user opts in per file or group.
    private bool isChecked;
    public CanonicalFileEntry Entry { get; } = entry;
    public bool CanDeploy { get; } = deployable && entry.CanDeploy;
    public bool IsChecked { get => isChecked; set { isChecked = value && CanDeploy; Changed(); } }
    public string Path => Entry.RelativePath;
    public string StatusText => Entry.Status switch
    {
        CanonicalFileStatus.Same => "동일",
        CanonicalFileStatus.Changed => Entry.ProjectSha256 == "" || Entry.CanonicalSha256 == "" ? "읽기 실패" : "변경됨",
        CanonicalFileStatus.MissingInProject => "프로젝트에 없음",
        _ => "프로젝트에만 있음"
    };
    public string PolicyText => Entry.Status == CanonicalFileStatus.ProjectOnly ? "유지 (삭제 안 함)" : Entry.Policy switch
    {
        CanonicalDeployPolicy.Overwrite => Entry.Status == CanonicalFileStatus.MissingInProject ? "새로 만들기" : "정본으로 덮어쓰기",
        CanonicalDeployPolicy.CreateOnly => Entry.Status == CanonicalFileStatus.MissingInProject ? "새로 만들기" : "Meld로 직접 병합",
        _ => "참고용"
    };
}
