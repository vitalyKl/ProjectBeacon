using ProjectBeacon.Application.Tasks;
using ProjectBeacon.Application.Authorization;

namespace ProjectBeacon.Web.Features.Tasks;
/// <summary>
/// Which pipeline dialog is open: create, report, fail, approve, reopen, close, or force-close.
/// </summary>
public enum PipelineDialogMode
{
    CreateSubtask,
    ReportResult,
    FailSubtask,
    ReviewApprove,
    ReviewReopen,
    ConfirmClose,
    ForceClose
}
/// <summary>
/// Inputs for that dialog: mode, task, optional subtask, and the trusted actor resolved by the page.
/// </summary>
public record PipelineDialogParams(
    PipelineDialogMode Mode,
    Guid TaskId,
    ActorContext Actor,
    SubtaskDto? Subtask = null,
    IReadOnlyList<SubtaskDto>? Subtasks = null);
