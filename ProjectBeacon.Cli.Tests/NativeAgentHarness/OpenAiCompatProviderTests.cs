namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ProjectBeacon.Cli.Client.AgentHarness;

public sealed class OpenAiCompatProviderTests
{
    [Fact]
    public async Task StreamsReasoningTextToolFragmentsUsageAndFinish()
    {
        const string stream = """
            data: {"choices":[{"delta":{"reasoning_content":"checking"},"finish_reason":null}]}

            data: {"choices":[{"delta":{"content":"Done."},"finish_reason":null}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_a","function":{"name":"read_file","arguments":"{\"path\":\"src/"}}]},"finish_reason":null}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"a.cs\"}"}}]},"finish_reason":"tool_calls"}]}

            data: {"choices":[],"usage":{"prompt_tokens":41,"completion_tokens":9}}

            data: [DONE]

            """;
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(stream, Encoding.UTF8, "text/event-stream")
        });
        using var http = new HttpClient(handler);
        var provider = new OpenAiCompatProvider(http, "http://127.0.0.1:8080/v1/", "test-secret");
        var request = new ChatProviderRequest(
            "test-model",
            new JsonArray { new JsonObject { ["role"] = "user", ["content"] = "test" } },
            new JsonArray { new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "read_file" } } },
            ReasoningEffort: "medium");

        var events = new List<ChatProviderEvent>();
        await foreach (var item in provider.StreamAsync(request, CancellationToken.None))
            events.Add(item);

        Assert.Contains(events, e => e.Kind == ChatProviderEventKind.ReasoningDelta && e.Text == "checking");
        Assert.Contains(events, e => e.Kind == ChatProviderEventKind.TextDelta && e.Text == "Done.");
        Assert.Equal(2, events.Count(e => e.Kind == ChatProviderEventKind.ToolCallDelta));
        Assert.Equal("read_file", events.First(e => e.Kind == ChatProviderEventKind.ToolCallDelta && e.ToolName is not null).ToolName);
        Assert.Equal("{\"path\":\"src/", events.First(e => e.Kind == ChatProviderEventKind.ToolCallDelta).ToolArguments);
        Assert.Equal("a.cs\"}", events.Last(e => e.Kind == ChatProviderEventKind.ToolCallDelta).ToolArguments);
        Assert.Contains(events, e => e.Kind == ChatProviderEventKind.Usage && e.PromptTokens == 41 && e.CompletionTokens == 9);
        Assert.Equal("tool_calls", events.First(e => e.Kind == ChatProviderEventKind.Finished).FinishReason);

        Assert.Equal("Bearer test-secret", handler.LastAuthorization);
        var body = JsonNode.Parse(handler.LastBody!);
        Assert.Equal("test-model", body!["model"]!.GetValue<string>());
        Assert.True(body["stream"]!.GetValue<bool>());
        Assert.Equal("medium", body["reasoning_effort"]!.GetValue<string>());
    }


    [Fact]
    public async Task OmitsUnspecifiedReasoningEffortAndForwardsXhighUnchanged()
    {
        const string stream = """
            data: {"choices":[{"delta":{},"finish_reason":"stop"}]}

            data: [DONE]

            """;
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(stream, Encoding.UTF8, "text/event-stream")
        });
        using var http = new HttpClient(handler);
        var provider = new OpenAiCompatProvider(http, "http://127.0.0.1:8080/v1", null);
        var messages = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = "test" } };

        await foreach (var _ in provider.StreamAsync(
            new ChatProviderRequest("model", messages.DeepClone().AsArray(), new JsonArray()),
            CancellationToken.None))
        {
        }

        var defaultBody = JsonNode.Parse(handler.LastBody!);
        Assert.False(defaultBody!.AsObject().ContainsKey("reasoning_effort"));

        await foreach (var _ in provider.StreamAsync(
            new ChatProviderRequest("model", messages.DeepClone().AsArray(), new JsonArray(), ReasoningEffort: "xhigh"),
            CancellationToken.None))
        {
        }

        var explicitBody = JsonNode.Parse(handler.LastBody!);
        Assert.Equal("xhigh", explicitBody!["reasoning_effort"]!.GetValue<string>());
    }

    [Fact]
    public async Task PreservesMultipleToolIndexesAndUnicodeArgumentFragments()
    {
        const string stream = """
            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call-a","function":{"name":"read_file","arguments":"{\"path\":\"src/"}} ,{"index":1,"id":"call-b","function":{"name":"read_file","arguments":"{\"path\":\"данные/"}}]},"finish_reason":null}]}

            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"alpha.cs\"}"}} ,{"index":1,"function":{"arguments":"файл.cs\"}"}}]},"finish_reason":"tool_calls"}]}

            data: [DONE]

            """;
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(stream, Encoding.UTF8, "text/event-stream")
        }));
        var provider = new OpenAiCompatProvider(http, "http://127.0.0.1:8080/v1", null);
        var events = new List<ChatProviderEvent>();
        await foreach (var item in provider.StreamAsync(new ChatProviderRequest("model", new JsonArray(), new JsonArray()), CancellationToken.None))
            events.Add(item);

        var calls = events.Where(item => item.Kind == ChatProviderEventKind.ToolCallDelta).ToArray();
        Assert.Contains(calls, item => item.ToolIndex == 0 && item.ToolCallId == "call-a");
        Assert.Contains(calls, item => item.ToolIndex == 1 && item.ToolCallId == "call-b");
        Assert.Equal("{\"path\":\"src/alpha.cs\"}", string.Concat(calls.Where(item => item.ToolIndex == 0).Select(item => item.ToolArguments)));
        Assert.Equal("{\"path\":\"данные/файл.cs\"}", string.Concat(calls.Where(item => item.ToolIndex == 1).Select(item => item.ToolArguments)));
    }

    [Fact]
    public async Task PreservesLengthFinishReasonForNativeRuntimeContinuation()
    {
        const string stream = """
            data: {"choices":[{"delta":{"content":"partial"},"finish_reason":"length"}]}

            data: [DONE]

            """;
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(stream, Encoding.UTF8, "text/event-stream")
        }));
        var provider = new OpenAiCompatProvider(http, "http://127.0.0.1:8080/v1", null);
        var events = new List<ChatProviderEvent>();
        await foreach (var item in provider.StreamAsync(
            new ChatProviderRequest("model", new JsonArray(), new JsonArray()),
            CancellationToken.None))
            events.Add(item);

        Assert.Contains(events, item =>
            item.Kind == ChatProviderEventKind.Finished && item.FinishReason == "length");
    }

    [Fact]
    public async Task RejectsStreamThatEndsAfterToolCallFinishWithoutDoneSentinel()
    {
        const string stream = """
            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call-1","function":{"name":"read_file","arguments":"{\"path\":\"README.md\"}"}}]},"finish_reason":null}]}

            data: {"choices":[{"delta":{},"finish_reason":"tool_calls"}]}

            """;
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(stream, Encoding.UTF8, "text/event-stream")
        }));
        var provider = new OpenAiCompatProvider(http, "http://127.0.0.1:8080/v1", null);
        var request = new ChatProviderRequest("test-model", new JsonArray(), new JsonArray());

        var exception = await Assert.ThrowsAsync<ChatProviderException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(request, CancellationToken.None)) { }
        });

        Assert.True(exception.Retryable);
        Assert.Contains("before [DONE]", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsNonHttpUrlBeforeSending()
    {
        using var http = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("request should not run")));
        Assert.Throws<ArgumentException>(() => new OpenAiCompatProvider(http, "file:///tmp/model", null));
    }

    [Fact]
    public async Task DoesNotIncludeProviderResponseBodyInHttpError()
    {
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("sensitive gateway response")
        }));
        var provider = new OpenAiCompatProvider(http, "https://example.test/v1", "private-key");
        var request = new ChatProviderRequest("model", new JsonArray(), new JsonArray());

        var ex = await Assert.ThrowsAsync<ChatProviderException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(request, CancellationToken.None)) { }
        });
        Assert.True(ex.Retryable);
        Assert.DoesNotContain("sensitive gateway response", ex.Message);
        Assert.DoesNotContain("private-key", ex.Message);
    }

    [Fact]
    public async Task RecognizesContextLengthErrorInsideSseStream()
    {
        const string privateDetail = "context_length_exceeded for private prompt fragment";
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "data: " + JsonSerializer.Serialize(new { error = new { message = privateDetail, code = "context_length_exceeded" } }) + "\n\n",
                Encoding.UTF8,
                "text/event-stream")
        }));
        var provider = new OpenAiCompatProvider(http, "https://example.test/v1", "private-key");
        var request = new ChatProviderRequest("model", new JsonArray(), new JsonArray());

        var ex = await Assert.ThrowsAsync<ChatProviderException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(request, CancellationToken.None)) { }
        });

        Assert.Contains("context_length_exceeded", ex.Message);
        Assert.DoesNotContain("private prompt fragment", ex.Message);
        Assert.DoesNotContain(privateDetail, ex.Message);
    }

    [Fact]
    public async Task RecognizesRemoteContextLengthErrorWithoutExposingProviderBody()
    {
        const string privateDetail = "context_length_exceeded: maximum context length exceeded for private prompt fragment";
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                error = new { message = privateDetail, type = "invalid_request_error", code = "context_length_exceeded" }
            }))
        }));
        var provider = new OpenAiCompatProvider(http, "https://example.test/v1", "private-key");
        var request = new ChatProviderRequest("model", new JsonArray(), new JsonArray());

        var ex = await Assert.ThrowsAsync<ChatProviderException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(request, CancellationToken.None)) { }
        });

        Assert.Contains("context_length_exceeded", ex.Message);
        Assert.DoesNotContain("private prompt fragment", ex.Message);
        Assert.DoesNotContain(privateDetail, ex.Message);
        Assert.DoesNotContain("private-key", ex.Message);
    }

    [Fact]
    public async Task IncludesShortLoopbackResponseBodyInHttpError()
    {
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("tool call arguments failed schema validation")
        }));
        var provider = new OpenAiCompatProvider(http, "http://127.0.0.1:8080/v1", null);
        var request = new ChatProviderRequest("model", new JsonArray(), new JsonArray());

        var ex = await Assert.ThrowsAsync<ChatProviderException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(request, CancellationToken.None)) { }
        });

        Assert.Contains("HTTP 500", ex.Message);
        Assert.Contains("tool call arguments failed schema validation", ex.Message);
    }

    [Fact]
    public async Task AttachesOverflowNumbersFromARemoteRejectionWithoutExposingTheBody()
    {
        const string privateDetail = "private prompt fragment";
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                error = new
                {
                    message = $"This model's maximum context length is 4096 tokens. However, your messages resulted in 5000 tokens ({privateDetail}).",
                    code = "context_length_exceeded"
                }
            }))
        }));
        var provider = new OpenAiCompatProvider(http, "https://example.test/v1", "private-key");

        var ex = await Assert.ThrowsAsync<ChatProviderException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(
                new ChatProviderRequest("model", new JsonArray(), new JsonArray()),
                CancellationToken.None)) { }
        });

        Assert.Equal(4096, ex.ReportedContextWindow);
        Assert.Equal(5000, ex.ReportedPromptTokens);
        Assert.DoesNotContain(privateDetail, ex.Message);
    }

    [Fact]
    public async Task AttachesLlamaCppOverflowNumbersFromTheLoopbackBody()
    {
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                """{"error":{"type":"exceed_context_size_error","message":"input is too long","n_ctx":8192,"n_prompt_tokens":9216}}""")
        }));
        var provider = new OpenAiCompatProvider(http, "http://127.0.0.1:8080/v1", null);

        var ex = await Assert.ThrowsAsync<ChatProviderException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(
                new ChatProviderRequest("model", new JsonArray(), new JsonArray()),
                CancellationToken.None)) { }
        });

        Assert.Equal(8192, ex.ReportedContextWindow);
        Assert.Equal(9216, ex.ReportedPromptTokens);
    }

    [Fact]
    public void OverflowNumberParsingStaysNullWithoutNumbers()
    {
        ChatProviderException.TryReadOverflowNumbers("context length exceeded", out var window, out var prompt);
        Assert.Null(window);
        Assert.Null(prompt);

        ChatProviderException.TryReadOverflowNumbers(null, out window, out prompt);
        Assert.Null(window);
        Assert.Null(prompt);
    }

    [Fact]
    public async Task CapabilityProfileGatesOptionalRequestParameters()
    {
        const string stream = """
            data: {"choices":[{"delta":{"content":"ok"},"finish_reason":"stop"}]}

            data: [DONE]

            """;
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(stream, Encoding.UTF8, "text/event-stream")
        });
        using var http = new HttpClient(handler);
        var provider = new OpenAiCompatProvider(http, "http://127.0.0.1:8080/v1", null,
            new ChatProviderCapabilities(
                UsageReporting: false,
                ToolCalling: false,
                ReasoningEffort: false,
                MaxTokensParameter: "max_completion_tokens"));
        var messages = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = "test" } };
        var tools = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = "read_file" }
            }
        };

        await foreach (var _ in provider.StreamAsync(
            new ChatProviderRequest("model", messages.DeepClone().AsArray(), tools,
                ReasoningEffort: "medium", MaxTokens: 123),
            CancellationToken.None))
        {
        }

        var body = JsonNode.Parse(handler.LastBody!)!.AsObject();
        Assert.True(body["stream"]!.GetValue<bool>());
        Assert.False(body.ContainsKey("stream_options"));
        Assert.False(body.ContainsKey("reasoning_effort"));
        Assert.False(body.ContainsKey("tools"));
        Assert.False(body.ContainsKey("tool_choice"));
        Assert.False(body.ContainsKey("max_tokens"));
        Assert.Equal(123, body["max_completion_tokens"]!.GetValue<int>());
    }

    [Fact]
    public async Task StreamingUnsupportedProfileThrowsBeforeSending()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("request should not run"));
        using var http = new HttpClient(handler);
        var provider = new OpenAiCompatProvider(http, "http://127.0.0.1:8080/v1", null,
            new ChatProviderCapabilities(Streaming: false));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(
                new ChatProviderRequest("model", new JsonArray(), new JsonArray()),
                CancellationToken.None)) { }
        });
        Assert.Null(handler.LastBody);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.RequestTimeout, true)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    public async Task HttpErrorStatusesMapToRetryableAndKeepSanitizedErrorType(
        HttpStatusCode status, bool retryable)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(
                """{"error":{"type":"rate_limit_error","message":"private prompt fragment"}}""")
        };
        response.Headers.TryAddWithoutValidation("Retry-After", "30");
        using var http = new HttpClient(new StubHandler(_ => response));
        var provider = new OpenAiCompatProvider(http, "https://example.test/v1", "private-key");

        var ex = await Assert.ThrowsAsync<ChatProviderException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(
                new ChatProviderRequest("model", new JsonArray(), new JsonArray()),
                CancellationToken.None)) { }
        });

        Assert.Equal(retryable, ex.Retryable);
        Assert.Equal((int)status, (int)ex.StatusCode!);
        Assert.Equal("rate_limit_error", ex.ProviderErrorType);
        Assert.Equal(30, ex.RetryAfterSeconds);
        Assert.DoesNotContain("private prompt fragment", ex.Message);
        Assert.DoesNotContain("private-key", ex.Message);
    }

    [Fact]
    public async Task IncompleteUsageChunksDoNotEmitNoiseEvents()
    {
        const string stream = """
            data: {"choices":[{"delta":{}}],"usage":{}}

            data: {"choices":[{"delta":{"content":"ok"},"finish_reason":"stop"}],"usage":{"prompt_tokens":7,"completion_tokens":3}}

            data: [DONE]

            """;
        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(stream, Encoding.UTF8, "text/event-stream")
        }));
        var provider = new OpenAiCompatProvider(http, "http://127.0.0.1:8080/v1", null);
        var events = new List<ChatProviderEvent>();
        await foreach (var item in provider.StreamAsync(
            new ChatProviderRequest("model", new JsonArray(), new JsonArray()),
            CancellationToken.None))
            events.Add(item);

        var usage = Assert.Single(events, item => item.Kind == ChatProviderEventKind.Usage);
        Assert.Equal(7, usage.PromptTokens);
        Assert.Equal(3, usage.CompletionTokens);
    }

    [Fact]
    public async Task OptionalApiKeySendsNoAuthorizationHeader()
    {
        const string stream = """
            data: {"choices":[{"delta":{"content":"ok"},"finish_reason":"stop"}]}

            data: [DONE]

            """;
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(stream, Encoding.UTF8, "text/event-stream")
        });
        using var http = new HttpClient(handler);
        var provider = new OpenAiCompatProvider(http, "http://127.0.0.1:8080/v1", "   ");

        await foreach (var _ in provider.StreamAsync(
            new ChatProviderRequest("model", new JsonArray(), new JsonArray()),
            CancellationToken.None))
        {
        }

        Assert.Null(handler.LastAuthorization);
    }

    [Fact]
    public async Task CanceledTokenStopsBeforeSending()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var http = new HttpClient(handler);
        var provider = new OpenAiCompatProvider(http, "http://127.0.0.1:8080/v1", null);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(
                new ChatProviderRequest("model", new JsonArray(), new JsonArray()),
                cts.Token)) { }
        });
        Assert.Null(handler.LastBody);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public string? LastAuthorization { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastAuthorization = request.Headers.Authorization?.ToString();
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request);
        }
    }
}
