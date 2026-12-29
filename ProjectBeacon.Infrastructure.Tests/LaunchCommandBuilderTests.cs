namespace ProjectBeacon.Infrastructure.Tests;

using Infrastructure.ModelRuntime;

public sealed class LaunchCommandBuilderTests
{
    [Fact]
    public void BuildCommand_ExistingCtxSize_IsNotDuplicated()
    {
        var spec = new ModelSpec("m", "llama-server --ctx-size 2048 -m m.gguf", 4096, 0, []);

        Assert.Equal("llama-server --jinja --ctx-size 2048 -m m.gguf", LaunchCommandBuilder.BuildCommand(spec));
    }

    [Fact]
    public void BuildCommand_ExtraFlags_AreAppendedAndTrimmed()
    {
        var spec = new ModelSpec("m", "llama-server", 0, 0, [" -ngl 99 ", "", "  "]);

        Assert.Equal("llama-server --jinja -ngl 99", LaunchCommandBuilder.BuildCommand(spec));
    }

    [Fact]
    public void BuildCommand_LlamaServer_AddsJinjaBeforeChatTemplate()
    {
        var spec = new ModelSpec("m", "llama-server -m m.gguf --chat-template chatml", 0, 0, []);

        Assert.Equal("llama-server --jinja -m m.gguf --chat-template chatml", LaunchCommandBuilder.BuildCommand(spec));
    }

    [Fact]
    public void BuildCommand_ExistingJinja_IsNotDuplicated()
    {
        var spec = new ModelSpec("m", "llama-server --jinja -m m.gguf", 0, 0, []);

        Assert.Equal("llama-server --jinja -m m.gguf", LaunchCommandBuilder.BuildCommand(spec));
    }

    [Fact]
    public void BuildCommand_ExtraJinjaFlag_IsNotDuplicated()
    {
        var spec = new ModelSpec("m", "llama-server -m m.gguf", 0, 0, ["--jinja"]);

        Assert.Equal("llama-server --jinja -m m.gguf", LaunchCommandBuilder.BuildCommand(spec));
    }

    [Fact]
    public void BuildCommand_ExtraJinjaFlag_PrecedesChatTemplate()
    {
        var spec = new ModelSpec("m", "llama-server -m m.gguf --chat-template chatml", 0, 0, ["--jinja"]);

        Assert.Equal("llama-server --jinja -m m.gguf --chat-template chatml", LaunchCommandBuilder.BuildCommand(spec));
    }

    [Fact]
    public void BuildCommand_ExplicitNoJinja_IsPreserved()
    {
        var spec = new ModelSpec("m", "llama-server --no-jinja -m m.gguf", 0, 0, []);

        Assert.Equal("llama-server --no-jinja -m m.gguf", LaunchCommandBuilder.BuildCommand(spec));
        Assert.False(LaunchCommandBuilder.HasJinjaEnabled(spec.LaunchCommand));
    }

    [Fact]
    public void BuildCommand_NonLlamaServerCommand_IsNotModified()
    {
        var spec = new ModelSpec("m", "vllm serve model", 0, 0, []);

        Assert.Equal("vllm serve model", LaunchCommandBuilder.BuildCommand(spec));
    }

    [Fact]
    public void IsLlamaServerCommand_RecognizesQuotedWindowsExecutable()
    {
        Assert.True(LaunchCommandBuilder.IsLlamaServerCommand("\"C:\\Program Files\\llama.cpp\\llama-server.exe\" -m qwen.gguf"));
        Assert.False(LaunchCommandBuilder.IsLlamaServerCommand("custom-llama-server-wrapper"));
    }
}