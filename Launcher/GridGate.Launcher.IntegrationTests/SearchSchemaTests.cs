using MySqlConnector;
using Xunit;

namespace GridGate.Launcher.IntegrationTests;

[Collection(GridCollection.Name)]
public sealed class SearchSchemaTests(MoneyMariaDb maria) : IClassFixture<MoneyMariaDb>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Schema_is_created_once_and_again_is_harmless()
    {
        var db = await maria.FreshAsync();

        await db.EnsureSearchSchemaAsync();
        await db.EnsureSearchSchemaAsync();

        Assert.Equal(5, await db.Scalar("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = 'search'"));
        foreach (var table in new[] { "search_regions", "search_parcels", "search_objects", "search_events", "state" })
            Assert.Equal(1, await db.Scalar($"SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = 'search' AND table_name = '{table}'"));
        Assert.Equal("3", await db.Text("SELECT value FROM `search`.`state` WHERE name = 'schema_version'"));
    }

    [Fact]
    public async Task A_parcels_table_from_before_the_indexes_gets_them()
    {
        var db = await maria.FreshAsync();
        await db.EnsureSearchSchemaAsync();
        await db.Sql("DROP INDEX parcels_by_owner ON `search`.`search_parcels`; DROP INDEX parcels_by_group ON `search`.`search_parcels`");

        await db.EnsureSearchSchemaAsync();

        foreach (var (index, column) in new[] { ("parcels_by_owner", "owner_id"), ("parcels_by_group", "group_id") })
            Assert.Equal(1, await db.Scalar("SELECT COUNT(*) FROM information_schema.statistics WHERE table_schema = 'search' " +
                $"AND table_name = 'search_parcels' AND index_name = '{index}' AND column_name = '{column}'"));
    }

    [Fact]
    public async Task Searchuser_can_write_rows_but_cannot_drop_tables()
    {
        var db = await maria.FreshAsync();
        await db.EnsureSearchSchemaAsync();
        await using var conn = await db.OpenSearch(Ct);

        await using (var insert = new MySqlCommand("INSERT INTO search_objects (object_id, region_id) VALUES (UUID(), UUID())", conn))
            Assert.Equal(1, await insert.ExecuteNonQueryAsync(Ct));
        await using var drop = new MySqlCommand("DROP TABLE search_parcels", conn);

        await Assert.ThrowsAsync<MySqlException>(() => drop.ExecuteNonQueryAsync(Ct));
    }
}
