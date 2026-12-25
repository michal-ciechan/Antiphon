namespace Antiphon.Checkpoints;

public sealed class CheckpointLineModel
{
    public string Name { get; init; } = "";
    public string Commit { get; init; } = new string('0', 40);
    public string Build { get; init; } = "ok";
    public string? Cache { get; init; }
    public string Filter { get; init; } = "";
    public string? Executed { get; init; }
    public string? Passed { get; init; }
    public string? Failed { get; init; }
    public string? Skipped { get; init; }
    public string? Trx { get; init; }
    internal string? TrxSha256 { get; init; }
    public string Slot { get; init; } = "unavailable";
    public string? SlotReason { get; init; }
    public int WaitedSeconds { get; init; }
    public int Reruns { get; init; }
    public int? ExitCode { get; init; }
    public string? Timeout { get; init; }
    public bool Command { get; init; }
    public SourceEvidence Source { get; init; } = new();
    public RepeatEvidence? Repeat { get; init; }
}

public static class CheckpointLine
{
    public static string Format(CheckpointLineModel model)
    {
        var executed = model.Executed ?? (model.Command || model.Timeout is not null ? "n/a" : "0");
        var passed = model.Passed ?? (model.Command || model.Timeout is not null ? "n/a" : "0");
        var failed = model.Failed ?? (model.Command || model.Timeout is not null ? "n/a" : "0");
        var skipped = model.Skipped ?? (model.Command || model.Timeout is not null ? "n/a" : "0");
        var trx = model.Trx ?? "n/a";
        var cache = string.IsNullOrEmpty(model.Cache) ? "" : " cache=" + model.Cache;
        var line =
            $"CHECKPOINT {model.Name} commit={model.Commit} build={model.Build}{cache} filter={model.Filter} " +
            $"executed={executed} passed={passed} failed={failed} skipped={skipped} trx={trx}";
        if (model.Timeout is not null)
            line += " timeout=" + model.Timeout;
        if (model.Command && model.ExitCode is int code)
            line += " exit=" + code;
        line += $" slot={model.Slot} waited={model.WaitedSeconds}s";
        if (!string.IsNullOrWhiteSpace(model.SlotReason))
            line += " slot-reason=" + model.SlotReason;
        if (model.Reruns > 0)
            line += " reruns=" + model.Reruns;
        if (model.Repeat is { } repeat)
            line += $" repeat={repeat.Requested} repetitions={repeat.Passed}/{repeat.Requested} hostInvocations={repeat.HostInvocations}";
        var start = model.Source.Start;
        line += $" dirty={(start.DirtyFiles is int count ? count.ToString() : "unknown")}" +
            $" source={SourceEvidence.Token(start)} sourceState={model.Source.State} buildSource={model.Source.BuildSource}";
        if (model.Source.SourceMode is { } mode)
            line += " sourceMode=" + mode;
        if (model.Source.CleanSource)
            line += " cleanSource=true externalInputs=" + (model.Source.ExternalInputs?.Digest ?? "missing");
        if (model.TrxSha256 is { } digest) line += " trxSha256=" + digest;
        return line;
    }
}
