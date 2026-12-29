namespace ProjectBeacon.Infrastructure.Tests;

using Infrastructure.LlamaSwap;

public sealed class LlamaSwapConfigGeneratorTests
{
    [Fact]
    public void BuildCommand_ExistingCtxSize_IsNotDuplicated()
    {
        var spec = new LlamaSwapModelSpec("m", "llama-server --ctx-size 2048 -m m.gguf", 4096, 0, []);

        Assert.Equal("llama-server --jinja --ctx-size 2048 -m m.gguf", LlamaSwapConfigGenerator.BuildCommand(spec));
    }

    [Fact]
    public void BuildCommand_ExtraFlags_AreAppendedAndTrimmed()
    {
        var spec = new LlamaSwapModelSpec("m", "llama-server", 0, 0, [" -ngl 99 ", "", "  "]);

        Assert.Equal("llama-server --jinja -ngl 99", LlamaSwapConfigGenerator.BuildCommand(spec));
    }

    [Fact]
    public void BuildCommand_LlamaServer_AddsJinjaBeforeChatTemplate()
    {
        var spec = new LlamaSwapModelSpec("m", "llama-server -m m.gguf --chat-template chatml", 0, 0, []);

        Assert.Equal("llama-server --jinja -m m.gguf --chat-template chatml", LlamaSwapConfigGenerator.BuildCommand(spec));
    }

    [Fact]
    public void BuildCommand_ExistingJinja_IsNotDuplicated()
    {
        var spec = new LlamaSwapModelSpec("m", "llama-server --jinja -m m.gguf", 0, 0, []);

        Assert.Equal("llama-server --jinja -m m.gguf", LlamaSwapConfigGenerator.BuildCommand(spec));
    }

    [Fact]
    public void BuildCommand_ExtraJinjaFlag_IsNotDuplicated()
    {
        var spec = new LlamaSwapModelSpec("m", "llama-server -m m.gguf", 0, 0, ["--jinja"]);

        Assert.Equal("llama-server --jinja -m m.gguf", LlamaSwapConfigGenerator.BuildCommand(spec));
    }

    [Fact]
    public void BuildCommand_ExtraJinjaFlag_PrecedesChatTemplate()
    {
        var spec = new LlamaSwapModelSpec("m", "llama-server -m m.gguf --chat-template chatml", 0, 0, ["--jinja"]);

        Assert.Equal("llama-server --jinja -m m.gguf --chat-template chatml", LlamaSwapConfigGenerator.BuildCommand(spec));
    }

    [Fact]
    public void BuildCommand_ExplicitNoJinja_IsPreserved()
    {
        var spec = new LlamaSwapModelSpec("m", "llama-server --no-jinja -m m.gguf", 0, 0, []);

        Assert.Equal("llama-server --no-jinja -m m.gguf", LlamaSwapConfigGenerator.BuildCommand(spec));
        Assert.False(LlamaSwapConfigGenerator.HasJinjaEnabled(spec.LaunchCommand));
    }

    [Fact]
    public void BuildCommand_NonLlamaServerCommand_IsNotModified()
    {
        var spec = new LlamaSwapModelSpec("m", "vllm serve model", 0, 0, []);

        Assert.Equal("vllm serve model", LlamaSwapConfigGenerator.BuildCommand(spec));
    }

    [Fact]
    public void IsLlamaServerCommand_RecognizesQuotedWindowsExecutable()
    {
        Assert.True(LlamaSwapConfigGenerator.IsLlamaServerCommand("\"C:\\Program Files\\llama.cpp\\llama-server.exe\" -m qwen.gguf"));
        Assert.False(LlamaSwapConfigGenerator.IsLlamaServerCommand("custom-llama-server-wrapper"));
    }
}