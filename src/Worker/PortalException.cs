using Data;

namespace Worker;

/// <summary>A failure in the portal that we recognise.</summary>
public sealed class PortalException(ErrorType type, string message) : Exception(message)
{
    public ErrorType Type { get; } = type;
}
