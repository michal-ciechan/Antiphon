using System.Runtime.CompilerServices;

namespace Antiphon.Messaging.Client;

/// <summary>
/// GitHub #184: the producer registered when <see cref="AntiphonMessagingOptions.Enabled"/> is false. No Kafka client is
/// built; a send fails at once, naming the switch.
/// </summary>
internal sealed class DisabledAntiphonMessagingProducer : IAntiphonMessagingProducer
{
    internal const string Message = "Antiphon messaging is disabled (AntiphonMessaging:Enabled is false); the reply was not sent.";

    public Task SendAsync(ChannelReply reply, CancellationToken cancellationToken = default) =>
        Task.FromException(new InvalidOperationException(Message));
}

/// <summary>
/// GitHub #184: the consumer registered when <see cref="AntiphonMessagingOptions.Enabled"/> is false. No Kafka client is
/// built; the stream yields nothing and ends only when it is cancelled, so a consuming loop does not spin.
/// </summary>
internal sealed class DisabledAntiphonMessagingConsumer : IAntiphonMessagingConsumer
{
    public async IAsyncEnumerable<ChannelMessage> ConsumeAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        yield break;
    }
}
