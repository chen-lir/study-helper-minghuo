using System.Text.Json;

namespace Minghuo.Desktop.Core;

public sealed record OcrLine(string Text, double CenterY);
public sealed record ReadingLocation(Guid DocumentId, int Revision, string AnchorId, double Score);
public sealed record ReadingObservation(
    long Generation, long Sequence, TimeSpan SampleTime, bool DocumentIdentityConfirmed, IReadOnlyList<OcrLine> Lines);

public sealed class ReadingLocator
{
    private static readonly TimeSpan MinimumInterval = TimeSpan.FromMilliseconds(600);
    private readonly SearchIndex selected;
    private readonly SearchIndex[] competingDocuments;
    private Candidate? previous;
    private TimeSpan previousTime;
    private long lastSequence;
    private TimeSpan lastSampleTime;
    public long Generation { get; private set; }
    public ReadingLocation? Current { get; private set; }

    public ReadingLocator(VerifiedDocumentIndex selected, IEnumerable<VerifiedDocumentIndex>? otherDocuments = null)
    {
        this.selected = new SearchIndex(selected);
        competingDocuments = (otherDocuments ?? [])
            .Where(index => index.DocumentId != selected.DocumentId).Select(index => new SearchIndex(index)).ToArray();
        Invalidate();
    }

    public void Invalidate()
    {
        Generation++;
        lastSequence = -1;
        lastSampleTime = TimeSpan.MinValue;
        previous = null;
        Current = null;
    }

    public ReadingLocation? Observe(ReadingObservation observation)
    {
        if (observation.Generation != Generation || observation.Sequence <= lastSequence ||
            observation.SampleTime <= lastSampleTime)
            return Current;
        lastSequence = observation.Sequence;
        lastSampleTime = observation.SampleTime;

        if (!observation.DocumentIdentityConfirmed)
            return Clear();

        var lines = ReadLines(observation.Lines);
        var best = BestCandidate(selected, lines);
        if (best is null)
            return Clear();
        foreach (var other in competingDocuments)
        {
            var alternative = Rank(other, lines).FirstOrDefault(item => item.Eligible);
            if (alternative is { Eligible: true } && best.Score - alternative.Score < 0.15)
                return Clear();
        }

        if (previous?.Id != best.Id)
        {
            Current = null;
            previous = best;
            previousTime = observation.SampleTime;
            return null;
        }
        if (observation.SampleTime - previousTime >= MinimumInterval)
            Current = new ReadingLocation(selected.DocumentId, selected.Revision, best.Id, best.Score);
        return Current;
    }

    private ReadingLocation? Clear()
    {
        previous = null;
        Current = null;
        return null;
    }

    private static Evidence[] ReadLines(IReadOnlyList<OcrLine> input)
    {
        var lines = new Dictionary<string, Evidence>(StringComparer.Ordinal);
        foreach (var line in input.Take(256))
        {
            if (line.CenterY is < 0 or > 1 || !double.IsFinite(line.CenterY) || string.IsNullOrWhiteSpace(line.Text))
                continue;
            var length = Math.Min(line.Text.Length, 4096);
            if (char.IsHighSurrogate(line.Text[length - 1]))
                length--;
            HashSet<string> terms;
            try
            {
                terms = ReadingFeatures.Extract(line.Text[..length]);
            }
            catch (ArgumentException)
            {
                // An invalid Unicode line supplies no reliable evidence.
                continue;
            }
            if (terms.Count == 0)
                continue;
            var key = LineKey(terms);
            lines.TryAdd(key, new Evidence(terms, line.CenterY >= 0.2 && line.CenterY <= 0.8));
        }
        return lines.Values.ToArray();
    }

    private static string LineKey(HashSet<string> terms) => string.Join('\n', terms.Order(StringComparer.Ordinal));

    private static Candidate? BestCandidate(SearchIndex index, Evidence[] lines)
    {
        var ranked = Rank(index, lines);
        if (ranked.FirstOrDefault() is not { Eligible: true } best)
            return null;
        foreach (var other in ranked.Skip(1))
        {
            // Adjacent paragraphs may describe one area. Merge only when the best anchor's own evidence is stronger.
            if (best.IsParagraph && other.IsParagraph && Math.Abs(best.Ordinal - other.Ordinal) == 1 &&
                best.PrimaryCoverage - other.PrimaryCoverage >= 0.10)
                continue;
            if (best.Score - other.Score < 0.15)
                return null;
            break;
        }
        return best;
    }

    private static Candidate[] Rank(SearchIndex index, Evidence[] evidence)
    {
        var lines = evidence.Select(line => new Evidence(
            line.Terms.Where(term => !index.IsTemplate(term)).ToHashSet(StringComparer.Ordinal), line.Central))
            .Where(line => line.Terms.Count > 0)
            .DistinctBy(line => LineKey(line.Terms), StringComparer.Ordinal).ToArray();
        if (lines.Length < 2)
            return [];

        var weights = lines.SelectMany(line => line.Terms).Distinct(StringComparer.Ordinal)
            .ToDictionary(term => term, term => 1 + Math.Log((index.Anchors.Length + 1.0) / (index.Frequency(term) + 1.0)),
                StringComparer.Ordinal);
        if (weights.Count < 12)
            return [];

        var candidateOrdinals = new HashSet<int>();
        foreach (var term in weights.Keys)
            if (index.Postings.TryGetValue(term, out var ordinals))
                foreach (var ordinal in ordinals)
                {
                    candidateOrdinals.Add(ordinal);
                    if (index.Anchors[ordinal].IsParagraph)
                    {
                        if (ordinal > 0 && index.Anchors[ordinal - 1].IsParagraph)
                            candidateOrdinals.Add(ordinal - 1);
                        if (ordinal + 1 < index.Anchors.Length && index.Anchors[ordinal + 1].IsParagraph)
                            candidateOrdinals.Add(ordinal + 1);
                    }
                }

        var total = weights.Values.Sum();
        var central = lines.Where(line => line.Central).SelectMany(line => line.Terms)
            .Distinct(StringComparer.Ordinal).ToArray();
        var centralWeight = central.Sum(term => weights[term]);
        return candidateOrdinals.Select(ordinal =>
        {
            var anchor = index.Anchors[ordinal];
            var main = anchor.Terms;
            var support = main;
            if (anchor.IsParagraph)
            {
                support = new HashSet<string>(main, StringComparer.Ordinal);
                if (ordinal > 0 && index.Anchors[ordinal - 1].IsParagraph)
                    support.UnionWith(index.Anchors[ordinal - 1].Terms);
                if (ordinal + 1 < index.Anchors.Length && index.Anchors[ordinal + 1].IsParagraph)
                    support.UnionWith(index.Anchors[ordinal + 1].Terms);
            }

            var matches = weights.Keys.Where(support.Contains).ToArray();
            var matchedLines = lines.Count(line => line.Terms.Count(term => support.Contains(term)) >= 0.60 * line.Terms.Count);
            var primaryCoverage = weights.Keys.Where(main.Contains).Sum(term => weights[term]) / total;
            var coverage = matches.Sum(term => weights[term]) / total;
            var centralScore = centralWeight == 0 ? 0 : central.Where(support.Contains).Sum(term => weights[term]) / centralWeight;
            var score = 0.65 * coverage + 0.25 * matchedLines / lines.Length + 0.10 * centralScore;
            var primaryLine = lines.Any(line => line.Terms.Count(term => main.Contains(term)) >= 0.60 * line.Terms.Count);
            return new Candidate(anchor.Id, ordinal, anchor.IsParagraph, primaryCoverage, score,
                score >= 0.70 && matches.Length >= 12 && matchedLines >= 2 && primaryLine);
        }).OrderByDescending(item => item.Score).ThenByDescending(item => item.PrimaryCoverage)
            .ThenBy(item => item.Ordinal).ToArray();
    }

    private sealed record Evidence(HashSet<string> Terms, bool Central);
    private sealed record Candidate(string Id, int Ordinal, bool IsParagraph, double PrimaryCoverage, double Score, bool Eligible);
    private sealed record Anchor(string Id, bool IsParagraph, HashSet<string> Terms);

    private sealed class SearchIndex
    {
        public Guid DocumentId { get; }
        public int Revision { get; }
        public Anchor[] Anchors { get; }
        public Dictionary<string, int[]> Postings { get; }

        public SearchIndex(VerifiedDocumentIndex index)
        {
            DocumentId = index.DocumentId;
            Revision = index.Revision;
            Anchors = index.Payload.GetProperty("anchors").EnumerateArray().Select(item => new Anchor(
                item.GetProperty("id").GetString()!,
                item.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String &&
                    kind.GetString() == "paragraph", new(StringComparer.Ordinal))).ToArray();
            var byId = Anchors.Select((anchor, ordinal) => (anchor.Id, ordinal))
                .ToDictionary(pair => pair.Id, pair => pair.ordinal, StringComparer.Ordinal);
            var spanAnchors = index.Payload.GetProperty("spans").EnumerateArray().Select(span =>
            {
                var ordinal = byId[span.GetProperty("anchorId").GetString()!];
                Anchors[ordinal].Terms.UnionWith(span.GetProperty("features").EnumerateArray().Select(term => term.GetString()!));
                return ordinal;
            }).ToArray();
            Postings = index.Payload.GetProperty("postings").EnumerateObject().ToDictionary(
                term => term.Name, term => term.Value.EnumerateArray().Select(span => spanAnchors[span.GetInt32() - 1])
                    .Distinct().ToArray(), StringComparer.Ordinal);
        }

        public int Frequency(string term) => Postings.TryGetValue(term, out var hits) ? hits.Length : 0;

        public bool IsTemplate(string term) => Anchors.Length >= 4 && Frequency(term) * 2 >= Anchors.Length;
    }
}
