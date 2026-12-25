// GitHub #239: Antiphon dogfoods its after-merge model. The nightly and rc lanes post their result as a test run on the SHA they
// qualified (POST /api/test-runs), and the deploy commands and promote-release post what they deployed or released
// (POST /api/deployments), with the operator token (ANTIPHON_OPERATOR_TOKEN_FILE, else %LOCALAPPDATA%\Antiphon\operator-token; never
// printed) to ANTIPHON_API (else http://localhost:17202). Best effort: a report never fails the command that sends it, and
// ANTIPHON_AFTER_MERGE_REPORT=0 turns it off. The repo is ANTIPHON_AFTER_MERGE_REPO, else this repository. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Abstractions;
using System.Text.Json.Nodes;

namespace Antiphon.Nightly
{
    /// <summary>The after-merge reports the scripts send to the Antiphon API.</summary>
    public static class AfterMergeReport
    {
        /// <summary>This repository, when ANTIPHON_AFTER_MERGE_REPO is unset.</summary>
        public const string DefaultRepo = "michal-ciechan/Antiphon";

        public const string TestRunsRoute = "/api/test-runs";

        public const string DeploymentsRoute = "/api/deployments";

        /// <summary>The repo the reports name.</summary>
        public static string Repo(Func<string, string> variables)
        {
            var repo = variables?.Invoke("ANTIPHON_AFTER_MERGE_REPO");
            return string.IsNullOrWhiteSpace(repo) ? DefaultRepo : repo.Trim();
        }

        /// <summary>True when ANTIPHON_AFTER_MERGE_REPORT is 0 (or false / off).</summary>
        public static bool Off(Func<string, string> variables)
        {
            var value = (variables?.Invoke("ANTIPHON_AFTER_MERGE_REPORT") ?? "").Trim();
            return value == "0" || string.Equals(value, "false", StringComparison.OrdinalIgnoreCase) || string.Equals(value, "off", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The operator token file: ANTIPHON_OPERATOR_TOKEN_FILE, else %LOCALAPPDATA%\Antiphon\operator-token.</summary>
        public static string TokenPath(Func<string, string> variables)
        {
            var path = variables?.Invoke("ANTIPHON_OPERATOR_TOKEN_FILE");
            if (!string.IsNullOrWhiteSpace(path)) return path;
            var local = variables?.Invoke("LOCALAPPDATA");
            return string.IsNullOrWhiteSpace(local) ? "" : System.IO.Path.Combine(local, "Antiphon", "operator-token");
        }

        /// <summary>A test run on a SHA: the lane's name (rc, nightly), passed or failed, the release and the run id.</summary>
        public static JsonObject TestRun(string repo, string name, string sha, bool passed, string release, string externalId, string summary)
        {
            return new JsonObject
            {
                ["repo"] = repo, ["name"] = name, ["sha"] = sha, ["status"] = passed ? "passed" : "failed", ["release"] = Blank(release),
                ["source"] = "nightly", ["externalId"] = Blank(externalId), ["summary"] = Blank(summary),
            };
        }

        /// <summary>A deployment of a SHA to an environment, succeeded or failed.</summary>
        public static JsonObject Deployment(string repo, string environment, string sha, bool succeeded, string release, string externalId,
            string startedBy, string note)
        {
            return new JsonObject
            {
                ["repo"] = repo, ["environment"] = environment, ["sha"] = sha, ["status"] = succeeded ? "succeeded" : "failed",
                ["release"] = Blank(release), ["externalId"] = Blank(externalId), ["startedBy"] = Blank(startedBy), ["note"] = Blank(note),
            };
        }

        /// <summary>Posts one report; never throws. The answer is one line for the log (it never holds the token).</summary>
        public static string Post(NightlyReportHttp http, IFileSystem files, Func<string, string> variables, string route, JsonObject body)
        {
            if (Off(variables)) return "after-merge report: off (ANTIPHON_AFTER_MERGE_REPORT=0)";
            if (http == null || files == null) return "after-merge report skipped: no HTTP";
            var sha = body?["sha"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(sha)) return "after-merge report skipped: no SHA";
            try
            {
                var token = OperatorApi.ReadToken(files, TokenPath(variables), out var refusal);
                if (token == null) return "after-merge report skipped: " + refusal;
                var headers = new Dictionary<string, string>(StringComparer.Ordinal) { [OperatorApi.OperatorTokenHeader] = token };
                var answer = http("POST", OperatorApi.Base(variables?.Invoke("ANTIPHON_API")) + route, headers, OperatorApi.Json(body));
                return OperatorApi.Succeeded(answer)
                    ? "after-merge report: POST " + route + " ok"
                    : "after-merge report: POST " + route + " failed: " + Cap(OperatorApi.Failure(answer), 300);
            }
            catch (Exception e)
            {
                return "after-merge report: POST " + route + " failed: " + Cap(e.Message, 300);
            }
        }

        /// <summary>The checkout's HEAD SHA (git rev-parse HEAD), or null.</summary>
        public static string HeadSha(string checkout)
        {
            if (string.IsNullOrWhiteSpace(checkout)) return null;
            try
            {
                var start = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                start.ArgumentList.Add("-C");
                start.ArgumentList.Add(checkout);
                start.ArgumentList.Add("rev-parse");
                start.ArgumentList.Add("HEAD");
                using var process = Process.Start(start);
                if (process == null) return null;
                var text = process.StandardOutput.ReadToEnd().Trim();
                if (!process.WaitForExit(15000))
                {
                    try { process.Kill(true); } catch (InvalidOperationException) { }
                    return null;
                }
                return process.ExitCode == 0 && text.Length >= 7 ? text : null;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException)
            {
                return null;
            }
        }

        private static string Blank(string text) => string.IsNullOrWhiteSpace(text) ? null : text;

        private static string Cap(string text, int max) => text == null || text.Length <= max ? text : text.Substring(0, max);
    }
}
