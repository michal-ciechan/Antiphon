// GH-56: close a review run from a shell. The CLI runs it as `antiphon-scripts review-run close ...` (scripts/antiphon
// review-run on sh, scripts\antiphon.cmd on Windows).
//
//   review-run close <runId> [--reason <text> | --reason-file <path>]
//       POST /api/review-runs/{runId}/close with {"reason": "<trimmed text>"}, or {} without a reason (the server then
//       records "closed by <viewer>"). The reason is at most 2000 characters, the server's limit.
//
// The request sends X-Antiphon-Task-Token from ANTIPHON_TASK_TOKEN when it is set (the CLI passes it in); the token is a
// header only, never printed. With review sign-in on, the server answers 401 sign_in_required to a caller without a
// review session, and that answer is passed on. The answer is printed as one compact JSON line. Exit 0 closed; 1 a
// refused value, a missing reason file or a failed request (one stderr line); usage errors are NightlyUsageException
// (the CLI's exit 2). ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO.Abstractions;
using System.Linq;
using System.Text.Json.Nodes;

namespace Antiphon.Nightly
{
    /// <summary>The review-run command's options.</summary>
    public sealed class ReviewRunCloseOptions
    {
        /// <summary>The CLI's usage line.</summary>
        public const string Usage = "review-run close <runId> [--reason <text> | --reason-file <path>]";

        /// <summary>The run, in its canonical form.</summary>
        public Guid RunId { get; init; }

        /// <summary>The reason, as given; empty: none or a file.</summary>
        public string Reason { get; init; } = "";

        /// <summary>The file that holds the reason; empty: none.</summary>
        public string ReasonFile { get; init; } = "";

        /// <summary>The API base (ANTIPHON_API), without a trailing slash.</summary>
        public string Api { get; init; } = OperatorApi.DefaultApi;

        /// <summary>The task token (ANTIPHON_TASK_TOKEN); empty: no token header.</summary>
        public string TaskToken { get; init; } = "";

        /// <summary>GitHub #167: the BYOA key (ANTIPHON_API_KEY); empty: no key header.</summary>
        public string ApiKey { get; init; } = "";

        /// <summary>GitHub #167: the bearer token (ANTIPHON_TOKEN); empty: no Authorization header.</summary>
        public string BearerToken { get; init; } = "";

        /// <summary>The verb, the run id and the flags after the command name; the API and the tokens come from the CLI.</summary>
        public static ReviewRunCloseOptions Parse(IReadOnlyList<string> arguments, string api, string taskToken, string apiKey = null,
            string bearerToken = null)
        {
            var verb = arguments != null && arguments.Count > 0 ? arguments[0] ?? "" : "";
            if (verb != "close") throw new NightlyUsageException("the first argument is the verb: close, not '" + verb + "'");
            if (arguments.Count < 2 || arguments[1] == null || arguments[1].StartsWith("--", StringComparison.Ordinal))
                throw new NightlyUsageException("close needs the run id: review-run close <runId>");
            if (!Guid.TryParse(arguments[1], out var runId)) throw new NightlyUsageException("the run id must be a GUID, not '" + arguments[1] + "'");
            var flags = NightlyArgs.Parse(arguments.Skip(2).ToArray(), new[] { "--reason", "--reason-file" }, Array.Empty<string>());
            if (flags.Has("--reason") && flags.Has("--reason-file")) throw new NightlyUsageException("use --reason or --reason-file, not both");
            return new ReviewRunCloseOptions
            {
                RunId = runId,
                Reason = flags.Value("--reason", ""),
                ReasonFile = flags.Value("--reason-file", ""),
                Api = OperatorApi.Base(api),
                TaskToken = taskToken ?? "",
                ApiKey = apiKey ?? "",
                BearerToken = bearerToken ?? "",
            };
        }
    }

    /// <summary>The explicit close of a review run (GH-56).</summary>
    public static class ReviewRunClose
    {
        /// <summary>The request's deadline.</summary>
        public static readonly TimeSpan Deadline = TimeSpan.FromMinutes(2);

        /// <summary>The longest close reason (ReviewService.MaxCloseReasonLength).</summary>
        public const int MaxReasonLength = 2000;

        /// <summary>Posts the close once: the answer on host.Out and exit 0, or 1 after one line on host.Error.</summary>
        public static int Run(ReviewRunCloseOptions options, NightlyHost host, IFileSystem files, NightlyReportHttp http)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (host == null) throw new ArgumentNullException(nameof(host));
            if (files == null) throw new ArgumentNullException(nameof(files));
            if (http == null) throw new ArgumentNullException(nameof(http));

            var reason = options.Reason ?? "";
            if (options.ReasonFile.Length > 0)
            {
                var file = files.Path.GetFullPath(options.ReasonFile);
                if (!files.File.Exists(file)) return Refuse(host, "review-run: --reason-file " + options.ReasonFile + " does not exist.");
                reason = files.File.ReadAllText(file);
            }
            reason = reason.Trim();
            if (reason.Length > MaxReasonLength) return Refuse(host, "review-run: a close reason is at most " + MaxReasonLength + " characters.");

            var headers = new ReviewApiAuth { TaskToken = options.TaskToken, ApiKey = options.ApiKey, BearerToken = options.BearerToken }.Headers();
            var body = new JsonObject();
            if (reason.Length > 0) body["reason"] = reason;
            var path = "/api/review-runs/" + options.RunId.ToString("D") + "/close";

            NightlyReportHttpResponse answer;
            try
            {
                answer = http("POST", options.Api + path, headers, OperatorApi.Json(body));
            }
            catch (Exception e)
            {
                // A transport failure: no status. The exception text names the address, never a header.
                return Refuse(host, "Antiphon POST " + path + " failed: " + e.Message);
            }
            if (!OperatorApi.Succeeded(answer)) return Refuse(host, "Antiphon POST " + path + " failed: " + OperatorApi.Failure(answer));
            JsonNode parsed;
            try
            {
                parsed = string.IsNullOrWhiteSpace(answer.Body) ? null : JsonNode.Parse(answer.Body);
            }
            catch (System.Text.Json.JsonException e)
            {
                return Refuse(host, "Antiphon POST " + path + " answered with a body that is not JSON: " + e.Message);
            }
            host.Out.WriteLine(OperatorApi.Json(parsed));
            return 0;
        }

        private static int Refuse(NightlyHost host, string message)
        {
            host.Error.WriteLine(message);
            return 1;
        }
    }
}
