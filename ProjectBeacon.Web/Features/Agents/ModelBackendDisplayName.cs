namespace ProjectBeacon.Web.Features.Agents;

using ProjectBeacon.Application.Agents;
using ProjectBeacon.Domain.Enums;

/// <summary>Disambiguates local model backends that share a model name across engines.</summary>
internal static class ModelBackendDisplayName
{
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
