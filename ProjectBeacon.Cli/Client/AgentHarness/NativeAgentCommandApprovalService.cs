namespace ProjectBeacon.Cli.Client.AgentHarness;

using System.Text.Json;
using System.Text.Json.Nodes;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client.ModelSwapping;

/// <summary>
/// Owns user-interaction flows required by command execution: collecting command-prefix approvals
/// and pausing/resuming the owning model-task lease for individual command consent.
/// </summary>
internal sealed class NativeAgentCommandApprovalService(Action<string>? log)
{
    private readonly Action<string>? _log = log;

    internal static bool TryReadCommandPrefixSuggestions(JsonObject arguments, out string[] suggestions)
    {
        suggestions = [];
        if (arguments["additionalPrefixes"] is null)
            return true;
        if (arguments["additionalPrefixes"] is not JsonArray array
            || array.Count > 20
            || array.Any(item => item is not JsonValue value || value.GetValueKind() != JsonValueKind.String))
            return false;
        suggestions = array.Select(item => item!.GetValue<string>()).ToArray();
        return true;
    }

    public async Task<McpToolResult> RequestCommandSuggestionsAsync(
        NativeAgentSessionState session,
        string projectRoot,
        string workingDirectory,
        IReadOnlyList<(string Prefix, string Source)> suggestions,
        IModelTaskLease taskLease,
        CancellationToken ct,
        Action<bool>? userWaitStateChanged = null)
    {
        await session.CommandPermissionGate.WaitAsync(ct);
        try
        {
            var formId = "command-suggestions:" + Guid.NewGuid().ToString("N");
            var allSuggestions = suggestions.ToArray();
            var safeSuggestions = allSuggestions.Take(50).ToArray();
            var truncated = allSuggestions.Length > safeSuggestions.Length;
            var options = new JsonArray();
            var defaults = new JsonArray();
            foreach (var suggestion in safeSuggestions)
            {
                options.Add(new JsonObject
                {
                    ["value"] = suggestion.Prefix,
                    ["label"] = suggestion.Prefix + " — " + suggestion.Source
                });
                defaults.Add(JsonValue.Create(suggestion.Prefix));
            }

            var fields = new JsonArray
            {
                new JsonObject
                {
                    ["key"] = "prefixes",
                    ["title"] = "Command prefixes to approve",
                    ["description"] = "These are argv prefixes, not shell commands. They were read from project manifests, CI workflow run steps, or proposed by the agent. Uncheck anything you do not want this project to run. Selected entries are stored locally for this project only.",
                    ["type"] = "multiselect",
                    ["options"] = options,
                    ["default"] = defaults
                }
            };
            var form = new AgentRuntimeForm(
                formId,
                "Review project command suggestions",
                "No command has been executed. Review the exact prefixes and submit your selection to approve them.",
                fields.ToJsonString());
            var pending = new NativePendingFormState(form,
                new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
            if (!session.PendingForms.TryAdd(formId, pending))
                return new McpToolResult(true, "Could not register the command suggestion form.");

            try
            {
                var answerJson = await WaitForUserAsync(taskLease, pending, ct, userWaitStateChanged);
                if (!TryReadApprovedCommandPrefixes(answerJson, out var selected))
                    return new McpToolResult(true, "The command suggestion answer was malformed; no prefixes were approved.");

                var allowed = safeSuggestions.Select(item => item.Prefix).ToHashSet(StringComparer.OrdinalIgnoreCase);
                selected = selected.Where(allowed.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var approved = 0;
                foreach (var prefix in selected)
                {
                    if (CommandExecutionPolicy.ApprovePrefix(
                        projectRoot,
                        prefix,
                        CommandExecutionPolicy.GetManifestFingerprint(workingDirectory),
                        out var error))
                        approved++;
                    else
                        _log?.Invoke("could not persist command prefix approval: " + (error ?? "unknown error"));
                }

                var selectedAll = !truncated
                    && safeSuggestions.Length > 0
                    && selected.Length == safeSuggestions.Length
                    && safeSuggestions.All(item => selected.Contains(item.Prefix, StringComparer.OrdinalIgnoreCase));
                var manifestSourcesMatch = string.Equals(
                    CommandExecutionPolicy.GetManifestFingerprint(projectRoot),
                    CommandExecutionPolicy.GetManifestFingerprint(workingDirectory),
                    StringComparison.Ordinal);
                var fingerprintTrusted = selectedAll
                    && manifestSourcesMatch
                    && CommandExecutionPolicy.TrustCurrentManifestFingerprint(projectRoot);

                return new McpToolResult(false, JsonSerializer.Serialize(new
                {
                    approvedCount = approved,
                    selectedPrefixes = selected,
                    manifestFingerprintTrusted = fingerprintTrusted,
                    truncated,
                    note = selected.Length == 0
                        ? "No command prefixes were approved."
                        : truncated
                            ? "Only the first 50 suggestions were displayed. Selected prefixes were approved locally, but the manifest fingerprint remains untrusted until the full list is reviewed."
                            : fingerprintTrusted
                                ? "All listed prefixes were approved. The current manifest and workflow fingerprint is now trusted for future turns."
                                : "Selected prefixes were approved locally. Other manifest-derived prefixes will still require confirmation."
                }));
            }
            finally
            {
                session.PendingForms.TryRemove(formId, out _);
                userWaitStateChanged?.Invoke(false);
            }
        }
        finally
        {
            session.CommandPermissionGate.Release();
        }
    }

    private static bool TryReadApprovedCommandPrefixes(string? answerJson, out string[] prefixes)
    {
        prefixes = [];
        if (string.IsNullOrWhiteSpace(answerJson))
            return false;
        try
        {
            using var document = JsonDocument.Parse(answerJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("prefixes", out var array)
                || array.ValueKind != JsonValueKind.Array
                || array.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
                return false;
            prefixes = array.EnumerateArray()
                .Select(item => item.GetString() ?? string.Empty)
                .Where(value => value.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }


    internal static bool TryCreateUserQuestionForm(
        JsonObject arguments,
        out AgentRuntimeForm form,
        out string error)
    {
        form = new AgentRuntimeForm("", "", "", "[]");
        error = "The question payload is invalid.";
        if (arguments.Any(pair => pair.Key is not ("question" or "fields"))
            || !TryReadBoundedString(arguments, "question", 4000, out var question)
            || string.IsNullOrWhiteSpace(question))
            return false;

        var fields = new JsonArray();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (arguments.ContainsKey("fields") && arguments["fields"] is not JsonArray)
        {
            error = "ask_user fields must be an array.";
            return false;
        }
        if (arguments["fields"] is JsonArray sourceFields)
        {
            if (sourceFields.Count > 8)
            {
                error = "ask_user supports at most 8 fields.";
                return false;
            }

            foreach (var source in sourceFields)
            {
                if (source is not JsonObject field
                    || field.Any(pair => pair.Key is not ("key" or "title" or "description" or "placeholder" or "type" or "options"))
                    || !TryReadBoundedString(field, "key", 32, out var key)
                    || !System.Text.RegularExpressions.Regex.IsMatch(key, @"^[A-Za-z][A-Za-z0-9_]{0,31}$")
                    || !keys.Add(key)
                    || !TryReadBoundedString(field, "title", 120, out var title)
                    || !TryReadBoundedString(field, "type", 20, out var type)
                    || type is not ("string" or "textarea" or "number" or "integer" or "boolean" or "multiselect"))
                {
                    error = "Each ask_user field needs a unique key, title, and supported type.";
                    return false;
                }

                var clean = new JsonObject
                {
                    ["key"] = key,
                    ["title"] = title,
                    ["type"] = type
                };
                if (field.ContainsKey("description"))
                {
                    if (!TryReadBoundedString(field, "description", 500, out var description))
                    {
                        error = "Field descriptions must be non-empty strings up to 500 characters.";
                        return false;
                    }
                    clean["description"] = description;
                }
                if (field.ContainsKey("placeholder"))
                {
                    if (!TryReadBoundedString(field, "placeholder", 200, out var placeholder))
                    {
                        error = "Field placeholders must be non-empty strings up to 200 characters.";
                        return false;
                    }
                    clean["placeholder"] = placeholder;
                }

                if (field.ContainsKey("options") && field["options"] is not JsonArray)
                {
                    error = "Field options must be an array.";
                    return false;
                }
                if (field["options"] is JsonArray options)
                {
                    if (type is not ("string" or "multiselect") || options.Count is < 1 or > 20)
                    {
                        error = "Options are supported only for string and multiselect fields, with 1 to 20 choices.";
                        return false;
                    }
                    var cleanOptions = new JsonArray();
                    var values = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var option in options)
                    {
                        if (option is not JsonObject optionObject
                            || optionObject.Any(pair => pair.Key is not ("value" or "label"))
                            || !TryReadBoundedString(optionObject, "value", 100, out var value)
                            || !TryReadBoundedString(optionObject, "label", 120, out var label)
                            || !values.Add(value))
                        {
                            error = "Each option needs a unique value and a label.";
                            return false;
                        }
                        cleanOptions.Add(new JsonObject { ["value"] = value, ["label"] = label });
                    }
                    clean["options"] = cleanOptions;
                }
                else if (type == "multiselect")
                {
                    error = "Multiselect fields require at least one option.";
                    return false;
                }
                fields.Add(clean);
            }
        }

        if (fields.Count == 0)
        {
            // The chat form renderer needs an input control. A question without
            // structured fields therefore receives one free-form textarea by default.
            fields.Add(new JsonObject
            {
                ["key"] = "answer",
                ["title"] = "Your answer",
                ["type"] = "textarea",
                ["placeholder"] = "Write your answer..."
            });
        }

        form = new AgentRuntimeForm(
            "ask-user:" + Guid.NewGuid().ToString("N"),
            "The agent needs your input",
            question,
            fields.ToJsonString());
        error = string.Empty;
        return true;
    }

    private static bool TryReadBoundedString(JsonObject source, string key, int maxLength, out string value)
    {
        value = string.Empty;
        if (source[key] is not JsonValue json || json.GetValueKind() != JsonValueKind.String)
            return false;
        value = json.GetValue<string>()?.Trim() ?? string.Empty;
        return value.Length > 0 && value.Length <= maxLength;
    }

    internal static bool ValidateUserAnswer(AgentRuntimeForm form, string? answerJson, out string normalizedAnswer, out string error)
    {
        normalizedAnswer = "{}";
        error = "The answer must be a JSON object matching the requested fields.";
        if (string.IsNullOrWhiteSpace(answerJson) || answerJson.Length > 8192)
            return false;
        try
        {
            if (JsonNode.Parse(form.FieldsJson) is not JsonArray fields
                || JsonNode.Parse(answerJson) is not JsonObject answer
                || answer.Count == 0)
                return false;
            var schema = fields.OfType<JsonObject>()
                .Where(field => field["key"] is JsonValue)
                .ToDictionary(field => field["key"]!.GetValue<string>(), StringComparer.Ordinal);
            foreach (var pair in answer)
            {
                if (!schema.TryGetValue(pair.Key, out var field) || pair.Value is null)
                    return false;
                var type = field["type"]?.GetValue<string>();
                var options = field["options"] as JsonArray;
                var allowed = options?.OfType<JsonObject>()
                    .Select(option => option["value"]?.GetValue<string>())
                    .Where(value => value is not null)
                    .Cast<string>()
                    .ToHashSet(StringComparer.Ordinal) ?? [];
                switch (type)
                {
                    case "string":
                        if (pair.Value is not JsonValue stringValue
                            || stringValue.GetValueKind() != JsonValueKind.String
                            || (stringValue.GetValue<string>()?.Length ?? 0) > 2000
                            || (allowed.Count > 0 && !allowed.Contains(stringValue.GetValue<string>())))
                            return false;
                        break;
                    case "textarea":
                        if (pair.Value is not JsonValue textAreaValue
                            || textAreaValue.GetValueKind() != JsonValueKind.String
                            || (textAreaValue.GetValue<string>()?.Length ?? 0) > 4000)
                            return false;
                        break;
                    case "number":
                        if (pair.Value is not JsonValue numberValue
                            || numberValue.GetValueKind() != JsonValueKind.Number
                            || !numberValue.TryGetValue<double>(out var number)
                            || !double.IsFinite(number))
                            return false;
                        break;
                    case "integer":
                        if (pair.Value is not JsonValue integerValue
                            || integerValue.GetValueKind() != JsonValueKind.Number
                            || !integerValue.TryGetValue<double>(out var integerNumber)
                            || !double.IsFinite(integerNumber)
                            || Math.Truncate(integerNumber) != integerNumber)
                            return false;
                        break;
                    case "boolean":
                        if (pair.Value is not JsonValue booleanValue
                            || booleanValue.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                            return false;
                        break;
                    case "multiselect":
                        if (pair.Value is not JsonArray selected || selected.Count > 20
                            || selected.Any(item => item is not JsonValue selectedValue
                                || selectedValue.GetValueKind() != JsonValueKind.String
                                || !allowed.Contains(selectedValue.GetValue<string>()))
                            || selected.Select(item => item!.GetValue<string>()).Distinct(StringComparer.Ordinal).Count() != selected.Count)
                            return false;
                        break;
                    default:
                        return false;
                }
            }
            normalizedAnswer = answer.ToJsonString();
            error = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    public async Task<McpToolResult> RequestUserAnswerAsync(
        NativeAgentSessionState session,
        JsonObject arguments,
        IModelTaskLease taskLease,
        CancellationToken ct,
        Action<bool>? userWaitStateChanged = null)
    {
        if (!TryCreateUserQuestionForm(arguments, out var form, out var validationError))
            return new McpToolResult(true, "Tool error: " + validationError);

        await session.CommandPermissionGate.WaitAsync(ct);
        try
        {
            var pending = new NativePendingFormState(
                form,
                new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
            if (!session.PendingForms.TryAdd(form.Id, pending))
                return new McpToolResult(true, "Tool error: could not register the question form.");
            try
            {
                var answerJson = await WaitForUserAsync(taskLease, pending, ct, userWaitStateChanged);
                if (!ValidateUserAnswer(form, answerJson, out var normalizedAnswer, out validationError))
                    return new McpToolResult(true, "Tool error: " + validationError);
                return new McpToolResult(false, normalizedAnswer);
            }
            finally
            {
                session.PendingForms.TryRemove(form.Id, out _);
                userWaitStateChanged?.Invoke(false);
            }
        }
        finally
        {
            session.CommandPermissionGate.Release();
        }
    }


    public async Task<(bool Allowed, string? Error)> RequestCommandPermissionAsync(
        NativeAgentSessionState session,
        string workingDirectory,
        string approvalProjectRoot,
        IReadOnlyList<string> argv,
        IModelTaskLease taskLease,
        CancellationToken ct,
        Action<bool>? userWaitStateChanged = null)
    {
        await session.CommandPermissionGate.WaitAsync(ct);
        try
        {
            var formId = "command-permission:" + Guid.NewGuid().ToString("N");
            var prefix = CommandExecutionPolicy.CreateApprovalPrefix(argv);
            var form = CreateCommandPermissionForm(formId, workingDirectory, argv, prefix);
            var pending = new NativePendingFormState(form,
                new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
            if (!session.PendingForms.TryAdd(formId, pending))
                throw new InvalidOperationException("Could not register the command permission request.");
            try
            {
                var answerJson = await WaitForUserAsync(taskLease, pending, ct, userWaitStateChanged);
                switch (ParseCommandPermissionDecision(answerJson))
                {
                    case "once":
                        return (true, null);
                    case "always":
                        if (CommandExecutionPolicy.ApprovePrefix(
                            approvalProjectRoot,
                            prefix,
                            CommandExecutionPolicy.GetManifestFingerprint(workingDirectory),
                            out var error))
                            return (true, null);
                        var message = "Could not save the project command approval: " + (error ?? "unknown error");
                        _log?.Invoke("could not persist project command approval: " + (error ?? "unknown error"));
                        return (false, message);
                    default:
                        return (false, null);
                }
            }
            finally
            {
                session.PendingForms.TryRemove(formId, out _);
                userWaitStateChanged?.Invoke(false);
            }
        }
        finally
        {
            session.CommandPermissionGate.Release();
        }
    }

    private static async Task<string> WaitForUserAsync(
        IModelTaskLease taskLease,
        NativePendingFormState pending,
        CancellationToken ct,
        Action<bool>? userWaitStateChanged)
    {
        userWaitStateChanged?.Invoke(true);
        return await taskLease.WaitForUserAsync(
            pending.Completion.Task, ct, pending.RegisterResumeCallback);
    }

    internal static AgentRuntimeForm CreateCommandPermissionForm(
        string formId,
        string workingDirectory,
        IReadOnlyList<string> argv,
        string prefix)
    {
        var directory = string.IsNullOrWhiteSpace(workingDirectory)
            ? "(unknown)"
            : Path.GetFullPath(workingDirectory);
        var commandDetails = JsonSerializer.Serialize(argv);
        var description =
            $"Command (argv):{Environment.NewLine}{commandDetails}{Environment.NewLine}{Environment.NewLine}" +
            $"Approval prefix saved for this project: {prefix}{Environment.NewLine}{Environment.NewLine}" +
            $"Working directory: {directory}{Environment.NewLine}{Environment.NewLine}" +
            "The process runs without shell interpretation, with a temporary HOME and without Beacon tokens or provider keys. " +
            "It can still execute repository scripts and may access the network or write outside the worktree; a worktree is not an OS security boundary.";
        var fields = new JsonArray
        {
            new JsonObject
            {
                ["key"] = "decision",
                ["title"] = "Permission",
                ["description"] = description,
                ["type"] = "string",
                ["options"] = new JsonArray
                {
                    new JsonObject { ["value"] = "once", ["label"] = "Allow this command once" },
                    new JsonObject { ["value"] = "always", ["label"] = "Always allow this prefix for this project" },
                    new JsonObject { ["value"] = "deny", ["label"] = "Deny" }
                }
            }
        };
        return new AgentRuntimeForm(formId, "Command approval requested",
            "The agent is waiting for your approval before running an unfamiliar command.",
            fields.ToJsonString());
    }

    internal static string ParseCommandPermissionDecision(string? answerJson)
    {
        if (string.IsNullOrWhiteSpace(answerJson))
            return "deny";
        try
        {
            using var document = JsonDocument.Parse(answerJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("decision", out var decision)
                || decision.ValueKind != JsonValueKind.String)
                return "deny";
            return decision.GetString()?.Trim().ToLowerInvariant() switch
            {
                "once" => "once",
                "always" => "always",
                _ => "deny"
            };
        }
        catch (JsonException)
        {
            return "deny";
        }
    }

    internal static bool TryReadCommandArgv(JsonObject arguments, out string[] argv)
    {
        argv = [];
        if (arguments["argv"] is not JsonArray array
            || array.Count == 0
            || array.Any(item => item is not JsonValue value || value.GetValueKind() != JsonValueKind.String))
            return false;
        argv = array.Select(item => item!.GetValue<string>()).ToArray();
        return true;
    }

}
