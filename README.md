# Document extraction in .NET: samples

[![Open in GitHub Codespaces](https://github.com/codespaces/badge.svg)](https://codespaces.new/luisquintanilla/dotnet-document-extraction-samples)

Small, runnable C# file-based apps that show `DocumentExtractionClient`
(`Microsoft.Extensions.DocumentExtraction`) and the five
[CommunityToolkit document extraction providers](https://github.com/CommunityToolkit/AI/tree/main/DocumentExtraction).

You write your document code once against `DocumentExtractionClient`. Then you pick the
provider: a local PDF parser, a vision model, or a cloud OCR service.

![Where document extraction fits in the .NET AI stack](docs/images/document-extraction-ai-stack.png)

> [!NOTE]
> These APIs are previews and marked experimental (`MEDE0001`, `EXTEXP0019`, `CTDE0001`).
> Expect them to change.

## What you need

- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)
- Optional: [Ollama](https://ollama.com) for the vision model and embeddings samples
- Optional: an Azure subscription and the [Azure Developer CLI](https://aka.ms/azd) for the
  Azure Document Intelligence, Azure Content Understanding, and Mistral OCR providers

Or skip all of that and open the repo in GitHub Codespaces. The dev container has .NET 11 and an
Ollama sidecar with the models already pulled. Pick a 4-core or larger machine; vision models on
CPU are slow.

## Samples

Run each one from the repo root with `dotnet run <file>`.

| Sample | What it shows | Needs |
|---|---|---|
| [`01-extract.cs`](01-extract.cs) | Extract a PDF and print its outline | Nothing |
| [`02-swap-providers.cs`](02-swap-providers.cs) | Same code, any provider: `dotnet run 02-swap-providers.cs -- ollama` | The provider you pick |
| [`03-compare.cs`](03-compare.cs) | Run every configured provider on one page and write a side-by-side report | Any providers |
| [`04-tables-and-sources.cs`](04-tables-and-sources.cs) | Walk tables cell by cell and see where each element came from on the page | A provider that returns tables |
| [`05-pipeline.cs`](05-pipeline.cs) | Dependency injection, logging, and custom middleware, including an OCR fallback for scanned PDFs | Ollama or an Azure provider |
| [`06-ingest.cs`](06-ingest.cs) | Feed extraction into `Microsoft.Extensions.DataIngestion`: chunk, embed, search | Ollama (embeddings) |
| [`07-evaluate.cs`](07-evaluate.cs) | Score extraction against an answer key with `Microsoft.Extensions.AI.Evaluation`: text facts and table relationships | Nothing (PdfPig); any provider optionally |

Captured runs for every sample are in [`outputs/`](outputs/), so you can see what each provider
returns without setting anything up.

All samples share [`common/Providers.cs`](common/Providers.cs), which creates a provider by name
and reads its settings from environment variables. Providers you haven't configured are skipped
with a message instead of failing.

## Providers

| Name | Provider | Runs | Good for | Settings |
|---|---|---|---|---|
| `pdfpig` | PdfPig | Locally, in process | PDFs with a text layer | None |
| `ollama` | Vision language model (any `IChatClient`) | Locally with Ollama, or any hosted model | Scans and images, when you can review the output | `OLLAMA_ENDPOINT`, `OLLAMA_VISION_MODEL`, `OLLAMA_STRUCTURED` |
| `docintel` | Azure Document Intelligence | Azure | Layout, tables, and page coordinates | `AZURE_DOCUMENT_INTELLIGENCE_ENDPOINT` |
| `cu` | Azure Content Understanding | Azure | Layout plus analyzers you can customize | `AZURE_CONTENT_UNDERSTANDING_ENDPOINT`, `AZURE_CONTENT_UNDERSTANDING_ANALYZER` |
| `mistral` | Mistral OCR | Microsoft Foundry or the Mistral API | Fast OCR to Markdown | `AZURE_MISTRAL_OCR_URI` and `AZURE_MISTRAL_OCR_MODEL`, or `MISTRAL_API_KEY` |

The Azure providers sign in with `DefaultAzureCredential` (for example, `az login`). No keys.

## Try it with Ollama

```bash
ollama pull qwen3.5:4b
ollama pull embeddinggemma
dotnet run 02-swap-providers.cs -- ollama
dotnet run 06-ingest.cs
```

The defaults are `http://localhost:11434`, `qwen3.5:4b`, and `embeddinggemma`. Override them with
`OLLAMA_ENDPOINT`, `OLLAMA_VISION_MODEL`, and `OLLAMA_EMBEDDING_MODEL`.

## Try the Azure providers (optional)

`azd up` creates one Microsoft Foundry (Azure AI Services) resource with local auth turned off,
deploys `mistral-ocr-4-0`, and gives your account the roles it needs. The samples read the
endpoints from your azd environment automatically.

```bash
az login
azd auth login
azd provision        # pick a region with Content Understanding and Mistral OCR, such as eastus2
dotnet run 03-compare.cs
```

When you're done, delete everything:

```bash
azd down --purge
```

Cloud providers send your document to the service and bill per page. Check the pricing for
[Document Intelligence](https://azure.microsoft.com/pricing/details/ai-document-intelligence/),
[Content Understanding](https://azure.microsoft.com/pricing/details/content-understanding/), and
Mistral OCR in Foundry before you run large batches.

## Evaluate extraction quality

[`07-evaluate.cs`](07-evaluate.cs) scores one page against a hand-made answer key,
[`books/expected/tokens-explained-hero.json`](books/expected/tokens-explained-hero.json), which is
curated from the book's source Markdown. The checks are inspired by
[ParseBench](https://github.com/run-llama/ParseBench)'s rule-based approach. This is a small
illustration, not ParseBench: it uses none of ParseBench's data, and its numbers aren't comparable
to ParseBench scores.

```bash
dotnet run 07-evaluate.cs            # PdfPig, runs locally with no network calls
dotnet run 07-evaluate.cs -- cu      # any configured provider; unconfigured ones are skipped
```

The checks are two custom `IEvaluator`s from `Microsoft.Extensions.AI.Evaluation`. Neither needs
a chat model. The extracted text goes in as the `ChatResponse`, and the answer key and extracted
tables go in as `EvaluationContext`s.

- **Text.** `F1Evaluator` from `Microsoft.Extensions.AI.Evaluation.NLP` gives a baseline. F1
  measures shared words. It doesn't measure meaning or edit distance, so "no Python dependency"
  and "a Python dependency" score almost the same. Critical facts catch that: each must appear as
  an exact run of words, and when one is missing, the score is capped at 0.9. The cap is
  illustrative. Page headers, page numbers, and figure captions are removed from both sides, and
  table cell text is added once, so providers that return structured tables aren't penalized.
- **Tables.** Each value is checked as a (row key, column header path, value) triple, such as
  `(Tiktoken | Where you'll see it > Model families | GPT-4o, GPT-4, o1, o3)`. The table has no
  row headers, so the answer key names the Tokenizer column as the row key. That's a choice for
  this table, not a general rule. Merged header cells are expanded from each cell's position and
  span to build the header paths. The relationship score is the F1 of recall (expected values
  found) and precision (extracted values that are in the answer key), so made-up values lower it.
  A row whose key isn't in the answer key is a `FAIL`.

Table results are `PASS`, `FAIL`, `AMBIGUOUS` (more than one candidate table, or repeated row
keys), `DEGRADED` (no header roles, so the score is a best guess and never a pass), or
`NOT APPLICABLE` (the answer key has no table). When the answer key requires a table and the
extraction has none, the result is `FAIL` and relationships are `NOT SCORABLE`. A missing table
never counts as a success.

The published PdfPig provider returns text, not structured tables, so the default run reports a
table `FAIL`. That's the expected result. A PdfPig table-detection change is open in
[CommunityToolkit/AI#99](https://github.com/CommunityToolkit/AI/pull/99) but isn't published, and
this sample doesn't use it. After the provider run, the sample scores eleven synthetic documents
with known problems, such as swapped headers, a changed value, or a made-up row. It checks each
outcome and the key scores, and exits with a nonzero code if any of them are unexpected. See [`outputs/07-evaluate.txt`](outputs/07-evaluate.txt).

The sample keeps results in memory and doesn't write reports or extracted content to disk. If you
add MEAI's reporting storage, note that only an `EvaluationContext`'s `Contents` is stored, not
the typed tables this sample passes in.

## The sample books

The input documents in [`books/`](books/) are three short intro books written for this repo:

- *Tokens, Explained*: what tokens are and how to count them in .NET
- *Tensors in Ten Pages*: shapes, math, and `TensorPrimitives`
- *Agents Propose, Tools Decide*: checking AI-written code with tools you already have

Each has headings, running headers and footers, a table with a merged header cell, a figure,
and code, so you can see how each provider handles real structure. Every book also comes as a
`-scanned.pdf` with no text layer, which is where PdfPig stops and OCR takes over. See
[`books/AUTHORING.md`](books/AUTHORING.md) to rebuild them or add your own.

## Learn more

- [`DocumentExtractionClient` API reference](https://learn.microsoft.com/dotnet/api/microsoft.extensions.documentextraction.documentextractionclient?view=net-11.0-pp)
- [`Microsoft.Extensions.DocumentExtraction` API proposal](https://github.com/dotnet/extensions/issues/7587)
- [CommunityToolkit document extraction providers](https://github.com/CommunityToolkit/AI/tree/main/DocumentExtraction)
- [Data ingestion building blocks for .NET](https://devblogs.microsoft.com/dotnet/introducing-data-ingestion-building-blocks-preview/)

## License

[MIT](LICENSE)
