using PWE.Core.Application.Deployment;
using PWE.Core.Domain;
using Xunit;

namespace PWE.Core.Tests.Deployment;

public sealed class DeploymentPlannerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static DeploySourceNode Dir(string path, bool link = false) => new(path, true, link, 0, T0);
    private static DeploySourceNode File(string path, long size = 10, double minutes = 0) => new(path, false, false, size, T0.AddMinutes(minutes));
    private static DeploySourceSnapshot Folder(string source, bool contentsOnly, params DeploySourceNode[] nodes) =>
        new(new(Guid.NewGuid(), source, DeployItemKind.Directory, contentsOnly), [Dir(""), .. nodes]);
    private static DeploySourceSnapshot SingleFile(string source, long size = 10) =>
        new(new(Guid.NewGuid(), source, DeployItemKind.File), [File("", size)]);
    private static DeployTargetEntry Target(string path, long size = 10, double seconds = 0, bool dir = false) => new(path, dir, size, T0.AddSeconds(seconds));

    private static DeployLayout Layout(string? filter, params DeploySourceSnapshot[] sources)
    {
        var result = DeploymentPlanner.Layout(sources, filter);
        Assert.True(result.IsSuccess, result.Error?.UserMessage);
        return result.Value!;
    }

    [Fact]
    public void FolderItemsKeepTheirNameUnlessContentsOnly()
    {
        var layout = Layout(null,
            Folder(@"D:\work\app", false, File("a.dll"), Dir("sub"), File(@"sub\b.json")),
            Folder(@"D:\work\cfg\", true, File("c.ini")),
            SingleFile(@"D:\work\readme.txt"));
        Assert.Equal(new[] { @"app\a.dll", @"app\sub\b.json", "c.ini", "readme.txt" }, layout.Files.Select(f => f.RelativePath).ToArray());
        Assert.Equal(@"D:\work\app\sub\b.json", layout.Files[1].SourcePath);
        Assert.Equal(@"D:\work\cfg\c.ini", layout.Files[2].SourcePath);
        Assert.Equal(new[] { "app", @"app\a.dll", @"app\sub", @"app\sub\b.json", "c.ini", "readme.txt" }, layout.PathsToQuery.ToArray());
    }

    [Fact]
    public void FileFilterAppliesFullyToFilesAndOnlyExclusionsToFolders()
    {
        var layout = Layout("*.dll;!*.pdb;!obj",
            Folder(@"D:\app", true, File("a.dll"), File("a.pdb"), File("notes.txt"), Dir("plugins"), File(@"plugins\p.dll"),
                Dir("obj"), File(@"obj\x.dll"), Dir("objects")));
        Assert.Equal(new[] { "a.dll", @"plugins\p.dll" }, layout.Files.Select(f => f.RelativePath).ToArray());
        // "!obj" is a substring term, so "objects" is excluded too; obj\x.dll is covered by its excluded folder.
        Assert.Equal(new[] { "a.pdb", "notes.txt", "obj", "objects" }, layout.Excluded.ToArray());
    }

    [Fact]
    public void ExplicitItemsAreNotFiltered()
    {
        var layout = Layout("!*.pdb;!obj", SingleFile(@"D:\app\debug.pdb"), Folder(@"D:\src\obj", false, File("keep.dll")));
        Assert.Equal(new[] { "debug.pdb", @"obj\keep.dll" }, layout.Files.Select(f => f.RelativePath).ToArray());
    }

    [Fact]
    public void LinksAreListedAndNotFollowed()
    {
        var link = new DeploySourceSnapshot(new(Guid.NewGuid(), @"D:\linked", DeployItemKind.Directory), [Dir("", link: true)]);
        var layout = Layout(null, Folder(@"D:\app", true, File("a.txt"), Dir("junction", link: true)), link);
        Assert.Equal(new[] { "a.txt" }, layout.Files.Select(f => f.RelativePath).ToArray());
        Assert.Equal(new[] { "junction", "linked" }, layout.SkippedLinks.ToArray());
    }

    [Fact]
    public void ReadErrorsAndChangedItemTypesBlockThePlan()
    {
        var failed = new DeploySourceSnapshot(new(Guid.NewGuid(), @"D:\gone", DeployItemKind.Directory), [], new(ErrorCode.NotFound, "missing"));
        var changed = new DeploySourceSnapshot(new(Guid.NewGuid(), @"D:\was-file", DeployItemKind.File), [Dir("")]);
        var layout = Layout(null, failed, changed, SingleFile(@"D:\ok.txt"));
        Assert.Equal(2, layout.ItemErrors.Count);
        Assert.Equal(ErrorCode.Conflict, layout.ItemErrors[1].Error!.Code);
        var plan = DeploymentPlanner.Compare(layout, []);
        Assert.True(plan.IsBlocked);
        Assert.Equal(DeployPlanAction.New, Assert.Single(plan.Entries).Action);
    }

    [Fact]
    public void FileLimitStopsLayout()
    {
        var nodes = Enumerable.Range(0, 4).Select(i => File($"f{i}.txt")).ToArray();
        var result = DeploymentPlanner.Layout([Folder(@"D:\big", true, nodes)], null, fileLimit: 3);
        Assert.False(result.IsSuccess);
        Assert.Equal(ErrorCode.EnumerationPartial, result.Error!.Code);
        Assert.True(DeploymentPlanner.Layout([Folder(@"D:\big", true, nodes)], null, fileLimit: 4).IsSuccess);
    }

    [Fact]
    public void ItemsThatCollideAtTheDestinationConflict()
    {
        var layout = Layout(null,
            SingleFile(@"D:\one\config.json"), SingleFile(@"E:\two\CONFIG.json"),
            SingleFile(@"D:\tools"), Folder(@"D:\src\tools", false, File("t.exe")));
        var plan = DeploymentPlanner.Compare(layout, []);
        Assert.True(plan.IsBlocked);
        Assert.Equal(3, plan.Count(DeployPlanAction.Conflict));
        Assert.Equal(DeployPlanAction.New, plan.Entries.Single(e => e.RelativePath == @"tools\t.exe").Action);
        Assert.Contains("폴더로", plan.Entries.Single(e => e.RelativePath == "tools").Reason);
    }

    [Fact]
    public void CompareClassifiesEachFile()
    {
        var layout = Layout(null, Folder(@"D:\app", true,
            File("new.txt"), File("size.txt", size: 11), File("older.txt", minutes: 0), File("same.txt"), File("tolerance.txt"),
            File("newer-target.txt"), File("is-dir.txt"), Dir("parent"), File(@"parent\child.txt")));
        var plan = DeploymentPlanner.Compare(layout, [
            Target("SIZE.txt", size: 10),
            Target("older.txt", seconds: -60),
            Target("same.txt"),
            Target("tolerance.txt", seconds: 2),
            Target("newer-target.txt", seconds: 3),
            Target("is-dir.txt", dir: true),
            Target("parent", size: 5),
            Target("only-on-target.txt")
        ]);
        DeployPlanAction Action(string path) => plan.Entries.Single(e => e.RelativePath == path).Action;
        Assert.Equal(DeployPlanAction.New, Action("new.txt"));
        Assert.Equal(DeployPlanAction.Changed, Action("size.txt"));
        Assert.Equal(DeployPlanAction.Changed, Action("older.txt"));
        Assert.Equal(DeployPlanAction.Same, Action("same.txt"));
        Assert.Equal(DeployPlanAction.Same, Action("tolerance.txt"));
        Assert.Equal(DeployPlanAction.TargetNewer, Action("newer-target.txt"));
        Assert.Equal(DeployPlanAction.Conflict, Action("is-dir.txt"));
        Assert.Equal(DeployPlanAction.Conflict, Action(@"parent\child.txt"));
        Assert.DoesNotContain(plan.Entries, e => e.RelativePath == "only-on-target.txt");
        Assert.Equal(11, plan.Entries.Single(e => e.RelativePath == "size.txt").SourceSize);
        Assert.Equal(10, plan.Entries.Single(e => e.RelativePath == "size.txt").TargetSize);
    }

    [Fact]
    public void PlanTotalsCountOnlyFilesThatWillBeCopied()
    {
        var layout = Layout(null, Folder(@"D:\app", true, File("a.txt", size: 100), File("b.txt", size: 50), File("c.txt", size: 7)));
        var plan = DeploymentPlanner.Compare(layout, [Target("b.txt", size: 50), Target(@"c.txt", size: 1, seconds: 600)]);
        Assert.False(plan.IsBlocked);
        Assert.Equal(1, plan.Count(DeployPlanAction.New));
        Assert.Equal(1, plan.Count(DeployPlanAction.Same));
        Assert.Equal(1, plan.Count(DeployPlanAction.TargetNewer));
        Assert.Equal(107, plan.BytesToCopy);
    }

    [Fact]
    public void AncestorsListParentFoldersShortestFirst()
    {
        Assert.Equal(new[] { "a", @"a\b" }, DeploymentPlanner.Ancestors(@"a\b\c.txt").ToArray());
        Assert.Empty(DeploymentPlanner.Ancestors("c.txt"));
    }
}
