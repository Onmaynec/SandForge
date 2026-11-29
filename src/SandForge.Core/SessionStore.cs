using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using SandForge.Domain;

namespace SandForge.Core;

public sealed class SessionStore
{
    private readonly string _dataDirectory;
    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private bool _initialized;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public SessionStore(string dataDirectory)
    {
        _dataDirectory = Path.GetFullPath(dataDirectory);
        _databasePath = Path.Combine(_dataDirectory, "sandforge.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            ForeignKeys = true
        }.ToString();
    }

    public const int CurrentSchemaVersion = 3;
    public string DatabasePath => _databasePath;
    public string DataDirectory => _dataDirectory;

    public async Task SaveAsync(SandboxSession session, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        using SqliteTransaction transaction = connection.BeginTransaction();
        await SaveCoreAsync(connection, transaction, session, cancellationToken);
        transaction.Commit();
    }

    private static async Task SaveCoreAsync(SqliteConnection connection, SqliteTransaction transaction, SandboxSession session, CancellationToken cancellationToken)
    {
        await using (SqliteCommand command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO Sessions
                (Id, TemplateId, CreatedAt, StartedAt, EndedAt, Status, WorkspacePath, ConfigurationPath,
                 TargetFileHash, Risk, SandboxProcessId, CleanupState, Error, UpdatedAt)
                VALUES ($id, $template, $created, $started, $ended, $status, $workspace, $config,
                        $hash, $risk, $pid, $cleanup, $error, $updated)
                ON CONFLICT(Id) DO UPDATE SET
                    TemplateId=excluded.TemplateId, StartedAt=excluded.StartedAt, EndedAt=excluded.EndedAt,
                    Status=excluded.Status, WorkspacePath=excluded.WorkspacePath,
                    ConfigurationPath=excluded.ConfigurationPath, TargetFileHash=excluded.TargetFileHash,
                    Risk=excluded.Risk, SandboxProcessId=excluded.SandboxProcessId,
                    CleanupState=excluded.CleanupState, Error=excluded.Error, UpdatedAt=excluded.UpdatedAt;
                """;
            Add(command, "$id", session.Id);
            Add(command, "$template", session.TemplateId);
            Add(command, "$created", session.CreatedAt.ToString("O"));
            Add(command, "$started", session.StartedAt?.ToString("O"));
            Add(command, "$ended", session.EndedAt?.ToString("O"));
            Add(command, "$status", (int)session.Status);
            Add(command, "$workspace", session.WorkspacePath);
            Add(command, "$config", session.ConfigurationPath);
            Add(command, "$hash", session.TargetFileHash);
            Add(command, "$risk", (int)session.Risk);
            Add(command, "$pid", session.SandboxProcessId);
            Add(command, "$cleanup", (int)session.Cleanup);
            Add(command, "$error", session.Error);
            Add(command, "$updated", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await ExecuteAsync(connection, transaction, "DELETE FROM SessionTemplateTrust WHERE SessionId=$id", session.Id, cancellationToken);
        if (session.TemplateTrust is not null)
        {
            await using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO SessionTemplateTrust(SessionId, TrustJson) VALUES ($id, $trust)";
            Add(command, "$id", session.Id);
            Add(command, "$trust", JsonSerializer.Serialize(session.TemplateTrust, JsonOptions));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await ExecuteAsync(connection, transaction, "DELETE FROM SessionArtifacts WHERE SessionId=$id", session.Id, cancellationToken);
        foreach (SessionArtifact artifact in session.Artifacts)
        {
            await using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO SessionArtifacts(Id, SessionId, Type, RelativePath, Size, Sha256, CreatedAt)
                VALUES($artifactId, $sessionId, $type, $path, $size, $hash, $created);
                """;
            Add(command, "$artifactId", artifact.Id);
            Add(command, "$sessionId", session.Id);
            Add(command, "$type", artifact.Type);
            Add(command, "$path", artifact.RelativePath);
            Add(command, "$size", artifact.Size);
            Add(command, "$hash", artifact.Sha256);
            Add(command, "$created", artifact.CreatedAt.ToString("O"));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await ExecuteAsync(connection, transaction, "DELETE FROM CollectorResults WHERE SessionId=$id", session.Id, cancellationToken);
        foreach (CollectorResult collector in session.Collectors)
        {
            await using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO CollectorResults(SessionId, CollectorId, RelativePath, ItemCount, Error)
                VALUES($sessionId, $collectorId, $path, $count, $error);
                """;
            Add(command, "$sessionId", session.Id);
            Add(command, "$collectorId", collector.Id);
            Add(command, "$path", collector.RelativePath);
            Add(command, "$count", collector.ItemCount);
            Add(command, "$error", collector.Error);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

    }

    public async Task<IReadOnlyList<SandboxSession>> LoadAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        var sessions = new List<SandboxSession>();
        await using (SqliteCommand command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Sessions.*, SessionTemplateTrust.TrustJson FROM Sessions LEFT JOIN SessionTemplateTrust ON Sessions.Id=SessionTemplateTrust.SessionId ORDER BY CreatedAt DESC";
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) sessions.Add(ReadSessionRow(reader));
        }
        for (int i = 0; i < sessions.Count; i++)
        {
            SandboxSession session = sessions[i];
            sessions[i] = session with
            {
                Artifacts = await ReadArtifactsAsync(connection, session.Id, cancellationToken),
                Collectors = await ReadCollectorsAsync(connection, session.Id, cancellationToken)
            };
        }
        return sessions;
    }

    public async Task<SandboxSession?> FindAsync(string id, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        SandboxSession? session;
        await using (SqliteCommand command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Sessions.*, SessionTemplateTrust.TrustJson FROM Sessions LEFT JOIN SessionTemplateTrust ON Sessions.Id=SessionTemplateTrust.SessionId WHERE Sessions.Id=$id";
            Add(command, "$id", id);
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            session = await reader.ReadAsync(cancellationToken) ? ReadSessionRow(reader) : null;
        }
        if (session is null) return null;
        return session with
        {
            Artifacts = await ReadArtifactsAsync(connection, session.Id, cancellationToken),
            Collectors = await ReadCollectorsAsync(connection, session.Id, cancellationToken)
        };
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        using SqliteTransaction transaction = connection.BeginTransaction();
        await ExecuteAsync(connection, transaction, "DELETE FROM SessionArtifacts WHERE SessionId=$id", id, cancellationToken);
        await ExecuteAsync(connection, transaction, "DELETE FROM CollectorResults WHERE SessionId=$id", id, cancellationToken);
        await ExecuteAsync(connection, transaction, "DELETE FROM Sessions WHERE Id=$id", id, cancellationToken);
        transaction.Commit();
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized) return;
        await _initializationLock.WaitAsync(cancellationToken);
        try
        {
            if (_initialized) return;
            SafePaths.RejectReparsePoints(_databasePath);
            Directory.CreateDirectory(_dataDirectory);
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            // An immediate transaction serializes migration across independent processes.
            using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            long historyExists = (long)(await ScalarAsync(connection, transaction,
                "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='MigrationHistory'", cancellationToken))!;
            if (historyExists == 0)
            {
                long tables = (long)(await ScalarAsync(connection, transaction,
                    "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'", cancellationToken))!;
                if (tables != 0) throw new InvalidDataException(DiagnosticText.Get("Db_Unknown"));
                await SqlAsync(connection, transaction, "CREATE TABLE MigrationHistory(Version INTEGER PRIMARY KEY, AppliedAt TEXT NOT NULL)", cancellationToken);
            }

            var versions = new List<int>();
            await using (SqliteCommand command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "SELECT Version FROM MigrationHistory ORDER BY Version";
                await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) versions.Add(reader.GetInt32(0));
            }
            if (versions.Count > CurrentSchemaVersion || !versions.SequenceEqual(Enumerable.Range(1, versions.Count)))
                throw new InvalidDataException(DiagnosticText.Get("Db_History"));

            for (int version = versions.Count + 1; version <= CurrentSchemaVersion; version++)
            {
                string migration = version switch
                {
                    1 => """
                CREATE TABLE Sessions(
                    Id TEXT PRIMARY KEY,
                    TemplateId TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    StartedAt TEXT NULL,
                    EndedAt TEXT NULL,
                    Status INTEGER NOT NULL,
                    WorkspacePath TEXT NOT NULL,
                    ConfigurationPath TEXT NOT NULL,
                    TargetFileHash TEXT NOT NULL,
                    Risk INTEGER NOT NULL,
                    SandboxProcessId INTEGER NULL,
                    CleanupState INTEGER NOT NULL DEFAULT 0,
                    Error TEXT NULL,
                    UpdatedAt TEXT NOT NULL
                );
                CREATE TABLE SessionArtifacts(
                    Id TEXT PRIMARY KEY,
                    SessionId TEXT NOT NULL REFERENCES Sessions(Id) ON DELETE CASCADE,
                    Type TEXT NOT NULL,
                    RelativePath TEXT NOT NULL,
                    Size INTEGER NOT NULL,
                    Sha256 TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL
                );
                CREATE TABLE CollectorResults(
                    SessionId TEXT NOT NULL REFERENCES Sessions(Id) ON DELETE CASCADE,
                    CollectorId TEXT NOT NULL,
                    RelativePath TEXT NOT NULL,
                    ItemCount INTEGER NOT NULL,
                    Error TEXT NULL,
                    PRIMARY KEY(SessionId, CollectorId)
                );
                """,
                    2 => """
                        CREATE TABLE SessionTemplateTrust(
                            SessionId TEXT PRIMARY KEY REFERENCES Sessions(Id) ON DELETE CASCADE,
                            TrustJson TEXT NOT NULL
                        );
                        """,
                    3 => """
                        CREATE TABLE LegacySessionImport(
                            Id INTEGER PRIMARY KEY CHECK(Id=1),
                            Sha256 TEXT NOT NULL,
                            ImportedCount INTEGER NOT NULL,
                            ExistingCount INTEGER NOT NULL,
                            ImportedAt TEXT NOT NULL
                        );
                        """,
                    _ => throw new InvalidDataException(DiagnosticText.Get("Db_History"))
                };
                await SqlAsync(connection, transaction, migration, cancellationToken);
                await using SqliteCommand record = connection.CreateCommand();
                record.Transaction = transaction;
                record.CommandText = "INSERT INTO MigrationHistory(Version, AppliedAt) VALUES($version, $time)";
                Add(record, "$version", version);
                Add(record, "$time", DateTimeOffset.UtcNow.ToString("O"));
                await record.ExecuteNonQueryAsync(cancellationToken);
            }

            await ImportLegacyJsonAsync(connection, transaction, cancellationToken);
            await using (SqliteCommand check = connection.CreateCommand())
            {
                check.Transaction = transaction;
                check.CommandText = "PRAGMA foreign_key_check";
                await using SqliteDataReader reader = await check.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken)) throw new InvalidDataException(DiagnosticText.Get("Db_ForeignKeys"));
            }
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
            _initialized = true;
        }
        finally { _initializationLock.Release(); }
    }

    private async Task ImportLegacyJsonAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        string legacyPath = Path.Combine(_dataDirectory, "sessions", "index.json");
        SafePaths.RejectReparsePoints(legacyPath);
        if (!File.Exists(legacyPath)) return;
        byte[] bytes;
        await using (var stream = new FileStream(legacyPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length > 64 * 1024 * 1024) throw new InvalidDataException(DiagnosticText.Get("Db_LegacyLarge"));
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken);
            bytes = buffer.ToArray();
        }
        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        string? imported = await ScalarAsync(connection, transaction, "SELECT Sha256 FROM LegacySessionImport WHERE Id=1", cancellationToken) as string;
        if (imported is not null)
        {
            if (!imported.Equals(hash, StringComparison.Ordinal)) throw new InvalidDataException(DiagnosticText.Get("Db_LegacyChanged"));
            return; // Never replay a committed import, including after a crash or a session deletion.
        }
        string json = System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        using JsonDocument doc = JsonDocument.Parse(json);
        PackageVerifier.RejectDuplicateProperties(doc.RootElement);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException(DiagnosticText.Get("Db_LegacyInvalid"));
        var sessions = new List<SandboxSession>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement item in doc.RootElement.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            SandboxSession session = ContractMigrationService.ReadLegacySession(item.GetRawText());
            if (!ids.Add(session.Id)) throw new InvalidDataException(DiagnosticText.Get("Db_LegacyInvalid"));
            sessions.Add(session);
        }
        int added = 0, existing = 0;
        foreach (SandboxSession session in sessions)
        {
            await using SqliteCommand probe = connection.CreateCommand();
            probe.Transaction = transaction;
            probe.CommandText = "SELECT COUNT(*) FROM Sessions WHERE Id=$id COLLATE NOCASE";
            Add(probe, "$id", session.Id);
            if ((long)(await probe.ExecuteScalarAsync(cancellationToken))! != 0) { existing++; continue; }
            await SaveCoreAsync(connection, transaction, session, cancellationToken);
            added++;
        }
        await using SqliteCommand marker = connection.CreateCommand();
        marker.Transaction = transaction;
        marker.CommandText = "INSERT INTO LegacySessionImport(Id, Sha256, ImportedCount, ExistingCount, ImportedAt) VALUES(1, $hash, $added, $existing, $time)";
        Add(marker, "$hash", hash);
        Add(marker, "$added", added);
        Add(marker, "$existing", existing);
        Add(marker, "$time", DateTimeOffset.UtcNow.ToString("O"));
        await marker.ExecuteNonQueryAsync(cancellationToken);
        // Keep original bytes as recovery evidence. The committed marker prevents reimport.
    }

    private static async Task<object?> ScalarAsync(SqliteConnection connection, SqliteTransaction transaction, string sql, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(token);
    }

    private static async Task SqlAsync(SqliteConnection connection, SqliteTransaction transaction, string sql, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(token);
    }

    private static SandboxSession ReadSessionRow(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(reader.GetOrdinal("Id")),
        TemplateId = reader.GetString(reader.GetOrdinal("TemplateId")),
        TemplateTrust = reader.IsDBNull(reader.GetOrdinal("TrustJson")) ? null : JsonSerializer.Deserialize<TemplateTrustInfo>(reader.GetString(reader.GetOrdinal("TrustJson")), JsonOptions),
        CreatedAt = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("CreatedAt"))),
        StartedAt = ReadDate(reader, "StartedAt"),
        EndedAt = ReadDate(reader, "EndedAt"),
        Status = (SessionStatus)reader.GetInt32(reader.GetOrdinal("Status")),
        WorkspacePath = reader.GetString(reader.GetOrdinal("WorkspacePath")),
        ConfigurationPath = reader.GetString(reader.GetOrdinal("ConfigurationPath")),
        TargetFileHash = reader.GetString(reader.GetOrdinal("TargetFileHash")),
        Risk = (RiskLevel)reader.GetInt32(reader.GetOrdinal("Risk")),
        SandboxProcessId = reader.IsDBNull(reader.GetOrdinal("SandboxProcessId")) ? null : reader.GetInt32(reader.GetOrdinal("SandboxProcessId")),
        Cleanup = (CleanupState)reader.GetInt32(reader.GetOrdinal("CleanupState")),
        Error = reader.IsDBNull(reader.GetOrdinal("Error")) ? null : reader.GetString(reader.GetOrdinal("Error"))
    };

    private static async Task<IReadOnlyList<SessionArtifact>> ReadArtifactsAsync(SqliteConnection connection, string sessionId, CancellationToken cancellationToken)
    {
        var result = new List<SessionArtifact>();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM SessionArtifacts WHERE SessionId=$id ORDER BY RelativePath";
        Add(command, "$id", sessionId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(new SessionArtifact
        {
            Id = reader.GetString(reader.GetOrdinal("Id")),
            Type = reader.GetString(reader.GetOrdinal("Type")),
            RelativePath = reader.GetString(reader.GetOrdinal("RelativePath")),
            Size = reader.GetInt64(reader.GetOrdinal("Size")),
            Sha256 = reader.GetString(reader.GetOrdinal("Sha256")),
            CreatedAt = DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal("CreatedAt")))
        });
        return result;
    }

    private static async Task<IReadOnlyList<CollectorResult>> ReadCollectorsAsync(SqliteConnection connection, string sessionId, CancellationToken cancellationToken)
    {
        var result = new List<CollectorResult>();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM CollectorResults WHERE SessionId=$id ORDER BY CollectorId";
        Add(command, "$id", sessionId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(new CollectorResult
        {
            Id = reader.GetString(reader.GetOrdinal("CollectorId")),
            RelativePath = reader.GetString(reader.GetOrdinal("RelativePath")),
            ItemCount = reader.GetInt32(reader.GetOrdinal("ItemCount")),
            Error = reader.IsDBNull(reader.GetOrdinal("Error")) ? null : reader.GetString(reader.GetOrdinal("Error"))
        });
        return result;
    }

    private static DateTimeOffset? ReadDate(SqliteDataReader reader, string name) =>
        reader.IsDBNull(reader.GetOrdinal(name)) ? null : DateTimeOffset.Parse(reader.GetString(reader.GetOrdinal(name)));

    private static async Task ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, string sql, string id, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        Add(command, "$id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void Add(SqliteCommand command, string name, object? value) =>
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
}
