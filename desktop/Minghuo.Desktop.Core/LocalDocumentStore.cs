using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minghuo.Desktop.Core;

public sealed record LocalDocument(
    Guid Id, ImportSource Source, string ConsentVersion, string State, int Revision, DateTimeOffset UpdatedAt,
    string? ErrorCode = null, bool Retryable = false);

public sealed record ReadingChatTurn(Guid RequestId, int Revision, string AnchorId, string Question, string Answer);

public sealed record PendingChatClear(Guid DocumentId, Guid Epoch);
public sealed record PendingDocumentRemoval(Guid DocumentId, Guid? OperationId);

public sealed class LocalDocumentStore
{
    private readonly string connectionString;

    public LocalDocumentStore(string databasePath)
    {
        var absolute = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = absolute,
            ForeignKeys = true,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();

        using var connection = Open();
        using var journal = connection.CreateCommand();
        journal.CommandText = "PRAGMA journal_mode = WAL;";
        journal.ExecuteScalar();

        using var transaction = connection.BeginTransaction(deferred: false);
        using var migration = connection.CreateCommand();
        migration.Transaction = transaction;
        migration.CommandText = "PRAGMA user_version;";
        switch (Convert.ToInt32(migration.ExecuteScalar(), CultureInfo.InvariantCulture))
        {
            case 0:
                migration.CommandText = """
                    CREATE TABLE documents_local (
                        doc_id TEXT PRIMARY KEY,
                        protected_source BLOB NOT NULL,
                        sha256 TEXT NOT NULL,
                        format TEXT NOT NULL,
                        size_bytes INTEGER NOT NULL,
                        consent_version TEXT NOT NULL,
                        cloud_state TEXT NOT NULL,
                        revision INTEGER NOT NULL,
                        updated_at TEXT NOT NULL,
                        remote_updated_at TEXT
                    );
                    PRAGMA user_version = 1;
                    """;
                migration.ExecuteNonQuery();
                goto case 1;
            case 1:
                migration.CommandText = """
                    ALTER TABLE documents_local ADD COLUMN error_code TEXT;
                    ALTER TABLE documents_local ADD COLUMN retryable INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE documents_local ADD COLUMN retry_request_id TEXT;
                    PRAGMA user_version = 2;
                    """;
                migration.ExecuteNonQuery();
                goto case 2;
            case 2:
                migration.CommandText = """
                    CREATE TABLE chat_epochs (
                        doc_id TEXT PRIMARY KEY REFERENCES documents_local(doc_id) ON DELETE CASCADE,
                        epoch TEXT NOT NULL
                    );
                    CREATE TABLE chat_turns (
                        doc_id TEXT NOT NULL REFERENCES chat_epochs(doc_id) ON DELETE CASCADE,
                        request_id TEXT NOT NULL,
                        saved_at INTEGER PRIMARY KEY AUTOINCREMENT,
                        protected_turn BLOB NOT NULL,
                        UNIQUE (doc_id, request_id)
                    );
                    CREATE INDEX ix_chat_turns_document ON chat_turns(doc_id, saved_at);
                    PRAGMA user_version = 3;
                    """;
                migration.ExecuteNonQuery();
                goto case 3;
            case 3:
                migration.CommandText = """
                    CREATE TABLE chat_clears (
                        doc_id TEXT NOT NULL REFERENCES documents_local(doc_id) ON DELETE CASCADE,
                        epoch TEXT NOT NULL,
                        PRIMARY KEY(doc_id, epoch)
                    );
                    PRAGMA user_version = 4;
                    """;
                migration.ExecuteNonQuery();
                goto case 4;
            case 4:
                migration.CommandText = """
                    CREATE TABLE document_removals (
                        doc_id TEXT PRIMARY KEY,
                        operation_id TEXT
                    );
                    PRAGMA user_version = 5;
                    """;
                migration.ExecuteNonQuery();
                goto case 5;
            case 5:
                migration.CommandText = """
                    CREATE TABLE IF NOT EXISTS badge_position (
                        id INTEGER PRIMARY KEY CHECK (id = 1),
                        dock_right INTEGER NOT NULL,
                        offset_ratio REAL NOT NULL CHECK (offset_ratio BETWEEN 0 AND 1)
                    );
                    PRAGMA user_version = 6;
                    """;
                migration.ExecuteNonQuery();
                goto case 6;
            case 6:
                migration.CommandText = """
                    ALTER TABLE badge_position ADD COLUMN monitor TEXT;
                    PRAGMA user_version = 7;
                    """;
                migration.ExecuteNonQuery();
                break;
            case 7:
                break;
            default:
                throw new InvalidDataException("Unsupported local document database version.");
        }
        transaction.Commit();
    }

    public (bool Right, double Ratio, string? Monitor)? ReadBadgePosition()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT dock_right, offset_ratio, monitor FROM badge_position WHERE id = 1;";
        using var row = command.ExecuteReader();
        return row.Read() ? (row.GetBoolean(0), row.GetDouble(1), row.IsDBNull(2) ? null : row.GetString(2)) : null;
    }

    public void SaveBadgePosition(bool right, double ratio, string? monitor = null)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO badge_position VALUES (1, $right, $ratio, $monitor);";
        command.Parameters.AddWithValue("$monitor", (object?)monitor ?? DBNull.Value);
        command.Parameters.AddWithValue("$right", right);
        command.Parameters.AddWithValue("$ratio", ratio);
        command.ExecuteNonQuery();
    }

    public LocalDocument Add(ImportSource source, string consentVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consentVersion);
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT INTO documents_local
            (doc_id, protected_source, sha256, format, size_bytes, consent_version, cloud_state, revision, updated_at)
            VALUES ($id, $source, $sha, $format, $size, $consent, 'awaiting_upload', 0, $updated);
            """;
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        command.Parameters.AddWithValue("$source", Protect(source));
        command.Parameters.AddWithValue("$sha", source.Sha256);
        command.Parameters.AddWithValue("$format", source.Format);
        command.Parameters.AddWithValue("$size", source.SizeBytes);
        command.Parameters.AddWithValue("$consent", consentVersion);
        command.Parameters.AddWithValue("$updated", Timestamp(now));
        command.ExecuteNonQuery();
        return new LocalDocument(id, source, consentVersion, "awaiting_upload", 0, now);
    }

    public IReadOnlyList<LocalDocument> ReadAll()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT doc_id, protected_source, sha256, format, size_bytes, consent_version,
                   cloud_state, revision, updated_at, error_code, retryable
            FROM documents_local ORDER BY updated_at DESC, doc_id;
            """;
        using var rows = command.ExecuteReader();
        var documents = new List<LocalDocument>();
        while (rows.Read())
        {
            var source = Unprotect(rows.GetFieldValue<byte[]>(1));
            documents.Add(new LocalDocument(
                Guid.ParseExact(rows.GetString(0), "D"),
                new ImportSource(source.Path, source.Name, rows.GetString(3), rows.GetInt64(4), rows.GetString(2)),
                rows.GetString(5), rows.GetString(6), rows.GetInt32(7),
                DateTimeOffset.ParseExact(rows.GetString(8), "O", CultureInfo.InvariantCulture),
                rows.IsDBNull(9) ? null : rows.GetString(9), rows.GetBoolean(10)));
        }
        return documents;
    }

    public void Remove(Guid documentId)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", documentId.ToString("D"));
        command.CommandText = """
            INSERT INTO document_removals(doc_id)
                SELECT doc_id FROM documents_local WHERE doc_id = $id
                ON CONFLICT(doc_id) DO NOTHING;
            DELETE FROM documents_local WHERE doc_id = $id;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
        command.Transaction = null;
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<PendingDocumentRemoval> ReadPendingRemovals()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT doc_id, operation_id FROM document_removals ORDER BY doc_id;";
        using var rows = command.ExecuteReader();
        var pending = new List<PendingDocumentRemoval>();
        while (rows.Read())
            pending.Add(new PendingDocumentRemoval(Guid.ParseExact(rows.GetString(0), "D"),
                rows.IsDBNull(1) ? null : Guid.ParseExact(rows.GetString(1), "D")));
        return pending;
    }

    internal void RecordRemovalOperation(Guid documentId, Guid operationId)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE document_removals SET operation_id = $operation WHERE doc_id = $id;";
        command.Parameters.AddWithValue("$operation", operationId.ToString("D"));
        command.Parameters.AddWithValue("$id", documentId.ToString("D"));
        command.ExecuteNonQuery();
    }

    internal void AcknowledgeRemoval(Guid documentId)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "DELETE FROM document_removals WHERE doc_id = $id;";
        command.Parameters.AddWithValue("$id", documentId.ToString("D"));
        command.ExecuteNonQuery();
    }

    public void SaveStatus(DocumentStatus status)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            UPDATE documents_local SET cloud_state = $state, revision = $revision,
                updated_at = $updated, remote_updated_at = $updated, error_code = $error, retryable = $retryable,
                retry_request_id = CASE WHEN revision < $revision OR remote_updated_at < $updated
                    OR $state <> 'failed' THEN NULL ELSE retry_request_id END
            WHERE doc_id = $id AND (remote_updated_at IS NULL OR revision < $revision OR
                (revision = $revision AND remote_updated_at <= $updated));
            """;
        command.Parameters.AddWithValue("$id", status.Id.ToString("D"));
        command.Parameters.AddWithValue("$state", status.State);
        command.Parameters.AddWithValue("$error", (object?)status.ErrorCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$retryable", status.Retryable);
        command.Parameters.AddWithValue("$revision", status.Revision);
        command.Parameters.AddWithValue("$updated", Timestamp(status.UpdatedAt));
        command.ExecuteNonQuery();
    }

    public Guid? BeginAnalysisRetry(Guid documentId)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            UPDATE documents_local SET retry_request_id = COALESCE(retry_request_id, $request)
            WHERE doc_id = $id AND cloud_state = 'failed' AND retryable = 1
            RETURNING retry_request_id;
            """;
        command.Parameters.AddWithValue("$id", documentId.ToString("D"));
        command.Parameters.AddWithValue("$request", Guid.NewGuid().ToString("D"));
        return command.ExecuteScalar() is string request ? Guid.ParseExact(request, "D") : null;
    }

    public LocalDocument Relocate(LocalDocument document, ImportSource inspected)
    {
        if (document.Source.Sha256 != inspected.Sha256 || document.Source.Format != inspected.Format ||
            document.Source.SizeBytes != inspected.SizeBytes)
            throw new InvalidDataException("The replacement is not the originally approved document.");
        var source = new ImportSource(inspected.Path, document.Source.DisplayName,
            inspected.Format, inspected.SizeBytes, inspected.Sha256);
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE documents_local SET protected_source = $value WHERE doc_id = $id;";
        command.Parameters.AddWithValue("$id", document.Id.ToString("D"));
        command.Parameters.AddWithValue("$value", Protect(source));
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("The local document is missing.");
        return document with { Source = source };
    }

    public Guid GetChatEpoch(Guid documentId)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO chat_epochs(doc_id, epoch) VALUES ($doc, $epoch)
            ON CONFLICT(doc_id) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$doc", documentId.ToString("D"));
        command.Parameters.AddWithValue("$epoch", Guid.NewGuid().ToString("D"));
        command.ExecuteNonQuery();
        command.CommandText = "SELECT epoch FROM chat_epochs WHERE doc_id = $doc;";
        var epoch = Guid.ParseExact((string)command.ExecuteScalar()!, "D");
        transaction.Commit();
        return epoch;
    }

    public void ClearChat(Guid documentId)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: false);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO chat_clears(doc_id, epoch)
                SELECT doc_id, epoch FROM chat_epochs WHERE doc_id = $id
                ON CONFLICT(doc_id, epoch) DO NOTHING;
            DELETE FROM chat_turns WHERE doc_id = $id;
            UPDATE chat_epochs SET epoch = $next WHERE doc_id = $id;
            """;
        command.Parameters.AddWithValue("$id", documentId.ToString("D"));
        command.Parameters.AddWithValue("$next", Guid.NewGuid().ToString("D"));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public IReadOnlyList<PendingChatClear> ReadPendingChatClears(Guid? documentId = null)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT doc_id, epoch FROM chat_clears WHERE ($doc IS NULL OR doc_id = $doc)
            ORDER BY doc_id, epoch;
            """;
        command.Parameters.AddWithValue("$doc", (object?)documentId?.ToString("D") ?? DBNull.Value);
        using var rows = command.ExecuteReader();
        var pending = new List<PendingChatClear>();
        while (rows.Read())
            pending.Add(new PendingChatClear(Guid.ParseExact(rows.GetString(0), "D"), Guid.ParseExact(rows.GetString(1), "D")));
        return pending;
    }

    public void AcknowledgeChatClear(PendingChatClear pending)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "DELETE FROM chat_clears WHERE doc_id = $doc AND epoch = $epoch;";
        command.Parameters.AddWithValue("$doc", pending.DocumentId.ToString("D"));
        command.Parameters.AddWithValue("$epoch", pending.Epoch.ToString("D"));
        command.ExecuteNonQuery();
    }

    public bool SaveChatTurn(Guid documentId, Guid epoch, ReadingChatTurn turn)
    {
        var raw = JsonSerializer.SerializeToUtf8Bytes(turn);
        try
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                INSERT INTO chat_turns(doc_id, request_id, protected_turn)
                SELECT doc_id, $request, $content FROM chat_epochs WHERE doc_id = $doc AND epoch = $epoch
                ON CONFLICT(doc_id, request_id) DO NOTHING;
                """;
            command.Parameters.AddWithValue("$doc", documentId.ToString("D"));
            command.Parameters.AddWithValue("$epoch", epoch.ToString("D"));
            command.Parameters.AddWithValue("$request", turn.RequestId.ToString("D"));
            command.Parameters.AddWithValue("$content", WindowsDataProtection.Transform(raw, protect: true));
            return command.ExecuteNonQuery() == 1;
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    public IReadOnlyList<ReadingChatTurn> ReadRecentChat(Guid documentId, int limit, int offset = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 100);
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT protected_turn FROM chat_turns WHERE doc_id = $doc
            ORDER BY saved_at DESC LIMIT $limit OFFSET $offset;
            """;
        command.Parameters.AddWithValue("$doc", documentId.ToString("D"));
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        using var rows = command.ExecuteReader();
        var turns = new List<ReadingChatTurn>();
        while (rows.Read())
        {
            var ciphertext = rows.GetFieldValue<byte[]>(0);
            var raw = WindowsDataProtection.Transform(ciphertext, protect: false);
            try
            {
                var turn = JsonSerializer.Deserialize<ReadingChatTurn>(raw)
                    ?? throw new InvalidDataException("Invalid local reading conversation.");
                turns.Add(turn);
            }
            finally { CryptographicOperations.ZeroMemory(raw); }
        }
        turns.Reverse();
        return turns;
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        try
        {
            db.Open();
            using var setup = db.CreateCommand();
            setup.CommandText = "PRAGMA secure_delete = ON;";
            setup.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static string Timestamp(DateTimeOffset time) => time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static byte[] Protect(ImportSource source)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(new PrivateSource(source.Path, source.DisplayName));
        try { return WindowsDataProtection.Transform(data, protect: true); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    private static PrivateSource Unprotect(byte[] blob)
    {
        var data = WindowsDataProtection.Transform(blob, protect: false);
        try
        {
            return JsonSerializer.Deserialize<PrivateSource>(data)
                ?? throw new InvalidDataException("Invalid local source details.");
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    private sealed record PrivateSource(string Path, string Name);
}
