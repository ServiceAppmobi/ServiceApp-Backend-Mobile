using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Resources;

namespace RoyalApps.Infrastructure.Localization;

public interface ILocalizationService
{
    CultureInfo ResolveCulture(string? cultureHeader);
    string GetString(string key, CultureInfo? culture = null);
    string GetErrorCode(string key, CultureInfo? culture = null);
    ResourceManager GetResourceManager(CultureInfo? culture = null);
    ResourceManager GetErrorCodeResourceManager(CultureInfo? culture = null);
}

public class LocalizationService : ILocalizationService
{
    private readonly Assembly _assembly = typeof(LocalizationService).Assembly;
    private readonly ConcurrentDictionary<string, ResourceManager> _resourceManagers = new(StringComparer.OrdinalIgnoreCase);

    public CultureInfo ResolveCulture(string? cultureHeader)
    {
        if (string.IsNullOrWhiteSpace(cultureHeader))
        {
            return new CultureInfo("en-US");
        }

        try
        {
            var normalized = cultureHeader.Trim().Replace('_', '-');
            if (normalized.Equals("es-la", StringComparison.OrdinalIgnoreCase))
            {
                return new CultureInfo("es-ES");
            }
            return new CultureInfo(normalized);
        }
        catch (CultureNotFoundException)
        {
            return new CultureInfo("en-US");
        }
    }

    public ResourceManager GetResourceManager(CultureInfo? culture = null)
    {
        var suffix = ResolveLanguageSuffix(culture);
        var baseName = string.IsNullOrEmpty(suffix)
            ? "RoyalApps.Resources.Resource"
            : $"RoyalApps.Resources.Resource_{suffix}";
        return GetOrCreate(baseName, "RoyalApps.Resources.Resource");
    }

    public ResourceManager GetErrorCodeResourceManager(CultureInfo? culture = null)
    {
        var suffix = ResolveLanguageSuffix(culture);
        var baseName = string.IsNullOrEmpty(suffix)
            ? "RoyalApps.Resources.ErrorCodesResource"
            : $"RoyalApps.Resources.ErrorCodesResource_{suffix}";
        return GetOrCreate(baseName, "RoyalApps.Resources.ErrorCodesResource");
    }

    public string GetString(string key, CultureInfo? culture = null)
    {
        var rm = GetResourceManager(culture);
        return TryGetString(rm, key, culture)
            ?? TryGetString(GetOrCreate("RoyalApps.Resources.Resource", "RoyalApps.Resources.Resource"), key, culture)
            ?? key;
    }

    public string GetErrorCode(string key, CultureInfo? culture = null)
    {
        var rm = GetErrorCodeResourceManager(culture);
        return TryGetString(rm, key, culture)
            ?? TryGetString(GetOrCreate("RoyalApps.Resources.ErrorCodesResource", "RoyalApps.Resources.ErrorCodesResource"), key, culture)
            ?? key;
    }

    private ResourceManager GetOrCreate(string baseName, string fallbackBaseName)
    {
        return _resourceManagers.GetOrAdd(baseName, name =>
        {
            var manifestName = $"{name}.resources";
            var exists = _assembly.GetManifestResourceNames()
                .Any(r => r.Equals(manifestName, StringComparison.OrdinalIgnoreCase));
            return new ResourceManager(exists ? name : fallbackBaseName, _assembly);
        });
    }

    private static string? TryGetString(ResourceManager rm, string key, CultureInfo? culture)
    {
        try
        {
            return culture != null ? rm.GetString(key, culture) : rm.GetString(key);
        }
        catch (MissingManifestResourceException)
        {
            return null;
        }
    }

    private static string ResolveLanguageSuffix(CultureInfo? culture)
    {
        if (culture == null) return string.Empty;
        var englishName = culture.EnglishName.Split('(')[0].Trim().ToLowerInvariant();
        return englishName switch
        {
            "polish" => "polish",
            "english" => "english",
            "spanish" => "spanish",
            "french" => "french",
            "portuguese" => "portuguese",
            "russian" => "russian",
            "turkish" => "turkish",
            "chinese" => "chinese",
            "japanese" => "japanese",
            _ => string.Empty
        };
    }
}
