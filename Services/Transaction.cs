using Grpc.Core;
using System.Data;
using Google.Protobuf;
using Dapper;
using Npgsql;
using SpreadCheetah;
using InfraCommon.Contracts.Wallet;
using Wallet.Extensions;
using Wallet.Models;
using InfraCommon.Grpcx;
using Wallet.Utils;

namespace Wallet.Services;

public sealed partial class Finance
{
    private const string ExportContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private static readonly TimeSpan MaxExportRange = TimeSpan.FromDays(366);
    private static readonly TimeSpan CancellationGrace = TimeSpan.FromSeconds(1);

    public override async Task<GetTransactionsResponse> GetTransactions(GetTransactionsRequest request,
        ServerCallContext context)
    {
        using var cts = context.CreateTimeout(options);
        await using var connection = await dataSource.OpenConnectionAsync(cts.Token);

        var limit = int.Clamp(request.Limit, 1, 50);
        var page = int.Max(request.Page, 1);
        var offset = request.After is null ? (long)(page - 1) * limit : 0;

        var whereClause = "where t.userId = @p_userId";

        var parameters = new DynamicParameters();
        parameters.Add("p_userId", request.UserId);
        parameters.Add("p_limit", limit + 1);
        parameters.Add("p_offset", offset);

        if (request.HasType)
        {
            whereClause += " and c.type = @p_type";
            parameters.Add("p_type", request.Type);
        }

        if (request.HasCategoryId)
        {
            whereClause += " and t.categoryId = @p_categoryId";
            parameters.Add("p_categoryId", request.CategoryId);
        }

        if (request.StartDate is not null)
        {
            whereClause += " and t.createdAt >= @p_startDate";
            parameters.Add("p_startDate", request.StartDate.ToDateTime());
        }

        if (request.EndDate is not null)
        {
            whereClause += " and t.createdAt < @p_endDate + interval '1 millisecond'";
            parameters.Add("p_endDate", request.EndDate.ToDateTime());
        }

        var sortColumn = request.HasSortBy && request.SortBy == TransactionSortField.UpdatedAt
            ? "t.updatedAt"
            : "t.createdAt";
        var sortDirection = request.HasSortDirection && request.SortDirection == SortDirection.Asc ? "asc" : "desc";

        if (request.After is not null)
        {
            whereClause += $" and ({sortColumn}, t.id) {(sortDirection == "asc" ? ">" : "<")} (@p_afterValue, @p_afterId)";
            parameters.Add("p_afterValue", request.After.Value.ToDateTime());
            parameters.Add("p_afterId", request.After.Id);
        }

        var query = $"""
                       select
                           t.id,
                           t.description,
                           t.amount,
                           c.id as categoryId,
                           c.name as categoryName,
                           c.icon as categoryIcon,
                           c.type as categoryType,
                           t.createdAt,
                           t.updatedAt
                       from wallet.transaction t
                       inner join wallet.category c on t.categoryId = c.id
                       {whereClause}
                       order by {sortColumn} {sortDirection}, t.id {sortDirection}
                       limit @p_limit offset @p_offset;
                     """;

        var rows = (await connection.QueryAsync<Models.Transaction>(
            new CommandDefinition(query, parameters, cancellationToken: cts.Token))).AsList();

        GetTransactionsResponse response = new();
        if (rows.Count > limit)
        {
            rows.RemoveAt(limit);
            var last = rows[^1];
            response.NextCursor = new TransactionCursor
            {
                Value = (sortColumn == "t.updatedAt" ? last.UpdatedAt : last.CreatedAt).ToGrpcTimestamp(),
                Id = last.Id
            };
        }

        response.Transactions.AddRange(rows.Select(x => new InfraCommon.Contracts.Wallet.Transaction
        {
            Id = x.Id,
            Description = x.Description,
            Amount = x.Amount.ToGrpcDecimal(),
            CreatedAt = x.CreatedAt.ToGrpcTimestamp(),
            UpdatedAt = x.UpdatedAt.ToGrpcTimestamp(),
            Category = new InfraCommon.Contracts.Wallet.CategorySummary
            {
                Id = x.Category.Id,
                Name = x.Category.Name,
                Icon = x.Category.Icon,
                Type = x.Category.Type
            }
        }));

        return response;
    }

    public override async Task<GetTransactionsUpdateHistoryResponse> GetTransactionsUpdateHistory(
        GetTransactionsUpdateHistoryRequest request,
        ServerCallContext context)
    {
        using var cts = context.CreateTimeout(options);
        await using var connection = await dataSource.OpenConnectionAsync(cts.Token);

        const string query = """
                             select
                                t.id,
                                coalesce(pc.id, 0) as previousCategoryId,
                                coalesce(pc.name, 'Deleted category') as previousCategoryName,
                                coalesce(pc.icon, '') as previousCategoryIcon,
                                coalesce(pc.type, 0::smallint) as previousCategoryType,
                                coalesce(cc.id, 0) as currentCategoryId,
                                coalesce(cc.name, 'Deleted category') as currentCategoryName,
                                coalesce(cc.icon, '') as currentCategoryIcon,
                                coalesce(cc.type, 0::smallint) as currentCategoryType,
                                t.previousDescription,
                                t.currentDescription,
                                t.previousAmount,
                                t.currentAmount,
                                t.createdAt
                             from wallet.transaction_update t
                             left join wallet.category pc on t.previousCategoryId = pc.id
                             left join wallet.category cc on t.currentCategoryId = cc.id
                             where t.transactionId = @p_transactionId and t.userId = @p_userId
                             order by t.createdAt
                             """;

        var result = await connection.QueryAsync<Models.TransactionsUpdateHistory>(new CommandDefinition(query,
            new { p_transactionId = request.TransactionId, p_userId = request.UserId },
            cancellationToken: cts.Token));

        GetTransactionsUpdateHistoryResponse response = new();
        response.History.AddRange(result.Select(x =>
            new InfraCommon.Contracts.Wallet.TransactionsUpdateHistory
            {
                Id = x.Id,
                PreviousCategory = new InfraCommon.Contracts.Wallet.CategorySummary
                {
                    Id = x.PreviousCategory.Id,
                    Name = x.PreviousCategory.Name,
                    Icon = x.PreviousCategory.Icon,
                    Type = x.PreviousCategory.Type
                },
                CurrentCategory = new InfraCommon.Contracts.Wallet.CategorySummary
                {
                    Id = x.CurrentCategory.Id,
                    Name = x.CurrentCategory.Name,
                    Icon = x.CurrentCategory.Icon,
                    Type = x.CurrentCategory.Type
                },
                PreviousDescription = x.PreviousDescription,
                CurrentDescription = x.CurrentDescription,
                PreviousAmount = x.PreviousAmount.ToGrpcDecimal(),
                CurrentAmount = x.CurrentAmount.ToGrpcDecimal(),
                CreatedAt = x.CreatedAt.ToGrpcTimestamp()
            }));

        return response;
    }

    public override async Task<SimpleResponse> CreateTransaction(CreateTransactionRequest request,
        ServerCallContext context)
    {
        var outcode = await CallFunction(context,
            "select outcode from wallet.edit_transaction(p_id := -1, p_userId := @p_userId, p_categoryId := @p_categoryId, p_description := @p_description, p_amount := @p_amount)",
            new
            {
                p_userId = request.UserId,
                p_categoryId = request.CategoryId,
                p_description = request.Description,
                p_amount = request.Amount.ToDecimal()
            });

        return outcode switch
        {
            -1 => new SimpleResponse { Message = "Transaction created successfully!" },
            4 => throw new RpcException(new Status(StatusCode.InvalidArgument, "Amount must be greater than 0 with at most 2 decimal places")),
            5 => throw new RpcException(new Status(StatusCode.NotFound, "Category not found")),
            _ => throw DatabaseError(outcode)
        };
    }

    public override async Task<SimpleResponse> UpdateTransaction(UpdateTransactionRequest request,
        ServerCallContext context)
    {
        var outcode = await CallFunction(context,
            "select outcode from wallet.edit_transaction(p_id := @p_id, p_userId := @p_userId, p_categoryId := @p_categoryId, p_description := @p_description, p_amount := @p_amount)",
            new
            {
                p_id = request.Id,
                p_userId = request.UserId,
                p_categoryId = request.CategoryId,
                p_description = request.Description,
                p_amount = request.Amount.ToDecimal()
            });

        return outcode switch
        {
            -1 => new SimpleResponse { Message = "Transaction updated successfully!" },
            1 => throw new RpcException(new Status(StatusCode.NotFound, "Transaction not found")),
            4 => throw new RpcException(new Status(StatusCode.InvalidArgument, "Amount must be greater than 0 with at most 2 decimal places")),
            5 => throw new RpcException(new Status(StatusCode.NotFound, "Category not found")),
            _ => throw DatabaseError(outcode)
        };
    }

    public override async Task<SimpleResponse> DeleteTransaction(DeleteRequest request, ServerCallContext context)
    {
        var outcode = await CallFunction(context,
            "select outcode from wallet.delete_transaction(p_id := @p_id, p_userId := @p_userId)",
            new
            {
                p_id = request.Id,
                p_userId = request.UserId
            });

        return outcode switch
        {
            -1 => new SimpleResponse { Message = "Transaction deleted successfully!" },
            1 => throw new RpcException(new Status(StatusCode.NotFound, "Transaction not found")),
            _ => throw DatabaseError(outcode)
        };
    }

    public override async Task StreamTransactionsExport(ExportTransactionsRequest request,
        IServerStreamWriter<ExportTransactionsChunk> responseStream, ServerCallContext context)
    {
        CheckExportRange(request);
        using var cts = context.CreateTimeout(options);

        var first = true;
        await using var stream = new ChunkStream(async (data, cancellationToken) =>
        {
            var chunk = new ExportTransactionsChunk { Data = ByteString.CopyFrom(data.Span) };
            if (first)
            {
                chunk.FileName = ExportFileName();
                chunk.ContentType = ExportContentType;
                first = false;
            }

            try
            {
                await responseStream.WriteAsync(chunk, cancellationToken);
            }
            catch (InvalidOperationException)
            {
                await Task.Delay(CancellationGrace, context.CancellationToken)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw;
            }
        });

        try
        {
            await WriteExport(stream, request, cts.Token);
            await stream.SendPendingAsync(cts.Token);
        }
        catch (Exception ex) when (ex is not RpcException && context.CancellationToken.IsCancellationRequested)
        {
            throw new RpcException(context.Deadline <= DateTime.UtcNow
                ? new Status(StatusCode.DeadlineExceeded, "Export timed out")
                : new Status(StatusCode.Cancelled, "Export cancelled"));
        }
    }

    private static string ExportFileName() => $"transactions_export_{DateTime.UtcNow:yyyyMMdd_HHmmss}.xlsx";

    private static void CheckExportRange(ExportTransactionsRequest request)
    {
        if (request.StartDate is null || request.EndDate is null)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Start and end dates are required"));

        var range = request.EndDate.ToDateTime() - request.StartDate.ToDateTime();
        if (range < TimeSpan.Zero)
            throw new RpcException(new Status(StatusCode.InvalidArgument,
                "End date must be after or equal to start date"));
        if (range > MaxExportRange)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Export range can be at most 366 days"));
    }

    private async Task WriteExport(Stream output, ExportTransactionsRequest request, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var snapshot =
            await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await using var spreadsheet =
            await Spreadsheet.CreateNewAsync(output, cancellationToken: cancellationToken);

        var indianTz = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");

        await spreadsheet.StartWorksheetAsync("Transactions", token: cancellationToken);
        await spreadsheet.AddRowAsync(
        [
            new DataCell("Id"),
            new DataCell("Description"),
            new DataCell("Amount"),
            new DataCell("Category"),
            new DataCell("Type"),
            new DataCell("Created At"),
            new DataCell("Updated At")
        ], cancellationToken);

        const string transactionsQuery = """
                                         select
                                             t.id, t.description, t.amount,
                                             c.name, c.type,
                                             t.createdAt, t.updatedAt
                                         from wallet.transaction t
                                         inner join wallet.category c on t.categoryId = c.id
                                         where t.userId = @p_userId
                                           and t.createdAt >= @p_startDate and t.createdAt < @p_endDate + interval '1 millisecond'
                                         order by t.createdAt desc, t.id desc;
                                         """;

        await using (var command = ExportCommand(connection, transactionsQuery, request))
        await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken))
        {
            var cells = new DataCell[7];
            while (await reader.ReadAsync(cancellationToken))
            {
                cells[0] = new DataCell(reader.GetInt32(0));
                cells[1] = new DataCell(reader.GetString(1));
                cells[2] = new DataCell((double)reader.GetDecimal(2));
                cells[3] = new DataCell(reader.GetString(3));
                cells[4] = new DataCell(reader.GetInt16(4) == 1 ? "Income" : "Expense");
                cells[5] = new DataCell(TimeZoneInfo.ConvertTimeFromUtc(reader.GetDateTime(5), indianTz));
                cells[6] = new DataCell(TimeZoneInfo.ConvertTimeFromUtc(reader.GetDateTime(6), indianTz));
                await spreadsheet.AddRowAsync(cells, cancellationToken);
            }
        }

        await spreadsheet.StartWorksheetAsync("History", token: cancellationToken);
        await spreadsheet.AddRowAsync(
        [
            new DataCell("Transaction Id"),
            new DataCell("Previous Description"),
            new DataCell("Current Description"),
            new DataCell("Previous Amount"),
            new DataCell("Current Amount"),
            new DataCell("Update Date"),
            new DataCell("Previous Category"),
            new DataCell("Current Category")
        ], cancellationToken);

        const string historyQuery = """
                                    select
                                        tu.transactionId,
                                        tu.previousDescription, tu.currentDescription,
                                        tu.previousAmount, tu.currentAmount,
                                        tu.createdAt,
                                        coalesce(pc.name, 'Deleted category'),
                                        coalesce(cc.name, 'Deleted category')
                                    from wallet.transaction t
                                    inner join wallet.transaction_update tu on t.id = tu.transactionId
                                    left join wallet.category pc on tu.previousCategoryId = pc.id
                                    left join wallet.category cc on tu.currentCategoryId = cc.id
                                    where t.userId = @p_userId
                                      and t.createdAt >= @p_startDate and t.createdAt < @p_endDate + interval '1 millisecond'
                                    order by t.createdAt desc, t.id desc, tu.createdAt desc, tu.id desc;
                                    """;

        await using (var command = ExportCommand(connection, historyQuery, request))
        await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken))
        {
            var cells = new DataCell[8];
            while (await reader.ReadAsync(cancellationToken))
            {
                cells[0] = new DataCell(reader.GetInt32(0));
                cells[1] = new DataCell(reader.GetString(1));
                cells[2] = new DataCell(reader.GetString(2));
                cells[3] = new DataCell((double)reader.GetDecimal(3));
                cells[4] = new DataCell((double)reader.GetDecimal(4));
                cells[5] = new DataCell(TimeZoneInfo.ConvertTimeFromUtc(reader.GetDateTime(5), indianTz));
                cells[6] = new DataCell(reader.GetString(6));
                cells[7] = new DataCell(reader.GetString(7));
                await spreadsheet.AddRowAsync(cells, cancellationToken);
            }
        }

        await spreadsheet.FinishAsync(cancellationToken);
    }

    private static NpgsqlCommand ExportCommand(NpgsqlConnection connection, string query,
        ExportTransactionsRequest request)
    {
        var command = connection.CreateCommand();
        command.CommandText = query;
        command.Parameters.AddWithValue("p_userId", request.UserId);
        command.Parameters.AddWithValue("p_startDate", request.StartDate.ToDateTime());
        command.Parameters.AddWithValue("p_endDate", request.EndDate.ToDateTime());
        return command;
    }
}
