using InfraCommon.Contracts.Wallet;
using Grpc.Core;
using Xunit;

namespace Wallet.Tests;

public sealed class CategoryTests : WalletDatabase
{
    private Task Update(int userId, int id, string name, string icon, CategoryType type) =>
        Finance.UpdateCategory(
            new UpdateCategoryRequest { UserId = userId, Id = id, Name = name, Icon = icon, Type = type }, Context);

    private Task Delete(int userId, int id) =>
        Finance.DeleteCategory(new DeleteRequest { UserId = userId, Id = id }, Context);

    [Fact]
    public async Task IconIsUniquePerUserAndType()
    {
        var food = await AddCategory(1, "Food", "🍕", CategoryType.Expense);
        await AddCategory(1, "Refund", "🍕", CategoryType.Income);
        await AddCategory(2, "Food", "🍕", CategoryType.Expense);
        var travel = await AddCategory(1, "Travel", "🚗", CategoryType.Expense);

        await ExpectStatus(StatusCode.AlreadyExists, () => AddCategory(1, "Pizza", "🍕", CategoryType.Expense));
        await ExpectStatus(StatusCode.AlreadyExists, () => Update(1, travel, "Travel", "🍕", CategoryType.Expense));
        await Update(1, food, "Groceries", "🍕", CategoryType.Expense);

        var categories = await Finance.GetCategories(new SimpleRequest { UserId = 1 }, Context);
        Assert.Equal(["Groceries", "Refund", "Travel"], categories.Categories.Select(x => x.Name).Order());
    }

    [Fact]
    public async Task InvalidTypeIsRefused()
    {
        await ExpectStatus(StatusCode.InvalidArgument, () => AddCategory(1, "Bad", "🍕", CategoryType.Unspecified));
        await ExpectStatus(StatusCode.InvalidArgument, () => AddCategory(1, "Bad", "🍕", (CategoryType)3));
        Assert.Equal(0, await Count("category"));
    }

    [Fact]
    public async Task OtherUsersCannotChangeACategory()
    {
        var food = await AddCategory(1, "Food", "🍕", CategoryType.Expense);

        await ExpectStatus(StatusCode.NotFound, () => Update(2, food, "Stolen", "🍕", CategoryType.Expense));
        await ExpectStatus(StatusCode.NotFound, () => Delete(2, food));

        var categories = await Finance.GetCategories(new SimpleRequest { UserId = 1 }, Context);
        Assert.Equal("Food", Assert.Single(categories.Categories).Name);
    }

    [Fact]
    public async Task UsedCategoryKeepsItsTypeAndCannotBeDeleted()
    {
        var food = await AddCategory(1, "Food", "🍕", CategoryType.Expense);
        var travel = await AddCategory(1, "Travel", "🚗", CategoryType.Expense);
        var transaction = await AddTransaction(1, food, 10m);

        await ExpectStatus(StatusCode.FailedPrecondition, () => Update(1, food, "Food", "🍕", CategoryType.Income));
        await ExpectStatus(StatusCode.FailedPrecondition, () => Delete(1, food));
        await Update(1, food, "Meals", "🍜", CategoryType.Expense);

        await EditTransaction(1, transaction, travel, 10m);
        await ExpectStatus(StatusCode.FailedPrecondition, () => Update(1, food, "Meals", "🍜", CategoryType.Income));
        await Delete(1, food);

        var history = await Finance.GetTransactionsUpdateHistory(
            new GetTransactionsUpdateHistoryRequest { UserId = 1, TransactionId = transaction }, Context);
        var entry = Assert.Single(history.History);
        Assert.Equal("Deleted category", entry.PreviousCategory.Name);
        Assert.Equal("Travel", entry.CurrentCategory.Name);
        await ExpectTotals(1, income: 0m, expense: 10m);
    }

    [Fact]
    public async Task UnusedCategoryCanChangeTypeAndBeDeleted()
    {
        var category = await AddCategory(1, "Misc", "📦", CategoryType.Expense);
        await Update(1, category, "Misc", "📦", CategoryType.Income);
        await Delete(1, category);
        Assert.Equal(0, await Count("category"));
    }
}
