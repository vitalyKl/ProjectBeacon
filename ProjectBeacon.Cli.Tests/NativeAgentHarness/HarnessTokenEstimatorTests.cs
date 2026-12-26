namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using System.Text.Json.Nodes;
using ProjectBeacon.Cli.Client.AgentHarness;

public sealed class HarnessTokenEstimatorTests
{
    [Fact]
    public void EstimatesGrowWithContent()
    {
        var estimator = new HarnessTokenEstimator();
        var small = estimator.EstimateMessages(
            new JsonArray { new JsonObject { ["role"] = "user", ["content"] = "Hello world" } },
            null);
        var big = estimator.EstimateMessages(
            new JsonArray { new JsonObject { ["role"] = "user", ["content"] = Repeat("word ", 600) } },
            null);

        Assert.True(small > 0);
        Assert.True(big > small * 4);
    }

    [Fact]
    public void ToolDeclarationsIncreaseTheEstimate()
    {
        var estimator = new HarnessTokenEstimator();
        var messages = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = "Hello" } };
        var tools = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "beacon_execute_tool_batch",
                    ["description"] = Repeat("tool ", 400),
                    ["parameters"] = new JsonObject { ["type"] = "object" }
                }
            }
        };

        Assert.True(
            estimator.EstimateMessages(messages, tools) > estimator.EstimateMessages(messages, null));
    }

    [Fact]
    public void CalibrationRaisesTheFactorWhenTheProviderReportsMoreTokens()
    {
        var estimator = new HarnessTokenEstimator();
        var messages = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = "Measure me" } };
        estimator.EstimateMessages(messages, null, out var raw);
        var before = estimator.EstimateMessages(messages, null);

        estimator.Calibrate(raw, raw * 2);
        var after = estimator.EstimateMessages(messages, null);

        Assert.True(estimator.CalibrationFactor > 1.5);
        Assert.True(after > before);
    }

    [Fact]
    public void CalibrationIgnoresNonPositiveInputs()
    {
        var estimator = new HarnessTokenEstimator();

        estimator.Calibrate(0, 100);
        estimator.Calibrate(100, 0);

        Assert.Equal(1.0, estimator.CalibrationFactor);
    }

    [Fact]
    public void FallsBackToTheByteHeuristicWhenTheEncodingCannotLoad()
    {
        var estimator = new HarnessTokenEstimator("definitely_not_an_encoding");
        var messages = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = Repeat("word ", 200) } };

        Assert.True(estimator.UsingFallbackEncoding);
        Assert.True(estimator.EstimateMessages(messages, null) > 0);
    }

    private static string Repeat(string value, int times) => string.Concat(Enumerable.Repeat(value, times));
}