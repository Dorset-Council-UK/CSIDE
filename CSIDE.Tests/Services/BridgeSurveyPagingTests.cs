using CSIDE.Data;
using CSIDE.Data.Models.Surveys;
using CSIDE.Data.Services;
using CSIDE.Shared.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using System.ComponentModel;
using System.Data;
using System.Data.Common;

namespace CSIDE.Tests.Services;

public class BridgeSurveyPagingTests
{
    [Theory]
    [InlineData(nameof(BridgeSurveyListViewModel.EndDate))]
    [InlineData(nameof(BridgeSurveyListViewModel.ParishName))]
    [InlineData(nameof(BridgeSurveyListViewModel.Status))]
    public async Task GetBridgeSurveysPage_FiltersCountsAndPagesInPostgres(string sortColumn)
    {
        var commands = new SurveyCommands(totalCount: 45);
        var service = CreateService(commands);

        var result = await service.GetBridgeSurveysPage(
            [SurveyStatus.Verified, SurveyStatus.Rejected], "surveyor", [17], sortColumn,
            ListSortDirection.Descending, pageNumber: 8, pageSize: 20, ct: TestContext.Current.CancellationToken);

        Assert.Equal(45, result.TotalResults);
        Assert.Equal(3, result.PageNumber);
        Assert.Collection(commands.Executed,
            count =>
            {
                Assert.Contains("count(*)", count.Sql, StringComparison.OrdinalIgnoreCase);
                AssertFilters(count.Sql);
                Assert.DoesNotContain("LIMIT", count.Sql, StringComparison.OrdinalIgnoreCase);
            },
            page =>
            {
                AssertFilters(page.Sql);
                Assert.Matches(@"(?s)ORDER BY .+? DESC, \w+\.id\s+LIMIT @\w+ OFFSET @\w+", page.Sql);
                Assert.Equal(20, page.Parameters[^2]);
                Assert.Equal(40, page.Parameters[^1]);
                Assert.DoesNotContain("geom", page.Sql, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("survey_media", page.Sql, StringComparison.OrdinalIgnoreCase);
            });
    }

    [Fact]
    public async Task GetBridgeSurveysPage_WithNoMatches_SkipsPageQuery()
    {
        var commands = new SurveyCommands(totalCount: 0);
        var service = CreateService(commands);

        var result = await service.GetBridgeSurveysPage(
            [SurveyStatus.Incomplete], null, [], null, ListSortDirection.Ascending,
            pageNumber: 2, pageSize: 20, ct: TestContext.Current.CancellationToken);

        Assert.Equal(1, result.PageNumber);
        Assert.Equal(0, result.TotalResults);
        Assert.Empty(result.Results);
        var count = Assert.Single(commands.Executed);
        Assert.DoesNotContain("surveyor_id", count.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("maintenance_team_id", count.Sql, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertFilters(string sql)
    {
        Assert.Contains(".status", sql, StringComparison.Ordinal);
        Assert.Contains(".surveyor_id", sql, StringComparison.Ordinal);
        Assert.Contains(".maintenance_team_id", sql, StringComparison.Ordinal);
    }

    private static InfrastructureService CreateService(SurveyCommands commands)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost;Database=unused", npgsql =>
                npgsql.UseNodaTime().UseNetTopologySuite().MapEnum<SurveyStatus>("survey_status", "cside"))
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(new NoConnection(), commands)
            .Options;
        return new InfrastructureService(new SurveyContextFactory(options));
    }

    private sealed class SurveyContextFactory(DbContextOptions<ApplicationDbContext> options) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(options, Options.Create(new DatabaseOptions { Schema = "cside" }));
    }

    // Exercise Npgsql query translation without connecting to a database.
    private sealed class NoConnection : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult.Suppress());
    }

    private sealed class SurveyCommands(int totalCount) : DbCommandInterceptor
    {
        public List<(string Sql, object?[] Parameters)> Executed { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Executed.Add((command.CommandText, [.. command.Parameters.Cast<DbParameter>().Select(parameter => parameter.Value)]));
            using var table = new DataTable { Locale = System.Globalization.CultureInfo.InvariantCulture };
            if (Executed.Count == 1)
            {
                table.Columns.Add("count", typeof(int));
                table.Rows.Add(totalCount);
            }

            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
        }
    }
}
