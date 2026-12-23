using System;
using System.IO.Abstractions;
using System.Linq;
using System.Net.Http;
using Antiphon.Nightly;

namespace Antiphon.Scripts;

internal static class TimingCommand
{
    internal static int Run(string[] args)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(OperatorApi.Base(Environment.GetEnvironmentVariable("ANTIPHON_API")) + "/"),
            Timeout = TimeSpan.FromSeconds(5),
            MaxResponseContentBufferSize = 512 * 1024,
        };
        var task = Environment.GetEnvironmentVariable("ANTIPHON_TASK_TOKEN");
        if (!string.IsNullOrWhiteSpace(task))
            client.DefaultRequestHeaders.Add(OperatorApi.TaskTokenHeader, task);
        else
        {
            var token = OperatorApi.ReadToken(new FileSystem(), OperatorCommands.OperatorTokenFile(), out _);
            if (token != null) client.DefaultRequestHeaders.Add(OperatorApi.OperatorTokenHeader, token);
        }
        return Nightly.TimingCommand.RunAsync(args.Skip(1).ToArray(), client, TimeProvider.System, Console.Out, Console.Error, default)
            .GetAwaiter().GetResult();
    }
}
