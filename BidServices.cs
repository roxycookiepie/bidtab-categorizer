using AI.Models;
using Azure;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using Azure.Search.Documents.Models;
using Azure.Storage.Blobs;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using iTextSharp.text.pdf;
using iTextSharp.text.pdf.parser;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web;
using System.Text.Json.Serialization;

namespace AI
{
    // ═══════════════════════════════════════════════════════════════════════════
    // BidItemIndexer
    // Populates the Azure AI Search index via the Indexer + Skillset pipeline:
    //
    //   bid-items.json → Blob Storage → AI Search Indexer
    //                                         ↓ AzureOpenAIEmbeddingSkill
    //                                     bid-items index
    //
    // Azure AI Search calls the embedding model automatically at index time —
    // no manual embedding calls needed here.  The query-time vectorizer on the
    // index handles embedding the search query (VectorizableTextQuery) the same
    // way it did before.
    // ═══════════════════════════════════════════════════════════════════════════
    public class BidItemIndexer
    {
        private readonly LogFile    _logFile;
        private readonly HttpClient _httpClient;  // kept for constructor compatibility

        private static readonly string _searchEndpoint      = System.Configuration.ConfigurationManager.AppSettings["azureAISearchEndpoint"];
        private static readonly string _searchAdminKey      = System.Configuration.ConfigurationManager.AppSettings["azureAISearchKey"];
        private static readonly string _indexName           = System.Configuration.ConfigurationManager.AppSettings["bidItemIndexName"];
        private static readonly string _embeddingEndpoint   = System.Configuration.ConfigurationManager.AppSettings["azureOpenAIEmbeddingsEndpoint"];
        private static readonly string _embeddingKey        = System.Configuration.ConfigurationManager.AppSettings["azureOpenAIEmbeddingsKey"];
        private static readonly string _embeddingDeployment = System.Configuration.ConfigurationManager.AppSettings["azureOpenAIEmbeddingsDeployment"];
        private static readonly string _storageConnStr      = System.Configuration.ConfigurationManager.AppSettings["blobStorageConnectionString"];
        private static readonly string _storageContainer    = System.Configuration.ConfigurationManager.AppSettings["azureStorageBidItemContainer"];

        private const string DataSourceName = "bid-items-datasource";
        private const string SkillsetName   = "bid-items-skillset";
        private const string IndexerName    = "bid-items-indexer";

        public BidItemIndexer(LogFile logFile, HttpClient httpClient)
        {
            _logFile    = logFile;
            _httpClient = httpClient;
        }

        public async Task<string> RunAsync()
        {
            _logFile.MyLogFile("BidItemIndexer", "Starting indexer pipeline run.");

            var indexerClient = new SearchIndexerClient(new Uri(_searchEndpoint), new AzureKeyCredential(_searchAdminKey));
            var indexClient = new SearchIndexClient(new Uri(_searchEndpoint), new AzureKeyCredential(_searchAdminKey));

            // 0. Delete existing resources to ensure clean recreation
            await DeleteExistingResourcesAsync(indexerClient, indexClient);

            // 1. Upload bid-items.json to Blob Storage (the indexer's data source)
            await UploadBlobAsync();

            // 2. Create/update the AI Search index schema
            await CreateOrUpdateIndexAsync();

            // 3. Create/update the data source, skillset, and indexer
            await CreateOrUpdateDataSourceAsync(indexerClient);
            await CreateOrUpdateSkillsetAsync(indexerClient);
            await CreateOrUpdateIndexerAsync(indexerClient);

            // 4. Trigger the indexer and poll until done
            await indexerClient.RunIndexerAsync(IndexerName);
            _logFile.MyLogFile("BidItemIndexer", "Indexer triggered. Polling for completion...");

            var statusMsg = await PollIndexerAsync(indexerClient);
            var result    = $"Indexing complete. {statusMsg} Index: '{_indexName}'.";
            _logFile.MyLogFile("BidItemIndexer", result);
            return result;
        }

        // ── Step 0: delete existing resources ──────────────────────────────────
        private async Task DeleteExistingResourcesAsync(SearchIndexerClient indexerClient, SearchIndexClient indexClient)
        {
            _logFile.MyLogFile("BidItemIndexer", "Deleting existing resources...");

            try
            {
                // Delete in reverse order of dependencies: indexer -> skillset -> data source -> index
                try
                {
                    await indexerClient.DeleteIndexerAsync(IndexerName, System.Threading.CancellationToken.None);
                    _logFile.MyLogFile("BidItemIndexer", $"Deleted indexer '{IndexerName}'.");
                }
                catch (RequestFailedException ex) when (ex.Status == 404)
                {
                    _logFile.MyLogFile("BidItemIndexer", $"Indexer '{IndexerName}' does not exist, skipping deletion.");
                }

                try
                {
                    await indexerClient.DeleteSkillsetAsync(SkillsetName, System.Threading.CancellationToken.None);
                    _logFile.MyLogFile("BidItemIndexer", $"Deleted skillset '{SkillsetName}'.");
                }
                catch (RequestFailedException ex) when (ex.Status == 404)
                {
                    _logFile.MyLogFile("BidItemIndexer", $"Skillset '{SkillsetName}' does not exist, skipping deletion.");
                }

                try
                {
                    await indexerClient.DeleteDataSourceConnectionAsync(DataSourceName, System.Threading.CancellationToken.None);
                    _logFile.MyLogFile("BidItemIndexer", $"Deleted data source '{DataSourceName}'.");
                }
                catch (RequestFailedException ex) when (ex.Status == 404)
                {
                    _logFile.MyLogFile("BidItemIndexer", $"Data source '{DataSourceName}' does not exist, skipping deletion.");
                }

                try
                {
                    await indexClient.DeleteIndexAsync(_indexName, System.Threading.CancellationToken.None);
                    _logFile.MyLogFile("BidItemIndexer", $"Deleted index '{_indexName}'.");
                }
                catch (RequestFailedException ex) when (ex.Status == 404)
                {
                    _logFile.MyLogFile("BidItemIndexer", $"Index '{_indexName}' does not exist, skipping deletion.");
                }

                _logFile.MyLogFile("BidItemIndexer", "Resource deletion complete.");
            }
            catch (Exception ex)
            {
                _logFile.MyLogFile("BidItemIndexer", $"Error during resource deletion: {ex.Message}");
                throw;
            }
        }

        // ── Step 1: upload the JSON file to blob storage ──────────────────────
        private async Task UploadBlobAsync()
        {
            var dataPath = HttpContext.Current != null
                ? HttpContext.Current.Server.MapPath("~/bid-items.json")
                : System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "bid-items.json");

            var container = new BlobServiceClient(_storageConnStr)
                                .GetBlobContainerClient(_storageContainer);
            await container.CreateIfNotExistsAsync(Azure.Storage.Blobs.Models.PublicAccessType.None);

            using (var stream = File.OpenRead(dataPath))
                await container.GetBlobClient("bid-items.json").UploadAsync(stream, overwrite: true);

            _logFile.MyLogFile("BidItemIndexer", $"Uploaded bid-items.json → container '{_storageContainer}'.");
        }

        // ── Step 2: index schema (also configures the query-time vectorizer) ──
        private async Task CreateOrUpdateIndexAsync()
        {
            var indexClient  = new SearchIndexClient(new Uri(_searchEndpoint), new AzureKeyCredential(_searchAdminKey));
            var vectorSearch = new VectorSearch();

            vectorSearch.Algorithms.Add(new HnswAlgorithmConfiguration("bid-hnsw")
            {
                Parameters = new HnswParameters
                {
                    M = 4, EfConstruction = 400, EfSearch = 500,
                    Metric = VectorSearchAlgorithmMetric.Cosine
                }
            });

            // Query-time vectorizer — AI Search auto-embeds the search query text
            vectorSearch.Vectorizers.Add(new AzureOpenAIVectorizer("bid-openai-vectorizer")
            {
                Parameters = new AzureOpenAIVectorizerParameters
                {
                    ResourceUri    = new Uri(_embeddingEndpoint),
                    ApiKey         = _embeddingKey,
                    DeploymentName = _embeddingDeployment,
                    ModelName      = _embeddingDeployment
                }
            });
            vectorSearch.Profiles.Add(new VectorSearchProfile("bid-vector-profile", "bid-hnsw")
            {
                VectorizerName = "bid-openai-vectorizer"
            });

            var semanticSearch = new SemanticSearch();
            semanticSearch.Configurations.Add(new SemanticConfiguration("bid-semantic-config",
                new SemanticPrioritizedFields
                {
                    ContentFields  = { new SemanticField("embedText"), new SemanticField("item") },
                    KeywordsFields = { new SemanticField("group"), new SemanticField("subgroup") }
                }));
            semanticSearch.DefaultConfigurationName = "bid-semantic-config";

            var index = new SearchIndex(_indexName, new FieldBuilder().Build(typeof(BidItemDocument)))
            {
                VectorSearch   = vectorSearch,
                SemanticSearch = semanticSearch
            };

            await indexClient.CreateOrUpdateIndexAsync(index);
            _logFile.MyLogFile("BidItemIndexer", $"Index '{_indexName}' created/updated.");
        }

        // ── Step 3a: data source — points AI Search to the blob container ─────
        private async Task CreateOrUpdateDataSourceAsync(SearchIndexerClient client)
        {
            var ds = new SearchIndexerDataSourceConnection(
                DataSourceName,
                SearchIndexerDataSourceType.AzureBlob,
                _storageConnStr,
                new SearchIndexerDataContainer(_storageContainer));

            await client.CreateOrUpdateDataSourceConnectionAsync(ds);
            _logFile.MyLogFile("BidItemIndexer", "Data source created/updated.");
        }

        // ── Step 3b: skillset — AI Search calls the embedding model for us ────
        private async Task CreateOrUpdateSkillsetAsync(SearchIndexerClient client)
        {
            var skill = new AzureOpenAIEmbeddingSkill(
                inputs:  new[] { new InputFieldMappingEntry("text")      { Source    = "/document/embedText" } },
                outputs: new[] { new OutputFieldMappingEntry("embedding") { TargetName = "embedding" } }
            )
            {
                ResourceUri    = new Uri(_embeddingEndpoint),
                ApiKey         = _embeddingKey,
                DeploymentName = _embeddingDeployment,
                ModelName      = "text-embedding-ada-002",
                Dimensions     = 1536
            };

            await client.CreateOrUpdateSkillsetAsync(new SearchIndexerSkillset(SkillsetName, new[] { skill }));
            _logFile.MyLogFile("BidItemIndexer", "Skillset created/updated.");
        }

        // ── Step 3c: indexer — reads blob, runs skillset, writes to index ──────
        private async Task CreateOrUpdateIndexerAsync(SearchIndexerClient client)
        {
            var indexer = new SearchIndexer(IndexerName, DataSourceName, _indexName)
            {
                SkillsetName = SkillsetName,
                Parameters   = new IndexingParameters()
            };
            // Parse the single JSON array file — each element becomes one document
            indexer.Parameters.Configuration["parsingMode"] = "jsonArray";

            // Map the skillset's embedding output into the index's embedding field
            indexer.OutputFieldMappings.Add(
                new FieldMapping("/document/embedding") { TargetFieldName = "embedding" });

            await client.CreateOrUpdateIndexerAsync(indexer);
            _logFile.MyLogFile("BidItemIndexer", "Indexer created/updated.");
        }

        // ── Step 4: poll until the indexer run finishes ────────────────────────
        private async Task<string> PollIndexerAsync(SearchIndexerClient client, int timeoutSeconds = 300)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(5000);
                var status = (await client.GetIndexerStatusAsync(IndexerName)).Value;
                var last   = status.LastResult;
                if (last == null) continue;

                _logFile.MyLogFile("BidItemIndexer",
                    $"Indexer: {last.Status} — succeeded={last.ItemCount}, failed={last.FailedItemCount}");

                if (last.Status == IndexerExecutionStatus.Success)
                    return $"{last.ItemCount} items indexed successfully.";

                if (last.Status == IndexerExecutionStatus.TransientFailure)
                    throw new Exception($"Indexer failed: {last.ErrorMessage}");
            }
            return "Timed out — check Azure portal for indexer status.";
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // BidTabParser
    // Extracts bid item rows from a PDF (via GPT-4.1 vision) or Excel.
    // ═══════════════════════════════════════════════════════════════════════════
    public class BidTabParser
    {
        private readonly LogFile _logFile;
        public BidTabParser(LogFile logFile, HttpClient httpClient)
        {
            _logFile = logFile;
            // httpClient retained for constructor compatibility
        }

        public async Task<List<BidTabItem>> ParsePdfAsync(byte[] pdfBytes)
        {
            var items = new List<BidTabItem>();

            // Extract text from all pages using iTextSharp (pure managed, no native DLLs)
            var fullText = new StringBuilder();
            using (var reader = new PdfReader(pdfBytes))
            {
                for (int pageNum = 1; pageNum <= reader.NumberOfPages; pageNum++)
                {
                    var strategy = new SimpleTextExtractionStrategy();
                    string pageText = PdfTextExtractor.GetTextFromPage(reader, pageNum, strategy);
                    if (!string.IsNullOrWhiteSpace(pageText))
                    {
                        fullText.AppendLine($"--- Page {pageNum} ---");
                        fullText.AppendLine(pageText);
                    }
                }
            }

            if (fullText.Length == 0)
            {
                _logFile.MyLogFile("BidTabParser", "No text extracted from PDF.");
                return items;
            }

            var llmPrompt = @"This is a construction bid tabulation document.
Extract every bid item row and return a JSON array only.
Each object must have exactly these keys: payItemNumber, description, unitPrice.

Rules:
- Only rows that represent actual bid items (typically have a numeric pay item number like ""1."", ""2."", ""3."")
- Extract the pay item number (e.g., ""1"", ""2"", ""3"") - remove any trailing periods or special characters
- Skip header rows, subtotal rows, total rows, blank rows
- Preserve the full description text, joining any wrapped lines
- IMPORTANT: Each item has multiple contractors/bidders with different unit prices - extract ONLY THE LOWEST unit price
- If quantity is zero (0) for an item, skip that item entirely
- If NO unit price is provided by ANY contractors/bidders for an item, skip that item entirely
- Extract unit price as a NUMBER ONLY, remove $ and commas (e.g. ""125.00"", ""1250.50"")
- Column headers may vary: unit price/price/unit cost/cost
- If no valid bid item rows are found, return an empty array []

Return ONLY the raw JSON array. No markdown, no explanation.

Here is the document text:
" + fullText.ToString();

            var llm = new AzureOpenAIApi(_logFile, "", 0.0m);
            var response = await llm.GetCompletionAsync(llmPrompt, 4000);

            if (!response.Success)
            {
                _logFile.MyLogFile("BidTabParser", $"LLM parsing failed: {response.ErrorMessage}");
                return items;
            }

            var match = Regex.Match(response.Content, @"\[[\s\S]*\]");
            if (!match.Success)
            {
                _logFile.MyLogFile("BidTabParser", "Failed to extract JSON array from LLM response.");
                _logFile.MyLogFile("BidTabParser", $"Response: {response.Content}");
                return items;
            }

            try
            {
                var sanitizedJson = SanitizeJsonResponse(match.Value);
                items = JsonConvert.DeserializeObject<List<BidTabItem>>(sanitizedJson) ?? new List<BidTabItem>();
                
                // Ensure unit prices are formatted to two decimal places
                foreach (var item in items)
                {
                    if (!string.IsNullOrWhiteSpace(item.UnitPrice) && 
                        decimal.TryParse(item.UnitPrice, System.Globalization.NumberStyles.Any, 
                            System.Globalization.CultureInfo.InvariantCulture, out var price))
                    {
                        item.UnitPrice = price.ToString("F2");
                    }
                }
                
                _logFile.MyLogFile("BidTabParser", $"PDF total: {items.Count} items extracted");
            }
            catch (JsonException ex)
            {
                _logFile.MyLogFile("BidTabParser", $"JSON deserialization failed: {ex.Message}");
                _logFile.MyLogFile("BidTabParser", $"Raw JSON: {match.Value}");
            }

            return items;
        }

        /// <summary>
        /// Sanitizes JSON response from LLM to fix common formatting issues.
        /// </summary>
        private string SanitizeJsonResponse(string json)
        {
            // Remove invalid consecutive dots in numeric fields
            json = Regex.Replace(json, @":\s*\.+(\d)", ": $1");
            
            // Remove invalid leading dots after colons
            json = Regex.Replace(json, @":\s*\.\.", ": \"\"");
            
            // Remove currency symbols ($, commas) that shouldn't be in numeric strings
            json = Regex.Replace(json, @":\s*[""\$,]+(\d)", ": \"$1");
            
            // Fix malformed empty numeric values (e.g., ": .." or ": .")
            json = Regex.Replace(json, @":\s*\.+\s*([,}])", ": \"\"$1");
            
            return json;
        }

        public async Task<List<BidTabItem>> ParseExcelAsync(byte[] excelBytes)
        {
            var items = new List<BidTabItem>();

            using (var stream = new MemoryStream(excelBytes))
            using (var doc    = SpreadsheetDocument.Open(stream, false))
            {
                var wbPart = doc.WorkbookPart;

                // Prefer a sheet whose name contains "BID TAB" or "BID"; fall back to the largest sheet
                var allSheets = wbPart.Workbook.Sheets.Elements<Sheet>().ToList();
                var sheet = allSheets
                    .OrderByDescending(s =>
                        ((WorksheetPart)wbPart.GetPartById(s.Id))
                            .Worksheet.GetFirstChild<SheetData>()
                            ?.Elements<Row>().Count() ?? 0)
                    .FirstOrDefault();

                if (sheet == null) return items;

                var wsPart    = (WorksheetPart)wbPart.GetPartById(sheet.Id);
                var sheetData = wsPart.Worksheet.GetFirstChild<SheetData>();
                var sharedStr = wbPart.SharedStringTablePart?.SharedStringTable;

                _logFile.MyLogFile("BidTabParser", $"Parsing sheet: '{sheet.Name?.Value}'");

                // Resolve cell value (handles shared strings and inline strings)
                string CellText(Cell cell)
                {
                    if (cell?.CellValue == null) return "";
                    var raw = cell.CellValue.Text ?? "";
                    if (cell.DataType?.Value == CellValues.SharedString && sharedStr != null)
                        return sharedStr.ElementAt(int.Parse(raw)).InnerText;
                    if (cell.DataType?.Value == CellValues.InlineString)
                        return cell.InlineString?.Text?.Text ?? raw;
                    return raw;
                }

                // Convert column letter(s) to 1-based index (A=1, B=2, ... Z=26, AA=27, ...)
                int ColIndex(string cellRef)
                {
                    var col = new string(cellRef.TakeWhile(char.IsLetter).ToArray()).ToUpper();
                    return col.Aggregate(0, (acc, c) => acc * 26 + (c - 'A' + 1));
                }

                var allRows = sheetData.Elements<Row>()
                    .OrderBy(r => r.RowIndex?.Value ?? 0).ToList();

                // Helper: build a column-index → value map for a row (gaps preserved)
                Dictionary<int, string> GetRowCells(Row row) =>
                    row.Elements<Cell>()
                       .Where(c => c.CellReference?.Value != null)
                       .ToDictionary(c => ColIndex(c.CellReference.Value), c => CellText(c));

                // ── Step 1: detect unit-cost columns from the header row ──────────
                // Look for a row (within the first 30) that has "Unit Cost" or
                // "Unit Price" in two or more columns.
                var unitCostCols = new List<int>();
                foreach (var row in allRows.Take(30))
                {
                    var cells = GetRowCells(row);
                    var matches = cells
                        .Where(kv =>
                            (kv.Value.IndexOf("Unit Cost",  StringComparison.OrdinalIgnoreCase) >= 0 ||
                             kv.Value.IndexOf("Unit Price", StringComparison.OrdinalIgnoreCase) >= 0) &&
                             kv.Value.IndexOf("Total",      StringComparison.OrdinalIgnoreCase) < 0)
                        .Select(kv => kv.Key)
                        .OrderBy(k => k)
                        .ToList();

                    if (matches.Count >= 2)
                    {
                        unitCostCols = matches;
                        _logFile.MyLogFile("BidTabParser",
                            $"Detected {unitCostCols.Count} unit-cost columns: {string.Join(", ", unitCostCols)}");
                        break;
                    }
                }

                if (unitCostCols.Count == 0)
                {
                    _logFile.MyLogFile("BidTabParser", "Could not detect unit-cost columns; falling back to LLM.");
                    return await ParseExcelWithLlmAsync(allRows,
                        r => r.Elements<Cell>()
                               .Where(c => c.CellReference?.Value != null)
                               .ToDictionary(c => ColIndex(c.CellReference.Value), c => CellText(c)));
                }

                // ── Step 2: extract item rows programmatically ────────────────────
                // • Column B (index 2) must start with a digit followed by an optional "."
                // • Stop at "ADD ALTERNATE" / "ADDITIVE" section headers
                foreach (var row in allRows)
                {
                    var cells = GetRowCells(row);
                    if (!cells.TryGetValue(2, out var colB) || string.IsNullOrWhiteSpace(colB))
                        continue;

                    var trimmed = colB.Trim();

                    // Stop before alternates / additive sections
                    if (trimmed.IndexOf("ALTERNATE", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        trimmed.IndexOf("ADDITIVE",  StringComparison.OrdinalIgnoreCase) >= 0)
                        break;

                    // Must begin with a digit to be an item row
                    if (!char.IsDigit(trimmed[0])) continue;

                    var numStr = trimmed.TrimEnd('.').Trim();
                    if (!int.TryParse(numStr, out _)) continue;

                    cells.TryGetValue(3, out var description); // col C = description

                    // Collect all positive unit prices across every contractor column
                    var prices = new List<decimal>();
                    foreach (var col in unitCostCols)
                    {
                        if (cells.TryGetValue(col, out var priceStr) &&
                            !string.IsNullOrWhiteSpace(priceStr) &&
                            decimal.TryParse(priceStr,
                                System.Globalization.NumberStyles.Any,
                                System.Globalization.CultureInfo.InvariantCulture,
                                out var price) &&
                            price > 0)
                        {
                            prices.Add(price);
                        }
                    }

                    if (prices.Count == 0) continue; // no valid bids — skip

                    items.Add(new BidTabItem
                    {
                        PayItemNumber = numStr,
                        Description   = description ?? "",
                        UnitPrice     = prices.Min().ToString("F2")
                    });
                }

                _logFile.MyLogFile("BidTabParser",
                    $"Excel total (programmatic): {items.Count} items extracted");
            }

            return items;
        }

        /// <summary>
        /// LLM-based fallback for Excel files whose column layout doesn't match
        /// the standard "Unit Cost / Item Total" header pattern.
        /// </summary>
        private async Task<List<BidTabItem>> ParseExcelWithLlmAsync(
            List<Row> allRows,
            Func<Row, Dictionary<int, string>> getRowCells)
        {
            var items = new List<BidTabItem>();

            // Build a tab-separated table, preserving column positions (gaps filled)
            // so the LLM can correlate headers with values.
            var tableText = new System.Text.StringBuilder();
            foreach (var row in allRows.Take(500))
            {
                var cellMap = getRowCells(row);
                if (cellMap.Count == 0) continue;

                var maxCol = cellMap.Keys.Max();
                var rowValues = Enumerable.Range(1, maxCol)
                    .Select(i => cellMap.TryGetValue(i, out var v) ? v : "");
                tableText.AppendLine(string.Join("\t", rowValues));
            }

            if (tableText.Length == 0)
            {
                _logFile.MyLogFile("BidTabParser", "Excel sheet is empty.");
                return items;
            }

            var llmPrompt = @"This is a construction bid tabulation in tab-separated format.
Extract every bid item row and return a JSON array only.
Each object must have exactly these keys: payItemNumber, description, unitPrice.

Rules:
- Only rows that represent actual bid items (typically have a numeric pay item number)
- Extract the pay item number (e.g., ""1"", ""2"", ""3"") - remove any trailing periods or special characters
- Skip header rows, subtotal rows, total rows, blank rows, and alternate/additive bid sections
- Preserve the full description text
- IMPORTANT: Each item has multiple contractors/bidders with different unit prices - extract ONLY THE LOWEST unit price
- If quantity is zero (0) for an item, skip that item entirely
- If NO unit price is provided by ANY contractors/bidders for an item, skip that item entirely
- Extract unit price as a NUMBER ONLY, remove $ and commas (e.g. ""125.00"", ""1250.50"")
- Column headers may vary: unit price/price/unit cost/cost
- If no valid bid item rows are found, return an empty array []

Return ONLY the raw JSON array. No markdown, no explanation.

Here is the table data:
" + tableText.ToString();

            var llm      = new AzureOpenAIApi(_logFile, "", 0.1m);
            var response = await llm.GetCompletionAsync(llmPrompt, 4000);

            if (!response.Success)
            {
                _logFile.MyLogFile("BidTabParser", $"LLM parsing failed: {response.ErrorMessage}");
                return items;
            }

            var match = Regex.Match(response.Content, @"\[[\s\S]*\]");
            if (!match.Success)
            {
                _logFile.MyLogFile("BidTabParser", "Failed to extract JSON array from LLM response.");
                _logFile.MyLogFile("BidTabParser", $"Response: {response.Content}");
                return items;
            }

            try
            {
                items = JsonConvert.DeserializeObject<List<BidTabItem>>(match.Value)
                        ?? new List<BidTabItem>();
                
                // Ensure unit prices are formatted to two decimal places
                foreach (var item in items)
                {
                    if (!string.IsNullOrWhiteSpace(item.UnitPrice) && 
                        decimal.TryParse(item.UnitPrice, System.Globalization.NumberStyles.Any, 
                            System.Globalization.CultureInfo.InvariantCulture, out var price))
                    {
                        item.UnitPrice = price.ToString("F2");
                    }
                }
                
                _logFile.MyLogFile("BidTabParser", $"Excel total (LLM): {items.Count} items extracted");
            }
            catch (JsonException ex)
            {
                _logFile.MyLogFile("BidTabParser", $"JSON deserialization failed: {ex.Message}");
                _logFile.MyLogFile("BidTabParser", $"JSON: {match.Value}");
            }

            return items;
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // BidTabCategorizer
    // Vector-searches each bid item description against the bid-items index
    // and returns the best-matching Group, Subgroup, and Item.
    // ═══════════════════════════════════════════════════════════════════════════
    public class BidTabCategorizer
    {
        private readonly LogFile _logFile;

        private static readonly string _searchEndpoint = System.Configuration.ConfigurationManager.AppSettings["azureAISearchEndpoint"];
        private static readonly string _searchKey      = System.Configuration.ConfigurationManager.AppSettings["azureAISearchKey"];
        private static readonly string _indexName      = System.Configuration.ConfigurationManager.AppSettings["bidItemIndexName"];

        public BidTabCategorizer(LogFile logFile)
        {
            _logFile = logFile;
        }

        /// <param name="preferredRegion">Optional "TXH" or "TXN" to restrict matches to one region.</param>
        public async Task<List<CategorizedBidItem>> CategorizeAsync(List<BidTabItem> items, string preferredRegion = null)
        {
            var client  = new SearchClient(new Uri(_searchEndpoint), _indexName, new AzureKeyCredential(_searchKey));
            var results = new List<CategorizedBidItem>();

            foreach (var item in items)
            {
                var categorized = new CategorizedBidItem
                {
                    PayItemNumber = item.PayItemNumber,
                    UnitPrice = item.UnitPrice
                };

                try
                {
                    var options = new SearchOptions { Size = 1 };
                    options.VectorSearch = new VectorSearchOptions();
                    options.VectorSearch.Queries.Add(new VectorizableTextQuery(item.Description)
                    {
                        KNearestNeighborsCount = 3,
                        Fields = { "embedding" }
                    });

                    if (!string.IsNullOrWhiteSpace(preferredRegion))
                        options.Filter = $"region eq '{preferredRegion}'";

                    var top = (await client.SearchAsync<BidItemDocument>(null, options)).Value.GetResults().FirstOrDefault();
                    if (top?.Document != null)
                    {
                        categorized.Id = top.Document.Id;
                    }
                }
                catch (Exception ex)
                {
                    _logFile.MyLogFile("BidTabCategorizer", $"Search failed for description '{item.Description}': {ex.Message}");
                }

                _logFile.MyLogFile("BidTabCategorizer",
                    string.Format("PayItem: {0}, Description: {1}... -> ID={2}, Price={3}",
                        item.PayItemNumber ?? "",
                        item.Description != null && item.Description.Length > 50 
                            ? item.Description.Substring(0, 50) 
                            : item.Description ?? "",
                        categorized.Id ?? "",
                        categorized.UnitPrice ?? ""));

                results.Add(categorized);
            }

            return results;
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // MODEL CLASSES
    // ═══════════════════════════════════════════════════════════════════════════

    #region Bid Item Models

    /// <summary>
    /// Source record deserialized from bid-items.json.
    /// </summary>
    public class BidItemSource
    {
        [JsonPropertyName("id")]
        public string Id { get; set; }

        [JsonPropertyName("region")]
        public string Region { get; set; }

        [JsonPropertyName("group")]
        public string Group { get; set; }

        [JsonPropertyName("subgroup")]
        public string Subgroup { get; set; }

        [JsonPropertyName("item")]
        public string Item { get; set; }

        [JsonPropertyName("unit")]
        public string Unit { get; set; }

        [JsonPropertyName("embedText")]
        public string EmbedText { get; set; }
    }

    /// <summary>
    /// Azure AI Search document schema for bid items.
    /// Region is stored as filterable metadata to distinguish TXH vs TXN.
    /// The embedding vector is built from: Group | Subgroup | Item.
    /// </summary>
    public class BidItemDocument
    {
        /// <summary>Unique key: "{Region}_{SourceId}", e.g. "TXH_1"</summary>
        [SimpleField(IsKey = true, IsFilterable = true)]
        [JsonPropertyName("id")]
        public string Id { get; set; }

        /// <summary>Region metadata — "TXH" or "TXN".</summary>
        [SimpleField(IsFilterable = true, IsFacetable = true)]
        [JsonPropertyName("region")]
        public string Region { get; set; }

        /// <summary>Top-level cost group, e.g. "WATER" or "CONSTRUCTION - HARD COSTS".</summary>
        [SearchableField(IsFilterable = true, IsFacetable = true)]
        [JsonPropertyName("group")]
        public string Group { get; set; }

        /// <summary>Sub-classification within the group (empty for all TXN records).</summary>
        [SearchableField(IsFilterable = true)]
        [JsonPropertyName("subgroup")]
        public string Subgroup { get; set; }

        /// <summary>Specific bid item description.</summary>
        [SearchableField]
        [JsonPropertyName("item")]
        public string Item { get; set; }

        /// <summary>Unit of measure, e.g. "LF", "EA", "CY".</summary>
        [SimpleField(IsFilterable = true, IsFacetable = true)]
        [JsonPropertyName("unit")]
        public string Unit { get; set; }

        /// <summary>
        /// Concatenated text used to generate the embedding:
        /// "{Group} | {Subgroup} | {Item}" (subgroup omitted when empty).
        /// </summary>
        [SearchableField]
        [JsonPropertyName("embedText")]
        public string EmbedText { get; set; }

        /// <summary>Embedding vector generated from EmbedText via Azure OpenAI.</summary>
        [VectorSearchField(VectorSearchDimensions = 1536, VectorSearchProfileName = "bid-vector-profile")]
        [JsonPropertyName("embedding")]
        public float[] Embedding { get; set; }
    }

    #endregion

    #region Bid Tab Models

    /// <summary>
    /// A single row extracted from a bid tabulation PDF or Excel.
    /// </summary>
    public class BidTabItem
    {
        [Newtonsoft.Json.JsonProperty("payItemNumber")]
        public string PayItemNumber { get; set; } // Pay item number (e.g., "1", "2", "3")

        [Newtonsoft.Json.JsonProperty("description")]
        public string Description { get; set; }   // Full item description

        [Newtonsoft.Json.JsonProperty("unitPrice")]
        public string UnitPrice { get; set; }     // Numeric: "125.00", "1250.50" (no $ sign)
    }

    /// <summary>
    /// A bid tab item enriched with the best-matching group/subgroup/item
    /// from the Azure AI Search vector database.
    /// </summary>
    public class CategorizedBidItem
    {
        [Newtonsoft.Json.JsonProperty("payItemNumber")]
        public string PayItemNumber { get; set; } // Pay item number from bid tabulation

        [Newtonsoft.Json.JsonProperty("id")]
        public string Id { get; set; }            // Unique identifier from vector search (e.g., "TXH_1")

        [Newtonsoft.Json.JsonProperty("unitPrice")]
        public string UnitPrice { get; set; }     // Numeric: "125.00", "1250.50" (no $ sign)
    }

    #endregion
}
