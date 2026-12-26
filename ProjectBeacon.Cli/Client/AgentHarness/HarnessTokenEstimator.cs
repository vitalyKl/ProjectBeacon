namespace ProjectBeacon.Cli.Client.AgentHarness;

using System.Text;
using System.Text.Json.Nodes;
using SharpToken;

/// <summary>
/// Token counting for the wire-level context guard. SharpToken counts real BPE tokens when its
/// embedded tokenizer data loads; every failure path falls back to the historical UTF-8 byte
/// heuristic so the guard degrades to the old behavior instead of throwing. The provider's own
/// prompt_tokens calibrate a bounded correction factor because a local GGUF tokenizer never
/// matches the embedded one exactly.
/// </summary>
internal sealed class HarnessTokenEstimator
{
    private const string DefaultEncodingName = "cl100k_base";
    private const double MinCalibrationFactor = 0.75;
    private const double MaxCalibrationFactor = 2.0;
    private const double CalibrationSmoothing = 0.3;

    private readonly GptEncoding? _encoding;
    private readonly object _calibrationSync = new();
    private double _calibrationFactor = 1.0;
    private int _calibrationSamples;

    public HarnessTokenEstimator(string? encodingName = null)
    {
        var name = string.IsNullOrWhiteSpace(encodingName) ? DefaultEncodingName : encodingName.Trim();
        try
        {
            _encoding = GptEncoding.GetEncoding(name);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _encoding = null;
        }
    }

    public bool UsingFallbackEncoding => _encoding is null;

    public double CalibrationFactor
    {
        get { lock (_calibrationSync) return _calibrationFactor; }
    }

    /// <summary>Calibrated estimate of one full request payload (messages plus tool declarations).</summary>
    public int EstimateMessages(JsonArray messages, JsonArray? tools) => EstimateMessages(messages, tools, out _);

    /// <summary>
    /// Calibrated estimate of one full request payload. Also reports the raw (uncalibrated) count
    /// so the caller can fold the provider's own prompt_tokens back in via <see cref="Calibrate"/>.
    /// </summary>
    public int EstimateMessages(JsonArray messages, JsonArray? tools, out int rawEstimate) =>
        EstimateMessages(messages.OfType<JsonObject>().ToList(), tools, out rawEstimate);

    /// <summary>Calibrated estimate over a detached message list (the compactor mutates such lists).</summary>
    public int EstimateMessages(IReadOnlyList<JsonObject> messages, JsonArray? tools) =>
        EstimateMessages(messages, tools, out _);

    public int EstimateMessages(IReadOnlyList<JsonObject> messages, JsonArray? tools, out int rawEstimate)
    {
        var raw = HarnessContextLimits.ContextRequestTemplateOverheadTokens;
        foreach (var message in messages)
            raw += HarnessContextLimits.ContextRequestMessageOverheadTokens + RawCount(message.ToJsonString());

        if (tools is { Count: > 0 })
            raw += RawCount(tools.ToJsonString());

        rawEstimate = raw;
        return ApplyCalibration(raw);
    }

    /// <summary>
    /// Folds one provider-reported prompt token count into the correction factor. The estimate
    /// must be the raw (uncalibrated) count of the request that was actually sent.
    /// </summary>
    public void Calibrate(int rawEstimate, int reportedPromptTokens)
    {
        if (rawEstimate <= 0 || reportedPromptTokens <= 0)
            return;

        var observed = Math.Clamp((double)reportedPromptTokens / rawEstimate, MinCalibrationFactor, MaxCalibrationFactor);
        lock (_calibrationSync)
        {
            _calibrationFactor = _calibrationSamples == 0
                ? observed
                : Math.Clamp(_calibrationFactor * (1 - CalibrationSmoothing) + observed * CalibrationSmoothing,
                    MinCalibrationFactor, MaxCalibrationFactor);
            _calibrationSamples++;
        }
    }

    private int ApplyCalibration(int raw)
    {
        if (raw <= 0)
            return 0;
        lock (_calibrationSync)
            return (int)Math.Ceiling(raw * _calibrationFactor);
    }

    private int RawCount(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;
        if (_encoding is not null)
        {
            try
            {
                return _encoding.CountTokens(text);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Fall through to the byte heuristic: a tokenizer failure must not break a turn.
            }
        }

        return Math.Max(1, Encoding.UTF8.GetByteCount(text) / 4);
    }
}