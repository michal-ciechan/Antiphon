using Antiphon.Messaging;
using Antiphon.Messaging.Client;

namespace Antiphon.Tests.Application;

/// <summary>Accepts every message and runs <see cref="OnFirstSend"/> with the first: another writer that changes the
/// row between a notifier's message and its stamp.</summary>
internal sealed class FirstSendProducer : IAntiphonMessagingProducer
{
    public List<ChannelReply> Sent { get; } = [];
    public Func<ChannelReply, Task>? OnFirstSend { get; set; }

    public async Task SendAsync(ChannelReply reply, CancellationToken cancellationToken = default)
    {
        Sent.Add(reply);
        if (Sent.Count == 1 && OnFirstSend is { } first)
            await first(reply);
    }
}
