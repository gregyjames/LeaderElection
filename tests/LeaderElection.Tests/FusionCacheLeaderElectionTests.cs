using LeaderElection.FusionCache;
using Microsoft.Extensions.DependencyInjection;
using ZiggyCreatures.Caching.Fusion;

namespace LeaderElection.Tests;

[Collection("Redis Container")]
[Trait("Kind", "Integration")]
[Trait("Category", "FusionCache")]
public sealed class FusionCacheLeaderElectionTests(RedisContainerFixture redisFixture)
    : TestBase,
        IAsyncDisposable
{
    private readonly List<ServiceProvider> _serviceProviders = [];

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        foreach (var sp in _serviceProviders ?? [])
            await sp.DisposeAsync();
    }

    private static FusionCacheSettings CreateSettings(
        string lockKey, // should be unique per test to avoid conflicts
        string instanceId = "test-instance-1",
        TimeSpan? lockExpiry = null,
        TimeSpan? renewInterval = null,
        TimeSpan? retryInterval = null,
        TimeSpan? maxRetryInterval = null,
        bool enableGracefulShutdown = true
    ) =>
        new()
        {
            LockKey = lockKey,
            InstanceId = instanceId,
            LockExpiry = lockExpiry ?? TimeSpan.FromSeconds(10),
            RenewInterval = renewInterval ?? TimeSpan.FromSeconds(2),
            RetryInterval = retryInterval ?? TimeSpan.FromSeconds(1),
            MaxRetryInterval = maxRetryInterval ?? TimeSpan.FromSeconds(60),
            EnableGracefulShutdown = enableGracefulShutdown,
        };

    private (FusionCacheLeaderElection LeaderElection, IFusionCache Cache) CreateSutWithCache(
        FusionCacheSettings settings
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddStackExchangeRedisCache(options =>
            options.Configuration = redisFixture.ConnectionString
        );
        services.AddFusionCache().WithRegisteredDistributedCache().WithSystemTextJsonSerializer();
        services.AddFusionCacheLeaderElection(builder => builder.WithSettings(settings));

        var serviceProvider = services.BuildServiceProvider();
        _serviceProviders.Add(serviceProvider);

        return (
            serviceProvider.GetRequiredService<FusionCacheLeaderElection>(),
            serviceProvider.GetRequiredService<IFusionCache>()
        );
    }

    private FusionCacheLeaderElection CreateSut(FusionCacheSettings settings) =>
        CreateSutWithCache(settings).LeaderElection;

    [Fact]
    public async Task ShouldAcquireLeadershipWhenNoOtherInstanceExists()
    {
        // Arrange
        var options = CreateSettings(
            "fc-test-leader-election",
            lockExpiry: TimeSpan.FromSeconds(10)
        );

        await using var leaderElection = CreateSut(options);

        // Act
        await leaderElection.StartAsync(CancellationToken);

        // Assert
        await WaitForLeadershipChange(leaderElection, true, TimeSpan.FromSeconds(10));
        leaderElection.IsLeader.Should().BeTrue();

        await leaderElection.StopAsync(CancellationToken);
    }

    [Fact]
    public async Task ShouldNotAcquireLeadershipWhenAnotherInstanceHasLeadership()
    {
        // Arrange
        var options1 = CreateSettings(
            "fc-test-leader-election-conflict",
            lockExpiry: TimeSpan.FromSeconds(30)
        );

        var options2 = CreateSettings(
            "fc-test-leader-election-conflict",
            "test-instance-2",
            lockExpiry: TimeSpan.FromSeconds(30)
        );

        await using var leaderElection1 = CreateSut(options1);
        await using var leaderElection2 = CreateSut(options2);

        // Act
        await leaderElection1.StartAsync(CancellationToken);
        await WaitForLeadershipChange(leaderElection1, true, TimeSpan.FromSeconds(10));

        await leaderElection2.StartAsync(CancellationToken);
        await TimeProvider.Delay(TimeSpan.FromSeconds(5), CancellationToken);

        // Assert
        leaderElection1.IsLeader.Should().BeTrue();
        leaderElection2.IsLeader.Should().BeFalse();

        await leaderElection1.StopAsync(CancellationToken);
        await leaderElection2.StopAsync(CancellationToken);
    }

    [Fact]
    public async Task ShouldTransferLeadershipWhenCurrentLeaderStops()
    {
        // Arrange
        var options1 = CreateSettings(
            "fc-test-leader-election-transfer",
            lockExpiry: TimeSpan.FromSeconds(5),
            renewInterval: TimeSpan.FromSeconds(1)
        );

        var options2 = CreateSettings(
            "fc-test-leader-election-transfer",
            "test-instance-2",
            lockExpiry: TimeSpan.FromSeconds(5),
            renewInterval: TimeSpan.FromSeconds(1)
        );

        await using var leaderElection1 = CreateSut(options1);
        await using var leaderElection2 = CreateSut(options2);

        // Act
        await leaderElection1.StartAsync(CancellationToken);
        await WaitForLeadershipChange(leaderElection1, true, TimeSpan.FromSeconds(10));

        await leaderElection2.StartAsync(CancellationToken);

        // Stop the first leader
        await leaderElection1.StopAsync(CancellationToken);

        // Assert
        await WaitForLeadershipChange(leaderElection2, true, TimeSpan.FromSeconds(15));
        leaderElection1.IsLeader.Should().BeFalse();
        leaderElection2.IsLeader.Should().BeTrue();

        await leaderElection2.StopAsync(CancellationToken);
    }

    [Fact]
    public async Task ShouldTransferLeadershipWhenLockExpiresWithoutGracefulShutdown()
    {
        // Arrange
        var options1 = CreateSettings(
            "fc-test-leader-election-expiry",
            lockExpiry: TimeSpan.FromSeconds(3),
            renewInterval: TimeSpan.FromSeconds(1),
            enableGracefulShutdown: false
        );

        var options2 = CreateSettings(
            "fc-test-leader-election-expiry",
            "test-instance-2",
            lockExpiry: TimeSpan.FromSeconds(3),
            renewInterval: TimeSpan.FromSeconds(1),
            retryInterval: TimeSpan.FromSeconds(1)
        );

        await using var leaderElection1 = CreateSut(options1);
        await using var leaderElection2 = CreateSut(options2);

        // Act
        await leaderElection1.StartAsync(CancellationToken);
        await WaitForLeadershipChange(leaderElection1, true, TimeSpan.FromSeconds(10));

        await leaderElection2.StartAsync(CancellationToken);
        await leaderElection1.StopAsync(CancellationToken);

        // Assert - instance 2 acquires after lock expires
        await WaitForLeadershipChange(leaderElection2, true, TimeSpan.FromSeconds(15));
        leaderElection1.IsLeader.Should().BeFalse();
        leaderElection2.IsLeader.Should().BeTrue();

        await leaderElection2.StopAsync(CancellationToken);
    }

    [Fact]
    public async Task ShouldRunTaskOnlyWhenLeader()
    {
        // Arrange
        var options = CreateSettings(
            "fc-test-leader-election-task",
            lockExpiry: TimeSpan.FromSeconds(10)
        );

        await using var leaderElection = CreateSut(options);

        var taskExecuted = false;

        // Act
        await leaderElection.StartAsync(CancellationToken);
        await WaitForLeadershipChange(leaderElection, true, TimeSpan.FromSeconds(10));

        var result = await leaderElection.RunTaskIfLeaderAsync(
            _ => taskExecuted = true,
            CancellationToken
        );

        // Assert
        taskExecuted.Should().BeTrue();
        result.Should().BeTrue();

        await leaderElection.StopAsync(CancellationToken);
    }

    [Fact]
    public async Task ShouldNotRunTaskWhenNotLeader()
    {
        // Arrange
        var options = CreateSettings("fc-test-leader-election-no-task");

        await using var leaderElection = CreateSut(options);

        var taskExecuted = false;

        // Act - Don't start the leader election, so it won't be leader
        var result = await leaderElection.RunTaskIfLeaderAsync(
            _ => taskExecuted = true,
            CancellationToken
        );

        // Assert
        taskExecuted.Should().BeFalse();
        result.Should().BeFalse();
    }

    [Fact]
    public async Task ShouldHandleManualLeadershipAcquisition()
    {
        // Arrange
        var options = CreateSettings("fc-test-leader-election-manual");

        await using var leaderElection = CreateSut(options);
        await leaderElection.StartAsync(CancellationToken);
        await WaitForLeadershipChange(leaderElection, true);

        // Act
        var result = await leaderElection.TryAcquireLeadershipAsync(CancellationToken);

        // Assert
        result.Should().BeTrue();
        leaderElection.IsLeader.Should().BeTrue();

        await leaderElection.StopAsync(CancellationToken);
    }

    [Fact]
    public async Task ShouldRetainLeadershipAfterAtLeastOneRenewalCycle()
    {
        // Arrange
        var options = CreateSettings(
            "fc-test-leader-election-renewal",
            renewInterval: TimeSpan.FromSeconds(1)
        );

        await using var leaderElection = CreateSut(options);

        // Act & Assert
        await TestShouldRetainLeadershipAfterAtLeastOneRenewalCycle(leaderElection, options);
    }

    [Fact]
    public async Task ShouldLoseLeadershipWhenLockIsOverwrittenExternally()
    {
        // Arrange
        var options = CreateSettings(
            "fc-test-leader-election-overwrite",
            lockExpiry: TimeSpan.FromSeconds(10),
            renewInterval: TimeSpan.FromSeconds(1)
        );

        var (leaderElection, cache) = CreateSutWithCache(options);
        await using var _ = leaderElection;

        await leaderElection.StartAsync(CancellationToken);
        await WaitForLeadershipChange(leaderElection, true, TimeSpan.FromSeconds(10));

        // Act - overwrite the lock in the distributed cache as another instance
        var entryOptions = new FusionCacheEntryOptions(TimeSpan.FromSeconds(30))
            .SetSkipMemoryCacheRead(true)
            .SetSkipMemoryCacheWrite(true);
        await cache.SetAsync(options.LockKey, "external-instance", entryOptions, CancellationToken);

        // Assert
        await WaitForLeadershipChange(leaderElection, false, TimeSpan.FromSeconds(10));
        leaderElection.IsLeader.Should().BeFalse();

        await leaderElection.StopAsync(CancellationToken);
    }
}
