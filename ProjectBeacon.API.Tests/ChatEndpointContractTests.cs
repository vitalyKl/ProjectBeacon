namespace ProjectBeacon.API.Tests;

using System.Text.Json;
using Endpoints = ProjectBeacon.API.Endpoints.ChatEndpoints;

public sealed class ChatEndpointContractTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public void CreateBody_ReadsOptionalTaskIdAndKeepsLegacyFreeChatPayload()
    {
        var taskId = Guid.NewGuid();
        var taskBound = JsonSerializer.Deserialize<Endpoints.CreateBody>(
            JsonSerializer.Serialize(new { title = "Task discussion", taskId }, WebJson), WebJson);

        Assert.NotNull(taskBound);
        Assert.Equal("Task discussion", taskBound.Title);
        Assert.Equal(taskId, taskBound.TaskId);

        var free = JsonSerializer.Deserialize<Endpoints.CreateBody>(
            """{"title":"Free project chat"}""", WebJson);

        Assert.NotNull(free);
        Assert.Equal("Free project chat", free.Title);
        Assert.Null(free.TaskId);
    }
}
