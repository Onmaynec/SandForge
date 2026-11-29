using System.Text.Json;
using SandForge.Domain;

namespace SandForge.Cli;

internal sealed record UiConfiguration(string Language, bool Animations)
{
    public static UiConfiguration Load(string baseDirectory)
    {
        string? environmentLanguage = Environment.GetEnvironmentVariable("SANDFORGE_LANGUAGE");
        foreach (string candidate in CandidatePaths(baseDirectory))
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(candidate));
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("schemaVersion", out JsonElement schema) ||
                    schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out int version) || version is not (1 or 2))
                    throw new InvalidDataException(DiagnosticText.GetFor(environmentLanguage == "en" ? "en" : "ru", "Migration_ConfigVersion"));
                if (!document.RootElement.TryGetProperty("ui", out JsonElement ui) || ui.ValueKind != JsonValueKind.Object) break;
                string language = environmentLanguage
                    ?? (ui.TryGetProperty("language", out JsonElement languageElement) ? languageElement.GetString() : null)
                    ?? "ru";
                bool animations = ui.TryGetProperty("animations", out JsonElement animationsElement)
                    && animationsElement.ValueKind is JsonValueKind.True;
                return new UiConfiguration(NormalizeLanguage(language), animations);
            }
            catch (JsonException e)
            {
                throw new InvalidDataException(DiagnosticText.GetFor(environmentLanguage == "en" ? "en" : "ru", "Migration_ConfigVersion"), e);
            }
        }
        return new UiConfiguration(NormalizeLanguage(environmentLanguage ?? "ru"), false);
    }

    private static IEnumerable<string> CandidatePaths(string baseDirectory)
    {
        yield return Path.Combine(baseDirectory, "sandforge.json");
        yield return Path.Combine(Directory.GetCurrentDirectory(), "sandforge.json");
        yield return Path.GetFullPath(Path.Combine(baseDirectory, "..", "..", "..", "..", "..", "sandforge.json"));
    }

    private static string NormalizeLanguage(string language) => language.Trim().ToLowerInvariant() switch
    {
        "en" => "en",
        "auto" => "auto",
        _ => "ru"
    };
}
