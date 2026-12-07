#!/usr/bin/env dotnet
// 07: Evaluate extraction against an answer key.
// Scores one page with Microsoft.Extensions.AI.Evaluation: text accuracy (word-overlap F1 plus
// critical facts) and table relationships (does each value sit under the right headers in the
// right row?). Inspired by ParseBench's rule-based checks. It is not ParseBench and its numbers
// aren't comparable to ParseBench scores.
//
// The default run uses PdfPig, which runs locally with no network calls, then scores a set of
// synthetic documents so you can see what each outcome looks like.
//   dotnet run 07-evaluate.cs
//   dotnet run 07-evaluate.cs -- cu
//   dotnet run 07-evaluate.cs -- ollama books/pages/tokens-explained-hero.png
#:include common/Providers.cs
#:package Microsoft.Extensions.AI.Evaluation@11.0.0
#:package Microsoft.Extensions.AI.Evaluation.NLP@11.0.0-preview.1.26560.3

using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using Microsoft.Extensions.AI.Evaluation.NLP;
using Microsoft.Extensions.Documents;

string provider = args.Length > 0 ? args[0] : "pdfpig";
string path = args.Length > 1 ? args[1] : Path.Combine("books", "pages", "tokens-explained-hero.pdf");

// Only pages with a hand-made answer key can be scored.
string keyFile = $"{Path.GetFileNameWithoutExtension(path)}.json";
string keyPath = Path.Combine(Samples.Root, "books", "expected", keyFile);
if (!File.Exists(keyPath))
{
    Console.Error.WriteLine($"No answer key for {Path.GetFileName(path)}. Add books/expected/{keyFile} to score it.");
    return 2;
}
AnswerKey key = AnswerKey.Load(keyPath);

Console.WriteLine("ParseBench-inspired check. Not ParseBench, and not comparable to its scores.");
Console.WriteLine($"Answer key: books/expected/{keyFile}, curated from {key.DerivedFrom}");
Console.WriteLine();

using (var extractor = Providers.Create(provider, out string? skipped))
{
    if (extractor is null)
    {
        Console.WriteLine($"Skipping {provider}: {skipped}.");
    }
    else
    {
        ExtractionDocument document = await Samples.ExtractFileAsync(extractor, path);
        Console.WriteLine($"{Providers.DisplayNames[provider]}: {document.Identifier}");
        var scores = await PageScores.EvaluateAsync(document, key);
        scores.Print();
    }
}

// The synthetic documents run without any provider, so this part is the same everywhere.
Console.WriteLine();
Console.WriteLine("Synthetic cases (built in code, no extraction):");
int broken = await SyntheticCases.RunAsync(key);
if (broken > 0)
{
    Console.WriteLine($"{broken} synthetic case(s) didn't match the expected outcome.");
    return 1;
}
Console.WriteLine("Every synthetic case matched its expected outcome.");
return 0;

// ---------------------------------------------------------------------------------------------
// Answer key: books/expected/<page>.json
// ---------------------------------------------------------------------------------------------

sealed class AnswerKey
{
    public required string DerivedFrom { get; init; }
    public required string[] Text { get; init; }
    public ExcludedText[] Excluded { get; init; } = [];
    public CriticalFact[] CriticalFacts { get; init; } = [];
    public TableKey? Table { get; init; }

    public const string TablePlaceholder = "{{table}}";

    /// <summary>The answer text. The table placeholder becomes the cell text, row by row, each merged cell once.</summary>
    public string ReferenceText => string.Join("\n", Text.SelectMany(block => block == TablePlaceholder
        ? Table?.Cells.OrderBy(c => c.Row).ThenBy(c => c.Column).Select(c => c.Text) ?? []
        : [block]));

    public static AnswerKey Load(string path)
    {
        var key = JsonSerializer.Deserialize<AnswerKey>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException($"Can't read {path}.");

        // The hand-written column paths must agree with what the cells and spans say.
        if (key.Table is { } table)
        {
            var read = TableReader.Read(table.ToTableElement(), table.KeyColumn);
            var annotated = table.ColumnPaths.Select(p => string.Join(" > ", p.Select(Normalize.Text))).ToArray();
            if (read.HeaderRows != table.HeaderRows || !read.ColumnPaths.SequenceEqual(annotated))
                throw new InvalidDataException($"{path}: columnPaths or headerRows don't match the cells.");
        }
        return key;
    }
}

sealed record ExcludedText(string Text, string Why);

sealed record CriticalFact(string Id, string Text, string Why);

sealed class TableKey
{
    public int Rows { get; init; }
    public int Columns { get; init; }
    public int HeaderRows { get; init; }
    public bool HasRowHeaders { get; init; }
    public required string KeyColumn { get; init; }
    public required string[][] ColumnPaths { get; init; }
    public required KeyCell[] Cells { get; init; }

    public ExtractionDocumentTableElement ToTableElement() => SyntheticCases.Table(Rows, Columns, Cells);
}

sealed record KeyCell
{
    public int Row { get; init; }
    public int Column { get; init; }
    public int RowSpan { get; init; } = 1;
    public int ColumnSpan { get; init; } = 1;
    public string Text { get; init; } = "";
    public string? Role { get; init; }
    public bool Critical { get; init; }
}

// ---------------------------------------------------------------------------------------------
// Evaluation contexts. MEAI passes these to evaluators next to the response being scored.
// ---------------------------------------------------------------------------------------------

/// <summary>The answer key. Contents holds the reference text; the typed key holds facts and the table.</summary>
sealed class AnswerKeyContext(AnswerKey key) : EvaluationContext("Answer key", key.ReferenceText)
{
    public AnswerKey Key { get; } = key;
}

/// <summary>
/// The tables the provider returned, as typed objects. Only the Contents text survives if you
/// store results with MEAI reporting, so this sample keeps results in memory and doesn't
/// write reports, raw documents, or provider payloads to disk.
/// </summary>
sealed class ExtractedTablesContext(IReadOnlyList<ExtractionDocumentTableElement> tables)
    : EvaluationContext("Extracted tables", $"{tables.Count} structured table(s), available at run time only")
{
    public IReadOnlyList<ExtractionDocumentTableElement> Tables { get; } = tables;
}

// ---------------------------------------------------------------------------------------------
// Text: F1 as a baseline, plus critical facts that must appear exactly.
// ---------------------------------------------------------------------------------------------

/// <summary>
/// F1 counts shared words. It ignores word order and meaning, and it isn't an edit distance,
/// so "no Python dependency" and "a Python dependency" score almost the same. Critical facts
/// catch that: each must appear as an exact run of words. When one is missing, the score is
/// capped at 0.9. The cap is illustrative; pick a rule that fits your documents.
/// </summary>
sealed class TextAccuracyEvaluator : IEvaluator
{
    public const string F1 = "F1";
    public const string Facts = "Critical facts";
    public const string Score = "Text score";
    public const double Cap = 0.9;

    public IReadOnlyCollection<string> EvaluationMetricNames => [F1, Facts, Score];

    public async ValueTask<EvaluationResult> EvaluateAsync(IEnumerable<ChatMessage> messages, ChatResponse modelResponse,
        ChatConfiguration? chatConfiguration = null, IEnumerable<EvaluationContext>? additionalContext = null,
        CancellationToken cancellationToken = default)
    {
        AnswerKey key = additionalContext?.OfType<AnswerKeyContext>().SingleOrDefault()?.Key
            ?? throw new ArgumentException("Pass an AnswerKeyContext.", nameof(additionalContext));

        // Both sides get the same cleanup: markup, page furniture, and figure captions are removed.
        var excluded = key.Excluded.Select(e => Normalize.Tokens(e.Text)).ToList();
        var actual = Normalize.Tokens(modelResponse.Text, excluded);
        var expected = Normalize.Tokens(key.ReferenceText, excluded);

        // The built-in F1 evaluator needs no chat model.
        var f1Result = await new F1Evaluator().EvaluateAsync(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Join(" ", actual))),
            additionalContext: [new F1EvaluatorContext(string.Join(" ", expected))],
            cancellationToken: cancellationToken);
        var f1 = f1Result.Get<NumericMetric>(F1Evaluator.F1MetricName);
        var f1Metric = new NumericMetric(F1, f1.Value, "Word overlap with the answer text. Not meaning, not edit distance.");

        var missing = key.CriticalFacts.Where(f => !Normalize.ContainsRun(actual, Normalize.Tokens(f.Text))).ToList();
        int found = key.CriticalFacts.Length - missing.Count;
        var facts = new BooleanMetric(Facts, missing.Count == 0, $"{found} of {key.CriticalFacts.Length} found");
        facts.Interpretation = new(missing.Count == 0 ? EvaluationRating.Good : EvaluationRating.Unacceptable,
            failed: missing.Count > 0, facts.Reason);
        foreach (var fact in missing)
            facts.AddDiagnostics(EvaluationDiagnostic.Error($"Missing critical fact '{fact.Id}': \"{fact.Text}\". {fact.Why}"));

        double? capped = f1.Value is double v && missing.Count > 0 ? Math.Min(v, Cap) : f1.Value;
        var score = new NumericMetric(Score, capped, missing.Count > 0
            ? $"F1 capped at {Cap} because a critical fact is missing"
            : "Same as F1, because every critical fact was found");

        return new EvaluationResult(f1Metric, facts, score);
    }
}

// ---------------------------------------------------------------------------------------------
// Tables: is each value in the right row, under the right column headers?
// ---------------------------------------------------------------------------------------------

enum Outcome { Pass, Fail, NotScorable, Ambiguous, Degraded, NotApplicable }

static class Outcomes
{
    public static string Label(this Outcome outcome) => outcome switch
    {
        Outcome.Pass => "PASS",
        Outcome.Fail => "FAIL",
        Outcome.NotScorable => "NOT SCORABLE",
        Outcome.Ambiguous => "AMBIGUOUS",
        Outcome.Degraded => "DEGRADED",
        _ => "NOT APPLICABLE",
    };

    public static Outcome Parse(string label) =>
        Enum.GetValues<Outcome>().Single(o => o.Label() == label);
}

/// <summary>
/// Scores a table as (row key, column header path, value) triples. For this table the key is
/// the Tokenizer column, chosen by the answer key because the table has no row headers. A
/// value only counts if it's in the row with the right key and under the full header path,
/// such as "Where you'll see it > Model families". A missing table is a failure, not a pass.
/// </summary>
sealed class TableRelationshipEvaluator : IEvaluator
{
    public const string Structure = "Table";
    public const string Relationships = "Table relationships";
    public const double PassThreshold = 0.9;

    public IReadOnlyCollection<string> EvaluationMetricNames => [Structure, Relationships];

    public ValueTask<EvaluationResult> EvaluateAsync(IEnumerable<ChatMessage> messages, ChatResponse modelResponse,
        ChatConfiguration? chatConfiguration = null, IEnumerable<EvaluationContext>? additionalContext = null,
        CancellationToken cancellationToken = default)
    {
        AnswerKey key = additionalContext?.OfType<AnswerKeyContext>().SingleOrDefault()?.Key
            ?? throw new ArgumentException("Pass an AnswerKeyContext.", nameof(additionalContext));
        var tables = additionalContext.OfType<ExtractedTablesContext>().SingleOrDefault()?.Tables ?? [];

        var result = Score(key.Table, tables);

        var structure = new StringMetric(Structure, result.Table.Label(), result.Reason);
        structure.Interpretation = new(result.Table switch
        {
            Outcome.Pass => EvaluationRating.Good,
            Outcome.NotApplicable or Outcome.Ambiguous or Outcome.Degraded => EvaluationRating.Inconclusive,
            _ => EvaluationRating.Unacceptable,
        }, failed: result.Table is not (Outcome.Pass or Outcome.NotApplicable), result.Reason);
        structure.AddDiagnostics(result.Diagnostics);

        // Value is null when relationships can't be scored. Metadata says why.
        var relationships = new NumericMetric(Relationships, result.Accuracy, result.RelationshipNote);
        relationships.AddOrUpdateMetadata("status", result.Relationship.Label());

        return ValueTask.FromResult(new EvaluationResult(structure, relationships));
    }

    record TableScore(Outcome Table, Outcome Relationship, double? Accuracy, string Reason, string RelationshipNote,
        List<EvaluationDiagnostic> Diagnostics);

    static TableScore Score(TableKey? key, IReadOnlyList<ExtractionDocumentTableElement> tables)
    {
        var diagnostics = new List<EvaluationDiagnostic>();
        if (key is null)
            return new(Outcome.NotApplicable, Outcome.NotApplicable, null, "The answer key has no table", "nothing to compare", diagnostics);
        if (tables.Count == 0)
            return new(Outcome.Fail, Outcome.NotScorable, null,
                "The answer key requires a table, but the extraction has no structured table",
                "no table to read relationships from", diagnostics);

        var reads = tables.Select(t => TableReader.Read(t, key.KeyColumn)).ToList();
        var candidates = reads.Where(r => r.KeyColumnIndex >= 0).ToList();
        if (candidates.Count == 0)
            return new(Outcome.Fail, Outcome.NotScorable, null,
                $"No extracted table has a '{key.KeyColumn}' column to match rows by",
                "rows can't be matched", diagnostics);
        if (candidates.Count > 1)
            return new(Outcome.Ambiguous, Outcome.NotScorable, null,
                $"{candidates.Count} tables have a '{key.KeyColumn}' column, so it's unclear which one to score",
                "no single table to score", diagnostics);

        var read = candidates[0];
        var duplicates = read.RowKeys.Where(k => k.Length > 0).GroupBy(k => k)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (duplicates.Count > 0)
            return new(Outcome.Ambiguous, Outcome.NotScorable, null,
                $"Row key(s) {string.Join(", ", duplicates.Select(d => $"'{d}'"))} appear more than once",
                "rows can't be matched one to one", diagnostics);

        var expected = TableReader.Read(key.ToTableElement(), key.KeyColumn);
        var critical = key.Cells.Where(c => c.Critical).Select(c => (c.Row, c.Column)).ToHashSet();
        var actual = read.Triples.ToHashSet();
        var expectedSet = expected.Triples.ToHashSet();
        var missed = expected.Triples.Where(t => !actual.Contains(t)).ToList();
        var missedCritical = missed.Where(t => critical.Contains((t.Row, t.Column))).ToList();
        var extra = read.Triples.Where(t => !expectedSet.Contains(t)).ToList();
        var expectedKeys = expected.RowKeys.ToHashSet();
        var unexpectedRows = read.RowKeys.Where(k => !expectedKeys.Contains(k)).Distinct().ToList();

        // Recall alone would ignore made-up values, so the score is the F1 of recall (expected
        // values found) and precision (extracted values that are in the answer key).
        int matched = expected.Triples.Count - missed.Count;
        double recall = (double)matched / expected.Triples.Count;
        double precision = read.Triples.Count == 0 ? 0 : (double)(read.Triples.Count - extra.Count) / read.Triples.Count;
        double accuracy = precision + recall == 0 ? 0 : 2 * precision * recall / (precision + recall);
        string note = $"{matched} of {expected.Triples.Count} expected values in the right row and column, " +
            $"{extra.Count} extracted value(s) not in the answer key";

        // Shape differences are worth knowing about but don't decide the outcome on their own.
        if (read.Rows != key.Rows || read.Columns != key.Columns)
            diagnostics.Add(EvaluationDiagnostic.Warning($"Shape is {read.Rows}x{read.Columns}; the answer key is {key.Rows}x{key.Columns}."));
        if (!read.Degraded && read.HeaderRows != key.HeaderRows)
            diagnostics.Add(EvaluationDiagnostic.Warning($"{read.HeaderRows} header row(s); the answer key has {key.HeaderRows}."));
        if (read.HasRowHeaders && !key.HasRowHeaders)
            diagnostics.Add(EvaluationDiagnostic.Informational("The extraction marks row headers; the answer key has none."));
        foreach (var t in missedCritical)
            diagnostics.Add(EvaluationDiagnostic.Error($"Critical value not found: {t}."));
        foreach (var t in missed.Except(missedCritical).Take(3))
            diagnostics.Add(EvaluationDiagnostic.Warning($"Value not found: {t}."));
        if (missed.Count - missedCritical.Count > 3)
            diagnostics.Add(EvaluationDiagnostic.Warning($"...and {missed.Count - missedCritical.Count - 3} more."));
        foreach (var row in unexpectedRows)
            diagnostics.Add(EvaluationDiagnostic.Error($"Row '{(row.Length > 0 ? row : "(blank)")}' isn't in the answer key."));
        foreach (var t in extra.Take(3))
            diagnostics.Add(EvaluationDiagnostic.Warning($"Unexpected value: {t}."));
        if (extra.Count > 3)
            diagnostics.Add(EvaluationDiagnostic.Warning($"...and {extra.Count - 3} more unexpected."));

        if (read.Degraded)
            return new(Outcome.Degraded, Outcome.Degraded, accuracy,
                $"{read.DegradedReason}, so the first row was used as the header. Shown for diagnosis, never a pass",
                note + " (best guess)", diagnostics);
        if (missedCritical.Count > 0)
            return new(Outcome.Fail, Outcome.Fail, accuracy, $"{missedCritical.Count} critical value(s) wrong or misplaced", note, diagnostics);
        if (unexpectedRows.Count > 0)
            return new(Outcome.Fail, Outcome.Fail, accuracy, $"{unexpectedRows.Count} row(s) not in the answer key", note, diagnostics);
        if (accuracy < PassThreshold)
            return new(Outcome.Fail, Outcome.Fail, accuracy, $"Fewer than {PassThreshold:P0} of values in the right place", note, diagnostics);
        return new(Outcome.Pass, Outcome.Pass, accuracy,
            missed.Count == 0 && extra.Count == 0 ? "Every value is in the right row and column" : "Every critical value is right", note, diagnostics);
    }
}

/// <summary>One value with the row key and header path it belongs to.</summary>
readonly record struct Triple(string Key, string Path, string Value, int Row, int Column)
{
    // Row and Column only point back at the source cell; they don't take part in matching.
    public bool Equals(Triple other) => Key == other.Key && Path == other.Path && Value == other.Value;
    public override int GetHashCode() => HashCode.Combine(Key, Path, Value);
    public override string ToString() => $"({Key} | {Path} | {Value})";
}

sealed record TableRead(int Rows, int Columns, int HeaderRows, bool Degraded, string? DegradedReason, bool HasRowHeaders,
    string[] ColumnPaths, int KeyColumnIndex, List<string> RowKeys, List<Triple> Triples);

static class TableReader
{
    public static TableRead Read(ExtractionDocumentTableElement table, string keyColumn)
    {
        int rows = table.Cells.RowCount, columns = table.Cells.ColumnCount;

        // A merged cell is stored once, at its top-left position. The positions it covers read
        // as null, so fill them in from each cell's index and span.
        var grid = new ExtractionDocumentTableCell?[rows, columns];
        var cells = table.Cells.Where(c => c is not null).Select(c => c!).ToList();
        foreach (var cell in cells)
            for (int r = cell.RowIndex; r < Math.Min(rows, cell.RowIndex + Math.Max(1, cell.RowSpan)); r++)
                for (int c = cell.ColumnIndex; c < Math.Min(columns, cell.ColumnIndex + Math.Max(1, cell.ColumnSpan)); c++)
                    grid[r, c] ??= cell;

        // Header rows are the leading rows where every cell is a column header.
        int headerRows = 0;
        while (headerRows < rows && Enumerable.Range(0, columns).Select(c => grid[headerRows, c])
                   .Where(c => c is not null).ToList() is { Count: > 0 } row && row.All(c => c!.Role == "columnHeader"))
            headerRows++;

        bool degraded = headerRows == 0 && rows > 0;
        string? degradedReason = null;
        if (degraded)
        {
            degradedReason = cells.Any(c => c.Role is not null) ? "No cells are marked as column headers" : "No cells have roles";
            headerRows = 1;
        }

        // A column's header path is every distinct header cell above it, top to bottom.
        var paths = new string[columns];
        for (int c = 0; c < columns; c++)
        {
            var parts = new List<string>();
            ExtractionDocumentTableCell? previous = null;
            for (int r = 0; r < headerRows; r++)
            {
                if (grid[r, c] is { } cell && cell != previous && TextOf(cell) is { Length: > 0 } text) parts.Add(text);
                previous = grid[r, c];
            }
            paths[c] = string.Join(" > ", parts);
        }

        int keyIndex = Array.IndexOf(paths, Normalize.Text(keyColumn));
        var rowKeys = new List<string>();
        var triples = new List<Triple>();
        if (keyIndex >= 0)
        {
            for (int r = headerRows; r < rows; r++)
            {
                string rowKey = grid[r, keyIndex] is { } k ? TextOf(k) : "";
                rowKeys.Add(rowKey);
                for (int c = 0; c < columns; c++)
                {
                    if (c == keyIndex) continue;
                    triples.Add(new(rowKey, paths[c], grid[r, c] is { } v ? TextOf(v) : "", r, c));
                }
            }
        }

        bool rowHeaders = cells.Any(c => c.Role == "rowHeader");
        return new(rows, columns, headerRows, degraded, degradedReason, rowHeaders, paths, keyIndex, rowKeys, triples);
    }

    static string TextOf(ExtractionDocumentTableCell cell) =>
        cell.Content is null ? "" : Normalize.Text(Samples.TextOf(cell.Content));
}

// ---------------------------------------------------------------------------------------------
// Text cleanup shared by the answer key and every provider.
// ---------------------------------------------------------------------------------------------

static partial class Normalize
{
    /// <summary>Lowercase words and punctuation marks, with markup removed.</summary>
    public static List<string> Tokens(string text, IReadOnlyList<List<string>>? exclude = null)
    {
        text = Markup().Replace(text, " ");
        text = MarkdownLink().Replace(text, "$1");
        text = TableRule().Replace(text, " ");
        text = text.Replace('\u2019', '\'').Replace('\u2018', '\'').Replace('\u201C', '"').Replace('\u201D', '"')
                   .Replace("**", " ").Replace("`", "").Replace("|", " ");
        text = Heading().Replace(text, "");
        var tokens = Word().Matches(text.ToLowerInvariant()).Select(m => m.Value).ToList();
        foreach (var run in exclude ?? [])
            RemoveRuns(tokens, run);
        return tokens;
    }

    public static string Text(string text) => string.Join(" ", Tokens(text));

    public static bool ContainsRun(List<string> tokens, List<string> run) => IndexOf(tokens, run, 0) >= 0;

    static void RemoveRuns(List<string> tokens, List<string> run)
    {
        for (int i = IndexOf(tokens, run, 0); i >= 0; i = IndexOf(tokens, run, i))
            tokens.RemoveRange(i, run.Count);
    }

    static int IndexOf(List<string> tokens, List<string> run, int start)
    {
        if (run.Count == 0) return -1;
        for (int i = start; i <= tokens.Count - run.Count; i++)
            if (tokens.Skip(i).Take(run.Count).SequenceEqual(run)) return i;
        return -1;
    }

    // HTML formatting tags only, so code like List<int> is left alone.
    [GeneratedRegex(@"</?(?:b|i|em|strong|code|span|div|p|br|sup|sub|table|thead|tbody|tr|th|td)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex Markup();

    [GeneratedRegex(@"\[([^\]]+)\]\([^)]*\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"(?m)^\s*\|?(?:\s*:?-{3,}:?\s*\|?)+\s*$")]
    private static partial Regex TableRule();

    [GeneratedRegex(@"(?m)^\s*#{1,6}\s+")]
    private static partial Regex Heading();

    [GeneratedRegex(@"[\p{L}\p{N}_]+|[^\s\p{L}\p{N}_]")]
    private static partial Regex Word();
}

// ---------------------------------------------------------------------------------------------
// Running the evaluators on one extracted document.
// ---------------------------------------------------------------------------------------------

sealed record PageScores(EvaluationResult Result)
{
    public static async Task<PageScores> EvaluateAsync(ExtractionDocument document, AnswerKey key)
    {
        // MEAI evaluates a chat response, so the extracted text goes in as the "answer".
        // Neither evaluator needs a chat model, so there's no ChatConfiguration.
        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, ScoredText(document)));
        var tables = document.EnumerateContent().OfType<ExtractionDocumentTableElement>().ToList();

        IEvaluator evaluator = new CompositeEvaluator(new TextAccuracyEvaluator(), new TableRelationshipEvaluator());
        var result = await evaluator.EvaluateAsync(
            [new ChatMessage(ChatRole.User, $"Extract {document.Identifier}.")],
            response,
            additionalContext: [new AnswerKeyContext(key), new ExtractedTablesContext(tables)]);
        return new(result);
    }

    /// <summary>
    /// The text to score. EnumerateContent doesn't go inside table cells, so a provider that
    /// returns a structured table would lose those words. Add each cell's text once, row by
    /// row, which is also how the answer key lays out the table.
    /// </summary>
    static string ScoredText(ExtractionDocument document)
    {
        var parts = new List<string>();
        foreach (var element in document.EnumerateContent())
        {
            switch (element)
            {
                case ExtractionDocumentTableElement table:
                    parts.AddRange(table.Cells.Where(c => c?.Content is not null).Select(c => Samples.TextOf(c!.Content!)));
                    break;
                case ExtractionDocumentImageElement:
                    break; // figures aren't part of the answer key
                case ExtractionDocumentTextElement text when Samples.IsPageFurniture(text) || text.Role is "caption" or "figureCaption":
                    break;
                default:
                    parts.Add(Samples.TextOf(element));
                    break;
            }
        }
        if (parts.Count == 0 && document.Content is TextContent whole) parts.Add(whole.Text);
        return string.Join("\n", parts);
    }

    public double? F1 => Result.Get<NumericMetric>(TextAccuracyEvaluator.F1).Value;
    public bool FactsFound => Result.Get<BooleanMetric>(TextAccuracyEvaluator.Facts).Value == true;
    public double? TextScore => Result.Get<NumericMetric>(TextAccuracyEvaluator.Score).Value;
    public Outcome Text => FactsFound ? Outcome.Pass : Outcome.Fail;
    public Outcome Table => Outcomes.Parse(Result.Get<StringMetric>(TableRelationshipEvaluator.Structure).Value!);
    public NumericMetric Relationships => Result.Get<NumericMetric>(TableRelationshipEvaluator.Relationships);
    public Outcome Relationship => Outcomes.Parse(Relationships.Metadata!["status"]);

    public string RelationshipSummary => Relationships.Value is double v
        ? $"{Relationship.Label()} {v:0.00} ({Relationships.Reason})"
        : $"{Relationship.Label()} ({Relationships.Reason})";

    public void Print()
    {
        var facts = Result.Get<BooleanMetric>(TextAccuracyEvaluator.Facts);
        var table = Result.Get<StringMetric>(TableRelationshipEvaluator.Structure);
        Console.WriteLine("  Text");
        Console.WriteLine($"    F1 (word overlap baseline)  {F1:0.00}");
        Console.WriteLine($"    Critical facts              {Text.Label()}, {facts.Reason}");
        Console.WriteLine($"    Text score                  {TextScore:0.00} ({Result.Get<NumericMetric>(TextAccuracyEvaluator.Score).Reason})");
        Console.WriteLine("  Table");
        Console.WriteLine($"    Table                       {table.Value}: {table.Reason}");
        Console.WriteLine($"    Relationships               {RelationshipSummary}");
        var diagnostics = Result.Metrics.Values.SelectMany(m => m.Diagnostics ?? []).ToList();
        if (diagnostics.Count > 0)
        {
            Console.WriteLine("  Diagnostics");
            foreach (var d in diagnostics) Console.WriteLine($"    {d.Severity}: {d.Message}");
        }
    }
}

// ---------------------------------------------------------------------------------------------
// Synthetic documents with known problems, so every outcome shows up without a provider.
// ---------------------------------------------------------------------------------------------

static class SyntheticCases
{
    record Case(string Name, ExtractionDocument Document, AnswerKey Key, Outcome Text, Outcome Table, Outcome Relationship,
        Expect? Numbers = null);

    /// <summary>Scores a case must produce, so the outcome labels can't hide a broken calculation.</summary>
    record Expect(double? F1 = null, double? MinF1 = null, double? TextScore = null, double? Relationships = null);

    const double Tolerance = 0.0005;

    static IEnumerable<string> CheckNumbers(PageScores s, Expect? e)
    {
        static bool Near(double? actual, double expected) => actual is double a && Math.Abs(a - expected) <= Tolerance;
        if (e?.F1 is double f1 && !Near(s.F1, f1)) yield return $"F1 {s.F1:0.0000}, expected {f1:0.0000}";
        if (e?.MinF1 is double min && !(s.F1 >= min)) yield return $"F1 {s.F1:0.0000}, expected at least {min:0.00}";
        if (e?.TextScore is double score && !Near(s.TextScore, score)) yield return $"text score {s.TextScore:0.0000}, expected {score:0.0000}";
        if (e?.Relationships is double rel && !Near(s.Relationships.Value, rel))
            yield return $"relationships {s.Relationships.Value:0.0000}, expected {rel:0.0000}";
        // Relationships that can't be scored must not carry a number.
        if (s.Relationship is Outcome.NotScorable or Outcome.NotApplicable && s.Relationships.Value is not null)
            yield return $"relationships {s.Relationships.Value:0.0000}, expected no score";
    }

    public static async Task<int> RunAsync(AnswerKey key)
    {
        var table = key.Table ?? throw new InvalidDataException("The synthetic cases need an answer key with a table.");
        KeyCell[] cells = table.Cells;
        KeyCell[] With(params (int Row, int Column, Func<KeyCell, KeyCell> Change)[] changes) =>
            cells.Select(c => changes.FirstOrDefault(x => x.Row == c.Row && x.Column == c.Column).Change?.Invoke(c) ?? c).ToArray();

        var correct = Table(table.Rows, table.Columns, cells);

        // The spanning header covers ".NET type" too, so that column's path gains a parent.
        var shifted = Table(table.Rows, table.Columns, With(
            (0, 2, c => c with { Row = 1, RowSpan = 1 }),
            (0, 3, c => c with { Column = 2, ColumnSpan = 3 })));

        var swapped = Table(table.Rows, table.Columns, With(
            (1, 3, c => c with { Text = "Typical use" }),
            (1, 4, c => c with { Text = "Model families" })));

        var criticalChanged = Table(table.Rows, table.Columns, With((4, 2, c => c with { Text = "SentencePieceTokenizer" })));
        var minorChanged = Table(table.Rows, table.Columns, With((3, 4, c => c with { Text = "Custom vocab files" })));

        // Like a provider that finds the grid but not the merges or header roles.
        var flat = Table(table.Rows, table.Columns, cells
            .Select(c => c with { RowSpan = 1, ColumnSpan = 1, Role = null })
            .Concat([new KeyCell { Row = 0, Column = 4 }, new KeyCell { Row = 1, Column = 0 },
                     new KeyCell { Row = 1, Column = 1 }, new KeyCell { Row = 1, Column = 2 }])
            .ToArray());

        // Every expected value is present, plus a row the page doesn't have.
        var extraRow = Table(table.Rows + 1, table.Columns, cells.Concat(
            new[] { "ExampleTokenizer", "Invented", "ExampleTokenizerType", "No real models", "Not a real tokenizer" }
                .Select((text, column) => new KeyCell { Row = table.Rows, Column = column, Text = text })).ToArray());

        string[] changedText = key.Text.Select(t => t
            .Replace("with no Python dependency", "with a Python dependency")
            .Replace("// Tokens: 4", "// Tokens: 5")).ToArray();
        var noTableKey = new AnswerKey { DerivedFrom = key.DerivedFrom, Text = key.Text, Excluded = key.Excluded, CriticalFacts = key.CriticalFacts };

        Case[] cases =
        [
            new("Structured table, all correct", Document(key, key.Text, correct), key, Outcome.Pass, Outcome.Pass, Outcome.Pass,
                new(F1: 1, TextScore: 1, Relationships: 1)),
            // F1 barely moves, but a missing critical fact caps the score at exactly 0.9.
            new("Changed values in the text", Document(key, changedText, correct), key, Outcome.Fail, Outcome.Pass, Outcome.Pass,
                new(MinF1: 0.95, TextScore: TextAccuracyEvaluator.Cap, Relationships: 1)),
            new("Header hierarchy shifted", Document(key, key.Text, shifted), key, Outcome.Pass, Outcome.Fail, Outcome.Fail,
                new(Relationships: 12.0 / 16)),
            new("Leaf headers swapped", Document(key, key.Text, swapped), key, Outcome.Pass, Outcome.Fail, Outcome.Fail,
                new(Relationships: 8.0 / 16)),
            new("Critical cell changed", Document(key, key.Text, criticalChanged), key, Outcome.Pass, Outcome.Fail, Outcome.Fail,
                new(Relationships: 15.0 / 16)),
            new("Minor cell changed", Document(key, key.Text, minorChanged), key, Outcome.Pass, Outcome.Pass, Outcome.Pass,
                new(Relationships: 15.0 / 16)),
            // Recall is 16/16, precision 16/20, so F1 is 0.889. The made-up row also fails on its own.
            new("Extra fabricated row", Document(key, key.Text, extraRow), key, Outcome.Pass, Outcome.Fail, Outcome.Fail,
                new(Relationships: 2 * (16.0 / 20) / (1 + 16.0 / 20))),
            new("Spans flattened, no roles", Document(key, key.Text, flat), key, Outcome.Pass, Outcome.Degraded, Outcome.Degraded),
            new("Two candidate tables", Document(key, key.Text, correct, criticalChanged), key, Outcome.Pass, Outcome.Ambiguous, Outcome.NotScorable),
            new("No table, cells as plain text", Document(key, key.Text), key, Outcome.Pass, Outcome.Fail, Outcome.NotScorable),
            new("Answer key has no table", Document(key, key.Text), noTableKey, Outcome.Pass, Outcome.NotApplicable, Outcome.NotApplicable),
        ];

        Console.WriteLine($"  {"Case",-30} {"Text",-5} {"F1",4} {"Score",5}  {"Table",-15} {"Relationships",-15} Expected?");
        int broken = 0;
        foreach (var c in cases)
        {
            var s = await PageScores.EvaluateAsync(c.Document, c.Key);
            var problems = new List<string>();
            if (s.Text != c.Text || s.Table != c.Table || s.Relationship != c.Relationship)
                problems.Add($"expected {c.Text.Label()} / {c.Table.Label()} / {c.Relationship.Label()}");
            problems.AddRange(CheckNumbers(s, c.Numbers));
            if (problems.Count > 0) broken++;
            string relationships = s.Relationships.Value is double v ? $"{s.Relationship.Label()} {v:0.00}" : s.Relationship.Label();
            Console.WriteLine($"  {c.Name,-30} {s.Text.Label(),-5} {s.F1,4:0.00} {s.TextScore,5:0.00}  {s.Table.Label(),-15} {relationships,-15} " +
                (problems.Count == 0 ? "yes" : $"NO, {string.Join("; ", problems)}"));
            Console.WriteLine($"  {"",-30} {Why(s)}");
        }
        return broken;
    }

    static string Why(PageScores s)
    {
        var facts = s.Result.Get<BooleanMetric>(TextAccuracyEvaluator.Facts);
        var table = s.Result.Get<StringMetric>(TableRelationshipEvaluator.Structure);
        var why = new List<string>();
        if (s.Text != Outcome.Pass)
            why.Add($"text: {string.Join("; ", facts.Diagnostics!.Select(d => d.Message.Split(". ")[0]))}");
        why.Add($"table: {table.Reason}");
        if (s.Relationships.Value is not null) why.Add(s.Relationships.Reason!);
        return string.Join(". ", why) + ".";
    }

    /// <summary>A document laid out like a text-layer extraction: furniture and caption included.</summary>
    static ExtractionDocument Document(AnswerKey key, string[] text, params ExtractionDocumentTableElement[] tables)
    {
        var section = new ExtractionDocumentSection(new TextContent(""));
        section.Elements.AddRange(key.Excluded.Take(2).Select(e => Paragraph(e.Text)));
        foreach (string block in text)
        {
            if (block != AnswerKey.TablePlaceholder)
                section.Elements.Add(Paragraph(block));
            else if (tables.Length > 0)
                section.Elements.AddRange(tables);
            else
                section.Elements.AddRange(key.Table!.Cells.Select(c => Paragraph(c.Text)));
        }
        section.Elements.AddRange(key.Excluded.Skip(2).Select(e => Paragraph(e.Text)));

        var document = new ExtractionDocument("synthetic", new TextContent(""));
        document.Sections.Add(section);
        return document;
    }

    static ExtractionDocumentTextElement Paragraph(string text) => new(new TextContent(text));

    public static ExtractionDocumentTableElement Table(int rows, int columns, KeyCell[] cells)
    {
        var table = new ExtractionDocumentTableElement(new TextContent(""), rows, columns);
        foreach (var c in cells)
            table.Cells[c.Row, c.Column] = new ExtractionDocumentTableCell(Paragraph(c.Text), c.RowSpan, c.ColumnSpan, c.Role);
        return table;
    }
}
