using Antiphon.Nightly;

namespace Antiphon.Tests.Scripts;

/// <summary>A recording Task Scheduler: the registered definitions by name and every call in order.</summary>
internal sealed class RecordingTasks : IScheduledTaskRegistry
{
    public Dictionary<string, ScheduledTaskDefinition?> Registered { get; } = new(StringComparer.Ordinal);
    public List<string> Calls { get; } = [];

    public bool Exists(string name) => Registered.ContainsKey(name);

    public bool Disabled(string name) => Registered.TryGetValue(name, out var definition) && definition is { Enabled: false };

    public void Delete(string name)
    {
        Calls.Add("delete " + name);
        Registered.Remove(name);
    }

    public void Register(ScheduledTaskDefinition definition)
    {
        Calls.Add("register " + definition.Name);
        Registered[definition.Name] = definition;
    }
}
