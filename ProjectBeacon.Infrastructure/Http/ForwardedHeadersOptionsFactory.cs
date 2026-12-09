namespace ProjectBeacon.Infrastructure.Http;

using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;

/// <summary>
/// Builds forwarded-header options while preserving the framework's loopback-only defaults
/// unless an explicit trusted-proxy/network list is configured.
/// </summary>
public static class ForwardedHeadersOptionsFactory
{
    public static ForwardedHeadersOptions Create(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            ForwardedProtoHeaderName = "X-Forwarded-Proto"
        };

        var section = configuration.GetSection("ForwardedHeaders");

        // Bind scalar/header options explicitly. Do not bind the obsolete
        // KnownNetworks collection: .NET 10 replaces it with KnownIPNetworks.
        if (int.TryParse(section["ForwardLimit"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var forwardLimit))
            options.ForwardLimit = forwardLimit;
        if (bool.TryParse(section["RequireHeaderSymmetry"], out var requireHeaderSymmetry))
            options.RequireHeaderSymmetry = requireHeaderSymmetry;

        options.ForwardedForHeaderName = section["ForwardedForHeaderName"] ?? options.ForwardedForHeaderName;
        options.ForwardedProtoHeaderName = section["ForwardedProtoHeaderName"] ?? options.ForwardedProtoHeaderName;
        options.ForwardedHostHeaderName = section["ForwardedHostHeaderName"] ?? options.ForwardedHostHeaderName;
        options.ForwardedPrefixHeaderName = section["ForwardedPrefixHeaderName"] ?? options.ForwardedPrefixHeaderName;
        options.OriginalForHeaderName = section["OriginalForHeaderName"] ?? options.OriginalForHeaderName;
        options.OriginalProtoHeaderName = section["OriginalProtoHeaderName"] ?? options.OriginalProtoHeaderName;
        options.OriginalHostHeaderName = section["OriginalHostHeaderName"] ?? options.OriginalHostHeaderName;
        options.OriginalPrefixHeaderName = section["OriginalPrefixHeaderName"] ?? options.OriginalPrefixHeaderName;

        var knownProxies = Values(section, "KnownProxies").ToList();
        // Keep the former key readable during deployments that still have the older
        // environment variable, while documenting and emitting KnownIPNetworks going forward.
        var knownNetworks = Values(section, "KnownIPNetworks")
            .Concat(Values(section, "KnownNetworks"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (knownProxies.Count > 0 || knownNetworks.Count > 0)
        {
            // An explicitly configured trust list replaces, rather than extends, the
            // framework loopback defaults.
            options.KnownProxies.Clear();
            options.KnownIPNetworks.Clear();

            foreach (var value in knownProxies)
                options.KnownProxies.Add(IPAddress.Parse(value));
            foreach (var value in knownNetworks)
                options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(value));
        }

        return options;
    }

    private static IEnumerable<string> Values(IConfiguration section, string key)
    {
        var child = section.GetSection(key);
        if (!string.IsNullOrWhiteSpace(child.Value))
            yield return child.Value;

        foreach (var entry in child.GetChildren())
        {
            if (!string.IsNullOrWhiteSpace(entry.Value))
                yield return entry.Value;
        }
    }
}
