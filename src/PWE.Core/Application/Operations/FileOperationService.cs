using PWE.Core.Abstractions;
using PWE.Core.Domain;

namespace PWE.Core.Application.Operations;

public sealed class FileOperationService(IPathPolicy paths, IOperationJournal journal,
    IShellFileOperationExecutor shell, IProjectRegistry registry) : IFileOperationService
{
    private readonly SemaphoreSlim queue = new(1, 1);
    public async Task<FileOperationResult> ExecuteAsync(FileOperationRequest request, IProgress<FileOperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        request = request with { Sources = Array.AsReadOnly(request.Sources.ToArray()) };
        await queue.WaitAsync().ConfigureAwait(false);
        try
        {
            if (cancellationToken.IsCancellationRequested) return Cancelled(request);
            var projects = registry.Current?.Projects.ToArray() ?? [];
            // Some Windows probes do synchronous filesystem work before their first await.
            // Start validation on a worker even when the queue was acquired synchronously on UI.
            var validation = await Task.Run(() => paths.ValidateOperationAsync(request, projects, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (!validation.IsSuccess) return new(request.OperationId, OperationStatus.Rejected, [], Error: validation.Error);
            request = validation.Value!.Request with { Sources = Array.AsReadOnly(validation.Value.Request.Sources.ToArray()) };
            if (cancellationToken.IsCancellationRequested) return Cancelled(request);
            var started = await journal.StartAsync(request, cancellationToken).ConfigureAwait(false);
            if (!started.IsSuccess) return new(request.OperationId, OperationStatus.Rejected, [], Error: started.Error);
            FileOperationResult result = Unknown(request, "Execution did not return a confirmed result.");
            try
            {
                result = await shell.ExecuteAsync(request, progress, cancellationToken).ConfigureAwait(false);
                result = Normalize(request, result);
            }
            catch (OperationCanceledException) { result = Unknown(request, "Execution was interrupted; inspect affected paths before retrying."); }
            catch (IOException error) { result = Unknown(request, error.Message); }
            catch (UnauthorizedAccessException error) { result = Unknown(request, error.Message); }
            finally
            {
                // Completion must survive cancellation; never discard already reported item results.
                try
                {
                    var completed = await journal.CompleteAsync(result, CancellationToken.None).ConfigureAwait(false);
                    if (!completed.IsSuccess) result = result with { ReconciliationRequired = true, Error = completed.Error };
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
                { result = result with { ReconciliationRequired = true, Error = new(ErrorCode.SaveFailed, "Operation result could not be recorded.", HResult: error.HResult) }; }
            }
            return result;
        }
        catch (OperationCanceledException) { return Cancelled(request); }
        finally { queue.Release(); }
    }

    private static FileOperationResult Cancelled(FileOperationRequest request) => new(request.OperationId, OperationStatus.Cancelled,
        request.Sources.Select(x => new OperationItemResult(x.AbsolutePath, null, OperationItemStatus.NotStarted)).ToArray(), true);
    private static FileOperationResult Unknown(FileOperationRequest request, string message) => new(request.OperationId, OperationStatus.Indeterminate,
        request.Sources.Select(x => new OperationItemResult(x.AbsolutePath, null, OperationItemStatus.Indeterminate)).ToArray(), ReconciliationRequired: true,
        Error: new(ErrorCode.Unknown, message));

    public static FileOperationResult Normalize(FileOperationRequest request, FileOperationResult result)
    {
        if (result.OverallStatus == OperationStatus.Rejected) return result with { Items = Array.AsReadOnly(result.Items.ToArray()) };
        var items = result.Items.ToList();
        var expected = request.Kind == FileOperationKind.CreateDirectory
            ? new[] { Path.Combine(request.DestinationDirectory ?? "", request.NewLeafName ?? "") }
            : request.Sources.Select(x => x.AbsolutePath).ToArray();
        foreach (var source in expected)
            if (!items.Any(x => StringComparer.OrdinalIgnoreCase.Equals(source, x.SourcePath)))
                items.Add(new(source, null, OperationItemStatus.Indeterminate));
        bool uncertain = result.OverallStatus == OperationStatus.Indeterminate || result.OperationId != request.OperationId || items.Count == 0 ||
            items.Any(x => x.Status == OperationItemStatus.Indeterminate || !expected.Contains(x.SourcePath, StringComparer.OrdinalIgnoreCase)) ||
            items.GroupBy(x => x.SourcePath, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() != 1);
        bool success = items.Any(x => x.Status == OperationItemStatus.Succeeded);
        bool bad = items.Any(x => x.Status is OperationItemStatus.Failed or OperationItemStatus.Cancelled or OperationItemStatus.NotStarted);
        var status = uncertain ? OperationStatus.Indeterminate
            : success && bad ? OperationStatus.Partial
            : items.All(x => x.Status == OperationItemStatus.Succeeded) && !result.WasAborted && result.OverallStatus == OperationStatus.Succeeded ? OperationStatus.Succeeded
            : !bad && items.Any(x => x.Status == OperationItemStatus.Skipped) && !result.WasAborted ? OperationStatus.CompletedWithSkips
            : success ? OperationStatus.Partial
            : result.WasAborted || items.Any(x => x.Status == OperationItemStatus.Cancelled) ? OperationStatus.Cancelled : OperationStatus.Failed;
        return result with { OperationId = request.OperationId, OverallStatus = status, Items = Array.AsReadOnly(items.ToArray()), ReconciliationRequired = result.ReconciliationRequired || uncertain };
    }
}
