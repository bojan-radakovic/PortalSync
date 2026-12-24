using System.ComponentModel.DataAnnotations;

namespace VendorPortal.Chaos;

public enum FailureMode
{
    BeforeSave,
    AfterSave
}

public sealed record ChaosSettings
{
    /// <summary>The first N saves of each order return HTTP 500.</summary>
    [Range(0, 1000)]
    public int FailFirstSaves { get; init; }

    /// <summary>Share of saves that randomly return HTTP 500.</summary>
    [Range(0.0, 1.0)]
    public double FailureRate { get; init; }

    [EnumDataType(typeof(FailureMode))]
    public FailureMode FailureMode { get; init; }

    [Range(0, 60_000)]
    public int DelayMs { get; init; }

    /// <summary>Version 2 renames a label and a button, simulating a changed form.</summary>
    [Range(1, 2)]
    public int LayoutVersion { get; init; } = 1;
}

/// <summary>Holds the current settings, which can change while the portal runs.</summary>
public sealed class ChaosState(ChaosSettings initial)
{
    private volatile ChaosSettings _current = initial;

    public ChaosSettings Current
    {
        get => _current;
        set => _current = value;
    }
}
