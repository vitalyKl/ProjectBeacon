namespace ProjectBeacon.Web.Features.Agents;

using ProjectBeacon.Application.Agents;
using ProjectBeacon.Domain.Enums;

/// <summary>Disambiguates local model backends that share a model name across engines.</summary>
internal static class ModelBackendDisplayName
{
    public static string FormatRuntime(string name, string? runtimeKey)
    {
        if (string.IsNullOrWhiteSpace(runtimeKey))
            return name;

        var separator = runtimeKey.IndexOf('/');
        if (separator <= 0)
            return name;

        var engine = runtimeKey[..separator] switch
        {
            "llama.cpp" => "llama.cpp",
            "basalt" => "Basalt",
            "strata" => "Strata",
            var key => key
        };
        return $"{name} · {engine}";
    }

    public static string Format(LocalModelBackendDto backend)
    {
        if (!backend.BackendType.IsLocalEngine())
            return backend.Name;

        var engine = backend.BackendType.EngineKey() switch
        {
            "llama.cpp" => "llama.cpp",
            "basalt" => "Basalt",
            "strata" => "Strata",
            _ => backend.BackendType.EngineKey()
        };
        return $"{backend.Name} · {engine}";
    }
}
