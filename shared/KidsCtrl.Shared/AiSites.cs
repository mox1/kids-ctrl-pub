namespace KidsCtrl.Shared;

/// <summary>An AI chatbot website, or its chat part (a path or a query value), that AI-Chat replaces.</summary>
public sealed class AiSite
{
    public string Name { get; set; } = "";
    /// <summary>A domain and its subdomains. "google.*" is the domain in every country.</summary>
    public string Host { get; set; } = "";
    /// <summary>Only paths that start with this ("/ask"). Null = the whole site.</summary>
    public string? Path { get; set; }
    /// <summary>Only addresses with this query value ("udm=50"). Null = any.</summary>
    public string? Query { get; set; }
}

/// <summary>The PC's Firefox sends these websites to the family's AI-Chat. Null = off.</summary>
public sealed class AiRedirect
{
    public List<AiSite> Sites { get; set; } = new();
    /// <summary>Also every website in <see cref="AiSites.CategoryId"/>, when Cloudflare is set up.</summary>
    public bool Category { get; set; }
}

/// <summary>The sites that "Send AI chatbots to AI-Chat" covers, all or none.</summary>
public static class AiSites
{
    /// <summary>Cloudflare's "Artificial Intelligence" content category (under Technology).</summary>
    public const int CategoryId = 184;

    static AiSite S(string name, string host, string? path = null, string? query = null) => new() { Name = name, Host = host, Path = path, Query = query };

    // The most visited chatbots (Similarweb, Visual Capitalist, 2026), companion chatbots, and search engines' chat
    // modes. A search engine's own AI answer above its results stays.
    public static IReadOnlyList<AiSite> Known { get; } =
    [
        S("ChatGPT", "chatgpt.com"), S("ChatGPT", "chat.openai.com"),
        S("Gemini", "gemini.google.com"),
        S("Claude", "claude.ai"),
        S("DeepSeek", "chat.deepseek.com"),
        S("Grok", "grok.com"), S("Grok", "x.com", "/i/grok"),
        S("Copilot", "copilot.microsoft.com"), S("Copilot", "bing.com", "/chat"),
        S("Perplexity", "perplexity.ai"),
        S("Character.AI", "character.ai"),
        S("Meta AI", "meta.ai"),
        S("Poe", "poe.com"),
        S("Le Chat", "chat.mistral.ai"),
        S("Pi", "pi.ai"),
        S("Qwen Chat", "chat.qwen.ai"),
        S("Kimi", "kimi.com"),
        S("You.com", "you.com"),
        S("HuggingChat", "huggingface.co", "/chat"),
        S("Replika", "replika.com"),
        S("Talkie", "talkie-ai.com"),
        S("JanitorAI", "janitorai.com"),
        S("Google AI Mode", "google.*", "/search", "udm=50"),
        S("Bing Copilot Search", "bing.com", "/copilotsearch"),
        S("Ask Brave", "search.brave.com", "/ask"),
        S("Duck.ai", "duck.ai"), S("Duck.ai", "duckduckgo.com", "/chat"), S("Duck.ai", "duckduckgo.com", "/aichat"),
        S("Duck.ai", "duckduckgo.com", null, "ia=chat"),
        S("Kagi Assistant", "kagi.com", "/assistant"),
    ];
}
