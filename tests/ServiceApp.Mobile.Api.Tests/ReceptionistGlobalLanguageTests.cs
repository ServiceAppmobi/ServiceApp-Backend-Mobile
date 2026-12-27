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
    [InlineData("US", "es", "es-US")]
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

    [Theory]
    [InlineData("accepted", "accepted")]
    [InlineData("queued", "queued")]
    [InlineData("sending", "sending")]
    [InlineData("sent", "sent")]
    [InlineData("delivered", "delivered")]
    [InlineData("undelivered", "undelivered")]
    [InlineData("failed", "failed")]
    [InlineData("read", "read")]
    [InlineData("DELIVERED", "delivered")]
    public void NormalizeTwilioMessageStatus_AcceptsKnownDeliveryStates(string input, string expected)
    {
        Assert.Equal(expected, ReceptionistStore.NormalizeTwilioMessageStatus(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("completed")]
    public void NormalizeTwilioMessageStatus_RejectsUnknownStates(string input)
    {
        Assert.Null(ReceptionistStore.NormalizeTwilioMessageStatus(input));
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

    [Fact]
    public void DefaultConfig_DisablesWhatsAppUntilExplicitConsent()
    {
        var config = ReceptionistConfigDto.CreateDefault();

        Assert.False(config.WhatsappConsentGiven);
        Assert.Null(config.WhatsappConsentAtUtc);
        Assert.False(config.WhatsappSummaries);
    }

    [Fact]
    public void DefaultTwilioNumber_UsesConfiguredSharedNumber()
    {
        const string key = "Integrations__Twilio__FromPhoneNumber";
        var previous = Environment.GetEnvironmentVariable(key);
        try
        {
            Environment.SetEnvironmentVariable(key, "+5511999999999");
            Assert.Equal("+5511999999999", ReceptionistStore.DefaultTwilioNumber());
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, previous);
        }
    }

    [Fact]
    public void DefaultTwilioNumber_UsesTheExistingSharedAiAgentNumberWhenNoOverrideIsSet()
    {
        var keys = new[] { "Integrations__Twilio__FromPhoneNumber", "TWILIO_PHONE_NUMBER" };
        var previous = keys.ToDictionary(k => k, k => Environment.GetEnvironmentVariable(k));
        try
        {
            foreach (var key in keys) Environment.SetEnvironmentVariable(key, null);
            Assert.Equal("+16729061431", ReceptionistStore.DefaultTwilioNumber());
        }
        finally
        {
            foreach (var pair in previous) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        }
    }
}
