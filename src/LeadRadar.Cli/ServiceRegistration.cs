using System;
using LeadRadar.Core.Application;
using LeadRadar.Core.Playbook;
using LeadRadar.Core.Ports;
using LeadRadar.Core.Scoring;
using LeadRadar.Infrastructure.Enrichment;
using LeadRadar.Infrastructure.Http;
using LeadRadar.Infrastructure.Persistence;
using LeadRadar.Infrastructure.Playbook;
using LeadRadar.Infrastructure.Rendering;
using LeadRadar.Infrastructure.Sources;
using LeadRadar.Infrastructure.Synthesis;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace LeadRadar.Cli;

/// <summary>
/// Manual Composition Root wiring <c>LeadRadar.Core</c> and <c>LeadRadar.Infrastructure</c> with eager <c>ValidateOnStart()</c>.
/// </summary>
public static class ServiceRegistration
{
    /// <summary>
    /// Registers all Lead Radar services and validates options on startup.
    /// </summary>
    public static ServiceProvider BuildServiceProvider(
        Action<LeadRadarOptions> configureOptions,
        Action<IServiceCollection>? overrideRegistrations = null)
    {
        ArgumentNullException.ThrowIfNull(configureOptions);

        var services = new ServiceCollection();
        services.AddSingleton<IValidateOptions<LeadRadarOptions>, LeadRadarOptionsValidator>();
        services.AddOptions<LeadRadarOptions>()
            .Configure(configureOptions)
            .ValidateOnStart();

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IDnsResolver, SystemDnsResolver>();

        services.AddSingleton<RadarPlaybook>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<LeadRadarOptions>>().Value;
            return JsonPlaybookLoader.LoadOrDefault(opts.PlaybookPath);
        });

        services.AddSingleton<SafePublicHttpClient>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<LeadRadarOptions>>().Value;
            var dns = sp.GetRequiredService<IDnsResolver>();
            return new SafePublicHttpClient(dns, opts.MaxResponseBytes, TimeSpan.FromSeconds(opts.HttpTimeoutSeconds));
        });

        services.AddSingleton<IRobotsPolicyChecker, RobotsTxtChecker>();
        services.AddSingleton<AtsBoardClient>();
        services.AddSingleton<ICompanyEnricher, PublicDomainEnricher>();

        services.AddSingleton<ISignalSource, HnAlgoliaSignalSource>();
        services.AddSingleton<ISignalSource>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<LeadRadarOptions>>().Value;
            return new GitHubSignalSource(sp.GetRequiredService<SafePublicHttpClient>(), opts.GitHubToken);
        });
        services.AddSingleton<ISignalSource, RssWatchlistSignalSource>();

        services.AddSingleton<ILeadRepository>(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<LeadRadarOptions>>().Value;
            return new SqliteLeadRepository(opts.DatabasePath);
        });

        services.AddSingleton<IcpScoringEngine>();
        services.AddSingleton<DeterministicBriefSynthesizer>();
        services.AddSingleton<IBriefSynthesizer>(sp =>
            new OptionalAiBriefSynthesizer(
                sp.GetRequiredService<DeterministicBriefSynthesizer>(),
                sp.GetService<IChatClient>()));

        services.AddSingleton<IDigestRenderer, HtmlDigestRenderer>();
        services.AddSingleton<IDigestRenderer, MarkdownDigestRenderer>();
        services.AddSingleton<IDigestRenderer, JsonDigestRenderer>();
        services.AddSingleton<IDigestRenderer, CsvDigestRenderer>();

        services.AddSingleton<ScanSignalsUseCase>();
        services.AddSingleton<EnrichDomainUseCase>();
        services.AddSingleton<ImportDomainsUseCase>();
        services.AddSingleton<ManageLeadUseCase>();
        services.AddSingleton<ExportDigestUseCase>();

        overrideRegistrations?.Invoke(services);

        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        // Force eager IValidateOptions<LeadRadarOptions> evaluation immediately on build.
        _ = provider.GetRequiredService<IOptions<LeadRadarOptions>>().Value;
        return provider;
    }
}
