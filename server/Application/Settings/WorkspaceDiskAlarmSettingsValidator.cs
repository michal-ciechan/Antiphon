using Antiphon.Server.Application.Services;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

public sealed class WorkspaceDiskAlarmSettingsValidator : IValidateOptions<WorkspaceDiskAlarmSettings>
{
    public ValidateOptionsResult Validate(string? name, WorkspaceDiskAlarmSettings options)
    {
        var failures = new List<string>();
        if (options.UsedPercent is < WorkspaceDiskAlarmSettings.MinUsedPercent or > WorkspaceDiskAlarmSettings.MaxUsedPercent)
            failures.Add($"WorkspaceDiskAlarm:UsedPercent must be between {WorkspaceDiskAlarmSettings.MinUsedPercent} and {WorkspaceDiskAlarmSettings.MaxUsedPercent}.");
        if (options.SampleFreshMinutes is < 1 or > WorkspaceDiskAlarmSettings.MaxSampleFreshMinutes)
            failures.Add($"WorkspaceDiskAlarm:SampleFreshMinutes must be between 1 and {WorkspaceDiskAlarmSettings.MaxSampleFreshMinutes}.");
        if (options.MinFreeGiB is < 0 or > WorkspaceDiskAlarmSettings.MaxMinFreeGiB)
            failures.Add($"WorkspaceDiskAlarm:MinFreeGiB must be between 0 and {WorkspaceDiskAlarmSettings.MaxMinFreeGiB}.");
        if (options.WarnFreeGiB is < 0 or > WorkspaceDiskAlarmSettings.MaxMinFreeGiB)
            failures.Add($"WorkspaceDiskAlarm:WarnFreeGiB must be between 0 and {WorkspaceDiskAlarmSettings.MaxMinFreeGiB}.");
        if (options.HoldFreeGiB is < 0 or > WorkspaceDiskAlarmSettings.MaxMinFreeGiB)
            failures.Add($"WorkspaceDiskAlarm:HoldFreeGiB must be between 0 and {WorkspaceDiskAlarmSettings.MaxMinFreeGiB}.");
        foreach (var (runnerId, volume) in options.Runners ?? [])
        {
            if (string.IsNullOrWhiteSpace(runnerId))
                failures.Add("WorkspaceDiskAlarm:Runners has a blank runner id.");
            // CARD-2639 D-1: the desktop is alarmed under its canonical key only. The lookup is ordinal, so
            // another desktop alias would silently alarm nothing.
            else if (WorkspaceDiskPressure.IsNonCanonicalDesktopKey(runnerId))
                failures.Add($"WorkspaceDiskAlarm:Runners must list the desktop as '{RunnerPlatformWire.DesktopId}', not '{runnerId}'.");
            if (string.IsNullOrWhiteSpace(volume) || !volume.StartsWith('/') && !WorkspaceDiskPressure.IsDriveRoot(volume))
                failures.Add($"WorkspaceDiskAlarm:Runners:{runnerId} must be an absolute Linux volume path or a Windows drive root such as C:\\.");
        }
        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }
}
