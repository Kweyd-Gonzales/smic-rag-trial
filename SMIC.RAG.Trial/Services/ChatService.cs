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
        // YOUR OpenAI key (from user secrets)
        var apiKey = configuration["CHATBOT_API"];
        if (string.IsNullOrEmpty(apiKey))
            throw new InvalidOperationException("OpenAI API key not found.");

        // YOUR Azure AI Search (from user secrets)
        var searchEndpoint = configuration["AZURE_SEARCH_ENDPOINT"];
        var searchKey = configuration["AZURE_SEARCH_KEY"];
        var searchIndex = configuration["AZURE_SEARCH_INDEX"];

        if (string.IsNullOrEmpty(searchEndpoint) || 
            string.IsNullOrEmpty(searchKey) || 
            string.IsNullOrEmpty(searchIndex))
            throw new InvalidOperationException("Azure Search config not found.");

        // Same LLM as before — YOUR key
        _chatClient = new ChatClient("gpt-4o-mini", apiKey);

        // NEW — Azure AI Search client
        _searchClient = new SearchClient(
            new Uri(searchEndpoint),
            searchIndex,
            new AzureKeyCredential(searchKey));
    }

    public async Task<string> GenerateResponseAsync(string userMessage)
    {
        // ===== STEP 1: Search Azure AI Search =====
        var searchOptions = new SearchOptions
        {
            Size = 3,
            QueryType = SearchQueryType.Semantic,
            SemanticSearch = new SemanticSearchOptions
            {
                SemanticConfigurationName = "default",
                QueryCaption = new QueryCaption(QueryCaptionType.Extractive),
                QueryAnswer = new QueryAnswer(QueryAnswerType.Extractive)
            },
            Select = { "chunk", "title", "chunk_id" }
        };

        var searchResults = await _searchClient.SearchAsync<SearchDocument>(
            userMessage, searchOptions);

        // ===== STEP 2: Build context from results =====
        var context = "";
        var sources = new List<string>();

        await foreach (var result in searchResults.Value.GetResultsAsync())
        {
            var chunk = result.Document.GetString("chunk") ?? "";
            var title = result.Document.GetString("title") ?? "Unknown";
            var score = result.SemanticSearch?.RerankerScore ?? 0;

            context += $"[Document: {title}]\n{chunk}\n\n";
            
            if (!sources.Contains(title))
                sources.Add(title);
        }

        if (string.IsNullOrEmpty(context))
            return "No relevant documents found for your query.";

        // ===== STEP 3: Send to OpenAI (YOUR key) =====
        var messages = new List<ChatMessage>
        {
            new SystemChatMessage(
                "You are an AI assistant for SM Investments Corporation (SMIC). " +
                "Answer questions based ONLY on the provided document context. " +
                "Always cite the source document title. " +
                "If the context doesn't contain enough information, say so."),
            new UserChatMessage(
                $"Context:\n{context}\n\nQuestion: {userMessage}")
        };

        var completion = await _chatClient.CompleteChatAsync(messages);
        var answer = completion.Value.Content[0].Text;

        // ===== STEP 4: Add sources to response =====
        var sourceList = string.Join("\n", sources.Select(s => $"📄 {s}"));
        return $"{answer}\n\n---\nSources:\n{sourceList}";
    }
}