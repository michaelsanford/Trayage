using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Trayage.Core.Configuration;
using Trayage.Core.Notifications;
using Trayage.Core.Updates;

namespace Trayage.Core.Tests;

public sealed class UpdateCheckServiceTests
{
    private sealed class StubTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }

    private sealed class FakeVersionProvider(string version) : IAppVersionProvider
    {
        public string CurrentVersion { get; } = version;
    }

    private sealed class InMemorySettingsStore(TrayageSettings initial) : ISettingsStore
    {
        private TrayageSettings _current = initial.Clone();

        public string FilePath => string.Empty;

        public TrayageSettings Load() => _current.Clone();

        public void Save(TrayageSettings settings) => _current = settings.Clone();
    }

    private static UpdateCheckResult Available(string version, string rid = "win-x64") => new(
        UpdateCheckStatus.UpdateAvailable,
        "1.0.0",
        LatestVersion: version,
        ReleaseUrl: $"https://github.com/michaelsanford/Trayage/releases/tag/{version}",
        PlatformRid: rid,
        DownloadUrl: $"https://github.com/michaelsanford/Trayage/releases/download/{version}/trayage-{version}-{rid}.zip",
        DownloadAssetName: $"trayage-{version}-{rid}.zip");

    [Fact]
    public async Task CheckOnceAsync_WhenAutoDisabled_SkipsBackgroundCheckButAllowsManual()
    {
        var checker = Substitute.For<IUpdateChecker>();
        checker.CheckAsync("1.0.0", Arg.Any<CancellationToken>())
            .Returns(new UpdateCheckResult(UpdateCheckStatus.UpToDate, "1.0.0"));

        var store = new InMemorySettingsStore(new TrayageSettings { CheckForUpdates = false });
        var state = new UpdateState();
        var notifier = Substitute.For<IToastNotifier>();
        var clock = new StubTimeProvider(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero));

        using var service = new UpdateCheckService(
            checker, state, store, notifier, new FakeVersionProvider("1.0.0"),
            NullLogger<UpdateCheckService>.Instance, clock);

        var autoResult = await service.CheckOnceAsync(manual: false, CancellationToken.None);
        Assert.Null(autoResult);
        await checker.DidNotReceive().CheckAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());

        var manualResult = await service.CheckNowAsync(CancellationToken.None);
        Assert.Equal(UpdateCheckStatus.UpToDate, manualResult.Status);
        await checker.Received(1).CheckAsync("1.0.0", Arg.Any<CancellationToken>());
        Assert.Equal(clock.GetUtcNow(), store.Load().LastUpdateCheckUtc);
    }

    [Fact]
    public async Task CheckOnceAsync_BackgroundNewRelease_NotifiesOncePerVersion()
    {
        var checker = Substitute.For<IUpdateChecker>();
        checker.CheckAsync("1.0.0", Arg.Any<CancellationToken>())
            .Returns(Available("v1.1.0"), Available("v1.1.0"), Available("v1.2.0"));

        var store = new InMemorySettingsStore(new TrayageSettings { CheckForUpdates = true });
        var state = new UpdateState();
        var notifier = Substitute.For<IToastNotifier>();
        var clock = new StubTimeProvider(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero));

        using var service = new UpdateCheckService(
            checker, state, store, notifier, new FakeVersionProvider("1.0.0"),
            NullLogger<UpdateCheckService>.Instance, clock);

        await service.CheckOnceAsync(manual: false, CancellationToken.None);
        Assert.Equal("v1.1.0", state.AvailableUpdate?.LatestVersion);
        Assert.Equal("v1.1.0", store.Load().LastNotifiedUpdateVersion);
        notifier.Received(1).ShowMessage(
            Arg.Is<string>(t => t.Contains("v1.1.0", StringComparison.Ordinal)),
            Arg.Any<string>(),
            "https://github.com/michaelsanford/Trayage/releases/tag/v1.1.0");

        // Same version on a later check does not toast again.
        clock.Advance(TimeSpan.FromDays(7));
        await service.CheckOnceAsync(manual: false, CancellationToken.None);
        notifier.Received(1).ShowMessage(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>());

        // A newer release does toast once.
        clock.Advance(TimeSpan.FromDays(7));
        await service.CheckOnceAsync(manual: false, CancellationToken.None);
        Assert.Equal("v1.2.0", state.AvailableUpdate?.LatestVersion);
        Assert.Equal("v1.2.0", store.Load().LastNotifiedUpdateVersion);
        notifier.Received(2).ShowMessage(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>());
    }

    [Fact]
    public async Task CheckNowAsync_ManualUpdateFound_DoesNotFireToast()
    {
        var checker = Substitute.For<IUpdateChecker>();
        checker.CheckAsync("1.0.0", Arg.Any<CancellationToken>()).Returns(Available("v1.1.0"));

        var store = new InMemorySettingsStore(new TrayageSettings { CheckForUpdates = true });
        var state = new UpdateState();
        var notifier = Substitute.For<IToastNotifier>();

        using var service = new UpdateCheckService(
            checker, state, store, notifier, new FakeVersionProvider("1.0.0"),
            NullLogger<UpdateCheckService>.Instance);

        var result = await service.CheckNowAsync(CancellationToken.None);

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal("v1.1.0", state.AvailableUpdate?.LatestVersion);
        Assert.Null(store.Load().LastNotifiedUpdateVersion);
        notifier.DidNotReceive().ShowMessage(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>());
    }

    [Fact]
    public async Task CheckOnceAsync_Failure_PreservesPreviousUpdateAndLastCheckTimestamp()
    {
        var checker = Substitute.For<IUpdateChecker>();
        checker.CheckAsync("1.0.0", Arg.Any<CancellationToken>()).Returns(
            Available("v1.1.0"),
            new UpdateCheckResult(UpdateCheckStatus.Failed, "1.0.0", ErrorMessage: "Offline"));

        var initialCheck = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var store = new InMemorySettingsStore(new TrayageSettings
        {
            CheckForUpdates = true,
            LastUpdateCheckUtc = initialCheck,
        });
        var state = new UpdateState();
        var notifier = Substitute.For<IToastNotifier>();
        var clock = new StubTimeProvider(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero));

        using var service = new UpdateCheckService(
            checker, state, store, notifier, new FakeVersionProvider("1.0.0"),
            NullLogger<UpdateCheckService>.Instance, clock);

        await service.CheckNowAsync(CancellationToken.None);
        var firstTimestamp = store.Load().LastUpdateCheckUtc;

        clock.Advance(TimeSpan.FromHours(2));
        var failed = await service.CheckNowAsync(CancellationToken.None);

        Assert.Equal(UpdateCheckStatus.Failed, failed.Status);
        Assert.Equal("v1.1.0", state.AvailableUpdate?.LatestVersion);
        Assert.Equal(firstTimestamp, store.Load().LastUpdateCheckUtc);
    }

    [Fact]
    public void NextDelay_EnforcesWeeklyCadenceAcrossRestarts()
    {
        var now = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        var clock = new StubTimeProvider(now);
        var checker = Substitute.For<IUpdateChecker>();
        var notifier = Substitute.For<IToastNotifier>();

        // Never checked -> immediate.
        var storeNever = new InMemorySettingsStore(new TrayageSettings { CheckForUpdates = true });
        using var svcNever = new UpdateCheckService(
            checker, new UpdateState(), storeNever, notifier, new FakeVersionProvider("1.0.0"),
            NullLogger<UpdateCheckService>.Instance, clock);
        Assert.Equal(TimeSpan.Zero, svcNever.NextDelay());

        // Checked 2 days ago -> 5 days remaining.
        var storeRecent = new InMemorySettingsStore(new TrayageSettings
        {
            CheckForUpdates = true,
            LastUpdateCheckUtc = now - TimeSpan.FromDays(2),
        });
        using var svcRecent = new UpdateCheckService(
            checker, new UpdateState(), storeRecent, notifier, new FakeVersionProvider("1.0.0"),
            NullLogger<UpdateCheckService>.Instance, clock);
        Assert.Equal(TimeSpan.FromDays(5), svcRecent.NextDelay());

        // Checked 8 days ago -> due immediately.
        var storeDue = new InMemorySettingsStore(new TrayageSettings
        {
            CheckForUpdates = true,
            LastUpdateCheckUtc = now - TimeSpan.FromDays(8),
        });
        using var svcDue = new UpdateCheckService(
            checker, new UpdateState(), storeDue, notifier, new FakeVersionProvider("1.0.0"),
            NullLogger<UpdateCheckService>.Instance, clock);
        Assert.Equal(TimeSpan.Zero, svcDue.NextDelay());
    }
}
