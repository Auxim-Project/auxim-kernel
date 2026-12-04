namespace Auxim.Core.Runtime;

public enum AuximExecutionOutcome
{
    Succeeded,
    Failed,
    Canceled,
}

/// <summary>The terminal result of a trusted host operation.</summary>
public sealed class AuximExecutionResult<T>
{
    internal AuximExecutionResult(
        AuximExecutionContext? context, AuximExecutionOutcome outcome, T? value, Exception? error)
    {
        ExecutionId = context?.ExecutionId;
        RunId = context?.RunId;
        Outcome = outcome;
        Value = value;
        Error = error;
    }

    /// <summary>Null when execution did not reach context creation.</summary>
    public AuximExecutionId? ExecutionId { get; }

    /// <summary>Null when execution did not reach context creation.</summary>
    public AuximRunId? RunId { get; }

    public AuximExecutionOutcome Outcome { get; }

    /// <summary>The host value on success. Use Outcome to distinguish success with a default or null value.</summary>
    public T? Value { get; }

    /// <summary>The primary exception on failure or cancellation.</summary>
    public Exception? Error { get; }
}
