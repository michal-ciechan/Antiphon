using System.Runtime.CompilerServices;
using Antiphon.Messaging.Client;

[assembly: TypeForwardedTo(typeof(IAntiphonMessagingProducer))]
[assembly: TypeForwardedTo(typeof(IAntiphonMessagingConsumer))]
[assembly: TypeForwardedTo(typeof(InboundDelivery))]
