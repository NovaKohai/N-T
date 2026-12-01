using NT.Core;

namespace NT.App;

/// <summary>Turns an accepted capture dialog into a job. The dialog's request already carries the folder the user confirmed (or null = the engine's
/// category folder), so Start now, Add to queue and Schedule all save exactly where the dialog said.</summary>
public static class CaptureCommit
{
    /// <summary>Null when the dialog was not accepted with a valid action.</summary>
    public static async Task<DownloadJob?> AddAsync(DownloadManager manager, DownloadOptionsDialog dialog)
    {
        if (dialog.Request is null) return null;
        if (dialog.DesiredConcurrency.HasValue) manager.MaxConcurrentDownloads = dialog.DesiredConcurrency.Value;
        var limit = dialog.SpeedLimit;
        DownloadJob job;
        switch (dialog.UserAction)
        {
            case DownloadOptionsDialog.DialogAction.StartNow:
            {
                var req = dialog.Request with { QueueId = null };
                job = await manager.AddScheduledAsync(req, null, startPaused: limit.HasValue);
                if (limit.HasValue)
                {
                    manager.SetSpeedLimit(job.Id, limit);
                    manager.Resume(job.Id);
                }
                break;
            }
            case DownloadOptionsDialog.DialogAction.Queue:
            {
                var qId = string.IsNullOrWhiteSpace(dialog.Request.QueueId) ? DownloadManager.MainQueueId : dialog.Request.QueueId;
                var req = dialog.Request with { QueueId = qId };
                job = await manager.AddScheduledAsync(req, null, startPaused: limit.HasValue);
                if (limit.HasValue)
                {
                    manager.SetSpeedLimit(job.Id, limit);
                    var targetQ = manager.Queues.FirstOrDefault(q => string.Equals(q.Id, qId, StringComparison.Ordinal));
                    if (targetQ is { IsRunning: true }) manager.StartQueue(qId);
                }
                break;
            }
            case DownloadOptionsDialog.DialogAction.Schedule:
                job = await manager.AddScheduledAsync(dialog.Request, dialog.ScheduledAt, startPaused: limit.HasValue);
                if (limit.HasValue)
                {
                    manager.SetSpeedLimit(job.Id, limit);
                    if (dialog.ScheduledAt.HasValue) manager.Schedule(job.Id, dialog.ScheduledAt.Value);
                    else manager.Resume(job.Id);
                }
                else if (dialog.ScheduledAt.HasValue) manager.Schedule(job.Id, dialog.ScheduledAt.Value);
                break;
            default: return null;
        }
        return job;
    }

    /// <summary>Only downloads that start right now open the window; queued-with-limit and scheduled ones stay quiet.</summary>
    public static bool StartsNow(DownloadOptionsDialog dialog) =>
        dialog.UserAction == DownloadOptionsDialog.DialogAction.StartNow;
}
