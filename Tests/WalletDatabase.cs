using System.Globalization;
using System.Net;
using InfraCommon.Grpcx;
using InfraCommon.Contracts.Wallet;
using Dapper;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Wallet.Db;
using Wallet.Extensions;
using Wallet.Services;
using Xunit;
using Xunit.Sdk;
using Xunit.v3;

[assembly: Parallelization(Mode = ParallelMode.None)]

namespace Wallet.Tests;

public abstract class WalletDatabase : IAsyncLifetime
{
    private static readonly string[] Scripts = ["master", "user", "category", "transaction"];

    private ServiceProvider? _admin;
    private ServiceProvider? _service;

    protected NpgsqlDataSource Admin => _admin!.GetRequiredService<NpgsqlDataSource>();
    protected NpgsqlDataSource Service => _service!.GetRequiredService<NpgsqlDataSource>();
    protected Finance Finance { get; private set; } = null!;
    protected User User { get; private set; } = null!;
    protected UserData UserData { get; private set; } = null!;
    protected static ServerCallContext Context => new TestCallContext(TestContext.Current.CancellationToken);

    protected static ServerCallContext CancelledBy(CancellationToken cancellation) => new TestCallContext(cancellation);

    public async ValueTask InitializeAsync()
    {
        var url = Environment.GetEnvironmentVariable("WALLET_TEST_POSTGRES_URL");
        if (string.IsNullOrEmpty(url)) Assert.Skip("WALLET_TEST_POSTGRES_URL is not set");

        _admin = Connect(url);
        await Execute("drop schema if exists wallet cascade");
        for (var run = 0; run < 2; run++)
        {
            foreach (var script in Scripts)
                await Execute(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Sql", $"{script}.sql")));
        }

        var separator = url.Contains('?') ? '&' : '?';
        _service = Connect($"{url}{separator}options={Uri.EscapeDataString("-c role=wallet_service")}");

        var options = new ServiceOptions(IPAddress.Loopback, 0, "", null, null, TimeSpan.FromSeconds(30));
        Finance = new Finance(Service, options);
        User = new User(NullLogger<User>.Instance, Service, options);
        UserData = new UserData(NullLogger<UserData>.Instance, Service, options);
    }

    public async ValueTask DisposeAsync()
    {
        if (_service is not null) await _service.DisposeAsync();
        if (_admin is not null) await _admin.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private static ServiceProvider Connect(string url)
    {
        Environment.SetEnvironmentVariable("POSTGRES_URL", url);
        var services = new ServiceCollection();
        services.AddPostgresDb();
        Environment.SetEnvironmentVariable("POSTGRES_URL", null);
        return services.BuildServiceProvider();
    }

    protected async Task Execute(string sql, object? parameters = null)
    {
        await using var connection = await Admin.OpenConnectionAsync();
        await connection.ExecuteAsync(sql, parameters);
    }

    protected async Task<T> Scalar<T>(string sql, object? parameters = null)
    {
        await using var connection = await Admin.OpenConnectionAsync();
        return (await connection.ExecuteScalarAsync<T>(sql, parameters))!;
    }

    protected Task<long> Count(string table) => Scalar<long>($"select count(*) from wallet.{table}");

    protected Task<bool> Reconcile(int userId) =>
        Scalar<bool>("select wallet.reconcile_user(@userId)", new { userId });

    protected async Task<int> AddCategory(int userId, string name, string icon, CategoryType type)
    {
        await Finance.CreateCategory(
            new CreateCategoryRequest { UserId = userId, Name = name, Icon = icon, Type = type }, Context);
        var categories = await Finance.GetCategories(new SimpleRequest { UserId = userId }, Context);
        return categories.Categories.Single(x => x.Name == name).Id;
    }

    protected async Task<int> AddTransaction(int userId, int categoryId, decimal amount, string description = "Item")
    {
        await Finance.CreateTransaction(new CreateTransactionRequest
        {
            UserId = userId, CategoryId = categoryId, Description = description, Amount = amount.ToGrpcDecimal()
        }, Context);
        return await Scalar<int>("select max(id) from wallet.transaction where userId = @userId", new { userId });
    }

    protected Task EditTransaction(int userId, int id, int categoryId, decimal amount, string description = "Item") =>
        Finance.UpdateTransaction(new UpdateTransactionRequest
        {
            UserId = userId, Id = id, CategoryId = categoryId, Description = description, Amount = amount.ToGrpcDecimal()
        }, Context);

    protected Task DeleteTransaction(int userId, int id) =>
        Finance.DeleteTransaction(new DeleteRequest { UserId = userId, Id = id }, Context);

    protected async Task ExpectTotals(int userId, (decimal Income, decimal Expense) all,
        (decimal Income, decimal Expense) month, (decimal Income, decimal Expense) week)
    {
        var summary = await User.GetUserSummary(new SimpleRequest { UserId = userId }, Context);
        Assert.Equal(all, (summary.AllIncome.ToDecimal(), summary.AllExpense.ToDecimal()));
        Assert.Equal(month, (summary.MonthIncome.ToDecimal(), summary.MonthExpense.ToDecimal()));
        Assert.Equal(week, (summary.WeekIncome.ToDecimal(), summary.WeekExpense.ToDecimal()));
        Assert.False(await Reconcile(userId), string.Create(CultureInfo.InvariantCulture, $"totals of user {userId} had drifted"));
    }

    protected Task ExpectTotals(int userId, decimal income, decimal expense) =>
        ExpectTotals(userId, (income, expense), (income, expense), (income, expense));

    protected static async Task ExpectStatus(StatusCode expected, Func<Task> call)
    {
        var error = await Assert.ThrowsAsync<RpcException>(call);
        Assert.Equal(expected, error.StatusCode);
    }

    private sealed class TestCallContext(CancellationToken cancellation) : ServerCallContext
    {
        protected override string MethodCore => "test";
        protected override string HostCore => "test";
        protected override string PeerCore => "test";
        protected override DateTime DeadlineCore => DateTime.MaxValue;
        protected override Metadata RequestHeadersCore { get; } = [];
        protected override CancellationToken CancellationTokenCore => cancellation;
        protected override Metadata ResponseTrailersCore { get; } = [];
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore { get; } = new(null, []);

        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) =>
            throw new NotSupportedException();

        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }
}
