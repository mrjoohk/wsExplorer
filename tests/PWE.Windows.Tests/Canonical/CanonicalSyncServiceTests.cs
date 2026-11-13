using System.IO;
using PWE.Core.Domain;
using PWE.Windows.FileSystem.Canonical;
using PWE.Windows.Shell.Launch;

namespace PWE.Windows.Tests.Canonical;

/// <summary>Fixture: workspace/ai_skills (catalog, one skill, starter template) and workspace/proj.</summary>
public sealed class CanonicalSyncServiceTests : IDisposable
{
    private readonly string workspace = Path.Combine(Path.GetTempPath(), "pwe-canonical-" + Guid.NewGuid().ToString("N"));
    private string Library => Path.Combine(workspace, "ai_skills");
    private string Project => Path.Combine(workspace, "proj");
    private readonly CanonicalSyncService service = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public CanonicalSyncServiceTests()
    {
        Write(Library, "skills/pipelines.json", """
            {"schema_version":3,"canonical_root":"skills",
             "categories":{"general":["alpha","beta"],"other":["gamma"]},
             "skill_install_excludes":{"alpha":["runtime"]},
             "skill_aliases":{"old-alpha":{"skill":"alpha"}}}
            """);
        Write(Library, "skills/general/alpha/SKILL.md", "alpha v2\n");
        Write(Library, "skills/general/alpha/references/ref.md", "ref\n");
        Write(Library, "skills/general/alpha/runtime/tool.py", "excluded\n");
        Write(Library, "skills/general/beta/SKILL.md", "beta\n");
        Write(Library, "templates/project/AGENTS.md", "agents canonical\n");
        Write(Library, "templates/project/GLOBAL_RULES.md", "rules v2\n");
        Write(Library, "templates/project/README.md", "starter readme\n");
        Write(Library, "templates/project/tools/graph_checks.py", "checks v2\n");

        Write(Project, "AGENTS.md", "project-specific agents\n");
        Write(Project, "GLOBAL_RULES.md", "rules v1\r\n");
        Write(Project, "README.md", "my project\n");
        Write(Project, ".claude/skills/alpha/SKILL.md", "alpha v1\n");
        Write(Project, ".claude/skills/alpha/local-notes.md", "mine\n");
        Write(Project, ".agents/skills/alpha/SKILL.md", "alpha v2\r\n");
        Write(Project, ".agents/skills/alpha/references/ref.md", "ref\n");
        Directory.CreateDirectory(Path.Combine(Project, ".claude/skills/beta")); // empty placeholder
        Write(Project, ".claude/skills/old-alpha/SKILL.md", "old\n");
        Write(Project, ".claude/skills/my-own/SKILL.md", "project only skill\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(workspace, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void Write(string root, string rel, string text)
    {
        var path = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private string Read(string rel) => File.ReadAllText(Path.Combine(Project, rel.Replace('/', Path.DirectorySeparatorChar)));
    private CanonicalComparison Compare() { var r = service.Compare(Project, Library, Ct); Assert.True(r.IsSuccess, r.Error?.UserMessage); return r.Value!; }
    private static CanonicalFileEntry File_(CanonicalComparison c, string projectRelative) =>
        c.Groups.SelectMany(g => g.Files).Single(f => f.ProjectRelativePath == projectRelative);

    [Fact]
    public void LocatesNearestAncestorLibrary()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(CanonicalLibraryLocator.EnvironmentVariable)))
            Assert.Skip("AI_SKILLS_HOME is set; ancestor discovery is bypassed by design.");
        var r = CanonicalLibraryLocator.Locate(Project);
        Assert.True(r.IsSuccess);
        Assert.Equal(Path.GetFullPath(Library), r.Value!.Root);
        Assert.Equal(["alpha", "beta"], r.Value.Skills.Keys.Order());  // gamma has no SKILL.md
        Assert.Equal("alpha", r.Value.Aliases["old-alpha"]);
    }

    [Fact]
    public void ComparesTemplateAndExistingSkillCopies()
    {
        var c = Compare();
        Assert.True(c.DeploymentAllowed);
        Assert.Equal(CanonicalFileStatus.Changed, File_(c, "GLOBAL_RULES.md").Status);
        Assert.Equal(CanonicalFileStatus.MissingInProject, File_(c, "tools/graph_checks.py").Status);
        Assert.Equal(CanonicalDeployPolicy.CreateOnly, File_(c, "AGENTS.md").Policy);
        Assert.False(File_(c, "AGENTS.md").CanDeploy); // differs: merge by hand
        Assert.False(File_(c, "README.md").CanDeploy); // reference only

        var claude = c.Groups.Single(g => g.Id == ".claude/skills/alpha");
        Assert.Equal(CanonicalFileStatus.Changed, claude.Files.Single(f => f.RelativePath == "SKILL.md").Status);
        Assert.Equal(CanonicalFileStatus.MissingInProject, claude.Files.Single(f => f.RelativePath == "references/ref.md").Status);
        Assert.Equal(CanonicalFileStatus.ProjectOnly, claude.Files.Single(f => f.RelativePath == "local-notes.md").Status);
        Assert.DoesNotContain(claude.Files, f => f.RelativePath.StartsWith("runtime/"));

        var agents = c.Groups.Single(g => g.Id == ".agents/skills/alpha");
        Assert.All(agents.Files, f => Assert.Equal(CanonicalFileStatus.Same, f.Status)); // CRLF-only difference

        Assert.False(c.Groups.Single(g => g.Id == ".claude/skills/beta").Comparable);       // empty placeholder
        Assert.False(c.Groups.Single(g => g.Id == ".claude/skills/old-alpha").Comparable);  // alias
        Assert.False(c.Groups.Single(g => g.Id == ".claude/skills/my-own").Comparable);     // project only
        Assert.DoesNotContain(c.Groups, g => g.Id == ".claude/skills/gamma");
    }

    [Fact]
    public void DeployOverwritesCreatesAndNeverDeletes()
    {
        var c = Compare();
        var items = c.Groups.SelectMany(g => g.Files).Where(f => f.CanDeploy).ToArray();
        var result = service.Deploy(c, items, Ct);
        Assert.Equal(items.Length, result.Copied);
        Assert.Equal("rules v2\n", Read("GLOBAL_RULES.md"));
        Assert.Equal("checks v2\n", Read("tools/graph_checks.py"));
        Assert.Equal("alpha v2\n", Read(".claude/skills/alpha/SKILL.md"));
        Assert.Equal("ref\n", Read(".claude/skills/alpha/references/ref.md"));
        Assert.Equal("mine\n", Read(".claude/skills/alpha/local-notes.md"));
        Assert.Equal("project-specific agents\n", Read("AGENTS.md"));
        Assert.Equal("my project\n", Read("README.md"));
        Assert.Empty(Directory.GetFiles(Path.Combine(Project, ".claude/skills/beta")));
        Assert.Empty(Directory.GetFiles(Project, "*.pwe-*.tmp", SearchOption.AllDirectories));

        var again = Compare();
        Assert.DoesNotContain(again.Groups.SelectMany(g => g.Files), f => f.CanDeploy);
    }

    [Fact]
    public void DeployCreatesMissingCreateOnlyFile()
    {
        File.Delete(Path.Combine(Project, "AGENTS.md"));
        var c = Compare();
        var agents = File_(c, "AGENTS.md");
        Assert.True(agents.CanDeploy);
        Assert.Equal(1, service.Deploy(c, [agents], Ct).Copied);
        Assert.Equal("agents canonical\n", Read("AGENTS.md"));
    }

    [Fact]
    public void ProjectChangeAfterComparisonIsSkipped()
    {
        var c = Compare();
        Write(Project, "GLOBAL_RULES.md", "edited after compare\n");
        var r = service.Deploy(c, [File_(c, "GLOBAL_RULES.md")], Ct);
        Assert.Equal(CanonicalDeployItemStatus.SkippedStale, r.Items.Single().Status);
        Assert.Equal("edited after compare\n", Read("GLOBAL_RULES.md"));
    }

    [Fact]
    public void CanonicalChangeAfterComparisonIsSkipped()
    {
        var c = Compare();
        Write(Library, "templates/project/GLOBAL_RULES.md", "rules v3\n");
        var r = service.Deploy(c, [File_(c, "GLOBAL_RULES.md")], Ct);
        Assert.Equal(CanonicalDeployItemStatus.SkippedStale, r.Items.Single().Status);
        Assert.Equal("rules v1\r\n", Read("GLOBAL_RULES.md"));
    }

    [Fact]
    public void FileCreatedAfterComparisonIsNotOverwritten()
    {
        var c = Compare();
        Write(Project, "tools/graph_checks.py", "local tool\n");
        var r = service.Deploy(c, [File_(c, "tools/graph_checks.py")], Ct);
        Assert.Equal(CanonicalDeployItemStatus.SkippedStale, r.Items.Single().Status);
        Assert.Equal("local tool\n", Read("tools/graph_checks.py"));
    }

    [Fact]
    public void ForgedEntriesAreRejected()
    {
        var c = Compare();
        var real = File_(c, "GLOBAL_RULES.md");
        var outside = real with { ProjectPath = Path.Combine(workspace, "outside.md") };
        var reference = File_(c, "README.md") with { Policy = CanonicalDeployPolicy.Overwrite };
        var r = service.Deploy(c, [outside, reference], Ct);
        Assert.All(r.Items, x => Assert.Equal(CanonicalDeployItemStatus.Failed, x.Status));
        Assert.False(File.Exists(Path.Combine(workspace, "outside.md")));
        Assert.Equal("my project\n", Read("README.md"));
    }

    [Fact]
    public void RemovedSkillCopyIsNotRecreated()
    {
        var c = Compare();
        var item = c.Groups.Single(g => g.Id == ".claude/skills/alpha").Files.Single(f => f.RelativePath == "SKILL.md");
        Directory.Delete(Path.Combine(Project, ".claude/skills/alpha"), true);
        var r = service.Deploy(c, [item], Ct);
        Assert.Equal(CanonicalDeployItemStatus.SkippedStale, r.Items.Single().Status);
        Assert.False(Directory.Exists(Path.Combine(Project, ".claude/skills/alpha")));
    }

    [Fact]
    public void LibraryItselfIsCompareOnly()
    {
        var r = service.Compare(Library, Library, Ct);
        Assert.True(r.IsSuccess);
        Assert.False(r.Value!.DeploymentAllowed);
    }

    [Fact]
    public void JunctionedSkillCopyIsNotCompared()
    {
        var link = Path.Combine(Project, ".agents", "skills", "beta");
        // A junction is what setup_shared_skills.py creates without Developer Mode.
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "/c", "mklink", "/J", link, Path.Combine(Library, "skills", "general", "beta") }) start.ArgumentList.Add(a);
        using (var p = System.Diagnostics.Process.Start(start)!) { p.WaitForExit(); Assert.Equal(0, p.ExitCode); }
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
        var c = Compare();
        var group = c.Groups.Single(g => g.Id == ".agents/skills/beta");
        Assert.False(group.Comparable);
        Assert.Equal(CanonicalExclusion.Link, group.Exclusion);
        Assert.Empty(group.Files);
        Directory.Delete(link); // Remove the junction only, never its canonical target.
        Assert.True(File.Exists(Path.Combine(Library, "skills", "general", "beta", "SKILL.md")));
    }

    private CanonicalGroup Group(CanonicalComparison c, string id) => c.Groups.Single(g => g.Id == id);
    private string Drafts => Path.Combine(Library, "drafts");

    [Fact]
    public void ProjectOnlySkillIsStagedToDraftsWithWarnings()
    {
        Write(Project, ".claude/skills/my-own/references/notes.md",
            "[ok](../SKILL.md) [web](https://example.com) [out](../../../../outside.md) [gone](missing.md)\nsee " + Project + "\n");
        Write(Project, ".claude/skills/my-own/__pycache__/x.pyc", "cache");
        var c = Compare();
        var group = Group(c, ".claude/skills/my-own");
        Assert.True(group.ProjectOnly);

        var preview = service.StageDraft(c, group, dryRun: true);
        Assert.True(preview.IsSuccess, preview.Error?.UserMessage);
        Assert.False(Directory.Exists(Drafts)); // dry run writes nothing
        Assert.Equal(3, preview.Value!.Warnings.Count); // outside link, missing link, project path

        var staged = service.StageDraft(c, group);
        Assert.True(staged.IsSuccess, staged.Error?.UserMessage);
        var draft = Path.Combine(Drafts, "my-own");
        Assert.Equal(draft, staged.Value!.DraftDirectory);
        Assert.Equal("project only skill\n", File.ReadAllText(Path.Combine(draft, "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(draft, "references", "notes.md")));
        Assert.False(Directory.Exists(Path.Combine(draft, "__pycache__")));
        Assert.Contains("pipelines.json에 등록되지 않았고", File.ReadAllText(Path.Combine(draft, CanonicalSyncService.DraftSourceFile)));
        Assert.Single(Directory.GetDirectories(Drafts)); // no leftover temporary folder
        Assert.True(File.Exists(Path.Combine(Project, ".claude/skills/my-own/SKILL.md"))); // project untouched
        Assert.DoesNotContain("my-own", File.ReadAllText(Path.Combine(Library, "skills", "pipelines.json")));
    }

    [Fact]
    public void ExistingDraftIsNeverOverwritten()
    {
        Write(Library, "drafts/MY-OWN/SKILL.md", "earlier draft\n");
        var c = Compare();
        var r = service.StageDraft(c, Group(c, ".claude/skills/my-own"));
        Assert.False(r.IsSuccess);
        Assert.Equal("earlier draft\n", File.ReadAllText(Path.Combine(Drafts, "MY-OWN", "SKILL.md")));
        Assert.Single(Directory.GetDirectories(Drafts));
    }

    [Fact]
    public void OnlyValidProjectOnlySkillsCanBeStaged()
    {
        Write(Project, ".claude/skills/My_Skill/SKILL.md", "bad name\n");
        var c = Compare();
        Assert.False(service.StageDraft(c, Group(c, ".claude/skills/alpha")).IsSuccess);      // canonical copy
        Assert.False(service.StageDraft(c, Group(c, ".claude/skills/old-alpha")).IsSuccess);  // alias
        Assert.False(service.StageDraft(c, Group(c, ".claude/skills/beta")).IsSuccess);       // empty placeholder
        var bad = service.StageDraft(c, Group(c, ".claude/skills/My_Skill"));
        Assert.False(bad.IsSuccess);
        Assert.Equal(ErrorCode.InvalidPath, bad.Error!.Code);
        Assert.False(Directory.Exists(Drafts));
    }

    private string HomeSkills => Path.Combine(workspace, "home", ".claude", "skills");
    private string HomeId(string name) => HomeSkills.Replace('\\', '/') + "/" + name;
    private CanonicalComparison CompareWithHome()
    {
        var r = service.Compare(Project, Library, Ct, [HomeSkills]);
        Assert.True(r.IsSuccess, r.Error?.UserMessage);
        return r.Value!;
    }

    [Fact]
    public void ExtraSkillFolderIsComparedAndWritesStayInsideIt()
    {
        Write(HomeSkills, "alpha/SKILL.md", "alpha v1\n");
        Write(HomeSkills, "personal/SKILL.md", "personal skill\n");
        var c = CompareWithHome();
        var alpha = Group(c, HomeId("alpha"));
        Assert.True(alpha.Comparable);
        Assert.Equal(HomeSkills, alpha.WriteRoot);
        Assert.Contains(".claude/skills", alpha.Title);
        Assert.True(Group(c, HomeId("personal")).ProjectOnly);
        Assert.Null(Group(c, ".claude/skills/alpha").WriteRoot);

        var skill = alpha.Files.Single(f => f.RelativePath == "SKILL.md");
        var forged = skill with { ProjectPath = Path.Combine(Project, "GLOBAL_RULES.md") };
        var r = service.Deploy(c, [forged, skill], Ct);
        Assert.Equal(CanonicalDeployItemStatus.Failed, r.Items[0].Status);   // outside the extra folder
        Assert.Equal(CanonicalDeployItemStatus.Copied, r.Items[1].Status);
        Assert.Equal("alpha v2\n", File.ReadAllText(Path.Combine(HomeSkills, "alpha", "SKILL.md")));
        Assert.Equal("rules v1\r\n", Read("GLOBAL_RULES.md"));
        Assert.False(File.Exists(Path.Combine(HomeSkills, "alpha", "references", "ref.md"))); // only the selected file
    }

    [Fact]
    public void ExclusionReasonsAreRecordedAndDotFoldersSkipped()
    {
        Write(HomeSkills, ".trash/old/SKILL.md", "trashed\n");
        Write(HomeSkills, "synced/state.json", "{}\n");
        Write(Project, ".claude/skills/.git/HEAD", "ref\n");
        var c = CompareWithHome();
        Assert.DoesNotContain(c.Groups, g => g.Id.Contains("/.trash") || g.Id.Contains("/.git"));
        Assert.Equal(CanonicalExclusion.NoSkillFile, Group(c, HomeId("synced")).Exclusion);
        Assert.False(Group(c, HomeId("synced")).ProjectOnly);
        Assert.Equal(CanonicalExclusion.NoSkillFile, Group(c, ".claude/skills/beta").Exclusion);   // catalog skill, empty folder
        Assert.Equal(CanonicalExclusion.Alias, Group(c, ".claude/skills/old-alpha").Exclusion);
        Assert.Equal(CanonicalExclusion.NotInCatalog, Group(c, ".claude/skills/my-own").Exclusion);
        Assert.Equal(CanonicalExclusion.None, Group(c, ".claude/skills/alpha").Exclusion);
    }

    [Fact]
    public void ExtraFolderSkillIsStagedToDraftsWithItsFolderRecorded()
    {
        Write(HomeSkills, "personal/SKILL.md", "personal skill\nlog: " + Path.Combine(HomeSkills, "personal", "log.csv") + "\n");
        var c = CompareWithHome();
        var staged = service.StageDraft(c, Group(c, HomeId("personal")));
        Assert.True(staged.IsSuccess, staged.Error?.UserMessage);
        Assert.Single(staged.Value!.Warnings); // absolute path of this PC
        var source = File.ReadAllText(Path.Combine(Drafts, "personal", CanonicalSyncService.DraftSourceFile));
        Assert.Contains("추가 스킬 폴더: `" + HomeSkills + "`", source);
        Assert.True(File.Exists(Path.Combine(HomeSkills, "personal", "SKILL.md")));
    }

    [Fact]
    public void UnusableExtraFoldersAreReportedNotCompared()
    {
        var missing = Path.Combine(workspace, "nowhere");
        var r = service.Compare(Project, Library, Ct,
            [missing, Path.Combine(Library, "skills"), Path.Combine(Project, ".claude", "skills") + "\\", "relative\\skills"]);
        Assert.True(r.IsSuccess);
        var c = r.Value!;
        Assert.Contains(c.Notices, n => n.Contains(missing));
        Assert.Contains(c.Notices, n => n.Contains("정본과 겹쳐"));
        Assert.Contains(c.Notices, n => n.Contains("이미 기본으로 비교"));
        Assert.Contains(c.Notices, n => n.Contains("절대 경로"));
        Assert.All(c.Groups, g => Assert.Null(g.WriteRoot));
    }

    [Fact]
    public void SettingsStoreKeepsLibraryAndFoldersPerProject()
    {
        var store = new CanonicalSyncSettingsStore(Path.Combine(workspace, "data"));
        Assert.Equal((CanonicalSyncSettings.Empty, (string?)null), store.Load());
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        Assert.Null(store.SaveLibraryRoot(Library + "\\"));
        Assert.Null(store.SaveExtraSkillFolders(a, [HomeSkills, HomeSkills.ToUpperInvariant() + "\\", "relative", ""]));
        Assert.Null(store.SaveExtraSkillFolders(b, [Project]));
        var (saved, problem) = store.Load();
        Assert.Null(problem);
        Assert.Equal(Library, saved.LibraryRoot);
        Assert.Equal([HomeSkills], saved.FoldersFor(a));
        Assert.Equal([Project], saved.FoldersFor(b));

        Assert.Null(store.SaveExtraSkillFolders(a, []));
        Assert.Null(store.SaveLibraryRoot(null));
        (saved, _) = store.Load();
        Assert.Empty(saved.FoldersFor(a));
        Assert.Equal([Project], saved.FoldersFor(b));
        Assert.Null(saved.LibraryRoot);
        Assert.Empty(Directory.GetFiles(Path.Combine(workspace, "data"), "*.tmp"));

        File.WriteAllText(store.FilePath, "{ not json");
        (saved, problem) = store.Load();
        Assert.NotNull(problem);
        Assert.Empty(saved.FoldersFor(b));
        File.WriteAllText(store.FilePath, """{"schemaVersion":2}""");
        Assert.NotNull(store.Load().Problem);
    }

    [Fact]
    public void MeldArgumentsPutCanonicalLeftAndRequireBothSides()
    {
        var left = Path.Combine(Library, "templates", "project", "GLOBAL_RULES.md");
        var right = Path.Combine(Project, "GLOBAL_RULES.md");
        var ok = MeldLauncher.BuildArguments(left, right, "정본", "프로젝트");
        Assert.True(ok.IsSuccess);
        Assert.Equal(["--label", "정본", "--label", "프로젝트", left, right], ok.Value!);
        Assert.False(MeldLauncher.BuildArguments(left, Path.Combine(Project, "missing.md"), "a", "b").IsSuccess);
        Assert.False(MeldLauncher.BuildArguments(left, Project, "a", "b").IsSuccess); // file vs directory
        Assert.False(MeldLauncher.FromPath(null).Compare(left, right).IsSuccess);
    }
}
