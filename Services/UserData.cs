using InfraCommon.Contracts.Wallet;
using Dapper;
using Grpc.Core;
using Npgsql;
using Wallet.Models;
using InfraCommon.Grpcx;

namespace Wallet.Services;

public sealed class UserData(ILogger<UserData> logger, NpgsqlDataSource dataSource, ServiceOptions options)
    : UserDataService.UserDataServiceBase
{
    public override async Task<SimpleResponse> PurgeUser(PurgeUserRequest request, ServerCallContext context)
    {
        using var cts = context.CreateTimeout(options);
        await using var connection = await dataSource.OpenConnectionAsync(cts.Token);

        var result = await connection.QuerySingleAsync<DbFuncResponse>(new CommandDefinition(
            "select outcode from wallet.delete_user_data(p_userId := @p_userId)",
            new { p_userId = request.TargetUserId }, cancellationToken: cts.Token));

        logger.LogInformation("User {UserId} purged wallet data of user {TargetUserId} with outcode {Outcode}",
            request.UserId, request.TargetUserId, result.Outcode);

        return result.Outcode switch
        {
            -1 => new SimpleResponse { Message = "User data deleted successfully!" },
            _ => throw new RpcException(new Status(StatusCode.Internal, $"Database error (outcode {result.Outcode})"))
        };
    }

    public override async Task<UserIdsResponse> ListUserIds(ListUserIdsRequest request, ServerCallContext context)
    {
        using var cts = context.CreateTimeout(options);
        await using var connection = await dataSource.OpenConnectionAsync(cts.Token);

        var result = await connection.QueryAsync<int>(new CommandDefinition(
            "select userId from wallet.list_user_ids()", cancellationToken: cts.Token));

        var response = new UserIdsResponse();
        response.UserIds.AddRange(result);
        return response;
    }
}
