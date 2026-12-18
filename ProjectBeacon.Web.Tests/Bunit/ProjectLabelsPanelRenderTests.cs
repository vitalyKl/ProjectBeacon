using Bunit;
using ProjectBeacon.Domain.Entities.Projects;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class ProjectLabelsPanelRenderTests : BUnitRenderBase
{
    [Fact]
    public void ProjectMember_CanReadLabelsButCannotSeeTaxonomyMutationControls()
    {
        var project = DbContext.Projects.Single();
        DbContext.Labels.Add(Label.Create("Public taxonomy", "#52525b", project.Id, "src"));
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Projects.ProjectLabelsPanel>(parameters => parameters
            .Add(component => component.ProjectId, project.Id)
            .Add(component => component.Actor, ProjectBeacon.Application.Authorization.ActorContext.Anonymous)
            .Add(component => component.CanManage, false));

        Assert.Contains("Public taxonomy", cut.Markup);
        Assert.Empty(cut.FindAll("[data-testid='label-save']"));
        Assert.Empty(cut.FindAll("[data-testid='label-edit']"));
        Assert.Empty(cut.FindAll("[data-testid='label-delete']"));
    }

    [Fact]
    public void ProjectOwner_CanSeeTaxonomyMutationControls()
    {
        var project = DbContext.Projects.Single();
        DbContext.Labels.Add(Label.Create("Editable taxonomy", "#52525b", project.Id, "src"));
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Projects.ProjectLabelsPanel>(parameters => parameters
            .Add(component => component.ProjectId, project.Id)
            .Add(component => component.Actor, ProjectBeacon.Application.Authorization.ActorContext.Anonymous)
            .Add(component => component.CanManage, true));

        Assert.Contains("Editable taxonomy", cut.Markup);
        Assert.Single(cut.FindAll("[data-testid='label-save']"));
        Assert.NotEmpty(cut.FindAll("[data-testid='label-edit']"));
        Assert.NotEmpty(cut.FindAll("[data-testid='label-delete']"));
    }

    [Fact]
    public void ProjectOwner_EmptyLabelName_ShowsErrorAndCreatesNoLabel()
    {
        var project = DbContext.Projects.Single();
        var labelsBefore = DbContext.Labels.Count();

        var cut = Bunit.Render<Features.Projects.ProjectLabelsPanel>(parameters => parameters
            .Add(component => component.ProjectId, project.Id)
            .Add(component => component.Actor, ProjectBeacon.Application.Authorization.ActorContext.Anonymous)
            .Add(component => component.CanManage, true));

        cut.FindAll("[data-testid='label-save']").Single().Click();

        cut.WaitForAssertion(() => Assert.Contains("Enter a label name.", cut.Markup));
        Assert.Equal(labelsBefore, DbContext.Labels.Count());
    }
}
