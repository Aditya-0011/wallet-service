using System.Net;
using System.Net.Sockets;
using Contracts.Grpcx;
using Contracts.Wallet;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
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
        Environment.SetEnvironmentVariable("INTERNAL_BIND_IP", "127.0.0.1");
        Environment.SetEnvironmentVariable("INTERNAL_AUTH_TOKEN", Token);
        Environment.SetEnvironmentVariable("PORT", port.ToString());
        Environment.SetEnvironmentVariable("METRICS_ADDR", $"127.0.0.1:{FreePort()}");

        var builder = WebApplication.CreateBuilder();
        builder.AddGrpcxServer(port);
        builder.AddGrpcMetrics();
        builder.Services.AddSingleton(Service);
        await using var app = builder.Build();
        app.MapGrpcService<Wallet.Services.Finance>();
        await app.StartAsync(cancellation);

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

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
