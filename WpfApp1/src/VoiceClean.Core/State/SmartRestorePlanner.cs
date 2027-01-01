using VoiceClean.Core.Routing;

namespace VoiceClean.Core.State;

public sealed record RestoreAction(
    EndpointFlow Flow,
    AudioRole Role,
    string TargetDeviceId,
    string TargetFriendlyName,
    string Reason);

public sealed record RestorePlan(
    IReadOnlyList<RestoreAction> Actions,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Pure DEVICE_STATE_ACTIVE smart-restore planner.
/// Never restores a stale/unplugged endpoint or a virtual audio cable, and respects a valid
/// physical device the user switched to (e.g., Bluetooth headset connected mid-call) while active.
/// </summary>
public static class SmartRestorePlanner
{
    private static readonly AudioRole[] AllRoles =
    [
        AudioRole.Console,
        AudioRole.Multimedia,
        AudioRole.Communications,
    ];

    public static RestorePlan BuildPlan(
        RecoveryState state,
        IReadOnlyList<EndpointFormatInfo> activeEndpoints,
        IReadOnlyDictionary<(EndpointFlow Flow, AudioRole Role), string?>? currentDefaults = null,
        IReadOnlyList<AudioRole>? renderRolesToRestore = null,
        IReadOnlyList<AudioRole>? captureRolesToRestore = null)
    {
        var actions = new List<RestoreAction>();
        var warnings = new List<string>();

        var physicalRender = activeEndpoints
            .Where(e => e.Flow == EndpointFlow.Render && !DeviceClassification.IsVirtualCable(e.FriendlyName))
            .ToList();
        var physicalCapture = activeEndpoints
            .Where(e => e.Flow == EndpointFlow.Capture && !DeviceClassification.IsVirtualCable(e.FriendlyName))
            .ToList();

        PlanFlow(
            EndpointFlow.Capture,
            captureRolesToRestore ?? AllRoles,
            state.OriginalCapture,
            physicalCapture,
            currentDefaults,
            actions,
            warnings);

        PlanFlow(
            EndpointFlow.Render,
            renderRolesToRestore ?? AllRoles,
            state.OriginalRender,
            physicalRender,
            currentDefaults,
            actions,
            warnings);

        return new RestorePlan(actions, warnings);
    }

    private static void PlanFlow(
        EndpointFlow flow,
        IReadOnlyList<AudioRole> roles,
        IReadOnlyDictionary<AudioRole, SavedEndpointSnapshot> originals,
        IReadOnlyList<EndpointFormatInfo> physicalCandidates,
        IReadOnlyDictionary<(EndpointFlow Flow, AudioRole Role), string?>? currentDefaults,
        List<RestoreAction> actions,
        List<string> warnings)
    {
        foreach (var role in roles)
        {
            if (physicalCandidates.Count == 0)
            {
                warnings.Add($"No active physical {flow} endpoints available to restore {role}.");
                continue;
            }

            // If Windows currently points to a valid active physical device (e.g., user connected
            // Bluetooth headphones mid-call while in Calls Only), keep it instead of yanking audio away.
            if (currentDefaults is not null
                && currentDefaults.TryGetValue((flow, role), out var currentId)
                && !string.IsNullOrWhiteSpace(currentId))
            {
                var currentPhysical = physicalCandidates.FirstOrDefault(e =>
                    string.Equals(e.Id, currentId, StringComparison.OrdinalIgnoreCase));
                if (currentPhysical is not null)
                {
                    // Check whether it actually changed from the saved original
                    if (!originals.TryGetValue(role, out var orig)
                        || !string.Equals(orig.Id, currentPhysical.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        actions.Add(new RestoreAction(
                            flow,
                            role,
                            currentPhysical.Id,
                            currentPhysical.FriendlyName,
                            "Kept currently active physical device (changed while active)."));
                        continue;
                    }

                    // Already matches original active physical endpoint — no-op / confirmed
                    continue;
                }
            }

            if (originals.TryGetValue(role, out var saved))
            {
                // 1. Exact ID match if still active and physical
                var byId = physicalCandidates.FirstOrDefault(e =>
                    string.Equals(e.Id, saved.Id, StringComparison.OrdinalIgnoreCase));
                if (byId is not null)
                {
                    actions.Add(new RestoreAction(flow, role, byId.Id, byId.FriendlyName, "Restored original endpoint ID."));
                    continue;
                }

                // 2. Same ContainerId match (ignores built-in generic all-F container ID when ambiguous)
                if (!string.IsNullOrWhiteSpace(saved.ContainerId)
                    && !string.Equals(saved.ContainerId, "00000000-0000-0000-ffff-ffffffffffff", StringComparison.OrdinalIgnoreCase))
                {
                    var byContainer = physicalCandidates.FirstOrDefault(e =>
                        string.Equals(e.ContainerId, saved.ContainerId, StringComparison.OrdinalIgnoreCase));
                    if (byContainer is not null)
                    {
                        actions.Add(new RestoreAction(
                            flow,
                            role,
                            byContainer.Id,
                            byContainer.FriendlyName,
                            "Original ID missing; matched active physical endpoint by ContainerId."));
                        continue;
                    }
                }

                // 3. Friendly-name match (BT re-pair / USB port swap)
                if (!string.IsNullOrWhiteSpace(saved.FriendlyName) && !DeviceClassification.IsVirtualCable(saved.FriendlyName))
                {
                    var byName = physicalCandidates.FirstOrDefault(e =>
                        string.Equals(e.FriendlyName, saved.FriendlyName, StringComparison.OrdinalIgnoreCase));
                    if (byName is not null)
                    {
                        actions.Add(new RestoreAction(
                            flow,
                            role,
                            byName.Id,
                            byName.FriendlyName,
                            "Original ID missing; matched active physical endpoint by FriendlyName."));
                        continue;
                    }
                }
            }

            // 4. Final safe fallback: first active physical endpoint (never a virtual cable!)
            var fallback = physicalCandidates[0];
            warnings.Add($"Original {flow}/{role} unavailable; falling back to '{fallback.FriendlyName}'.");
            actions.Add(new RestoreAction(
                flow,
                role,
                fallback.Id,
                fallback.FriendlyName,
                "Original endpoint unavailable or virtual; fell back to active physical endpoint."));
        }
    }
}
