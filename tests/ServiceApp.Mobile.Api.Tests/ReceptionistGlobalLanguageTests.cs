using RoyalApps.Areas.api.Receptionist;

namespace ServiceApp.Mobile.Api.Tests;

public class ReceptionistGlobalLanguageTests
{
    [Theory]
    [InlineData("BR", null, "pt-BR")]
    [InlineData("ES", null, "es-ES")]
    [InlineData("MX", null, "es-MX")]
    [InlineData("PL", null, "pl-PL")]
    [InlineData("JP", null, "ja-JP")]
    [InlineData("AE", null, "ar-AE")]
    [InlineData("CA", "fr-CA", "fr-CA")]
    [InlineData("US", "es", "es-ES")]
    public void DefaultVoiceLocale_UsesRegisteredCountryAndLanguage(string country, string? language, string expected)
    {
        Assert.Equal(expected, ReceptionistStore.DefaultVoiceLocale(country, language));
    }

    [Fact]
    public void GlobalVoiceCatalog_ContainsMajorSupportedLocales()
    {
        var voice = Assert.Single(ReceptionistStore.CuratedVoices, x => x.Id == "Aoede");
        Assert.Contains("pt-BR", voice.Languages);
        Assert.Contains("es-MX", voice.Languages);
        Assert.Contains("fr-CA", voice.Languages);
        Assert.Contains("ar-EG", voice.Languages);
        Assert.Contains("hi-IN", voice.Languages);
        Assert.Contains("ja-JP", voice.Languages);
        Assert.Contains("zh-CN", voice.Languages);
        Assert.Contains("vi-VN", voice.Languages);
    }

    [Fact]
    public void SystemInstruction_PrioritizesRegisteredLanguageAndAdaptsToCaller()
    {
        var config = ReceptionistConfigDto.CreateDefault();
        config.VoiceLanguage = "pl-PL";
        config.AcceptedLanguages = "pl,en,de";
        var instruction = GeminiLiveHelper.BuildSystemInstruction(config);

        Assert.Contains("pl-PL", instruction);
        Assert.Contains("pl, en, de", instruction);
        Assert.Contains("respond in that same language", instruction);
    }
}
