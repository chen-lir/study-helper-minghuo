using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minghuo.Desktop.Core;

public sealed record LocalDocument(
    Guid Id, ImportSource Source, string ConsentVersion, string State, int Revision, DateTimeOffset UpdatedAt,
    string? ErrorCode = null, bool Retryable = false);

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
                break;
            case 2:
                break;
            default:
                throw new InvalidDataException("Unsupported local document database version.");
        }
        transaction.Commit();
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
