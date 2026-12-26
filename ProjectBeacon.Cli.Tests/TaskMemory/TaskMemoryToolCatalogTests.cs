namespace ProjectBeacon.Cli.Tests.TaskMemory;

using System.Text.Json.Nodes;
using ProjectBeacon.Cli.Client.TaskMemory;

public sealed class TaskMemoryToolCatalogTests
{
    private static readonly string[] AllToolNames =
    [
        TaskMemoryToolCatalog.PlanCreate, TaskMemoryToolCatalog.PlanRead, TaskMemoryToolCatalog.PlanAddItem,
        TaskMemoryToolCatalog.PlanUpdate, TaskMemoryToolCatalog.PlanReorder, TaskMemoryToolCatalog.PlanComplete,
        TaskMemoryToolCatalog.KnowledgeSave, TaskMemoryToolCatalog.KnowledgeUpdate, TaskMemoryToolCatalog.KnowledgeSearch,
        TaskMemoryToolCatalog.KnowledgeRead, TaskMemoryToolCatalog.KnowledgeLink, TaskMemoryToolCatalog.KnowledgeArchive,
        TaskMemoryToolCatalog.Checkpoint, TaskMemoryToolCatalog.CheckpointRead, TaskMemoryToolCatalog.CheckpointHistory,
        TaskMemoryToolCatalog.Recover
    ];

    [Fact]
    public void DefinitionsAreSixteenUniqueTools()
    {
        var definitions = TaskMemoryToolCatalog.Definitions();

        Assert.Equal(16, definitions.Count);
        Assert.Equal(16, definitions.Select(nameOf).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void IsTaskMemoryToolRecognizesEveryToolAndRejectsOthers()
    {
        foreach (var name in AllToolNames)
            Assert.True(TaskMemoryToolCatalog.IsTaskMemoryTool(name), name);

        Assert.False(TaskMemoryToolCatalog.IsTaskMemoryTool("read_file"));
        Assert.False(TaskMemoryToolCatalog.IsTaskMemoryTool(""));
        Assert.False(TaskMemoryToolCatalog.IsTaskMemoryTool(null));
    }

    [Fact]
    public void DefinitionsHaveValidFunctionSchema()
    {
        foreach (var definition in TaskMemoryToolCatalog.Definitions())
        {
            Assert.Equal("function", definition?["type"]?.GetValue<string>());
            var function = definition?["function"] as JsonObject;
            Assert.NotNull(function);
            var name = function?["name"]?.GetValue<string>();
            Assert.False(string.IsNullOrWhiteSpace(name));

            var parameters = function?["parameters"] as JsonObject;
            Assert.NotNull(parameters);
            Assert.Equal("object", parameters!["type"]?.GetValue<string>());
            Assert.IsType<JsonObject>(parameters["properties"]);
            Assert.IsType<JsonArray>(parameters["required"]);
        }
    }

    [Fact]
    public void RequiredArgumentsExistInProperties()
    {
        foreach (var definition in TaskMemoryToolCatalog.Definitions())
        {
            var function = (JsonObject?)definition?["function"]!;
            var parameters = (JsonObject?)function["parameters"]!;
            var properties = (JsonObject)parameters["properties"]!;
            var required = (JsonArray)parameters["required"]!;

            foreach (var node in required.OfType<JsonValue>())
            {
                var name = node.GetValue<string>();
                Assert.True(properties.ContainsKey(name), $"required '{name}' missing from properties");
            }
        }
    }

    private static string nameOf(JsonNode? definition) =>
        ((JsonObject?)definition?["function"]!)["name"]!.GetValue<string>();
}