using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

// One connection, serialized by the writer gate. The regular heartbeat also advances
// idle hours. Never retain payloads, request ids, arbitrary event names or headers.
internal sealed class PhoneHomeTraffic(PhoneHomeWireStream wire, long epoch, TimeProvider clock, ILogger logger)
{
    private readonly Dictionary<string, (long Events, long Frames, long Json, long Wire)> _kinds = new();
    private long _start = clock.GetTimestamp();
    private long _events, _frames, _jsonBytes, _wireBytes, _largestFrame;
    private int _largestJson;

    public long Written => wire.Written;

    public void Record(PhoneHomeFrame frame, int jsonBytes, long before) =>
        Record(frame.Kind == PhoneHomeFrameKind.Result && frame.Operation is { } op
            ? op.ToString() : frame.Kind.ToString(), 0, jsonBytes, before);

    public void RecordEvents(string name, int count, int jsonBytes, long before) =>
        Record(name is SessionRunnerEventNames.SessionTranscript or SessionRunnerEventNames.SessionOutput
            ? name : "OtherEvent", count, jsonBytes, before);

    private void Record(string kind, int events, int jsonBytes, long before)
    {
        var written = wire.Written - before;
        var prior = _kinds.GetValueOrDefault(kind);
        _kinds[kind] = (prior.Events + events, prior.Frames + 1, prior.Json + jsonBytes, prior.Wire + written);
        _events += events;
        _frames++;
        _jsonBytes += jsonBytes;
        _wireBytes += written;
        _largestJson = Math.Max(_largestJson, jsonBytes);
        _largestFrame = Math.Max(_largestFrame, written);

        var now = clock.GetTimestamp();
        if (clock.GetElapsedTime(_start, now) < TimeSpan.FromHours(1)) return;
        logger.LogInformation(
            "Phone-home hourly epoch={Epoch} events={Events} frames={Frames} jsonBytes={JsonBytes} wireBytes={WireBytes} largestJsonBytes={LargestJsonBytes} largestFrameBytes={LargestFrameBytes} events/frames/json/wire={Kinds}",
            epoch, _events, _frames, _jsonBytes, _wireBytes, _largestJson, _largestFrame,
            string.Join(" ", _kinds.Select(k => $"{k.Key}={k.Value.Events}/{k.Value.Frames}/{k.Value.Json}/{k.Value.Wire}")));
        _start = now;
        _events = _frames = _jsonBytes = _wireBytes = _largestFrame = _largestJson = 0;
        _kinds.Clear();
    }
}
