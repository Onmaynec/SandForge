using System.Text.Json;
using Microsoft.Data.Sqlite;
using SandForge.Core;
using SandForge.Domain;
using Xunit;

namespace SandForge.Core.Tests;

public sealed class MigrationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sandforge-migration-test-").FullName;
    private static readonly CancellationToken Token = CancellationToken.None;
    private static string Fixtures => Path.Combine(AppContext.BaseDirectory, "fixtures", "legacy");

    [Theory]
    [InlineData("config-v1.json", "config", 1, 2)]
    [InlineData("report-v03.json", "report", 0, 1)]
    [InlineData("report-v04.json", "report", 0, 1)]
    [InlineData("templates/template-v1.yaml", "template", 1, 2)]
    public async Task HistoricalDocumentMigratesWithoutChangingSource(string name, string contract, int from, int to)
    {
        string source = Path.Combine(_root, Path.GetFileName(name));
        File.Copy(Path.Combine(Fixtures, name), source);
        byte[] initial = File.ReadAllBytes(source);
        string output = Path.Combine(_root, "migrated" + Path.GetExtension(source));
        var compatibility = new CompatibilityService(new TemplateEngine());
        ContractValidationResult before = await compatibility.ValidateAsync(source, contract, Token);
        Assert.True(before.IsValid, string.Join("; ", before.Errors));
        Assert.Equal(from, before.DetectedVersion);
        Assert.NotEmpty(before.Warnings);
        var migration = new ContractMigrationService(compatibility);
        ContractMigrationResult result = await migration.MigrateAsync(source, output, contract, Token);
        Assert.Equal(from, result.FromVersion);
        Assert.Equal(to, result.ToVersion);
        Assert.Equal(initial, File.ReadAllBytes(source));
        Assert.True((await compatibility.ValidateAsync(output, contract, Token)).IsValid);
        await Assert.ThrowsAsync<InvalidDataException>(() => migration.MigrateAsync(source, output, contract, Token));
        if (contract == "report")
        {
            using var json = JsonDocument.Parse(File.ReadAllText(output));
            var session = json.RootElement.GetProperty("session");
            Assert.Equal("completed", session.GetProperty("status").GetString());
            Assert.Equal("preserve me", session.GetProperty("futureField").GetString());
            Assert.Equal(name.Contains("v04", StringComparison.Ordinal) ? "en" : "ru", json.RootElement.GetProperty("language").GetString());
        }
        if (contract == "config")
        {
            using var json = JsonDocument.Parse(File.ReadAllText(output));
            Assert.False(json.RootElement.GetProperty("updates").GetProperty("autoApply").GetBoolean());
            Assert.Equal("auto", json.RootElement.GetProperty("ui").GetProperty("language").GetString());
        }
    }

    [Fact]
    public async Task FutureAndMalformedVersionsFailClosed()
    {
        var compatibility = new CompatibilityService(new TemplateEngine());
        string source = Path.Combine(_root, "report.json"), output = Path.Combine(_root, "out.json");
        foreach (string version in new[] { "99", "\"0\"", "null", "1.5" })
        {
            await File.WriteAllTextAsync(source, "{\"schemaVersion\":" + version + ",\"language\":\"ru\",\"session\":{}}");
            Assert.False((await compatibility.ValidateAsync(source, "report", Token)).IsValid);
            await Assert.ThrowsAsync<InvalidDataException>(() => new ContractMigrationService(compatibility).MigrateAsync(source, output, "report", Token));
            Assert.False(File.Exists(output));
        }
    }

    [Fact]
    public async Task SqliteV1UpgradeImportsOnceAndDoesNotOverwriteNewerRows()
    {
        string db = Path.Combine(_root, "sandforge.db");
        await SqlAsync(db, File.ReadAllText(Path.Combine(Fixtures, "sqlite-v1.sql")));
        var store = new SessionStore(_root);
        var old = new SandboxSession
        {
            Id = "legacy-session", TemplateId = "minimal", CreatedAt = DateTimeOffset.UtcNow,
            Status = SessionStatus.Failed, WorkspacePath = "existing", ConfigurationPath = "config",
            TargetFileHash = new string('A', 64), Risk = RiskLevel.Low
        };
        // Create a genuine v1 row before first v3 API access.
        await SqlAsync(db, """
            INSERT INTO Sessions(Id,TemplateId,CreatedAt,Status,WorkspacePath,ConfigurationPath,TargetFileHash,Risk,CleanupState,UpdatedAt)
            VALUES('legacy-session','minimal','2026-08-01T00:00:00+00:00',10,'existing','config',
            'AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA',0,0,'2026-08-01T00:00:00+00:00');
            """);
        string legacy = Path.Combine(_root, "sessions", "index.json");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        var other = old with { Id = "new-from-index", Status = SessionStatus.Completed };
        File.WriteAllText(legacy, JsonSerializer.Serialize(new[] { old with { Status = SessionStatus.Completed }, other }));
        byte[] initial = File.ReadAllBytes(legacy);
        Assert.Equal(2, (await store.LoadAsync(Token)).Count);
        Assert.Equal(SessionStatus.Failed, (await store.FindAsync(old.Id, Token))!.Status);
        Assert.Equal(initial, File.ReadAllBytes(legacy));
        await store.DeleteAsync(other.Id, Token);
        Assert.Single(await new SessionStore(_root).LoadAsync(Token));
        Assert.Equal(3L, await ScalarAsync(db, "SELECT MAX(Version) FROM MigrationHistory"));
        Assert.Equal(1L, await ScalarAsync(db, "SELECT ImportedCount FROM LegacySessionImport"));
        Assert.Equal(1L, await ScalarAsync(db, "SELECT ExistingCount FROM LegacySessionImport"));
    }

    [Fact]
    public async Task InvalidLegacyIndexRollsBackMigrationAndRetainsSource()
    {
        string db = Path.Combine(_root, "sandforge.db");
        await SqlAsync(db, File.ReadAllText(Path.Combine(Fixtures, "sqlite-v1.sql")));
        string legacy = Path.Combine(_root, "sessions", "index.json");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        string payload = "[{\"Id\":\"invalid\"}]";
        File.WriteAllText(legacy, payload);
        await Assert.ThrowsAnyAsync<Exception>(() => new SessionStore(_root).LoadAsync(Token));
        Assert.Equal(payload, File.ReadAllText(legacy));
        Assert.Equal(1L, await ScalarAsync(db, "SELECT MAX(Version) FROM MigrationHistory"));
        Assert.Equal(0L, await ScalarAsync(db, "SELECT COUNT(*) FROM sqlite_master WHERE name='LegacySessionImport'"));
    }

    [Fact]
    public async Task FutureSqliteHistoryIsRejectedWithoutChangingIt()
    {
        string db = Path.Combine(_root, "sandforge.db");
        await SqlAsync(db, File.ReadAllText(Path.Combine(Fixtures, "sqlite-v1.sql")));
        await SqlAsync(db, "INSERT INTO MigrationHistory VALUES(99,'future')");
        await Assert.ThrowsAsync<InvalidDataException>(() => new SessionStore(_root).LoadAsync(Token));
        Assert.Equal(99L, await ScalarAsync(db, "SELECT MAX(Version) FROM MigrationHistory"));
        Assert.Equal(0L, await ScalarAsync(db, "SELECT COUNT(*) FROM sqlite_master WHERE name='SessionTemplateTrust'"));
    }

    private static async Task SqlAsync(string db, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={db};Pooling=False");
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<object?> ScalarAsync(string db, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={db};Pooling=False");
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(Token);
    }
    public void Dispose() => Directory.Delete(_root, true);
}
