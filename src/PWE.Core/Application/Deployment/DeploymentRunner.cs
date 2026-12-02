using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.Core.Application.Deployment;

/// <summary>A deployment run over some of a profile's targets (all of them, or only the ones that failed last time).</summary>
/// <param name="Layout">DeploymentPlanner.Layout of the profile's items, shared by every target.</param>
/// <param name="Accounts">Saved accounts by id; a target whose account is missing is not started.</param>
public sealed record DeployRunRequest(Guid RunId, DeployProfile Profile, DeployLayout Layout, IReadOnlyList<DeployTarget> Targets,
    IReadOnlyDictionary<Guid, DeployAccount> Accounts);

/// <summary>
/// Drives check → list → compare → copy for each target (design sections 4, 6 and 7). Targets run in parallel up to
/// MaxParallelTargets; files within a target run one at a time. Nothing on a target is deleted and nothing is rolled back.
/// </summary>
public sealed class DeploymentRunner
{
    public const int RetryCount = 2;
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(3);
    private readonly IDeployTransport transport;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly TimeProvider clock;

    public DeploymentRunner(IDeployTransport transport, Func<TimeSpan, CancellationToken, Task>? delay = null, TimeProvider? clock = null)
    {
        this.transport = transport;
        this.delay = delay ?? Task.Delay;
        this.clock = clock ?? TimeProvider.System;
    }

    /// <summary>Builds the connection for a target; errors are returned as the check result to show.</summary>
    public static Result<DeployConnection> ConnectionFor(Guid runId, DeployProfile profile, DeployTarget target, IReadOnlyDictionary<Guid, DeployAccount> accounts)
    {
        var host = DeploymentRules.ValidateHost(target.Host);
        if (!host.IsSuccess) return Result<DeployConnection>.Failure(host.Error!);
        var destination = DeploymentRules.DestinationFor(profile, target);
        if (!destination.IsSuccess) return Result<DeployConnection>.Failure(destination.Error!);
        DeployAccount? account = null;
        if (target.AccountId is { } id && !accounts.TryGetValue(id, out account))
            return Result<DeployConnection>.Failure(new(ErrorCode.NotFound, "대상에 지정한 계정이 계정 목록에 없습니다."));
        return Result<DeployConnection>.Success(new(runId, host.Value!, destination.Value!, account, profile.Options.CreateDestination, profile.Options.VerifyHash));
    }

    /// <summary>Checks one target and, when it is ready, compares the layout with what it already has. Writes nothing.</summary>
    public async Task<DeployTargetPreview> PreviewAsync(DeployProfile profile, DeployTarget target, DeployLayout layout,
        IReadOnlyDictionary<Guid, DeployAccount> accounts, CancellationToken cancellationToken = default)
    {
        var connection = ConnectionFor(Guid.NewGuid(), profile, target, accounts);
        if (!connection.IsSuccess) return new(target, InputCheck(target, connection.Error!), null);
        await using var session = await transport.ConnectAsync(connection.Value!, cancellationToken);
        if (session.Check.State != DeployTargetState.Ready) return new(target, session.Check, null);
        var listed = await session.ListAsync(layout.PathsToQuery, cancellationToken);
        return listed.IsSuccess ? new(target, session.Check, DeploymentPlanner.Compare(layout, listed.Value!)) : new(target, session.Check, null, listed.Error);
    }

    public async Task<DeployRunRecord> RunAsync(DeployRunRequest request, IProgress<DeployRunProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var started = clock.GetUtcNow();
        using var slots = new SemaphoreSlim(DeploymentRules.ClampParallelTargets(request.Profile.Options.MaxParallelTargets));
        var records = await Task.WhenAll(request.Targets.Select(t => RunTargetInSlotAsync(request, t, slots, progress, cancellationToken)));
        return new(DeployRunRecord.CurrentSchemaVersion, request.RunId, request.Profile.Id, request.Profile.Revision, request.Profile.Name,
            started, clock.GetUtcNow(), records);
    }

    private async Task<DeployRunTargetRecord> RunTargetInSlotAsync(DeployRunRequest request, DeployTarget target, SemaphoreSlim slots,
        IProgress<DeployRunProgress>? progress, CancellationToken cancellationToken)
    {
        var tracker = new TargetTracker(target, DestinationText(request.Profile, target), progress);
        tracker.Report(DeployTargetPhase.Waiting, "대기 중");
        try { await slots.WaitAsync(cancellationToken); }
        catch (OperationCanceledException) { return tracker.Finish(DeployRunTargetOutcome.Cancelled, "시작 전에 취소했습니다."); }
        try { return await RunTargetAsync(request, tracker, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return tracker.Finish(DeployRunTargetOutcome.Cancelled, "취소했습니다."); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // A transport bug must not stop the other targets.
            return tracker.Finish(DeployRunTargetOutcome.Failed, "예기치 않은 오류: " + e.Message, e.HResult);
        }
        finally { slots.Release(); }
    }

    private async Task<DeployRunTargetRecord> RunTargetAsync(DeployRunRequest request, TargetTracker tracker, CancellationToken cancellationToken)
    {
        var target = tracker.Target;
        if (!target.Enabled) return tracker.Finish(DeployRunTargetOutcome.NotStarted, "사용하지 않는 대상입니다.");
        var connection = ConnectionFor(request.RunId, request.Profile, target, request.Accounts);
        if (!connection.IsSuccess) return tracker.Finish(DeployRunTargetOutcome.NotStarted, connection.Error!.UserMessage);

        tracker.Report(DeployTargetPhase.Checking, "연결 확인 중");
        await using var session = await transport.ConnectAsync(connection.Value!, cancellationToken);
        // The check runs again right before copying; only a green target is deployed to.
        if (session.Check.State != DeployTargetState.Ready)
            return tracker.Finish(DeployRunTargetOutcome.NotStarted, session.Check.Message, session.Check.HResult);

        tracker.Report(DeployTargetPhase.Comparing, "대상 파일 비교 중");
        var listed = await session.ListAsync(request.Layout.PathsToQuery, cancellationToken);
        if (!listed.IsSuccess) return tracker.Finish(DeployRunTargetOutcome.Failed, listed.Error!.UserMessage, listed.Error.HResult);
        var plan = DeploymentPlanner.Compare(request.Layout, listed.Value!);
        tracker.Skipped = plan.Count(DeployPlanAction.Same);
        if (plan.IsBlocked)
        {
            tracker.Items.AddRange(plan.Entries.Where(e => e.Action == DeployPlanAction.Conflict)
                .Select(e => new DeployRunItemRecord(e.RelativePath, DeployItemStatus.NotStarted, null, e.Reason)));
            return tracker.Finish(DeployRunTargetOutcome.NotStarted,
                plan.ItemErrors.Count > 0 ? "읽지 못한 배포 항목이 있어 배포하지 않았습니다." : "충돌이 있어 배포하지 않았습니다.");
        }

        var toCopy = plan.Entries.Where(e => e.WillCopy).ToArray();
        tracker.Start(toCopy.Length, toCopy.Sum(e => e.SourceSize));
        for (int i = 0; i < toCopy.Length; i++)
        {
            if (cancellationToken.IsCancellationRequested) return tracker.Stop(toCopy[i..], DeployItemStatus.Cancelled, DeployRunTargetOutcome.Cancelled, "취소했습니다.");
            var entry = toCopy[i];
            var result = await WriteWithRetryAsync(session, entry, tracker.FileProgress(), cancellationToken);
            tracker.Completed(entry, result);
            if (result.Status == DeployItemStatus.Cancelled)
                return tracker.Stop(toCopy[(i + 1)..], DeployItemStatus.Cancelled, DeployRunTargetOutcome.Cancelled, "취소했습니다. 이미 교체한 파일은 되돌리지 않습니다.");
            if (result.Status == DeployItemStatus.Failed && result.IsTargetLost)
                return tracker.Stop(toCopy[(i + 1)..], DeployItemStatus.NotStarted, null, "대상과 연결이 끊겨 나머지 파일을 배포하지 않았습니다.", result.Error!.HResult);
        }
        return tracker.Finish(null, null);
    }

    private async Task<DeployWriteResult> WriteWithRetryAsync(IDeploySession session, DeployPlanEntry entry, IProgress<long> progress, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            DeployWriteResult result;
            try { result = await session.WriteFileAsync(entry, progress, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return new(DeployItemStatus.Cancelled); }
            // Only transient network errors are retried; access, lock and space problems would fail the same way again.
            if (result.Status != DeployItemStatus.Failed || result.Error?.Retryable != true || attempt == RetryCount) return result;
            try { await delay(RetryDelay, cancellationToken); }
            catch (OperationCanceledException) { return new(DeployItemStatus.Cancelled); }
        }
    }

    /// <summary>Check result to show when <see cref="ConnectionFor"/> rejects a target's input (red for a bad address, amber otherwise).</summary>
    public static DeployTargetCheck InputCheck(DeployTarget target, AppError error) =>
        DeploymentRules.ValidateHost(target.Host).IsSuccess
            ? new(DeployTargetState.Blocked, error.UserMessage)
            : new(DeployTargetState.Unreachable, "주소 형식 오류");

    private static string DestinationText(DeployProfile profile, DeployTarget target)
    {
        var destination = DeploymentRules.DestinationFor(profile, target);
        return destination.IsSuccess ? destination.Value!.RelativePath : (string.IsNullOrWhiteSpace(target.DestinationOverride) ? profile.DestinationPath : target.DestinationOverride) ?? "";
    }

    /// <summary>Counts and progress of one target while it runs.</summary>
    private sealed class TargetTracker(DeployTarget target, string destination, IProgress<DeployRunProgress>? progress)
    {
        public DeployTarget Target { get; } = target;
        public List<DeployRunItemRecord> Items { get; } = [];
        public int Skipped { get; set; }
        private int copied, failed, filesToCopy;
        private long bytesDone, bytesToCopy;

        public void Start(int files, long bytes)
        {
            filesToCopy = files;
            bytesToCopy = bytes;
            Report(DeployTargetPhase.Copying, files == 0 ? "바뀐 파일 없음" : "복사 중");
        }

        public IProgress<long> FileProgress()
        {
            var before = bytesDone;
            return new InlineProgress<long>(current => Report(DeployTargetPhase.Copying, "복사 중", before + current));
        }

        public void Completed(DeployPlanEntry entry, DeployWriteResult result)
        {
            Items.Add(new(entry.RelativePath, result.Status, result.Error?.HResult, result.Error?.UserMessage));
            if (result.Status == DeployItemStatus.Copied) { copied++; bytesDone += entry.SourceSize; }
            else if (result.Status == DeployItemStatus.Failed) failed++;
            Report(DeployTargetPhase.Copying, "복사 중");
        }

        /// <summary>Marks the files not reached and finishes; a null outcome is derived from the counts.</summary>
        public DeployRunTargetRecord Stop(IEnumerable<DeployPlanEntry> rest, DeployItemStatus status, DeployRunTargetOutcome? outcome, string message, int? hresult = null)
        {
            Items.AddRange(rest.Select(e => new DeployRunItemRecord(e.RelativePath, status)));
            return Finish(outcome ?? (copied > 0 ? DeployRunTargetOutcome.PartiallyFailed : DeployRunTargetOutcome.Failed), message, hresult);
        }

        public DeployRunTargetRecord Finish(DeployRunTargetOutcome? outcome, string? message, int? hresult = null)
        {
            var final = outcome ?? (failed == 0 ? DeployRunTargetOutcome.Succeeded : copied == 0 ? DeployRunTargetOutcome.Failed : DeployRunTargetOutcome.PartiallyFailed);
            var text = message ?? final switch
            {
                DeployRunTargetOutcome.Succeeded => copied == 0 ? "바뀐 파일이 없습니다." : $"{copied}개 파일을 배포했습니다.",
                _ => $"{copied}개 배포, {failed}개 실패"
            };
            progress?.Report(new(Target.Id, Target.Host, DeployTargetPhase.Finished, text, copied + failed, filesToCopy, bytesDone, bytesToCopy, final));
            return new(Target.Id, Target.Host, destination, final, copied, Skipped, failed, bytesDone, Items.ToArray(), text, hresult);
        }

        public void Report(DeployTargetPhase phase, string message, long? bytes = null) =>
            progress?.Report(new(Target.Id, Target.Host, phase, message, copied + failed, filesToCopy, bytes ?? bytesDone, bytesToCopy));
    }

    /// <summary>Calls back on the reporting thread (no SynchronizationContext hop); the caller's IProgress decides where to show it.</summary>
    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
