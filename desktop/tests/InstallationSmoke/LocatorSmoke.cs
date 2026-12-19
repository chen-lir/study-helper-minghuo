using System.Text.Json;
using Minghuo.Desktop.Core;

internal static class LocatorSmoke
{
    private static readonly string[] FirstLines =
        ["gravity acceleration orbit planet velocity", "energy conservation changes kinetic potential"];
    private static readonly string[] SecondLines =
        ["database migration transaction schema recovery", "index query range comparison result"];

    public static void Run()
    {
        using var fixtures = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "norm-v1.json")));
        foreach (var example in fixtures.RootElement.EnumerateArray())
        {
            var expected = example.GetProperty("features").EnumerateArray().Select(value => value.GetString()!);
            if (!ReadingFeatures.Extract(example.GetProperty("text").GetString()!).SetEquals(expected))
                throw new InvalidOperationException("Desktop norm-v1 diverged from the shared fixtures.");
        }

        var main = MakeIndex("page", [FirstLines, SecondLines]);
        var locator = new ReadingLocator(main);
        Observe(locator, 1, 0, true, FirstLines);
        if (Observe(locator, 2, 300, true, FirstLines) is not null ||
            Observe(locator, 3, 600, true, FirstLines)?.AnchorId != "page-1")
            throw new InvalidOperationException("A page did not require independent stable OCR.");
        if (Observe(locator, 4, 1200, false, FirstLines) is not null || locator.Current is not null)
            throw new InvalidOperationException("An unconfirmed window identity yielded a reading location.");

        Observe(locator, 5, 1800, true, FirstLines);
        Observe(locator, 6, 2400, true, FirstLines);
        if (Observe(locator, 7, 3000, true, SecondLines) is not null ||
            Observe(locator, 8, 3600, true, SecondLines)?.AnchorId != "page-2")
            throw new InvalidOperationException("A page change left the previous location active.");
        var oldGeneration = locator.Generation;
        locator.Invalidate();
        var stale = new ReadingObservation(oldGeneration, 9, TimeSpan.FromSeconds(5), true, Lines(SecondLines));
        if (locator.Observe(stale) is not null || locator.Current is not null)
            throw new InvalidOperationException("An OCR callback from an obsolete session was accepted.");

        var collision = new ReadingLocator(main, [MakeIndex("page", [FirstLines, SecondLines])]);
        Observe(collision, 1, 0, true, FirstLines);
        if (Observe(collision, 2, 600, true, FirstLines) is not null)
            throw new InvalidOperationException("Indistinguishable documents were accepted.");

        var twoPages = new ReadingLocator(main);
        var mixed = FirstLines.Concat(SecondLines).ToArray();
        Observe(twoPages, 1, 0, true, mixed);
        if (Observe(twoPages, 2, 600, true, mixed) is not null)
            throw new InvalidOperationException("Ambiguous side-by-side pages yielded a location.");

        var repeated = new ReadingLocator(MakeIndex("page", [FirstLines, FirstLines, FirstLines, FirstLines]));
        Observe(repeated, 1, 0, true, FirstLines);
        if (Observe(repeated, 2, 600, true, FirstLines) is not null)
            throw new InvalidOperationException("Repeated template text yielded a location.");

        var docx = new ReadingLocator(MakeIndex("paragraph", [
            ["foreword methodology sample format"],
            FirstLines,
            ["later references bibliography chapter"]
        ]));
        Observe(docx, 1, 0, true, FirstLines);
        if (Observe(docx, 2, 600, true, FirstLines)?.AnchorId != "paragraph-2")
            throw new InvalidOperationException("The primary DOCX paragraph was not selected.");
    }

    private static ReadingLocation? Observe(ReadingLocator locator, long seq, int ms, bool identity, string[] lines) =>
        locator.Observe(new ReadingObservation(locator.Generation, seq, TimeSpan.FromMilliseconds(ms), identity, Lines(lines)));

    private static OcrLine[] Lines(string[] lines) => lines.Select(line => new OcrLine(line, 0.5)).ToArray();

    internal static VerifiedDocumentIndex MakeIndex(string kind, string[][] sources, Guid? documentId = null)
    {
        var id = documentId ?? Guid.NewGuid();
        var anchors = sources.Select((_, i) => new
        {
            id = $"{kind}-{i + 1}", kind,
            filePage = kind == "page" ? i + 1 : (int?)null,
            paragraphOrdinal = kind == "paragraph" ? i + 1 : (int?)null
        }).ToArray();
        var spans = sources.Select((lines, i) => new
        {
            id = $"span-{i + 1}", anchorId = anchors[i].id, ordinal = i + 1,
            features = lines.SelectMany(ReadingFeatures.Extract).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray()
        }).ToArray();
        var postings = spans.SelectMany(span => span.features.Select(term => (term, span.ordinal)))
            .GroupBy(pair => pair.term).ToDictionary(group => group.Key, group => group.Select(pair => pair.ordinal).ToArray());
        var root = JsonSerializer.SerializeToElement(new
        {
            schemaVersion = 1, normVersion = "norm-v1", docId = id, revision = 1, anchors, spans, postings
        });
        return VerifiedDocumentIndex.Parse(root, id, 1);
    }
}
