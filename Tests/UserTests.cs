using InfraCommon.Contracts.Wallet;
using Dapper;
using Npgsql;
using Xunit;

namespace Wallet.Tests;

public sealed class UserTests : WalletDatabase
{
    [Fact]
    public async Task SummaryStartsAWalletOnce()
    {
        var first = await User.GetUserSummary(new SimpleRequest { UserId = 1 }, Context);
        var second = await User.GetUserSummary(new SimpleRequest { UserId = 1 }, Context);
        Assert.Equal("0", first.AllIncome.Value);
        Assert.Equal(first.StartDate, second.StartDate);
        Assert.Equal(1, await Count("user"));
    }

    [Fact]
    public async Task PurgeRemovesOnlyThatUser()
    {
        foreach (var userId in new[] { 1, 2 })
        {
            var category = await AddCategory(userId, "Salary", "💰", CategoryType.Income);
            var transaction = await AddTransaction(userId, category, 10m);
            await EditTransaction(userId, transaction, category, 20m);
        }
        await AddCategory(7, "Only a category", "📦", CategoryType.Expense);

        var list = new ListUserIdsRequest { UserId = 1 };
        Assert.Equal([1, 2, 7], (await UserData.ListUserIds(list, Context)).UserIds);

        var purge = new PurgeUserRequest { UserId = 1, TargetUserId = 2 };
        await UserData.PurgeUser(purge, Context);
        await UserData.PurgeUser(purge, Context);

        Assert.Equal([1, 7], (await UserData.ListUserIds(list, Context)).UserIds);
        foreach (var table in new[] { "user", "transaction", "transaction_update" })
            Assert.Equal(1, await Count(table));
        Assert.Equal(2, await Count("category"));
        await ExpectTotals(1, 20m, 0m);
    }

    [Theory]
    [InlineData("insert into wallet.category (userId, name, icon, type) values (1, 'a', 'b', 1)")]
    [InlineData("insert into wallet.transaction (userId, categoryId, description, amount) values (1, 1, 'a', 1)")]
    [InlineData("update wallet.transaction set amount = 1")]
    [InlineData("delete from wallet.transaction_update")]
    [InlineData("update wallet.user set allIncome = 1")]
    [InlineData("select * from wallet.user")]
    [InlineData("select wallet.reconcile_user(1)")]
    [InlineData("drop table wallet.transaction")]
    public async Task ServiceRoleCannotBypassTheFunctions(string sql)
    {
        await using var connection = await Service.OpenConnectionAsync(TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<PostgresException>(() => connection.ExecuteAsync(sql));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }
}
