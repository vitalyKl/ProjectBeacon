namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using System.Text.Json;
using System.Text.Json.Nodes;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.AgentHarness;
using ProjectBeacon.Domain.Common;

public sealed class AskUserFormTests
{
    [Fact]
    public void UserQuestionFormAcceptsBoundedStructuredFieldsAndValidatesAnswers()
    {
        var arguments = JsonNode.Parse(
            """
            {
              "question": "Which part should be implemented first?",
              "fields": [
                {
                  "key": "area",
                  "title": "Area",
                  "type": "string",
                  "description": "Choose the first implementation area.",
                  "options": [
                    { "value": "api", "label": "API" },
                    { "value": "ui", "label": "UI" }
                  ]
                },
                {
                  "key": "urgent",
                  "title": "Urgent?",
                  "type": "boolean"
                }
              ]
            }
            """)!.AsObject();

        Assert.True(NativeAgentCommandApprovalService.TryCreateUserQuestionForm(
            arguments, out var form, out var error), error);
        Assert.StartsWith("ask-user:", form.Id, StringComparison.Ordinal);
        Assert.Equal("The agent needs your input", form.Title);
        Assert.Equal("Which part should be implemented first?", form.Metadata);

        Assert.True(NativeAgentCommandApprovalService.ValidateUserAnswer(
            form, """{"area":"api","urgent":true}""", out var normalized, out error), error);
        using var normalizedDocument = JsonDocument.Parse(normalized);
        Assert.Equal("api", normalizedDocument.RootElement.GetProperty("area").GetString());
        Assert.True(normalizedDocument.RootElement.GetProperty("urgent").GetBoolean());

        Assert.False(NativeAgentCommandApprovalService.ValidateUserAnswer(
            form, """{"area":"database","urgent":true}""", out _, out _));
        Assert.False(NativeAgentCommandApprovalService.ValidateUserAnswer(
            form, """{"area":"api","urgent":"yes"}""", out _, out _));
        Assert.False(NativeAgentCommandApprovalService.ValidateUserAnswer(
            form, """{"area":"api","urgent":true,"other":"unexpected"}""", out _, out _));
        Assert.False(NativeAgentCommandApprovalService.ValidateUserAnswer(
            form, """{"area":"api","urgent":true}""".PadRight(8193, ' '), out _, out _));
    }

    [Fact]
    public void UserQuestionWithoutStructuredFieldsGetsFreeFormTextarea()
    {
        Assert.True(NativeAgentCommandApprovalService.TryCreateUserQuestionForm(
            new JsonObject { ["question"] = "What should I change?" }, out var form, out var error), error);
        using var fields = JsonDocument.Parse(form.FieldsJson);
        var field = Assert.Single(fields.RootElement.EnumerateArray());
        Assert.Equal("answer", field.GetProperty("key").GetString());
        Assert.Equal("textarea", field.GetProperty("type").GetString());
        Assert.True(NativeAgentCommandApprovalService.ValidateUserAnswer(
            form, """{"answer":"Change the API and keep the response shape stable."}""",
            out _, out error), error);
        Assert.False(NativeAgentCommandApprovalService.ValidateUserAnswer(
            form, JsonSerializer.Serialize(new { answer = new string('x', 4001) }),
            out _, out _));
    }

    [Fact]
    public void UserQuestionFormRejectsMalformedAndUnboundedSchemas()
    {
        Assert.False(NativeAgentCommandApprovalService.TryCreateUserQuestionForm(
            new JsonObject { ["question"] = "Choose", ["fields"] = JsonValue.Create("not-an-array") },
            out _, out _));
        Assert.False(NativeAgentCommandApprovalService.TryCreateUserQuestionForm(
            new JsonObject { ["question"] = "Choose", ["unexpected"] = "value" },
            out _, out _));

        var duplicate = JsonNode.Parse(
            """
            {
              "question":"Choose",
              "fields":[
                {"key":"answer","title":"First","type":"string"},
                {"key":"answer","title":"Second","type":"string"}
              ]
            }
            """)!.AsObject();
        Assert.False(NativeAgentCommandApprovalService.TryCreateUserQuestionForm(duplicate, out _, out _));

        var tooMany = new JsonArray();
        for (var index = 0; index < 9; index++)
            tooMany.Add(new JsonObject
            {
                ["key"] = "field" + index,
                ["title"] = "Field " + index,
                ["type"] = "string"
            });
        Assert.False(NativeAgentCommandApprovalService.TryCreateUserQuestionForm(
            new JsonObject { ["question"] = "Choose", ["fields"] = tooMany }, out _, out _));

        Assert.False(NativeAgentCommandApprovalService.TryCreateUserQuestionForm(
            new JsonObject { ["question"] = new string('q', 4001) }, out _, out _));
    }

    [Fact]
    public void AskUserIsAdvertisedOnlyForIsolatedInteractiveChatIncludingTaskBoundChat()
    {
        var root = Path.GetTempPath();
        var catalog = new NativeAgentToolCatalog(() => new WorkstationSettings());
        AgentHarnessAuthorization Authorization(Guid? taskId, string? role = null, bool isolated = true)
            => new(
                "https://beacon.test", "ephemeral", Guid.NewGuid(), taskId, Guid.NewGuid(),
                1, root, DateTime.UtcNow.AddMinutes(2),
                SubtaskId: role is null ? null : Guid.NewGuid(),
                PipelineRole: role,
                ProjectRoot: root,
                IsolatedWorkspace: isolated,
                IsInteractiveChat: role is null);

        foreach (var taskId in new Guid?[] { null, Guid.NewGuid() })
        {
            var controls = new AgentPromptControls(null, "medium", null)
            {
                HarnessAuthorization = Authorization(taskId)
            };
            var tools = catalog.Build("build", controls, null).Tools;
            Assert.True(NativeAgentRuntime.IsAdvertisedMcpTool(tools, "ask_user"));
        }

        var pipelineControls = new AgentPromptControls(null, "medium", null)
        {
            HarnessAuthorization = Authorization(Guid.NewGuid(), "Actor")
        };
        Assert.False(NativeAgentRuntime.IsAdvertisedMcpTool(
            catalog.Build("build", pipelineControls, null).Tools, "ask_user"));

        var nonIsolatedControls = new AgentPromptControls(null, "medium", null)
        {
            HarnessAuthorization = Authorization(null, isolated: false)
        };
        Assert.False(NativeAgentRuntime.IsAdvertisedMcpTool(
            catalog.Build("build", nonIsolatedControls, null).Tools, "ask_user"));

        var evalControls = new AgentPromptControls(null, "medium", null)
        {
            HarnessAuthorization = Authorization(Guid.NewGuid(), "Eval")
        };
        Assert.False(NativeAgentRuntime.IsAdvertisedMcpTool(
            catalog.Build("build", evalControls, null).Tools, "ask_user"));
    }
}
