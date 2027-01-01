using System.IO.Pipelines;
using Antiphon.Observability;
using Microsoft.AspNetCore.Http.Features;

namespace Antiphon.Server.Api.Middleware;

/// <summary>Wrap the application, including compression, rejected requests and fallbacks.</summary>
internal sealed class RequestCostFilter(OperationCosts costs, TimeProvider clock) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(MeasureAsync);
        next(app);
    };

    private async Task MeasureAsync(HttpContext context, RequestDelegate next)
    {
        var started = clock.GetTimestamp();
        var original = context.Features.GetRequiredFeature<IHttpResponseBodyFeature>();
        var body = new CountingBody(original, context.Response);
        context.Features.Set<IHttpResponseBodyFeature>(body);
        costs.BeginRequest();
        var completed = false;
        try
        {
            await next(context);
            completed = true;
        }
        finally
        {
            context.Features.Set(original);
            var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
            var method = context.Request.Method switch
            {
                "GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD" or "OPTIONS" or "TRACE" or "CONNECT"
                    => context.Request.Method,
                _ => "OTHER"
            };
            var status = (completed || context.Response.HasStarted ? context.Response.StatusCode / 100 : 5) switch
            {
                1 => "1xx", 2 => "2xx", 3 => "3xx", 4 => "4xx", 5 => "5xx", _ => "other"
            };
            // ASP.NET owns the duration histogram. The export view retains only these three bounded dimensions.
            if (context.Features.Get<IHttpMetricsTagsFeature>() is { } metrics)
            {
                metrics.Tags.Add(new("route", route));
                metrics.Tags.Add(new("method", method));
                metrics.Tags.Add(new("status_class", status));
            }
            costs.EndRequest(method, route, status, clock.GetElapsedTime(started),
                method == "HEAD" ? 0 : body.Bytes);
        }
    }

    // Forward both write surfaces without staging, buffering or disabling native SendFile.
    private sealed class CountingBody(IHttpResponseBodyFeature inner, HttpResponse response) : Stream, IHttpResponseBodyFeature
    {
        private CountingWriter? _writer;
        public long Bytes { get; private set; }
        public Stream Stream => this;
        public PipeWriter Writer => _writer ??= new CountingWriter(inner.Writer, this);
        public void DisableBuffering() => inner.DisableBuffering();
        public Task StartAsync(CancellationToken cancellationToken) => inner.StartAsync(cancellationToken);
        public Task CompleteAsync() => inner.CompleteAsync();
        public async Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken)
        {
            await inner.SendFileAsync(path, offset, count, cancellationToken);
            Bytes += count ?? response.ContentLength ?? 0;
        }

        public override bool CanWrite => inner.Stream.CanWrite;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => inner.Stream.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.Stream.FlushAsync(cancellationToken);
        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Stream.Write(buffer, offset, count);
            Bytes += count;
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.Stream.WriteAsync(buffer, cancellationToken);
            Bytes += buffer.Length;
        }

        private sealed class CountingWriter(PipeWriter writer, CountingBody body) : PipeWriter
        {
            public override void Advance(int bytes) { writer.Advance(bytes); body.Bytes += bytes; }
            public override Memory<byte> GetMemory(int sizeHint) => writer.GetMemory(sizeHint);
            public override Span<byte> GetSpan(int sizeHint) => writer.GetSpan(sizeHint);
            public override bool CanGetUnflushedBytes => writer.CanGetUnflushedBytes;
            public override long UnflushedBytes => writer.UnflushedBytes;
            public override void CancelPendingFlush() => writer.CancelPendingFlush();
            public override void Complete(Exception? exception = null) => writer.Complete(exception);
            public override ValueTask CompleteAsync(Exception? exception = null) => writer.CompleteAsync(exception);
            public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken) => writer.FlushAsync(cancellationToken);
        }
    }
}
