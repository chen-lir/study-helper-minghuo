using System.Text.Json;

namespace Minghuo.Desktop.Core;

public sealed record VerifiedDocumentIndex(Guid DocumentId, int Revision, JsonElement Payload)
{
    internal static VerifiedDocumentIndex Parse(JsonElement root, Guid id, int revision)
    {
        try
        {
            if (root.GetProperty("schemaVersion").GetInt32() != 1 ||
                root.GetProperty("normVersion").GetString() != "norm-v1" ||
                root.GetProperty("docId").GetGuid() != id ||
                root.GetProperty("revision").GetInt32() != revision)
                throw new InvalidDataException("The index version or document identity does not match.");

            ValidateReferences(root);
            return new VerifiedDocumentIndex(id, revision, root.Clone());
        }
        catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("The document index structure is invalid.", exception);
        }
    }

    private static void ValidateReferences(JsonElement root)
    {
        var anchors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var anchor in root.GetProperty("anchors").EnumerateArray())
            if (!anchors.Add(Identifier(anchor, "id")))
                throw new InvalidDataException("The document index has repeated anchors.");

        var spanIds = new HashSet<string>(StringComparer.Ordinal);
        var occurrences = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var expectedOrdinal = 1;
        foreach (var span in root.GetProperty("spans").EnumerateArray())
        {
            if (!spanIds.Add(Identifier(span, "id")) ||
                !anchors.Contains(Identifier(span, "anchorId")) ||
                span.GetProperty("ordinal").GetInt32() != expectedOrdinal)
                throw new InvalidDataException("The document index has invalid spans.");
            string? previous = null;
            foreach (var feature in span.GetProperty("features").EnumerateArray())
            {
                var token = feature.GetString();
                if (string.IsNullOrEmpty(token) || string.CompareOrdinal(previous, token) >= 0)
                    throw new InvalidDataException("The document index has invalid span features.");
                if (!occurrences.TryGetValue(token, out var ordinals))
                    occurrences[token] = ordinals = [];
                ordinals.Add(expectedOrdinal);
                previous = token;
            }
            expectedOrdinal++;
        }

        foreach (var posting in root.GetProperty("postings").EnumerateObject())
        {
            if (!occurrences.Remove(posting.Name, out var expected))
                throw new InvalidDataException("The document index has unexpected postings.");

            var count = 0;
            foreach (var item in posting.Value.EnumerateArray())
            {
                if (count >= expected.Count || item.GetInt32() != expected[count++])
                    throw new InvalidDataException("The document index has invalid posting references.");
            }
            if (count != expected.Count)
                throw new InvalidDataException("The document index has incomplete posting references.");
        }
        if (spanIds.Count == 0 || occurrences.Count != 0 ||
            !root.GetProperty("postings").EnumerateObject().Any())
            throw new InvalidDataException("The document index is incomplete.");
    }

    private static string Identifier(JsonElement item, string property)
    {
        var value = item.GetProperty(property).GetString();
        return string.IsNullOrEmpty(value)
            ? throw new InvalidDataException("The document index has an empty identifier.")
            : value;
    }
}
