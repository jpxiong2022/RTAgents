using System.Text.Json;
using System.Text.Json.Serialization;

namespace RTAgents.Llm;

[JsonConverter(typeof(JsonStringEnumConverter<LlmProvider>))]
public enum LlmProvider
{
    Anthropic,
    AzureOpenAI,
    OpenAI,
    /// <summary>Google Gemini through its OpenAI-compatible endpoint.</summary>
    Google,
}

/// <summary>
/// A named model choice, e.g. "GPT-4o (Azure)" → AzureOpenAI deployment "gpt-4o".
/// <para><see cref="Model"/> is the model id (Anthropic/OpenAI/Google) or the <b>deployment name</b> (Azure OpenAI).</para>
/// <para><see cref="Effort"/>: Anthropic effort (low|medium|high|max; default high). For OpenAI/Azure it is sent as
/// reasoning effort and must be left null for non-reasoning models such as gpt-4o, which reject it.</para>
/// </summary>
public sealed record ModelProfile(LlmProvider Provider, string Model, string? Effort = null, int? MaxOutputTokens = null)
{
    public string Describe() => $"{Provider}:{Model}{(Effort is null ? "" : $" ({Effort})")}";
}

public sealed class AnthropicSettings
{
    public string ApiKey { get; set; } = "";
}

public sealed class AzureOpenAiSettings
{
    /// <summary>e.g. https://my-resource.openai.azure.com/</summary>
    public string Endpoint { get; set; } = "";
    public string ApiKey { get; set; } = "";
    /// <summary>Azure OpenAI REST API version; supported by the SDK: 2024-06-01, 2024-10-21. Empty = SDK default.</summary>
    public string ApiVersion { get; set; } = "2024-10-21";
    /// <summary>Use Microsoft Entra ID (DefaultAzureCredential) instead of an API key.</summary>
    public bool UseEntraId { get; set; }
}

public sealed class OpenAiSettings
{
    public string ApiKey { get; set; } = "";
    /// <summary>Optional base URL for OpenAI-compatible gateways. Empty = api.openai.com.</summary>
    public string Endpoint { get; set; } = "";
}

public sealed class GoogleSettings
{
    public string ApiKey { get; set; } = "";
    public string Endpoint { get; set; } = "https://generativelanguage.googleapis.com/v1beta/openai/";
}

public sealed class ProviderSettings
{
    public AnthropicSettings Anthropic { get; set; } = new();
    public AzureOpenAiSettings AzureOpenAI { get; set; } = new();
    public OpenAiSettings OpenAI { get; set; } = new();
    public GoogleSettings Google { get; set; } = new();
}

/// <summary>
/// LLM provider credentials, named model profiles, and which model each agent uses.
/// Loaded from <c>ai-settings.json</c> (git-ignored; see <c>ai-settings.example.json</c>).
/// Empty keys/endpoints fall back to environment variables:
/// ANTHROPIC_API_KEY, AZURE_OPENAI_ENDPOINT, AZURE_OPENAI_API_KEY, OPENAI_API_KEY, GEMINI_API_KEY.
/// </summary>
public sealed class LlmSettings
{
    public const string DefaultFileName = "ai-settings.json";

    public ProviderSettings Providers { get; set; } = new();

    /// <summary>Display name → model profile (the equivalent of a deployment map).</summary>
    public Dictionary<string, ModelProfile> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Claude Opus 5.5"] = new(LlmProvider.Anthropic, "claude-opus-5-5", "high"),
    };

    /// <summary>Profile used by every agent not listed in <see cref="AgentModels"/>.</summary>
    public string DefaultModel { get; set; } = "Claude Opus 5.5";

    /// <summary>Agent name (Intake, Protocol, StructurePrep, BeamGeometry, Optimization, Critic, Report) → profile name.</summary>
    public Dictionary<string, string> AgentModels { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static LlmSettings Parse(string json)
    {
        var s = JsonSerializer.Deserialize<LlmSettings>(json, JsonOptions) ?? new LlmSettings();
        // Re-wrap dictionaries so lookups stay case-insensitive after deserialization.
        s.Models = new(s.Models, StringComparer.OrdinalIgnoreCase);
        s.AgentModels = new(s.AgentModels, StringComparer.OrdinalIgnoreCase);
        return s;
    }

    /// <summary>
    /// Loads settings from <paramref name="path"/> if given, else ./ai-settings.json, else next to the executable.
    /// Returns defaults (Claude via environment credentials) when no file exists. Never writes a file.
    /// </summary>
    public static LlmSettings Load(string? path = null)
    {
        var candidates = path is not null
            ? [path]
            : new[] { Path.Combine(Directory.GetCurrentDirectory(), DefaultFileName), Path.Combine(AppContext.BaseDirectory, DefaultFileName) };
        foreach (var p in candidates)
            if (File.Exists(p)) return Parse(File.ReadAllText(p));
        if (path is not null) throw new FileNotFoundException($"Settings file not found: {path}");
        return new LlmSettings();
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>Model profile for an agent, honoring per-agent overrides.</summary>
    public ModelProfile ResolveForAgent(string agentName)
    {
        var name = AgentModels.TryGetValue(agentName, out var n) ? n : DefaultModel;
        return GetProfile(name, $"agent '{agentName}'");
    }

    public ModelProfile GetProfile(string name, string? usedBy = null) =>
        Models.TryGetValue(name, out var p)
            ? p
            : throw new InvalidOperationException(
                $"Model profile '{name}'{(usedBy is null ? "" : $" (used by {usedBy})")} is not defined. Known: {string.Join(", ", Models.Keys)}");

    /// <summary>Fails early (before any API call) on unknown profiles or missing credentials for providers in use.</summary>
    public IReadOnlyList<string> Validate(IEnumerable<string> agentNames)
    {
        var errors = new List<string>();
        var used = new HashSet<LlmProvider>();
        foreach (var agent in agentNames)
        {
            try { used.Add(ResolveForAgent(agent).Provider); }
            catch (InvalidOperationException ex) { errors.Add(ex.Message); }
        }
        foreach (var p in used)
        {
            switch (p)
            {
                case LlmProvider.AzureOpenAI:
                    if (string.IsNullOrWhiteSpace(Credentials.AzureEndpoint(this))) errors.Add("AzureOpenAI: endpoint not set (settings or AZURE_OPENAI_ENDPOINT).");
                    if (!Providers.AzureOpenAI.UseEntraId && string.IsNullOrWhiteSpace(Credentials.AzureKey(this)))
                        errors.Add("AzureOpenAI: API key not set (settings or AZURE_OPENAI_API_KEY), and useEntraId is false.");
                    break;
                case LlmProvider.OpenAI:
                    if (string.IsNullOrWhiteSpace(Credentials.OpenAiKey(this))) errors.Add("OpenAI: API key not set (settings or OPENAI_API_KEY).");
                    break;
                case LlmProvider.Google:
                    if (string.IsNullOrWhiteSpace(Credentials.GoogleKey(this))) errors.Add("Google: API key not set (settings or GEMINI_API_KEY).");
                    break;
                case LlmProvider.Anthropic:
                    // The SDK also accepts a bearer token from ANTHROPIC_AUTH_TOKEN.
                    if (string.IsNullOrWhiteSpace(Credentials.AnthropicKey(this))
                        && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN")))
                        errors.Add("Anthropic: API key not set (settings providers.anthropic.apiKey, ANTHROPIC_API_KEY or ANTHROPIC_AUTH_TOKEN).");
                    break;
            }
        }
        return errors;
    }
}

/// <summary>Settings value first, environment variable second.</summary>
public static class Credentials
{
    private static string Pick(string configured, string envVar) =>
        !string.IsNullOrWhiteSpace(configured) ? configured : Environment.GetEnvironmentVariable(envVar) ?? "";

    public static string AnthropicKey(LlmSettings s) => Pick(s.Providers.Anthropic.ApiKey, "ANTHROPIC_API_KEY");
    public static string AzureEndpoint(LlmSettings s) => Pick(s.Providers.AzureOpenAI.Endpoint, "AZURE_OPENAI_ENDPOINT");
    public static string AzureKey(LlmSettings s) => Pick(s.Providers.AzureOpenAI.ApiKey, "AZURE_OPENAI_API_KEY");
    public static string OpenAiKey(LlmSettings s) => Pick(s.Providers.OpenAI.ApiKey, "OPENAI_API_KEY");
    public static string GoogleKey(LlmSettings s) => Pick(s.Providers.Google.ApiKey, "GEMINI_API_KEY");
}
