using Azure;
using Azure.Search.Documents;
using Azure.Search.Documents.Models;
using OpenAI.Chat;
using System.ClientModel;

namespace SMIC.RAG.Trial.Services;

public class ChatService
{
    private readonly ChatClient _chatClient;
    private readonly SearchClient _searchClient;

    public ChatService(IConfiguration configuration)
    {
        var apiKey = configuration["CHATBOT_API"];
        if (string.IsNullOrEmpty(apiKey))
            throw new InvalidOperationException("OpenAI API key not found.");

        var searchEndpoint = configuration["AZURE_SEARCH_ENDPOINT"];
        var searchKey = configuration["AZURE_SEARCH_KEY"];
        var searchIndex = configuration["AZURE_SEARCH_INDEX"];

        if (string.IsNullOrEmpty(searchEndpoint) ||
            string.IsNullOrEmpty(searchKey) ||
            string.IsNullOrEmpty(searchIndex))
            throw new InvalidOperationException("Azure Search config not found.");

        _chatClient = new ChatClient("gpt-4o-mini", apiKey);

        _searchClient = new SearchClient(
            new Uri(searchEndpoint),
            searchIndex,
            new AzureKeyCredential(searchKey));
    }

    public async Task<string> GenerateResponseAsync(string userMessage)
    {
        var searchOptions = new SearchOptions
        {
            Size = 3,
            QueryType = SearchQueryType.Semantic,
            SemanticSearch = new SemanticSearchOptions
            {
                SemanticConfigurationName = "smic-ai-rag-semantic-configuration",
                QueryCaption = new QueryCaption(QueryCaptionType.Extractive),
                QueryAnswer = new QueryAnswer(QueryAnswerType.Extractive)
            },
            Select = { "chunk", "title", "chunk_id" }
        };

        var searchResults = await _searchClient.SearchAsync<SearchDocument>(
            userMessage, searchOptions);

        var context = "";
        var sources = new List<(string title, string url)>();

        await foreach (var result in searchResults.Value.GetResultsAsync())
        {
            var chunk = result.Document.GetString("chunk") ?? "";
            var title = result.Document.GetString("title") ?? "Unknown";

            var slug = title
                .Replace(".pdf", "")
                .Replace(" ", "-")
                .ToLower();
            var publicationUrl = $"https://www.sminvestments.com/publication/{slug}/";

            context += $"[Document: {title}]\n{chunk}\n\n";

            if (!sources.Any(s => s.title == title))
                sources.Add((title, publicationUrl));
        }

        if (string.IsNullOrEmpty(context))
            return "No relevant documents found for your query.";

        var messages = new List<ChatMessage>
        {
            new SystemChatMessage(
                "You are an AI assistant for SM Investments Corporation (SMIC). " +
                "Answer questions based ONLY on the provided document context. " +
                "Summarize the key information clearly. " +
                "Do NOT include download links — the system will add them automatically. " +
                "If the context doesn't contain enough information, say so."),
            new UserChatMessage(
                $"Context:\n{context}\n\nQuestion: {userMessage}")
        };

        var completion = await _chatClient.CompleteChatAsync(messages);
        var answer = completion.Value.Content[0].Text;

        var sourceLinks = string.Join("", sources.Select(s =>
            $"<div style='margin:8px 0; padding:8px; background:#f5f5f5; border-radius:4px;'>" +
            $"📄 <strong>{s.title}</strong><br/>" +
            $"<a href='{s.url}' target='_blank' style='color:#007bff;'>⬇️ Download PDF</a>" +
            $"</div>"));

        var htmlAnswer = answer.Replace("\n", "<br/>");

        return $"{htmlAnswer}<hr style='margin:12px 0;'/><strong>References:</strong>{sourceLinks}";
    }
}