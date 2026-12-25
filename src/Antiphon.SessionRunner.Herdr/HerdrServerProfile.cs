namespace Antiphon.SessionRunner;

/// <summary>Knowledge belongs to one validated peer, across its short-lived RPC connections.</summary>
internal sealed class HerdrServerProfile(string endpoint, HerdrServerInfo info)
{
    private readonly HashSet<string> _unsupported = new(StringComparer.Ordinal);
    internal HerdrServerInfo Info => info;
    internal bool ReplaysClosedPanes => HerdrProtocols.ReplaysClosedPanes(info.Protocol);
    internal HerdrServerCapabilities? Capabilities => info.Capabilities;

    internal bool Matches(string path, string? instanceId) =>
        instanceId is not null && instanceId == info.InstanceId && path == endpoint;

    internal bool CanReuse(string path, HerdrServerInfo next) =>
        Matches(path, next.InstanceId) && next == info;

    internal void RequireAvailable(string method)
    {
        lock (_unsupported)
            if (_unsupported.Contains(method))
                throw new HerdrApiException("unknown_method", "The validated server does not support this method.");
    }

    // Never remember arbitrary raw method names. Ping always goes to the wire.
    internal static bool CanLearn(string method) => method is
        "workspace.get" or "workspace.list" or "workspace.create" or "workspace.report_metadata" or
        "tab.get" or "tab.list" or "tab.create" or "tab.rename" or "tab.close" or
        "pane.split" or "pane.rename" or "pane.report_metadata" or "pane.report_agent_session" or
        "pane.get" or "pane.list" or "pane.process_info" or "pane.read" or "pane.send_text" or
        "pane.send_keys" or "pane.close" or "agent.start" or "agent.list" or "agent.rename" or "events.subscribe";

    internal void LearnUnsupported(string method)
    {
        if (CanLearn(method))
            lock (_unsupported) _unsupported.Add(method);
    }

    internal string[] UnsupportedMethods()
    {
        lock (_unsupported) return _unsupported.Order(StringComparer.Ordinal).ToArray();
    }
}
