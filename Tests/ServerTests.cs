using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using InfraCommon.Grpcx;
using InfraCommon.Contracts.Wallet;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wallet.Observability;
using Xunit;

namespace Wallet.Tests;

public sealed class ServerTests : WalletDatabase
{
    private const string Token = "test-token-test-token-test-token-1";

    [Fact]
    public async Task StreamingExportIsAuthenticatedAndValidated()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var port = FreePort();
        await using var app = await Start(port, cancellation);

        var category = await AddCategory(1, "Salary", "💰", CategoryType.Income);
        await AddTransaction(1, category, 10m);
        var request = new ExportTransactionsRequest
        {
            UserId = 1,
            StartDate = Timestamp.FromDateTime(DateTime.UtcNow.AddDays(-1)),
            EndDate = Timestamp.FromDateTime(DateTime.UtcNow.AddDays(1))
        };

        async Task<int> Export(string token)
        {
            using var channel = GrpcxClient.CreateChannel(new ClientOptions($"127.0.0.1:{port}", token));
            using var call = new FinanceService.FinanceServiceClient(channel)
                .StreamTransactionsExport(request, cancellationToken: cancellation);
            var size = 0;
            while (await call.ResponseStream.MoveNext(cancellation)) size += call.ResponseStream.Current.Data.Length;
            return size;
        }

        Assert.True(await Export(Token) > 0);
        await ExpectStatus(StatusCode.PermissionDenied, () => Export(new string('x', 40)));

        request.UserId = 0;
        await ExpectStatus(StatusCode.InvalidArgument, () => Export(Token));
        await app.StopAsync(cancellation);
    }

    [Theory]
    [InlineData(false, StatusCode.Cancelled)]
    [InlineData(true, StatusCode.DeadlineExceeded)]
    public async Task InterruptedExportsReportWhyTheyStopped(bool deadline, StatusCode expected)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var port = FreePort();
        using var logs = new StatusLog();
        await using var app = await Start(port, cancellation, logs);

        var category = await AddCategory(1, "Salary", "💰", CategoryType.Income);
        await Execute("""
                      insert into wallet.transaction(userId, categoryId, description, amount)
                      select 1, @category, md5(g::text) || md5((g * 7)::text), g from generate_series(1, 5000) g;
                      """, new { category });
        var request = new ExportTransactionsRequest
        {
            UserId = 1,
            StartDate = Timestamp.FromDateTime(DateTime.UtcNow.AddDays(-1)),
            EndDate = Timestamp.FromDateTime(DateTime.UtcNow.AddDays(1))
        };

        using var channel = GrpcxClient.CreateChannel(new ClientOptions($"127.0.0.1:{port}", Token));
        var client = new FinanceService.FinanceServiceClient(channel);
        await Parallel.ForAsync(0, 400, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellation },
            async (i, _) =>
            {
                using var stop = new CancellationTokenSource();
                var limit = TimeSpan.FromMilliseconds(i % 20 + 5);
                using var call = client.StreamTransactionsExport(request,
                    deadline: deadline ? DateTime.UtcNow + limit : null, cancellationToken: stop.Token);
                if (!deadline) stop.CancelAfter(limit);
                try
                {
                    while (await call.ResponseStream.MoveNext(CancellationToken.None))
                    {
                    }
                }
                catch (RpcException)
                {
                }
            });
        await app.StopAsync(cancellation);

        Assert.Contains(expected, logs.Statuses);
        Assert.All(logs.Statuses, x => Assert.True(x == StatusCode.OK || x == expected, $"logged {x}"));
    }

    [Fact]
    public async Task MetricsPortReportsTheVersion()
    {
        var cancellation = TestContext.Current.CancellationToken;
        Environment.SetEnvironmentVariable("APP_VERSION", "abc123");
        try
        {
            var port = FreePort();
            await using var app = await Start(port, cancellation);
            using var http = new HttpClient();
            var metrics = $"http://{Environment.GetEnvironmentVariable("METRICS_ADDR")}";

            Assert.Equal("""{"version":"abc123"}""", await http.GetStringAsync($"{metrics}/version", cancellation));
            Assert.Contains("dotnet_collection_count_total", await http.GetStringAsync($"{metrics}/metrics", cancellation));
            using var missing = await http.GetAsync($"{metrics}/elsewhere", cancellation);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            await app.StopAsync(cancellation);
        }
        finally
        {
            Environment.SetEnvironmentVariable("APP_VERSION", null);
        }
    }

    private async Task<WebApplication> Start(int port, CancellationToken cancellation, ILoggerProvider? logs = null)
    {
        Environment.SetEnvironmentVariable("INTERNAL_BIND_IP", "127.0.0.1");
        Environment.SetEnvironmentVariable("INTERNAL_AUTH_TOKEN", Token);
        Environment.SetEnvironmentVariable("PORT", port.ToString());
        Environment.SetEnvironmentVariable("METRICS_ADDR", $"127.0.0.1:{FreePort()}");

        var builder = WebApplication.CreateBuilder();
        builder.AddGrpcxServer(port);
        var metrics = builder.AddGrpcMetrics();
        builder.Services.AddSingleton(Service);
        if (logs is not null) builder.Logging.AddProvider(logs);
        var app = builder.Build();
        app.UseGrpcMetricsEndpoint(metrics);
        app.MapGrpcService<Wallet.Services.Finance>();
        await app.StartAsync(cancellation);
        return app;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class StatusLog : ILoggerProvider, ILogger
    {
        public ConcurrentBag<StatusCode> Statuses { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (state is not IEnumerable<KeyValuePair<string, object?>> values) return;
            foreach (var (key, value) in values)
                if (key == "Status" && value is StatusCode code) Statuses.Add(code);
        }

        public void Dispose()
        {
        }
    }
}
