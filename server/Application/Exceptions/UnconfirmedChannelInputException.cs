namespace Antiphon.Server.Application.Exceptions;

internal sealed class UnconfirmedChannelInputException()
    : ConflictException("An earlier channel delivery still owns input on this session.", "channel_input_unconfirmed");
