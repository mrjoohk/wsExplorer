namespace PWE.Core.Domain;

public enum ErrorCode
{
    InvalidPath, BoundaryViolation, UnsupportedReparse, NotFound, Offline, NetworkTimeout,
    AccessDenied, FileInUse, EnumerationPartial, WatcherUnavailable, Conflict, Cancelled,
    RecycleUnavailable, UnsupportedPath, ConfigurationCorrupt, FutureSchema, SaveFailed,
    DuplicateProject, NestedProjectConfirmationRequired, AppDataOverlap, Unknown
}

public sealed record AppError(ErrorCode Code, string UserMessage, bool Retryable = false, int? HResult = null, string? ContextId = null);
public readonly record struct Unit { public static Unit Value => default; }
public sealed class Result<T>
{
    private Result(T? value, AppError? error) { Value = value; Error = error; }
    public bool IsSuccess => Error is null;
    public T? Value { get; }
    public AppError? Error { get; }
    public static Result<T> Success(T value) => new(value, null);
    public static Result<T> Failure(AppError error) => new(default, error);
}
