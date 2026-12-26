namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using ProjectBeacon.Cli.Client.AgentHarness;

public sealed class HarnessContextBudgetTests
{
    [Fact]
    public void CreateReturnsNullWithoutAPositiveWindow()
    {
        Assert.Null(HarnessContextBudget.Create(null, null));
        Assert.Null(HarnessContextBudget.Create(0, 512));
        Assert.Null(HarnessContextBudget.Create(-1, 512));
    }

    [Fact]
    public void BudgetSubtractsTheReserveAndTheSafetyMargin()
    {
        var budget = HarnessContextBudget.Create(8192, 2048);

        Assert.NotNull(budget);
        Assert.Equal(8192, budget!.ContextWindow);
        Assert.Equal(2048, budget.ReserveTokens);
        Assert.Equal(409, budget.SafetyMargin);
        Assert.Equal(8192 - 2048 - 409, budget.PromptBudget);
    }

    [Fact]
    public void MissingReserveDefaultsToAQuarterWindow()
    {
        var budget = HarnessContextBudget.Create(4096, null);

        Assert.NotNull(budget);
        Assert.Equal(1024, budget!.ReserveTokens);
        Assert.Equal(204, budget.SafetyMargin);
        Assert.Equal(4096 - 1024 - 204, budget.PromptBudget);
    }

    [Fact]
    public void RetryTargetsUseTheDocumentedRatiosAndNeverGrow()
    {
        var budget = HarnessContextBudget.Create(8192, 2048)!;

        Assert.Equal((int)(budget.PromptBudget * 0.65), budget.RetryTarget(0));
        Assert.Equal((int)(budget.PromptBudget * 0.4), budget.RetryTarget(1));
        Assert.Equal(budget.RetryTarget(1), budget.RetryTarget(2));
    }

    [Fact]
    public void TinyWindowsKeepAtLeastOnePromptToken()
    {
        var budget = HarnessContextBudget.Create(64, null);

        Assert.NotNull(budget);
        Assert.True(budget!.PromptBudget >= 1);
    }
}