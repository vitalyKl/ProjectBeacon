using ProjectBeacon.Domain.Entities.Evals;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class ContextCostReportRuntimeTests : BUnitRenderBase
{
    [Fact]
    public void ContextCostReport_ShowsRuntimeForEachEvalVariant()
    {
        var project = DbContext.Projects.Single();
        var tasks = DbContext.Tasks.ToList();
        var evalRuns = new List<EvalRun>();

        foreach (var task in tasks)
        {
            evalRuns.Add(CreateRun(project.Id, task.Id, "maf-pair", EvalCondition.WithBrief, "maf"));
            evalRuns.Add(CreateRun(project.Id, task.Id, "maf-pair", EvalCondition.WithoutBrief, "maf"));
            evalRuns.Add(CreateRun(project.Id, task.Id, "native-pair", EvalCondition.WithBrief, "native"));
            evalRuns.Add(CreateRun(project.Id, task.Id, "native-pair", EvalCondition.WithoutBrief, "native"));
        }

        DbContext.EvalRuns.AddRange(evalRuns);
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Reports.ContextCostReport>(parameters =>
            parameters.Add(component => component.ProjectId, project.Id));

        Assert.Contains("MAF ·", cut.Markup);
        Assert.Contains("Native ·", cut.Markup);
    }

    private static EvalRun CreateRun(
        Guid projectId,
        Guid taskId,
        string pairId,
        EvalCondition condition,
        string runtime)
    {
        var run = EvalRun.Create(projectId, taskId, pairId, condition);
        run.Pin("test-model", 0.2, "high", "workspace-read", 300, "test-revision", "dotnet test", runtime);
        run.Complete(100, 50, 2, 0, $"{runtime}:session/test");
        return run;
    }
}
