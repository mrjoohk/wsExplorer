using PWE.Core.Abstractions;
using PWE.Core.Application.Paths;
using PWE.Core.Application.Projects;
using PWE.Core.Domain;
using Xunit;

namespace PWE.Core.Tests.Projects;

public sealed class ProjectRegistryTests
{
    [Fact]
    public async Task Missing_is_not_saved_and_failed_save_does_not_change_current()
    {
        var store = new FakeStore { FailSave = true }; var registry = new ProjectRegistry(store, new WindowsPathRules(), new Probe(), @"C:\AppData\PWE");
        Assert.True((await registry.LoadAsync(cancellationToken: TestContext.Current.CancellationToken)).IsSuccess); Assert.Equal(0, store.SaveCount);
        var before = registry.Current; var events = 0; registry.Changed += _ => events++;
        Assert.False((await registry.RegisterAsync(new(@"C:\Projects\One"), cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
        Assert.Same(before, registry.Current); Assert.Equal(0, events);
    }
    [Fact]
    public async Task Nested_registration_requires_confirmation_and_unregister_never_deletes_directory()
    {
        var store = new FakeStore(); var registry = new ProjectRegistry(store, new WindowsPathRules(), new Probe(), @"C:\AppData\PWE");
        await registry.LoadAsync(cancellationToken: TestContext.Current.CancellationToken);
        var first = await registry.RegisterAsync(new(@"C:\Projects\One"), cancellationToken: TestContext.Current.CancellationToken); Assert.True(first.IsSuccess);
        var nested = await registry.RegisterAsync(new(@"C:\Projects\One\Child"), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ErrorCode.NestedProjectConfirmationRequired, nested.Error!.Code);
        Assert.True((await registry.UnregisterAsync(first.Value!.Id, cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
        Assert.Empty(registry.Current!.Projects);
    }
    [Theory]
    [InlineData(@"C:\AppData")]
    [InlineData(@"C:\AppData\PWE")]
    [InlineData(@"C:\AppData\PWE\child")]
    public async Task Load_rejects_app_data_overlap_without_adopting_or_saving(string path)
    {
        var document = new WorkspaceDocument { Projects = [new ProjectRegistration { Path = path, DisplayName = "bad" }] };
        var store = new FakeStore { Loaded = document }; var registry = new ProjectRegistry(store, new WindowsPathRules(), new Probe(), @"C:\AppData\PWE");
        var result = await registry.LoadAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(result.IsSuccess); Assert.Equal(ErrorCode.AppDataOverlap, result.Error!.Code);
        Assert.Null(registry.Current); Assert.Equal(0, store.SaveCount);
        Assert.False((await registry.UnregisterAsync(document.Projects[0].Id, cancellationToken: TestContext.Current.CancellationToken)).IsSuccess);
    }
    [Fact]
    public async Task Batch_register_and_remove_commit_once_in_input_order()
    {
        var store = new FakeStore(); var registry = new ProjectRegistry(store, new WindowsPathRules(), new Probe(), @"C:\AppData\PWE");
        await registry.LoadAsync(cancellationToken: TestContext.Current.CancellationToken); var events = 0; registry.Changed += _ => events++;
        var result = await registry.RegisterBatchAsync([new(@"C:\Projects\Two"), new(@"C:\Projects\One"), new(@"C:\Projects\Two")], cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.IsSuccess); Assert.False(result.Value!.NeedsNestedConfirmation);
        Assert.Equal(ErrorCode.DuplicateProject, result.Value.Outcomes[2].Error!.Code);
        Assert.Equal(new[] { "Two", "One" }, registry.Current!.Projects.Select(p => p.DisplayName));
        Assert.Equal(new[] { 0, 1 }, registry.Current.Projects.Select(p => p.Order));
        Assert.Equal(1, store.SaveCount); Assert.Equal(1, events);
        var ids = registry.Current.Projects.Select(p => p.Id).ToArray();
        Assert.False((await registry.UnregisterBatchAsync([ids[0], Guid.NewGuid()], TestContext.Current.CancellationToken)).IsSuccess);
        Assert.Equal(1, store.SaveCount);
        Assert.True((await registry.UnregisterBatchAsync(ids, TestContext.Current.CancellationToken)).IsSuccess);
        Assert.Empty(registry.Current.Projects); Assert.Equal(2, store.SaveCount); Assert.Equal(2, events);
    }
    [Fact]
    public async Task Batch_nested_preflight_does_not_commit_and_retry_can_skip_nested()
    {
        var store = new FakeStore(); var registry = new ProjectRegistry(store, new WindowsPathRules(), new Probe(), @"C:\AppData\PWE");
        await registry.LoadAsync(cancellationToken: TestContext.Current.CancellationToken); var events = 0; registry.Changed += _ => events++;
        RegisterProjectRequest[] requests = [new(@"C:\Projects\One"), new(@"C:\Projects\One\Child"), new(@"C:\Projects\Two")];
        var preflight = await registry.RegisterBatchAsync(requests, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(preflight.IsSuccess); Assert.True(preflight.Value!.NeedsNestedConfirmation);
        Assert.Equal(ErrorCode.NestedProjectConfirmationRequired, preflight.Value.Outcomes[1].Error!.Code);
        Assert.Empty(registry.Current!.Projects); Assert.Equal(0, store.SaveCount); Assert.Equal(0, events);
        var retry = await registry.RegisterBatchAsync(requests, skipUnconfirmedNested: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(retry.IsSuccess); Assert.False(retry.Value!.NeedsNestedConfirmation);
        Assert.Equal(ErrorCode.NestedProjectConfirmationRequired, retry.Value.Outcomes[1].Error!.Code);
        Assert.Equal(2, registry.Current.Projects.Length); Assert.Equal(1, store.SaveCount); Assert.Equal(1, events);
    }
    [Fact]
    public async Task Duplicate_takes_priority_over_earlier_nested_match()
    {
        var store = new FakeStore(); var registry = new ProjectRegistry(store, new WindowsPathRules(), new Probe(), @"C:\AppData\PWE");
        await registry.LoadAsync(cancellationToken: TestContext.Current.CancellationToken);
        var result = await registry.RegisterBatchAsync([new(@"C:\Projects\One"), new(@"C:\Projects\One\Child", AllowNested: true), new(@"C:\Projects\One\Child")], cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.IsSuccess); Assert.False(result.Value!.NeedsNestedConfirmation);
        Assert.Equal(ErrorCode.DuplicateProject, result.Value.Outcomes[2].Error!.Code);
        Assert.Equal(2, registry.Current!.Projects.Length);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Preflight_compares_later_requests_with_pending_nested_projects(bool approve)
    {
        var store = new FakeStore(); var registry = new ProjectRegistry(store, new WindowsPathRules(), new Probe(), @"C:\AppData\PWE");
        await registry.LoadAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.True((await registry.RegisterAsync(new(@"C:\root\foo"), TestContext.Current.CancellationToken)).IsSuccess);
        RegisterProjectRequest[] requests = [new(@"C:\root"), new(@"C:\root\bar")];
        var preflight = await registry.RegisterBatchAsync(requests, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(preflight.Value!.NeedsNestedConfirmation);
        Assert.All(preflight.Value.Outcomes, outcome => Assert.Equal(ErrorCode.NestedProjectConfirmationRequired, outcome.Error!.Code));
        Assert.Single(registry.Current!.Projects);
        var retry = await registry.RegisterBatchAsync(approve ? requests.Select(r => r with { AllowNested = true }).ToArray() : requests, true, TestContext.Current.CancellationToken);
        Assert.True(retry.IsSuccess); Assert.False(retry.Value!.NeedsNestedConfirmation);
        Assert.Equal(approve ? 3 : 2, registry.Current.Projects.Length);
        Assert.Contains(registry.Current.Projects, p => p.Path == @"C:\root\bar");
    }
    private sealed class Probe : IProjectPathProbe
    {
        public Task<PathProbeResult> ProbeAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(new PathProbeResult(path, true, true, false, path, path));
    }
    private sealed class FakeStore : IStateStore<WorkspaceDocument>
    {
        public bool FailSave; public int SaveCount; public WorkspaceDocument? Loaded;
        public Task<Result<LoadedState<WorkspaceDocument>>> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Result<LoadedState<WorkspaceDocument>>.Success(Loaded is null ? new(StateReadState.Missing, null, StateVersion.Missing, [], true, []) : new(StateReadState.Loaded, Loaded, new(Loaded.Revision, "hash"), [], true, [])));
        public Task<Result<SaveReceipt>> SaveAsync(WorkspaceDocument value, StateVersion expectedVersion, CancellationToken cancellationToken = default)
        {
            SaveCount++;
            return Task.FromResult(FailSave ? Result<SaveReceipt>.Failure(new(ErrorCode.SaveFailed, "failure")) : Result<SaveReceipt>.Success(new(new(expectedVersion.Revision + 1, "hash"))));
        }
        public Task<Result<SaveReceipt>> RestoreAsync(RecoverySelection selection, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
