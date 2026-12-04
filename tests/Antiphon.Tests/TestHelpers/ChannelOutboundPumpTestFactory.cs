using Antiphon.Messaging.Client;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

internal static class ChannelOutboundPumpTestFactory
{
    public static ChannelOutboundDeliveryPump Create(AppDbContext db, OutboundConversionTaskRunner runner,
        IChannelOutboundFileStore files, IAntiphonMessagingProducer producer,
        IOptions<AntiphonMessagingOptions> messaging, TimeProvider clock,
        ILogger<ChannelOutboundDeliveryPump> logger,
        IOptions<ChannelOutboundSettings>? outboundSettings = null,
        ChannelReplyPreparation? preparation = null,
        ChannelOutboundFailureRecorder? failures = null,
        ChannelOutboundWorkCursor? cursor = null,
        ChannelOutboundMetadataRepair? repair = null,
        Func<string, Guid, CancellationToken, Task>? barrier = null)
    {
        var work = new EfUnitOfWork(db);
        return new ChannelOutboundDeliveryPump(new ChannelOutboundDeliveryStore(db), work, runner,
            files, producer, messaging, clock, logger,
            failures ?? new ChannelOutboundFailureRecorder(new ChannelOutboundFailureStore(db), work, clock),
            repair ?? new ChannelOutboundMetadataRepair(new ChannelOutboundMetadataStore(db), work,
                new EfRowLocks(db), new EfSetBasedWriter(db), files, clock),
            outboundSettings, preparation, cursor) { ProbeBarrierAsync = barrier };
    }
}
