using System.Net;
using System.Text;
using System.Text.Json;
using Antiphon.Review.Extensions.Mcp;
using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Review.Extensions.Mcp.Tests;

[Category("Unit")]
public sealed class McpReviewExtensionBackendTests
{
    private static readonly ReviewExtensionRequest Request = new(
        new Dictionary<string, JsonElement> { ["service"] = JsonSerializer.SerializeToElement("billing") },
        new("repo", 2, "base", "head", 1));

    [Test]
    [Arguments("ok")]
    [Arguments("tool-error")]
    [Arguments("response-too-large")]
    public async Task Calls_only_the_configured_tool_with_named_arguments(string expected)
    {
        var fake = new FakeMcpServer(expected);
        var backend = Backend(fake, "catalog.example.invalid");
        var result = await backend.InvokeAsync("owners", Request, CancellationToken.None);

        result.Status.ShouldBe(expected);
        fake.Methods.ShouldBe(["initialize", "notifications/initialized", "tools/call"]);
        if (expected == "ok")
            result.Value!.Value.GetProperty("team").GetString().ShouldBe("payments");
        else
            result.Value.ShouldBeNull();
    }

    [Test]
    public async Task An_unlisted_host_is_rejected_before_connecting()
    {
        var fake = new FakeMcpServer("ok");
        var result = await Backend(fake, "other.example.invalid").InvokeAsync("owners", Request, CancellationToken.None);
        result.Status.ShouldBe("invalid-configuration");
        fake.Methods.ShouldBeEmpty();
    }

    private static McpReviewExtensionBackend Backend(FakeMcpServer fake, string host) => new(new SettingsMonitor(new()
    {
        McpAllowedHosts = [host],
        McpServers = { ["catalog"] = "https://catalog.example.invalid/mcp" },
        Extensions = { ["owners"] = new() { Server = "catalog", Tool = "get_owner" } },
    })) { CreateHandler = () => fake };

    private sealed class SettingsMonitor(McpReviewExtensionSettings value) : IOptionsMonitor<McpReviewExtensionSettings>
    {
        public McpReviewExtensionSettings CurrentValue => value;
        public McpReviewExtensionSettings Get(string? name) => value;
        public IDisposable? OnChange(Action<McpReviewExtensionSettings, string?> listener) => null;
    }

    private sealed class FakeMcpServer(string outcome) : HttpMessageHandler
    {
        public List<string> Methods { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Method.ShouldBe(HttpMethod.Post);
            request.RequestUri!.AbsoluteUri.ShouldBe("https://catalog.example.invalid/mcp");
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var message = json.RootElement;
            var method = message.GetProperty("method").GetString()!;
            Methods.Add(method);
            if (method == "notifications/initialized")
                return new(HttpStatusCode.Accepted);

            var id = message.GetProperty("id").GetRawText();
            if (method == "initialize")
                return Response(id, """
                    {"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"test","version":"1"}}
                    """);

            method.ShouldBe("tools/call");
            var parameters = message.GetProperty("params");
            parameters.GetProperty("name").GetString().ShouldBe("get_owner");
            parameters.GetProperty("arguments").GetRawText().ShouldBe("""{"service":"billing"}""");
            return outcome switch
            {
                "tool-error" => Response(id, """{"isError":true,"content":[{"type":"text","text":"failure"}]}"""),
                "response-too-large" => Response(id, new string(' ', 33 * 1024)),
                _ => Response(id, """{"content":[],"structuredContent":{"team":"payments"}}"""),
            };
        }

        private static HttpResponseMessage Response(string id, string result) => new(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"jsonrpc":"2.0","id":{{id}},"result":{{result}}}""", Encoding.UTF8, "application/json"),
        };
    }
}
