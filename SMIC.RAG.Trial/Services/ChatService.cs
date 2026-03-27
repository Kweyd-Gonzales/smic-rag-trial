using Azure;
using Azure.Search.Documents;
using Azure.Search.Documents.Models;
using OpenAI.Chat;
using System.ClientModel;

namespace SMIC.RAG.Trial.Services;

public class ChatService
{
    private readonly ChatClient _chatClient;
    private readonly SearchClient _ragSearchClient;
    private readonly SearchClient _urlSearchClient;
    private readonly ILogger<ChatService> _logger;

    public ChatService(IConfiguration configuration, ILogger<ChatService> logger)
    {
        _logger = logger;

        var apiKey = configuration["CHATBOT_API"];
        if (string.IsNullOrEmpty(apiKey))
            throw new InvalidOperationException("OpenAI API key not found.");

        var searchEndpoint = configuration["AZURE_SEARCH_ENDPOINT"];
        var searchKey = configuration["AZURE_SEARCH_KEY"];

        if (string.IsNullOrEmpty(searchEndpoint) || string.IsNullOrEmpty(searchKey))
            throw new InvalidOperationException("Azure Search config not found.");

        _chatClient = new ChatClient("gpt-4o-mini", apiKey);

        var credential = new AzureKeyCredential(searchKey);
        var endpoint = new Uri(searchEndpoint);

        _ragSearchClient = new SearchClient(endpoint, "rag-dec-1", credential);
        _urlSearchClient = new SearchClient(endpoint, "smic-doc-url", credential);
    }

    public async Task<string> GenerateResponseAsync(string userMessage)
    {
        _logger.LogInformation("========== NEW QUERY ==========");
        _logger.LogInformation("User: {Message}", userMessage);

        // ===== STEP 1: Search smic-rag for document chunks =====
        _logger.LogInformation("STEP 1: Searching rag-dec-1 index...");

        var searchOptions = new SearchOptions
        {
            Size = 5,
            QueryType = SearchQueryType.Semantic,
            SemanticSearch = new SemanticSearchOptions
            {
                SemanticConfigurationName = "rag-dec-1-semantic-configuration",
                QueryCaption = new QueryCaption(QueryCaptionType.Extractive),
                QueryAnswer = new QueryAnswer(QueryAnswerType.Extractive)
            },
            Select = { "chunk", "title", "chunk_id" }
        };

        var searchResults = await _ragSearchClient.SearchAsync<SearchDocument>(
            userMessage, searchOptions);

        var context = "";
        var titles = new List<string>();

        await foreach (var result in searchResults.Value.GetResultsAsync())
        {
            var chunk = result.Document.GetString("chunk") ?? "";
            var title = result.Document.GetString("title") ?? "Unknown";

            _logger.LogInformation("  STEP 1 result — RAG title: [{Title}]", title);

            context += $"[Document: {title}]\n{chunk}\n\n";

            if (!titles.Contains(title))
                titles.Add(title);
        }

        if (string.IsNullOrEmpty(context))
            return "No relevant documents found for your query.";

        // ===== STEP 2: Look up URL candidates from smic-doc-url =====
        _logger.LogInformation("STEP 2: Looking up URL candidates...");

        var urlCandidates = "";
        foreach (var ragTitle in titles)
        {
            _logger.LogInformation("  Searching URLs for: [{RagTitle}]", ragTitle);

            var urlOptions = new SearchOptions
            {
                Size = 50,
                Select = { "title", "url" }
            };

            var urlResults = await _urlSearchClient.SearchAsync<SearchDocument>(
                ragTitle, urlOptions);

            await foreach (var r in urlResults.Value.GetResultsAsync())
            {
                var urlTitle = r.Document.GetString("title") ?? "";
                var url = r.Document.GetString("url") ?? "";

                _logger.LogInformation("    candidate: [{UrlTitle}] → {Url}", urlTitle, url);

                urlCandidates += $"Title: {urlTitle}\nURL: {url}\n\n";
            }
        }

        _logger.LogInformation("STEP 2 done — URL candidates collected");

        // ===== STEP 3: Send EVERYTHING to OpenAI — let AI match titles to URLs =====
        _logger.LogInformation("STEP 3: Sending to OpenAI (answer + URL matching)...");

        var chatMessages = new List<ChatMessage>
        {
            new SystemChatMessage(
                "You are an AI assistant for SM Investments Corporation (SMIC). " +
                $"Today's date is {DateTime.Now:MMMM d, yyyy}. " +
                "You will receive document content and a list of available download URLs. " +
                "\n\nYour tasks:" +
                "\n1. Answer the user's question based ONLY on the document content." +
                "\n2. When asked about 'latest' or 'most recent', pick the document with the most recent date." +
                "\n3. For each document you reference, find the BEST matching URL from the URL list by comparing titles." +
                "\n4. Format your response EXACTLY like this:" +
                "\n\n[ANSWER]" +
                "\nYour answer text here." +
                "\n\n[REFERENCES]" +
                "\nDocument: exact document title from content" +
                "\nURL: the matching URL from the URL list" +
                "\n\nDocument: next document title" +
                "\nURL: the matching URL" +
                "\n\nIMPORTANT RULES:" +
                "\n- Match document titles to URLs by finding the closest title match" +
                "\n- The document titles may be PDF filenames like '2-Mar-2026-SMIC-Share-Buy-Back.pdf'" +
                "\n- The URL titles may be formatted like 'SMIC – Share Buy-back Transactions (March 2, 2026)'" +
                "\n- Match them by comparing the DATE and DOCUMENT TYPE" +
                "\n- If no matching URL is found, write URL: NOT FOUND" +
                "\n- Only include documents you actually used in your answer"),
            new UserChatMessage(
                $"DOCUMENT CONTENT:\n{context}\n\n" +
                $"AVAILABLE DOWNLOAD URLs:\n{urlCandidates}\n\n" +
                $"QUESTION: {userMessage}")
        };

        var completion = await _chatClient.CompleteChatAsync(chatMessages);
        var aiResponse = completion.Value.Content[0].Text;

        _logger.LogInformation("STEP 3 done — AI response received");
        _logger.LogInformation("AI raw response:\n{Response}", aiResponse);

        // ===== STEP 4: Parse AI response and build HTML =====
        _logger.LogInformation("STEP 4: Parsing response...");

        var htmlResponse = ParseAiResponse(aiResponse);

        _logger.LogInformation("========== DONE ==========");
        return htmlResponse;
    }

    private string ParseAiResponse(string aiResponse)
    {
        var answer = "";
        var references = new List<(string title, string url)>();

        // Split by [ANSWER] and [REFERENCES]
        var parts = aiResponse.Split("[REFERENCES]", 2, StringSplitOptions.TrimEntries);

        if (parts.Length >= 1)
        {
            answer = parts[0]
                .Replace("[ANSWER]", "")
                .Trim();
        }

        if (parts.Length >= 2)
        {
            var refSection = parts[1];
            var lines = refSection.Split('\n', StringSplitOptions.RemoveEmptyEntries);

            string currentTitle = "";
            foreach (var line in lines)
            {
                if (line.StartsWith("Document:", StringComparison.OrdinalIgnoreCase))
                {
                    currentTitle = line.Substring("Document:".Length).Trim();
                }
                else if (line.StartsWith("URL:", StringComparison.OrdinalIgnoreCase))
                {
                    var url = line.Substring("URL:".Length).Trim();
                    if (!string.IsNullOrEmpty(currentTitle))
                    {
                        var isValidUrl = url.StartsWith("http") && !url.Contains("NOT FOUND");
                        references.Add((currentTitle, isValidUrl ? url : ""));

                        _logger.LogInformation("  Parsed ref: [{Title}] → {Url}",
                            currentTitle, isValidUrl ? url : "NOT FOUND");

                        currentTitle = "";
                    }
                }
            }
        }

        // Build HTML
        var htmlAnswer = answer.Replace("\n", "<br/>");

        var sourceLinks = "";
        if (references.Count > 0)
        {
            sourceLinks = string.Join("", references.Select(s =>
            {
                var hasUrl = !string.IsNullOrEmpty(s.url);
                var linkHtml = hasUrl
                    ? $"<a href='{s.url}' target='_blank' style='color:#007bff;'>⬇️ Download PDF</a>"
                    : "⚠️ URL not found";

                return $"<div style='margin:8px 0; padding:8px; background:#f5f5f5; border-radius:4px;'>" +
                       $"📄 <strong>{s.title}</strong><br/>{linkHtml}</div>";
            }));
        }

        return $"{htmlAnswer}<hr style='margin:12px 0;'/><strong>References:</strong>{sourceLinks}";
    }
}