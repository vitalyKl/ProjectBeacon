namespace ProjectBeacon.Domain.Enums;

/// <summary>
/// Where a provider connection executes. Remote bypasses the workstation scheduler; local
/// locations are lifecycle-managed only within Beacon's ownership boundary (TZ §4.1, §7).
/// </summary>
public enum ExecutionLocation
{
    ManagedLocal,
    AttachedLocal,
    Remote
}