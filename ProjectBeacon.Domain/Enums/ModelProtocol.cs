namespace ProjectBeacon.Domain.Enums;

/// <summary>
/// Wire protocol a provider connection speaks. Chosen per connection; the runtime never
/// infers it from the provider name (TZ multi-provider §2.1, §4.1).
/// </summary>
public enum ModelProtocol
{
    OpenAiCompatible,
    AnthropicMessages
}