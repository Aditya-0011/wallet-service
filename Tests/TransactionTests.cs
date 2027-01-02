using System.IO.Compression;
using InfraCommon.Contracts.Wallet;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Wallet.Extensions;
using Xunit;

namespace Wallet.Tests;

public sealed class TransactionTests : WalletDatabase
{
    private async Task<(int Income, int Expense)> Categories(int userId) => (
        await AddCategory(userId, "Salary", "💰", CategoryType.Income),
        await AddCategory(userId, "Food", "🍕", CategoryType.Expense));

    [Fact]
    public async Task TotalsFollowCreateEditAndDelete()
    {
        var (income, expense) = await Categories(1);
        var salary = await AddTransaction(1, income, 1000.10m);
        var lunch = await AddTransaction(1, expense, 0.20m);
        await ExpectTotals(1, 1000.10m, 0.20m);

        await EditTransaction(1, lunch, expense, 33.33m);
        await ExpectTotals(1, 1000.10m, 33.33m);

        await EditTransaction(1, lunch, income, 40m);
        await ExpectTotals(1, 1040.10m, 0m);

        await DeleteTransaction(1, salary);
        await ExpectTotals(1, 40m, 0m);

        await DeleteTransaction(1, lunch);
        await ExpectTotals(1, 0m, 0m);
        Assert.Equal(0, await Count("transaction_update"));
    }

    [Fact]
    public async Task SmallAmountsAddUpExactly()
    {
        var (income, _) = await Categories(1);
        for (var i = 0; i < 30; i++) await AddTransaction(1, income, 0.10m);
        await ExpectTotals(1, 3.00m, 0m);
    }

    [Fact]
    public async Task MonthAndWeekTotalsResetForOldTransactions()
    {
        var (income, expense) = await Categories(1);
        var old = await AddTransaction(1, income, 100m);
        await AddTransaction(1, expense, 10m);
        await Execute("""
                      update wallet.transaction set createdAt = now() - interval '40 days', updatedAt = now() - interval '40 days';
                      update wallet.user set updatedAt = now() - interval '40 days';
                      """);
        await ExpectTotals(1, (100m, 10m), (0m, 0m), (0m, 0m));

        await AddTransaction(1, income, 25m);
        await ExpectTotals(1, (125m, 10m), (25m, 0m), (25m, 0m));

        await EditTransaction(1, old, income, 60m);
        await ExpectTotals(1, (85m, 10m), (25m, 0m), (25m, 0m));

        await DeleteTransaction(1, old);
        await ExpectTotals(1, (25m, 10m), (25m, 0m), (25m, 0m));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EditOrDeleteAfterAQuietMonthDropsStaleTotals(bool edit)
    {
        var (income, _) = await Categories(1);
        var first = await AddTransaction(1, income, 100m);
        await AddTransaction(1, income, 50m);
        await Execute("""
                      update wallet.transaction set createdAt = now() - interval '40 days', updatedAt = now() - interval '40 days';
                      update wallet.user set updatedAt = now() - interval '40 days';
                      """);

        if (edit) await EditTransaction(1, first, income, 70m);
        else await DeleteTransaction(1, first);
        await ExpectTotals(1, (edit ? 120m : 50m, 0m), (0m, 0m), (0m, 0m));
    }

    [Fact]
    public async Task InvalidRequestsChangeNothing()
    {
        var (income, _) = await Categories(1);
        var (foreign, _) = await Categories(2);
        var transaction = await AddTransaction(1, income, 5m);

        foreach (var amount in new[] { 0m, -1m, 1.001m })
        {
            await ExpectStatus(StatusCode.InvalidArgument, () => AddTransaction(1, income, amount));
            await ExpectStatus(StatusCode.InvalidArgument, () => EditTransaction(1, transaction, income, amount));
        }

        await ExpectStatus(StatusCode.NotFound, () => AddTransaction(1, foreign, 5m));
        await ExpectStatus(StatusCode.NotFound, () => EditTransaction(1, transaction, foreign, 5m));
        await ExpectStatus(StatusCode.NotFound, () => EditTransaction(1, 9999, income, 5m));
        await ExpectStatus(StatusCode.NotFound, () => EditTransaction(2, transaction, foreign, 5m));
        await ExpectStatus(StatusCode.NotFound, () => DeleteTransaction(2, transaction));

        await ExpectTotals(1, 5m, 0m);
        await ExpectTotals(2, 0m, 0m);
        Assert.Equal(1, await Count("transaction"));
        Assert.Equal(0, await Count("transaction_update"));
    }

    [Fact]
    public async Task TransactionIsNotStoredWhenTotalsOverflow()
    {
        var (income, _) = await Categories(1);
        await AddTransaction(1, income, 9999999999999.99m);
        await ExpectStatus(StatusCode.Internal, () => AddTransaction(1, income, 0.01m));
        Assert.Equal(1, await Count("transaction"));
        await ExpectTotals(1, 9999999999999.99m, 0m);
    }

    [Fact]
    public async Task ParallelWritesKeepTotalsExact()
    {
        var (income, expense) = await Categories(1);
        var seeded = new List<int>();
        for (var i = 0; i < 10; i++) seeded.Add(await AddTransaction(1, income, 1.11m));

        await Task.WhenAll(
            Enumerable.Range(0, 20).Select(_ => AddTransaction(1, expense, 2.50m))
                .Concat<Task>(seeded.Take(5).Select(id => DeleteTransaction(1, id)))
                .Concat(seeded.Skip(5).Select(id => EditTransaction(1, id, income, 3.33m))));

        await ExpectTotals(1, 16.65m, 50.00m);
        Assert.Equal(25, await Count("transaction"));
    }

    [Fact]
    public async Task ParallelWritesAfterAQuietMonthResetOnlyOnce()
    {
        var (income, _) = await Categories(1);
        await AddTransaction(1, income, 100m);
        for (var round = 1; round <= 5; round++)
        {
            await Execute("""
                          update wallet.transaction set createdAt = now() - interval '40 days', updatedAt = now() - interval '40 days';
                          update wallet.user set updatedAt = now() - interval '40 days';
                          """);
            await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => AddTransaction(1, income, 1m)));
            await ExpectTotals(1, (100m + 12m * round, 0m), (12m, 0m), (12m, 0m));
        }
    }

    [Fact]
    public async Task ReconcileRepairsDrift()
    {
        var (income, _) = await Categories(1);
        await AddTransaction(1, income, 12.34m);
        await Execute("update wallet.user set allIncome = 999, weekIncome = 0 where id = 1");
        Assert.True(await Reconcile(1));
        await ExpectTotals(1, 12.34m, 0m);
        Assert.False(await Reconcile(42));
    }

    [Fact]
    public async Task HistoryRecordsEveryEdit()
    {
        var (income, expense) = await Categories(1);
        var transaction = await AddTransaction(1, income, 10m, "First");
        await EditTransaction(1, transaction, income, 20m, "Second");
        await EditTransaction(1, transaction, expense, 30m, "Third");

        var request = new GetTransactionsUpdateHistoryRequest { UserId = 1, TransactionId = transaction };
        var history = (await Finance.GetTransactionsUpdateHistory(request, Context)).History;
        Assert.Equal([("First", "Second", 10m, 20m), ("Second", "Third", 20m, 30m)], history.Select(x =>
            (x.PreviousDescription, x.CurrentDescription, x.PreviousAmount.ToDecimal(), x.CurrentAmount.ToDecimal())));
        Assert.Equal((income, expense), (history[1].PreviousCategory.Id, history[1].CurrentCategory.Id));

        request.UserId = 2;
        Assert.Empty((await Finance.GetTransactionsUpdateHistory(request, Context)).History);
    }

    [Fact]
    public async Task ListFiltersSortsAndPages()
    {
        var (income, expense) = await Categories(1);
        var (foreign, _) = await Categories(2);
        await AddTransaction(2, foreign, 1m, "Other user");
        var ids = new List<int>();
        for (var i = 0; i < 5; i++) ids.Add(await AddTransaction(1, i % 2 == 0 ? income : expense, i + 1));
        await Execute("update wallet.transaction set createdAt = now() - interval '10 days' where id = @id", new { id = ids[0] });
        await EditTransaction(1, ids[1], expense, 99m);

        async Task<int[]> List(Action<GetTransactionsRequest>? change = null)
        {
            var request = new GetTransactionsRequest { UserId = 1, Limit = 50, Page = 1 };
            change?.Invoke(request);
            return (await Finance.GetTransactions(request, Context)).Transactions.Select(x => x.Id).ToArray();
        }

        Assert.Equal([ids[4], ids[3], ids[2], ids[1], ids[0]], await List());
        Assert.Equal([ids[2], ids[1]], await List(x => { x.Limit = 2; x.Page = 2; }));
        Assert.Equal([ids[3], ids[1]], await List(x => x.Type = CategoryType.Expense));
        Assert.Equal([ids[4], ids[2], ids[0]], await List(x => x.CategoryId = income));
        Assert.Equal([ids[0]], await List(x => x.EndDate = Timestamp.FromDateTime(DateTime.UtcNow.AddDays(-5))));
        Assert.Equal(4, (await List(x => x.StartDate = Timestamp.FromDateTime(DateTime.UtcNow.AddDays(-5)))).Length);
        Assert.Equal(ids[1], (await List(x => x.SortBy = TransactionSortField.UpdatedAt))[0]);
        Assert.Equal(ids[0], (await List(x => x.SortDirection = SortDirection.Asc))[0]);
    }

    [Theory]
    [InlineData(TransactionSortField.CreatedAt, SortDirection.Desc)]
    [InlineData(TransactionSortField.CreatedAt, SortDirection.Asc)]
    [InlineData(TransactionSortField.UpdatedAt, SortDirection.Desc)]
    [InlineData(TransactionSortField.UpdatedAt, SortDirection.Asc)]
    public async Task CursorVisitsEveryTransactionOnce(TransactionSortField field, SortDirection direction)
    {
        var (income, _) = await Categories(1);
        for (var i = 0; i < 7; i++) await AddTransaction(1, income, i + 1);
        await Execute("""
                      update wallet.transaction set createdAt = date_trunc('day', now()) - interval '1.000001 seconds' * (id / 3),
                                                    updatedAt = date_trunc('day', now()) - interval '1.000001 seconds' * (id / 4);
                      """);

        var request = new GetTransactionsRequest
            { UserId = 1, Limit = 50, Page = 1, SortBy = field, SortDirection = direction };
        var all = await Finance.GetTransactions(request, Context);
        Assert.Null(all.NextCursor);
        Assert.Equal(7, all.Transactions.Count);

        foreach (var limit in new[] { 1, 2, 7 })
        {
            request.Limit = limit;
            request.After = null;
            request.Page = 1;
            var seen = new List<int>();
            GetTransactionsResponse page;
            do
            {
                page = await Finance.GetTransactions(request, Context);
                Assert.InRange(page.Transactions.Count, 1, limit);
                seen.AddRange(page.Transactions.Select(x => x.Id));
                request.After = page.NextCursor;
                request.Page++;
            } while (page.NextCursor is not null);

            Assert.Equal(all.Transactions.Select(x => x.Id), seen);
        }
    }

    [Fact]
    public async Task ExportContainsTransactionsAndHistory()
    {
        var (income, _) = await Categories(1);
        var transaction = await AddTransaction(1, income, 10m, "Before edit");
        await EditTransaction(1, transaction, income, 20m, "After edit");

        var request = new ExportTransactionsRequest
        {
            UserId = 1,
            StartDate = Timestamp.FromDateTime(DateTime.UtcNow.AddDays(-1)),
            EndDate = Timestamp.FromDateTime(DateTime.UtcNow.AddDays(1))
        };

        var writer = new ChunkWriter();
        await Finance.StreamTransactionsExport(request, writer, Context);
        Assert.EndsWith(".xlsx", Assert.Single(writer.Chunks).FileName);

        Assert.Contains("After edit", Sheet(writer.File, 1));
        Assert.DoesNotContain("Before edit", Sheet(writer.File, 1));
        Assert.Contains("Before edit", Sheet(writer.File, 2));
    }

    [Fact]
    public async Task LargeExportArrivesInSmallChunks()
    {
        var (income, _) = await Categories(1);
        await Execute("""
                      insert into wallet.transaction(userId, categoryId, description, amount)
                      select 1, @income, md5(g::text) || md5((g * 7)::text), g from generate_series(1, 10000) g;
                      """, new { income });

        var writer = new ChunkWriter();
        await Finance.StreamTransactionsExport(new ExportTransactionsRequest
        {
            UserId = 1,
            StartDate = Timestamp.FromDateTime(DateTime.UtcNow.AddDays(-1)),
            EndDate = Timestamp.FromDateTime(DateTime.UtcNow.AddDays(1))
        }, writer, Context);

        Assert.True(writer.Chunks.Count > 3);
        Assert.All(writer.Chunks, x => Assert.InRange(x.Data.Length, 1, 256 * 1024));
        Assert.Equal(10001, Sheet(writer.File, 1).Split("<row").Length - 1);
    }

    [Fact]
    public async Task ExportReportsCancellationThatArrivesAfterTheResponseCloses()
    {
        using var stop = new CancellationTokenSource();
        var writer = new ClosedWriter(() => stop.CancelAfter(50));

        await ExpectStatus(StatusCode.Cancelled,
            () => Finance.StreamTransactionsExport(AnyExport(), writer, CancelledBy(stop.Token)));
    }

    [Fact]
    public async Task ExportWriteFailuresAreNotReportedAsCancellation() =>
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Finance.StreamTransactionsExport(AnyExport(), new ClosedWriter(() => { }), Context));

    private static ExportTransactionsRequest AnyExport() => new()
    {
        UserId = 1,
        StartDate = Timestamp.FromDateTime(DateTime.UtcNow.AddDays(-1)),
        EndDate = Timestamp.FromDateTime(DateTime.UtcNow.AddDays(1))
    };

    private static string Sheet(byte[] file, int number)
    {
        using var archive = new ZipArchive(new MemoryStream(file));
        using var reader = new StreamReader(archive.GetEntry($"xl/worksheets/sheet{number}.xml")!.Open());
        return reader.ReadToEnd();
    }

    private sealed class ClosedWriter(Action onWrite) : IServerStreamWriter<ExportTransactionsChunk>
    {
        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(ExportTransactionsChunk message)
        {
            onWrite();
            throw new InvalidOperationException("Writing is not allowed after writer was completed.");
        }

        public Task WriteAsync(ExportTransactionsChunk message, CancellationToken cancellationToken) =>
            WriteAsync(message);
    }

    private sealed class ChunkWriter : IServerStreamWriter<ExportTransactionsChunk>
    {
        public List<ExportTransactionsChunk> Chunks { get; } = [];
        public byte[] File => Chunks.SelectMany(x => x.Data).ToArray();
        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(ExportTransactionsChunk message)
        {
            Chunks.Add(message);
            return Task.CompletedTask;
        }

        public Task WriteAsync(ExportTransactionsChunk message, CancellationToken cancellationToken) =>
            WriteAsync(message);
    }
}
