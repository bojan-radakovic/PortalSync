using System.ComponentModel.DataAnnotations;

namespace Worker;

public sealed class WorkerOptions
{
    /// <summary>Sets both the prefetch and the number of messages handled at the same time.</summary>
    [Range(1, 50)]
    public ushort MaxParallelJobs { get; init; } = 3;

    /// <summary>For all attempts of a job together.</summary>
    [Range(1, 3600)]
    public int JobTimeoutSeconds { get; init; } = 120;

    /// <summary>For one page or control to appear.</summary>
    [Range(1, 300)]
    public int PageTimeoutSeconds { get; init; } = 15;

    /// <summary>Wait before the first retry. It grows with every retry.</summary>
    [Range(0.0, 60.0)]
    public double RetryDelaySeconds { get; init; } = 1;

    /// <summary>Must be longer than the job timeout, so a running job never loses its claim.</summary>
    [Range(1, 7200)]
    public int ClaimSeconds { get; init; } = 180;

    /// <summary>How long the portal is paused after repeated changes of its pages.</summary>
    [Range(1, 86_400)]
    public int LayoutPauseSeconds { get; init; } = 300;

    /// <summary>How often a paused worker looks whether the pause is over.</summary>
    [Range(1, 300)]
    public int PauseCheckSeconds { get; init; } = 3;

    /// <summary>How often the worker looks for stuck jobs.</summary>
    [Range(1, 3600)]
    public int SweepSeconds { get; init; } = 60;

    /// <summary>A job is stuck when nobody works on it this long after its last message.</summary>
    [Range(1, 86_400)]
    public int StuckAfterSeconds { get; init; } = 300;

    /// <summary>Holds session cookies. Treat it as a secret.</summary>
    [Required]
    public string StorageStatePath { get; init; } = "storage-state.json";

    /// <summary>Traces of failed jobs. They hold session cookies too.</summary>
    [Required]
    public string TracesPath { get; init; } = "traces";
}

public sealed class PortalOptions
{
    [Required, Url]
    public string BaseUrl { get; init; } = "";

    [Required]
    public string Email { get; init; } = "";

    [Required]
    public string Password { get; init; } = "";
}
