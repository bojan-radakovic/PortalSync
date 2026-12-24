namespace Data;

public enum OrderStatus
{
    New,
    Processing,
    Shipped,
    Cancelled
}

public enum JobStatus
{
    Pending,
    InProgress,
    Succeeded,
    Skipped,
    Failed
}

public enum ErrorType
{
    Transient,
    LayoutChanged,
    OrderNotFound,
    SessionError,
    Unexpected
}

public sealed class Run
{
    public Guid Id { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public List<Job> Jobs { get; init; } = [];
}

public sealed class Job
{
    public Guid Id { get; init; }
    public Guid RunId { get; init; }
    public required string OrderNumber { get; init; }
    public OrderStatus TargetStatus { get; init; }

    public JobStatus Status { get; set; }
    public int Attempts { get; set; }
    public ErrorType? ErrorType { get; set; }
    public string? LastError { get; set; }
    public string? ConfirmationId { get; set; }
    public string? TracePath { get; set; }

    /// <summary>The OpenTelemetry trace of the last time a worker ran this job.</summary>
    public string? TimelineId { get; set; }

    /// <summary>Set before the message is published, never after: a worker may own the row by then.</summary>
    public DateTimeOffset LastPublishedAt { get; set; }

    public DateTimeOffset? ClaimedUntil { get; set; }

    /// <summary>Set before Save is clicked, so an unclear outcome can be recognised later.</summary>
    public DateTimeOffset? SaveAttemptedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>PostgreSQL xmin. A worker that lost its claim cannot overwrite a newer result.</summary>
    public uint Version { get; private set; }
}

/// <summary>A single row: the kill switch and circuit breaker of the portal.</summary>
public sealed class PortalState
{
    public const int SingleId = 1;

    public int Id { get; init; } = SingleId;
    /// <summary>Stays true after the breaker's pause ran out, until a save succeeds. See <see cref="IsPausedAt"/>.</summary>
    public bool IsPaused { get; set; }
    public DateTimeOffset? PausedUntil { get; set; }
    public int ConsecutiveLayoutFailures { get; set; }

    public bool IsPausedAt(DateTimeOffset now) => IsPaused && (PausedUntil is null || PausedUntil > now);
}
