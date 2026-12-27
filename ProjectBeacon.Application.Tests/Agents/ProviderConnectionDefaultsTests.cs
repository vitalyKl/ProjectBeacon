namespace ProjectBeacon.Application.Tests;

using Application.Agents;

public sealed class ProviderConnectionDefaultsTests
{
    [Theory]
    [InlineData("xai", "https://api.x.ai/v1")]
    [InlineData("openai", "https://api.openai.com/v1")]
    [InlineData("anthropic", "https://api.anthropic.com/v1")]
    public void DefaultBaseUrl_KnownProviders(string providerId, string expected) =>
        Assert.Equal(expected, ProviderConnectionDefaults.DefaultBaseUrl(providerId));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("my-server")]
    [InlineData("ollama")]
    public void DefaultBaseUrl_UnknownOrNullProvider(string? providerId) =>
        Assert.Null(ProviderConnectionDefaults.DefaultBaseUrl(providerId));

    [Fact]
    public void DefaultBaseUrl_IsCaseInsensitiveAndTrimmed()
    {
        Assert.Equal("https://api.openai.com/v1", ProviderConnectionDefaults.DefaultBaseUrl(" OpenAI "));
    }

    [Theory]
    [InlineData("xai", true)]
    [InlineData("openai", true)]
    [InlineData("anthropic", true)]
    [InlineData("my-server", false)]
    [InlineData(null, false)]
    public void RequiresCredential_OnlyForPresetProviders(string? providerId, bool expected) =>
        Assert.Equal(expected, ProviderConnectionDefaults.RequiresCredential(providerId));

    [Fact]
    public void ResolveBaseUrl_ExplicitWinsAndTrims() =>
        Assert.Equal("https://proxy.local/v1", ProviderConnectionDefaults.ResolveBaseUrl("xai", " https://proxy.local/v1 "));

    [Fact]
    public void ResolveBaseUrl_FallsBackToDefaultWhenBlank()
    {
        Assert.Equal("https://api.x.ai/v1", ProviderConnectionDefaults.ResolveBaseUrl("xai", "  "));
        Assert.Equal("https://api.x.ai/v1", ProviderConnectionDefaults.ResolveBaseUrl("xai", null));
        Assert.Null(ProviderConnectionDefaults.ResolveBaseUrl("custom", "  "));
    }

    [Theory]
    [InlineData("https://api.openai.com/v1", true)]
    [InlineData("http://localhost:8080/v1", true)]
    [InlineData("http://127.0.0.1:11434", true)]
    [InlineData("https://provider.invalid", true)]
    public void IsValidBaseUrl_AcceptsAbsoluteHttpUrls(string baseUrl, bool expected) =>
        Assert.Equal(expected, ProviderConnectionDefaults.IsValidBaseUrl(baseUrl));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-url")]
    [InlineData("ftp://files.example.com")]
    [InlineData("/models")]
    public void IsValidBaseUrl_RejectsNonAbsoluteOrNonHttp(string? baseUrl) =>
        Assert.False(ProviderConnectionDefaults.IsValidBaseUrl(baseUrl));

    [Fact]
    public void IsValidBaseUrl_RejectsOverlong() =>
        Assert.False(ProviderConnectionDefaults.IsValidBaseUrl("https://x.example/" + new string('a', ProviderConnectionDefaults.MaxBaseUrlLength)));

    [Theory]
    [InlineData("xai", true)]
    [InlineData("openai", true)]
    [InlineData("my-server", true)]
    [InlineData("provider_with.dots", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("two words", false)]
    [InlineData("slash/inside", false)]
    [InlineData("ctrl\u0001char", false)]
    public void IsValidProviderToken_Rules(string providerId, bool expected) =>
        Assert.Equal(expected, ProviderConnectionDefaults.IsValidProviderToken(providerId));

    [Fact]
    public void IsValidProviderToken_RejectsOverlong() =>
        Assert.False(ProviderConnectionDefaults.IsValidProviderToken(new string('a', ProviderConnectionDefaults.MaxProviderIdLength + 1)));

    [Theory]
    [InlineData("grok-3", true)]
    [InlineData("gpt-4o", true)]
    [InlineData("claude-sonnet-4-5", true)]
    [InlineData("vendor/model.path", true)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    [InlineData("/leading", false)]
    [InlineData("trailing/", false)]
    [InlineData("double//slash", false)]
    [InlineData("ctrl\u0001char", false)]
    public void IsValidModelId_Rules(string modelId, bool expected) =>
        Assert.Equal(expected, ProviderConnectionDefaults.IsValidModelId(modelId));

    [Fact]
    public void IsValidModelId_RejectsOverlong() =>
        Assert.False(ProviderConnectionDefaults.IsValidModelId(new string('a', ProviderConnectionDefaults.MaxModelIdLength + 1)));

    [Theory]
    [InlineData("xai/grok-3", "xai", "grok-3")]
    [InlineData("openai/gpt-4o", "openai", "gpt-4o")]
    [InlineData("anthropic/claude-sonnet-4-5", "anthropic", "claude-sonnet-4-5")]
    [InlineData(" OpenAI / GPT-4o ", "openai", "GPT-4o")]
    [InlineData("vendor/model/path", "vendor", "model/path")]
    public void TrySplitProviderModel_SplitsOnFirstSlash(string input, string expectedProvider, string expectedModel)
    {
        Assert.True(ProviderConnectionDefaults.TrySplitProviderModel(input, out var providerId, out var modelId));
        Assert.Equal(expectedProvider, providerId);
        Assert.Equal(expectedModel, modelId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no-slash")]
    [InlineData("/model")]
    [InlineData("provider/")]
    [InlineData("provider/  ")]
    [InlineData("/ provider")]
    [InlineData("a//b")]
    [InlineData("prov der/model")]
    public void TrySplitProviderModel_RejectsInvalid(string? input) =>
        Assert.False(ProviderConnectionDefaults.TrySplitProviderModel(input, out _, out _));
}