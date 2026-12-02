namespace PWE.Core.Domain;

// Run-time deployment models. Contract: docs/network-deployment-design.md sections 4, 7 and 10.

/// <summary>What a transport needs to reach one target. RunId names the temporary files of this run.</summary>
/// <param name="Host">Validated host (DeploymentRules.ValidateHost).</param>
/// <param name="Account">Account to connect with; null uses the current Windows logon and existing connections.</param>
public sealed record DeployConnection(Guid RunId, string Host, DeployDestination Destination, DeployAccount? Account,
    bool CreateDestination = false, bool VerifyHash = false);

/// <summary>
/// Result of writing one file. Error.Retryable marks the network errors the runner retries (design section 7);
/// <see cref="IsTargetLost"/> errors stop the rest of that target once retries are used up.
/// </summary>
public sealed record DeployWriteResult(DeployItemStatus Status, AppError? Error = null)
{
    public static DeployWriteResult Copied { get; } = new(DeployItemStatus.Copied);
    public bool IsTargetLost => Error?.Code is ErrorCode.Offline or ErrorCode.NetworkTimeout;
}

/// <summary>Connection check plus, when the target is ready, the comparison with what it already has.</summary>
public sealed record DeployTargetPreview(DeployTarget Target, DeployTargetCheck Check, DeployPlan? Plan, AppError? ListError = null);

public enum DeployTargetPhase { Waiting, Checking, Comparing, Copying, Finished }

public sealed record DeployRunProgress(Guid TargetId, string Host, DeployTargetPhase Phase, string Message,
    int FilesDone, int FilesToCopy, long BytesDone, long BytesToCopy, DeployRunTargetOutcome? Outcome = null);
