using System.Collections;
using System.Globalization;
using System.Resources;

namespace SandForge.Domain;

/// <summary>Localized diagnostics shared by Core, Sandbox and presentation. Russian is the neutral fallback.</summary>
public static class DiagnosticText
{
    private static readonly ResourceManager Resources = new("SandForge.Domain.Resources.Diagnostics", typeof(DiagnosticText).Assembly);
    private static readonly AsyncLocal<string?> SelectedLanguage = new();
    public static string Language => SelectedLanguage.Value ?? "ru";

    public static IDisposable Use(string language)
    {
        string? previous = SelectedLanguage.Value;
        SelectedLanguage.Value = language == "en" ? "en" : "ru";
        return new LanguageScope(previous);
    }

    public static string Get(string key, params object?[] values) => GetFor(Language, key, values);

    public static string GetFor(string language, string key, params object?[] values)
    {
        CultureInfo culture = CultureInfo.GetCultureInfo(language == "en" ? "en-US" : "ru-RU");
        string template = Resources.GetString(key, culture)
            ?? Resources.GetString(key, CultureInfo.InvariantCulture)
            ?? throw new MissingManifestResourceException(key);
        return values.Length == 0 ? template : string.Format(culture, template, values);
    }

    public static IReadOnlySet<string> Keys(string language)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        ResourceSet? set = Resources.GetResourceSet(language == "en" ? CultureInfo.GetCultureInfo("en") : CultureInfo.InvariantCulture, true, false);
        if (set is not null)
            foreach (DictionaryEntry entry in set)
                if (entry.Key is string key) result.Add(key);
        return result;
    }

    public const string SecurityPolicyCode = "SECURITY_POLICY";
    public static InvalidOperationException SecurityError(string key)
    {
        var exception = new InvalidOperationException(Get(key));
        exception.Data["SandForgeCode"] = SecurityPolicyCode;
        return exception;
    }

    private sealed class LanguageScope(string? previous) : IDisposable
    {
        public void Dispose() => SelectedLanguage.Value = previous;
    }
}
