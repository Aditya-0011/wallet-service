using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Prometheus;

namespace Wallet.Observability;

public sealed record MetricsOptions(IPEndPoint Endpoint)
{
    public const string DefaultAddress = "127.0.0.1:9297";

    public static MetricsOptions FromEnvironment()
    {
        var raw = Environment.GetEnvironmentVariable("METRICS_ADDR");
        if (string.IsNullOrEmpty(raw)) raw = DefaultAddress;

        if (!IPEndPoint.TryParse(raw, out var endpoint) || endpoint.Port == 0)
            throw new InvalidOperationException($"METRICS_ADDR \"{raw}\" must be ip:port");

        return new MetricsOptions(endpoint);
    }
}

public static class GrpcMetrics
{
    private static readonly double[] LatencyBuckets = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5];

    internal static readonly Counter Handled = Metrics.CreateCounter(
        "grpc_server_handled_total",
        "RPCs completed on the server, by service, method and status code.",
        new CounterConfiguration { LabelNames = ["grpc_service", "grpc_method", "grpc_code"] });

    internal static readonly Histogram Handling = Metrics.CreateHistogram(
        "grpc_server_handling_seconds",
        "Time the server took to handle RPCs, by service and method.",
        new HistogramConfiguration { LabelNames = ["grpc_service", "grpc_method"], Buckets = LatencyBuckets });

    public static MetricsOptions AddGrpcMetrics(this WebApplicationBuilder builder)
    {
        var options = MetricsOptions.FromEnvironment();

        Metrics.SuppressDefaultMetrics(new SuppressDefaultMetricOptions
        {
            SuppressMeters = true,
            SuppressEventCounters = true,
            SuppressDebugMetrics = true
        });

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(options.Endpoint, listen => listen.Protocols = HttpProtocols.Http1);
        });

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<GrpcMetricsInterceptor>();
        builder.Services.AddGrpc(grpc =>
        {
            grpc.Interceptors.Add<GrpcMetricsInterceptor>();
            var registration = grpc.Interceptors[^1];
            grpc.Interceptors.RemoveAt(grpc.Interceptors.Count - 1);
            grpc.Interceptors.Insert(0, registration);
        });

        return options;
    }

    public static IApplicationBuilder UseGrpcMetricsEndpoint(this WebApplication app, MetricsOptions options)
    {
        var port = options.Endpoint.Port;
        var version = Environment.GetEnvironmentVariable("APP_VERSION") is { Length: > 0 } value ? value : "dev";
        var versionJson = $"{{\"version\":\"{JsonEncodedText.Encode(version)}\"}}";
        return app.MapWhen(
            context => context.Connection.LocalPort == port,
            branch =>
            {
                branch.UseMetricServer(url: "/metrics");
                branch.Run(context =>
                {
                    if (context.Request.Path == "/version" && HttpMethods.IsGet(context.Request.Method))
                    {
                        context.Response.ContentType = "application/json";
                        return context.Response.WriteAsync(versionJson, context.RequestAborted);
                    }

                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return Task.CompletedTask;
                });
            });
    }

    internal static string CodeName(StatusCode code) => code == StatusCode.Cancelled ? "Canceled" : code.ToString();

    internal static (string Service, string Method) Split(string fullMethod)
    {
        var trimmed = fullMethod.AsSpan().TrimStart('/');
        var slash = trimmed.IndexOf('/');
        if (slash <= 0 || slash == trimmed.Length - 1) return ("unknown", "unknown");
        return (trimmed[..slash].ToString(), trimmed[(slash + 1)..].ToString());
    }
}

public sealed class GrpcMetricsInterceptor : Interceptor
{
    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request,
        ServerCallContext context,
        UnaryServerMethod<TRequest, TResponse> continuation) =>
        await Run(context, () => continuation(request, context));

    public override async Task ServerStreamingServerHandler<TRequest, TResponse>(
        TRequest request,
        IServerStreamWriter<TResponse> responseStream,
        ServerCallContext context,
        ServerStreamingServerMethod<TRequest, TResponse> continuation) =>
        await Run(context, async () =>
        {
            await continuation(request, responseStream, context);
            return true;
        });

    private static async Task<TResult> Run<TResult>(ServerCallContext context, Func<Task<TResult>> call)
    {
        var started = Stopwatch.GetTimestamp();
        var code = StatusCode.OK;

        try
        {
            return await call();
        }
        catch (RpcException ex)
        {
            code = ex.StatusCode;
            throw;
        }
        catch (OperationCanceledException)
        {
            code = StatusCode.Cancelled;
            throw;
        }
        catch
        {
            code = StatusCode.Unknown;
            throw;
        }
        finally
        {
            var (service, method) = GrpcMetrics.Split(context.Method);
            GrpcMetrics.Handling.WithLabels(service, method).Observe(Stopwatch.GetElapsedTime(started).TotalSeconds);
            GrpcMetrics.Handled.WithLabels(service, method, GrpcMetrics.CodeName(code)).Inc();
        }
    }
}
