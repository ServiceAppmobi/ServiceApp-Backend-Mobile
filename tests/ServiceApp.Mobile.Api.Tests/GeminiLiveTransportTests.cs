using System.Net.WebSockets;
using RoyalApps.Areas.api.Receptionist;

namespace ServiceApp.Mobile.Api.Tests;

public sealed class GeminiLiveTransportTests
{
    [Fact]
    public async Task ProductionSocketFactory_RejectsMissingApiKeyBeforeOpeningNetworkConnection()
    {
        var factory = new GeminiLiveSocketFactory();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            factory.ConnectAsync(" ", CancellationToken.None));
    }

    [Fact]
    public void LiveSetupPayload_DeclaresReceptionistToolsAndAudioTranscription()
    {
        var config = ReceptionistConfigDto.CreateDefault();

        var payload = GeminiLiveHelper.BuildLiveSetupPayload(config, includeTools: true);
        var setup = payload["setup"];

        Assert.NotNull(setup);
        Assert.Equal("models/" + GeminiLiveHelper.LiveModel, (string?)setup!["model"]);
        Assert.NotNull(setup["inputAudioTranscription"]);
        Assert.NotNull(setup["outputAudioTranscription"]);

        var declarations = setup["tools"]![0]!["functionDeclarations"]!;
        Assert.Contains(declarations, item => (string?)item!["name"] == "create_booking");
        Assert.Contains(declarations, item => (string?)item!["name"] == "request_callback");
        Assert.Contains(declarations, item => (string?)item!["name"] == "transfer_to_owner");
    }

    [Theory]
    [InlineData("pt-BR", "Olá, obrigado por ligar. Como posso ajudar?")]
    [InlineData("es-ES", "Hola, gracias por llamar. ¿En qué puedo ayudarle?")]
    [InlineData("fr-FR", "Bonjour, merci de votre appel. Comment puis-je vous aider ?")]
    [InlineData("en-US", "Hello, thank you for calling. How can I help you?")]
    public void StandardGreeting_UsesRequestedSupportedLanguage(string language, string expected)
    {
        Assert.Equal(expected, GeminiLiveHelper.StandardGreeting(language));
    }
}
