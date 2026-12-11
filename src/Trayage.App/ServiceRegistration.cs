using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Trayage.App.Notifications;
using Trayage.App.Services;
using Trayage.App.Tray;
using Trayage.App.ViewModels;
using Trayage.App.Views;
using Trayage.Core.Configuration;
using Trayage.Core.Inbox;
using Trayage.Core.Notifications;
using Trayage.Core.Providers;
using Trayage.Core.Providers.Bitbucket;
using Trayage.Core.Providers.GitHub;
using Trayage.Core.Providers.GitLab;
using Trayage.Core.Security;
using Trayage.Core.Updates;

namespace Trayage.App;

/// <summary>
/// Central composition root. Each phase registers its services here so the host
/// stays the single place that knows how the app is wired together.
/// </summary>
internal static class ServiceRegistration
{
    public static void ConfigureTrayageServices(this HostApplicationBuilder builder)
    {
        // Configuration & secure storage (Phase 2)
        builder.Services.AddSingleton<ISettingsStore, JsonSettingsStore>();
        builder.Services.AddSingleton<ISecretStore, DpapiSecretStore>();

        // Inbox processing (Phase 2 & 4)
        builder.Services.AddSingleton<InboxAggregator>();
        builder.Services.AddSingleton<InboxDiffer>();
        builder.Services.AddSingleton<InboxState>();
        builder.Services.AddSingleton<IReadStateStore, JsonReadStateStore>();
        builder.Services.AddSingleton<InboxService>();

        // Notifications & polling (Phase 5)
        builder.Services.AddSingleton<NotificationRuleEngine>();
        builder.Services.AddSingleton<IToastNotifier, WindowsToastNotifier>();
        builder.Services.AddHostedService<InboxPollingService>();

        // Lightweight release update checker (weekly, opt-out in Settings -> About)
        builder.Services.AddSingleton<IAppVersionProvider, AssemblyAppVersionProvider>();
        builder.Services.AddSingleton<IUpdateChecker, GitHubReleaseUpdateChecker>();
        builder.Services.AddSingleton<UpdateState>();
        builder.Services.AddSingleton<UpdateCheckService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<UpdateCheckService>());

        // Providers (Phase 3 & 7). Providers are per-account and come and go at runtime, so
        // instead of fixed singletons the factory builds them and the registry owns the live set.
        // The Options sections stay app-wide: they carry the shipped OAuth *client* identity,
        // which every account of that provider legitimately shares.
        builder.Services.AddHttpClient();

        builder.Services.Configure<GitHubOptions>(builder.Configuration.GetSection(GitHubOptions.SectionName));
        builder.Services.Configure<BitbucketOptions>(builder.Configuration.GetSection(BitbucketOptions.SectionName));
        builder.Services.Configure<GitLabOptions>(builder.Configuration.GetSection(GitLabOptions.SectionName));

        builder.Services.AddSingleton<IProviderFactory, ProviderFactory>();
        builder.Services.AddSingleton<ProviderRegistry>();

        // UI / shell (Phase 1, 4 & 6)
        // TrayIconService is deliberately not registered: App creates it before the host exists
        // so the icon appears immediately, and nothing else depends on it.
        builder.Services.AddSingleton<InboxViewModel>();
        builder.Services.AddSingleton<InboxFlyout>();
        builder.Services.AddSingleton<SettingsViewModel>();
        builder.Services.AddSingleton<SettingsWindow>();
    }
}
