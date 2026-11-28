using RTAgents.Llm;

namespace RTAgents.Server.Jobs;

/// <summary>Loads the server's LLM settings; a missing or broken file means "LLM not configured", not a server error.</summary>
public static class LlmConfig
{
    public static (LlmSettings? Settings, string? Error) Load(string? path, IEnumerable<string> agentNames)
    {
        try
        {
            if (path is not null && !File.Exists(path))
                return (null, $"LLM settings file not found ({path}). Copy ai-settings.example.json there and add a provider key, or set RTAgents:LlmSettingsPath.");
            var settings = LlmSettings.Load(path);
            var errors = settings.Validate(agentNames);
            return errors.Count > 0 ? (null, string.Join("; ", errors)) : (settings, null);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return (null, $"LLM settings could not be read: {ex.Message}");
        }
    }
}
