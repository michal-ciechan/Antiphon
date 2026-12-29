using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>Sends one loud ping each time a task enters Blocked, then records that the human was told.</summary>
public sealed class BlockedTaskNotifier
{
    private readonly IBlockedTaskNotifierStore _store;
    private readonly IUnitOfWork _work;
    private readonly AttentionService _attention;
    private readonly ChatChannelService _channels;
    private readonly DigestSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<BlockedTaskNotifier> _logger;

    public BlockedTaskNotifier(IBlockedTaskNotifierStore store, IUnitOfWork work, AttentionService attention, ChatChannelService channels,
        IOptions<DigestSettings> settings, TimeProvider time, ILogger<BlockedTaskNotifier> logger)
    { _store = store; _work = work; _attention = attention; _channels = channels; _settings = settings.Value; _time = time; _logger = logger; }

    public async Task SweepAsync(CancellationToken ct)
    {
        if (!_settings.WakeOnBlocked) return;
        var channelIds = await _store.ListDigestChannelIdsAsync(ct);
        if (channelIds.Count == 0) return;
        var blocked = await _store.ListBlockedTasksAsync(ct);
        if (blocked.Count == 0) return;
        var taskIds = blocked.Select(t => t.Id).ToList();
        var events = await _store.ListEventsAsync(taskIds, ct);
        var attention = await _attention.GetAsync(ct);
        var questionsByTask = attention.Items
            .Where(i => i.Kind == AttentionKind.BlockedQuestion && i.TaskId is not null)
            .GroupBy(i => i.TaskId!.Value)
            .ToDictionary(group => group.Key, group => group.First());
        foreach (var task in blocked)
        {
            var latestBlock = events.Where(e => e.AgentTaskId == task.Id && (e.Type == AgentTaskEventType.Blocked || e.Type == AgentTaskEventType.Conflicted))
                .OrderByDescending(e => e.At).FirstOrDefault();
            if (latestBlock is null || events.Any(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.HumanNotified && e.At > latestBlock.At)) continue;
            if (!questionsByTask.TryGetValue(task.Id, out var item)) continue;
            foreach (var channelId in channelIds)
            {
                try
                {
                    await _channels.SendAsync(channelId, AwayDigestFormatter.FormatPing(item), ct);
                    await NotificationReceipt.SaveAsync(_work, _ =>
                    {
                        _store.AddEvent(new AgentTaskEvent
                        {
                            Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.HumanNotified,
                            Detail = channelId.ToString("D"), At = _time.GetUtcNow().UtcDateTime,
                        });
                        return Task.CompletedTask;
                    }, _logger, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // CARD-2866: an unsaved receipt would fail the save of every later task, which is then pinged again.
                    _work.Discard();
                    _logger.LogWarning(ex, "Blocked task ping for {TaskId} to {ChannelId} failed", task.Id, channelId);
                }
            }
        }
    }
}
