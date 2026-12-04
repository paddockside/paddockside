using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Paddockside.Infrastructure.Persistence;

/// <summary>
/// For <c>dotnet ef database update</c> only (the design-time factories): when PADDOCKSIDE_SQL_TOKEN holds an Azure SQL access
/// token, connections use it. tools/deploy/deploy.ps1 fills it from <c>az account get-access-token</c>, because SqlClient's own
/// "Active Directory Default" doesn't find the az sign-in on David's machine (it tries managed identity and stops). The running
/// app never uses this.
/// </summary>
internal sealed class DesignTimeAccessToken : DbConnectionInterceptor
{
    public const string Variable = "PADDOCKSIDE_SQL_TOKEN";

    public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        Apply(connection);
        return result;
    }

    public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        Apply(connection);
        return ValueTask.FromResult(result);
    }

    private static void Apply(DbConnection connection)
    {
        var token = Environment.GetEnvironmentVariable(Variable);
        if (string.IsNullOrWhiteSpace(token) || connection is not SqlConnection sql || sql.State != System.Data.ConnectionState.Closed) return;
        if (new SqlConnectionStringBuilder(sql.ConnectionString).Authentication != SqlAuthenticationMethod.NotSpecified) return;
        sql.AccessToken = token.Trim();
    }
}
