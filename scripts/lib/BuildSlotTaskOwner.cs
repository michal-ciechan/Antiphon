#nullable enable
using System;
using System.Text.Json;

namespace Antiphon.Build
{
    // Warm reuse transfers the task token's binding. The process's launch-time task ID never changes.
    internal static class BuildSlotTaskOwner
    {
        public const string TokenHeader = "X-Antiphon-Task-Token";

        public static Uri? LookupUri(string? api, string? sessionId, string? token)
        {
            if (!Guid.TryParse(sessionId, out var session) || string.IsNullOrWhiteSpace(token)
                || !Uri.TryCreate(api, UriKind.Absolute, out var origin) || origin.Scheme is not ("http" or "https")
                || !string.IsNullOrEmpty(origin.UserInfo))
                return null;
            return new Uri(origin, "/api/agent-tasks/build-slot-owner/" + session.ToString("D"));
        }

        public static string? ReadId(string? body)
        {
            try
            {
                var id = JsonSerializer.Deserialize<Guid>(body ?? "");
                return id == Guid.Empty ? null : id.ToString("D");
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
