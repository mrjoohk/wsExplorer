using PWE.Core.Abstractions;
using PWE.Core.Application.Operations;
using PWE.Core.Domain;
using Xunit;

namespace PWE.Core.Tests.Operations;

public sealed class FileOperationServiceTests
{
    private static FileOperationRequest Request() => new(Guid.NewGuid(), FileOperationKind.Copy, [new("C:\\fixture\\a", false)], "C:\\fixture\\b");
    [Fact]
    public async Task StartFailurePreventsShellExecution()
    {
        var journal = new FakeJournal { StartFails = true };
        var shell = new FakeShell();
        var service = new FileOperationService(new FakePaths(), journal, shell, new FakeRegistry());
        var result = await service.ExecuteAsync(Request(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(OperationStatus.Rejected, result.OverallStatus);
        Assert.Equal(0, shell.Calls);
        Assert.Equal(0, journal.Completions);
    }
    [Fact]
    public async Task CompletionFailurePreservesSuccessfulItemsAndRequiresReconciliation()
    {
        var journal = new FakeJournal { CompleteFails = true };
        var service = new FileOperationService(new FakePaths(), journal, new FakeShell(), new FakeRegistry());
        var result = await service.ExecuteAsync(Request(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(OperationItemStatus.Succeeded, Assert.Single(result.Items).Status);
        Assert.True(result.ReconciliationRequired);
        Assert.Equal(1, journal.Completions);
    }
    [Fact]
    public void MissingItemEvidenceCannotBeSuccess()
    {
        var request = Request();
        var result = FileOperationService.Normalize(request, new(request.OperationId, OperationStatus.Succeeded, []));
        Assert.Equal(OperationStatus.Indeterminate, result.OverallStatus);
        Assert.True(result.ReconciliationRequired);
    }
    [Fact]
    public void ConfirmedSuccessAndCancellationArePartial()
    {
        var request = Request() with { Sources = [new("C:\\fixture\\a", false), new("C:\\fixture\\b", false)] };
        var result = FileOperationService.Normalize(request, new(request.OperationId, OperationStatus.Cancelled,
            [new(request.Sources[0].AbsolutePath, "C:\\target\\a", OperationItemStatus.Succeeded), new(request.Sources[1].AbsolutePath, null, OperationItemStatus.Cancelled)], true));
        Assert.Equal(OperationStatus.Partial, result.OverallStatus);
    }
    [Fact]
    public async Task ValidationStartsOffCallingThreadEvenWhenQueueIsAvailable()
    {
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var caller = new Thread(() =>
        {
            try
            {
                int callerId = Environment.CurrentManagedThreadId;
                bool worker = false;
                var service = new FileOperationService(new FakePaths(() => worker = Environment.CurrentManagedThreadId != callerId),
                    new FakeJournal(), new FakeShell(), new FakeRegistry());
                service.ExecuteAsync(Request()).GetAwaiter().GetResult();
                observed.SetResult(worker);
            }
            catch (Exception error) { observed.SetException(error); }
        }) { IsBackground = true };
        caller.Start();
        Assert.True(await observed.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken: TestContext.Current.CancellationToken));
    }
    private sealed class FakeShell : IShellFileOperationExecutor
    {
        public int Calls;
        public Task<FileOperationResult> ExecuteAsync(FileOperationRequest request, IProgress<FileOperationProgress>? progress = null, CancellationToken cancellationToken = default)
        { Calls++; return Task.FromResult(new FileOperationResult(request.OperationId, OperationStatus.Succeeded, request.Sources.Select(x => new OperationItemResult(x.AbsolutePath, "C:\\target\\a", OperationItemStatus.Succeeded)).ToArray())); }
    }
    private sealed class FakeJournal : IOperationJournal
    {
        public bool StartFails, CompleteFails;
        public int Completions;
        public Task<Result<Unit>> StartAsync(FileOperationRequest request, CancellationToken cancellationToken = default) => Task.FromResult(StartFails ? Result<Unit>.Failure(new(ErrorCode.SaveFailed, "start failed")) : Result<Unit>.Success(Unit.Value));
        public Task<Result<Unit>> CompleteAsync(FileOperationResult result, CancellationToken cancellationToken = default) { Completions++; return Task.FromResult(CompleteFails ? Result<Unit>.Failure(new(ErrorCode.SaveFailed, "complete failed")) : Result<Unit>.Success(Unit.Value)); }
        public Task<IReadOnlyList<JournalRecord>> GetUnresolvedAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<JournalRecord>>([]);
        public Task<Result<Unit>> AcknowledgeAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult(Result<Unit>.Success(Unit.Value));
    }
    private sealed class FakePaths(Action? beforeValidate = null) : IPathPolicy
    {
        public Task<Result<ValidatedOperation>> ValidateOperationAsync(FileOperationRequest request, IReadOnlyList<ProjectRegistration> projects, CancellationToken cancellationToken = default)
        { beforeValidate?.Invoke(); return Task.FromResult(Result<ValidatedOperation>.Success(new(request))); }
        public Task<Result<ResolvedLocation>> ResolveAsync(ProjectRegistration project, string path, PathIntent intent, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
    private sealed class FakeRegistry : IProjectRegistry
    {
        public WorkspaceDocument? Current => new();
        public event Action<WorkspaceDocument>? Changed { add { } remove { } }
        public Task<Result<WorkspaceDocument>> LoadAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<ProjectRegistration>> RegisterAsync(RegisterProjectRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<ProjectBatchRegistration>> RegisterBatchAsync(IReadOnlyList<RegisterProjectRequest> requests, bool skipUnconfirmedNested = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<Unit>> UnregisterBatchAsync(IReadOnlyList<Guid> projectIds, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<Unit>> UnregisterAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<Unit>> UpdateAsync(ProjectUpdate request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Result<Unit>> SetDefaultRootAsync(string? root, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
