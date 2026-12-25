// CARD-2743: the environment of a supervisor started through WMI Win32_Process Create. That start leaves the starter's Job
// Object but does not inherit the starter's environment (WMI gives the child the user's default block), so PATH and the
// rest would be lost. The starter serves its own environment (with the start's additions) once over a named pipe that only
// this user can open (PipeOptions.CurrentUserOnly), and the supervisor replaces its environment with it before anything else
// runs. Only the pipe name is on the command line; no value is printed, logged or written to a file. Plain C#. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Antiphon.Nightly
{
    /// <summary>The one-shot environment handoff from qualification-start-supervisor to a supervisor it started through WMI.</summary>
    public static class QualificationEnvironmentCarry
    {
        /// <summary>The supervise flag that names the pipe.</summary>
        public const string Flag = "--environment-pipe";

        /// <summary>How long each side waits for the other.</summary>
        public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

        /// <summary>A fresh pipe name (not a secret: it is on the supervisor's command line).</summary>
        public static string NewPipeName() => "antiphon-qualification-env-" + Guid.NewGuid().ToString("N");

        /// <summary>The server end: one client, this user only. Listen before the child starts.</summary>
        public static NamedPipeServerStream Listen(string name) =>
            new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);

        /// <summary>Waits up to the timeout for the client (connected: the server's WaitForConnectionAsync), then sends the variables as one JSON object.</summary>
        public static void Send(NamedPipeServerStream server, Task connected, IReadOnlyDictionary<string, string> variables, TimeSpan timeout)
        {
            if (server == null) throw new ArgumentNullException(nameof(server));
            if (connected == null) throw new ArgumentNullException(nameof(connected));
            if (!connected.Wait(timeout)) throw new TimeoutException("the supervisor did not take its environment within " + timeout.TotalSeconds + " s");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(variables);
            server.Write(bytes, 0, bytes.Length);
            server.Flush();
            if (OperatingSystem.IsWindows()) server.WaitForPipeDrain();
        }

        /// <summary>The client end: connects within the timeout and reads the variables to the end; refuses an empty set.</summary>
        public static IReadOnlyDictionary<string, string> Receive(string name, TimeSpan timeout)
        {
            using var client = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.CurrentUserOnly);
            client.Connect((int)timeout.TotalMilliseconds);
            using var buffer = new MemoryStream();
            client.CopyTo(buffer);
            var variables = JsonSerializer.Deserialize<Dictionary<string, string>>(buffer.ToArray());
            if (variables == null || variables.Count == 0) throw new InvalidDataException("the environment pipe carried no variables");
            return variables;
        }

        /// <summary>
        /// Replaces an environment with the carried one: each current name the carried set lacks is removed (set to null),
        /// then every carried name is set. Names compare without case on Windows.
        /// </summary>
        public static void Apply(IReadOnlyDictionary<string, string> carried, IEnumerable<string> currentNames, Action<string, string> set)
        {
            if (carried == null) throw new ArgumentNullException(nameof(carried));
            if (set == null) throw new ArgumentNullException(nameof(set));
            var keep = new HashSet<string>(carried.Keys, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var name in (currentNames ?? Array.Empty<string>()).Where(name => !keep.Contains(name)).ToArray()) set(name, null);
            foreach (var pair in carried) set(pair.Key, pair.Value);
        }
    }
}
