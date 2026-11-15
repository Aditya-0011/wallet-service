using System.Web;
using Npgsql;

namespace Wallet.Db;

public static class PostgresSetup
{
    public static void AddPostgresDb(this IServiceCollection services)
    {
        var connectionUrl = Environment.GetEnvironmentVariable("POSTGRES_URL");
        
        if (string.IsNullOrWhiteSpace(connectionUrl))
        {
            throw new InvalidOperationException("POSTGRES_URL environment variable is not set");
        }

        var finalConnectionString = connectionUrl;

        if (Uri.TryCreate(connectionUrl, UriKind.Absolute, out var uri) && 
            uri.Scheme is "postgres" or "postgresql")
        {
            var userInfo = uri.UserInfo.Split(':', 2);
            var builder = new NpgsqlConnectionStringBuilder
            {
                Host = uri.Host,
                Port = uri.IsDefaultPort ? 5432 : uri.Port,
                Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')),
                Username = userInfo.Length > 0 ? Uri.UnescapeDataString(userInfo[0]) : string.Empty,
                Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : string.Empty
            };

            ApplyQuery(builder, uri.Query);

            finalConnectionString = builder.ConnectionString;
        }

        var connStringBuilder = new NpgsqlConnectionStringBuilder(finalConnectionString)
        {
            MaxPoolSize = 3,
            MinPoolSize = 1,
            ConnectionLifetime = 1800,     
            ConnectionIdleLifetime = 300,  
            KeepAlive = 60                
        };

        var dataSourceBuilder = new NpgsqlDataSourceBuilder(connStringBuilder.ConnectionString);

        var dataSource = dataSourceBuilder.Build();
        services.AddSingleton(dataSource);
    }

    private static void ApplyQuery(NpgsqlConnectionStringBuilder builder, string query)
    {
        var parameters = HttpUtility.ParseQueryString(query);

        foreach (var key in parameters.AllKeys)
        {
            if (string.IsNullOrEmpty(key)) continue;

            var value = parameters[key] ?? string.Empty;

            switch (key.ToLowerInvariant())
            {
                case "sslmode":
                    if (!Enum.TryParse<SslMode>(value.Replace("-", ""), ignoreCase: true, out var sslMode) ||
                        !Enum.IsDefined(sslMode))
                        throw new InvalidOperationException($"POSTGRES_URL has an unsupported sslmode '{value}'");
                    builder.SslMode = sslMode;
                    break;
                case "sslrootcert":
                    builder.RootCertificate = value;
                    break;
                case "sslcert":
                    builder.SslCertificate = value;
                    break;
                case "sslkey":
                    builder.SslKey = value;
                    break;
                case "channel_binding":
                    if (!Enum.TryParse<ChannelBinding>(value, ignoreCase: true, out var channelBinding) ||
                        !Enum.IsDefined(channelBinding))
                        throw new InvalidOperationException(
                            $"POSTGRES_URL has an unsupported channel_binding '{value}'");
                    builder.ChannelBinding = channelBinding;
                    break;
                case "application_name":
                    builder.ApplicationName = value;
                    break;
                case "connect_timeout":
                    if (!int.TryParse(value, out var timeout) || timeout < 0)
                        throw new InvalidOperationException("POSTGRES_URL has an invalid connect_timeout");
                    builder.Timeout = timeout;
                    break;
                case "options":
                    builder.Options = value;
                    break;
                default:
                    throw new InvalidOperationException($"POSTGRES_URL has an unsupported query parameter '{key}'");
            }
        }
    }
}
