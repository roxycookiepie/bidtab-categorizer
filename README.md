# BidTab Categorizer

A RAG-powered tool that categorizes bid line items from construction cost estimates using Azure AI Search with vector embeddings.

## Overview

Construction bid tabs contain hundreds of raw line items with inconsistent descriptions. This tool indexes a reference dataset of known bid items into Azure AI Search (with OpenAI embeddings), then classifies incoming items by semantic similarity — replacing manual lookup with automated cost intelligence.

## Architecture

```
bid-items.json → Azure Blob Storage → AI Search Indexer
                                            ↓ AzureOpenAIEmbeddingSkill
                                      bid-items index (vector + keyword)
                                            ↓
                              Incoming bid item → VectorizableTextQuery
                                            ↓
                                    Matched category + cost data
```

## Key File

| File | Description |
|------|-------------|
| `BidServices.cs` | Builds and manages the AI Search index (indexer, skillset, data source); handles query-time vector search for bid item classification |

## Tech Stack

- **Search**: Azure AI Search (vector + hybrid search)
- **Embeddings**: Azure OpenAI (text-embedding model, called automatically by AI Search skillset)
- **Storage**: Azure Blob Storage (bid item reference data), SQL Server (results)
- **Document parsing**: iTextSharp (PDF bid tab extraction), OpenXML (Excel)
- **Platform**: ASP.NET Web API (Azure App Service)

## Configuration

```
azureAISearchEndpoint         - AI Search service URL
azureAISearchKey              - Admin key
bidItemIndexName              - Target index name
azureOpenAIEmbeddingsEndpoint - Embedding model endpoint
azureOpenAIEmbeddingsKey      - Embedding model key
azureOpenAIEmbeddingsDeployment - Deployment name
blobStorageConnectionString   - Blob storage for reference data
azureStorageBidItemContainer  - Container name
```

## How It Works

1. `BidItemIndexer` creates a data source (Blob), skillset (OpenAI embedding), and indexer in Azure AI Search
2. The indexer automatically processes `bid-items.json` and generates vector embeddings at index time
3. At query time, incoming bid descriptions are matched against the index using `VectorizableTextQuery` — Azure AI Search handles embedding the query via the configured vectorizer
4. Top-matched items and their cost data are returned for categorization
