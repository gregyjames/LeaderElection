using LeaderElection.FusionCache;
using Microsoft.Extensions.Caching.Distributed;
using Moq;
using ZiggyCreatures.Caching.Fusion;
using ZiggyCreatures.Caching.Fusion.Serialization.SystemTextJson;

namespace LeaderElection.Tests;

public sealed class FusionCacheLeaderElectionUnitTests : TestBase
{
    [Fact]
    public void ConstructorShouldThrowWhenSettingsIsNull()
    {
        var cache = Mock.Of<IFusionCache>();
        var act = () => new FusionCacheLeaderElection(null!, cache);
        act.Should().Throw<ArgumentNullException>().WithParameterName("settings");
    }

    [Fact]
    public void ConstructorShouldThrowWhenCacheIsNull()
    {
        var settings = new FusionCacheSettings();
        var act = () => new FusionCacheLeaderElection(settings, null!);
        act.Should().Throw<ArgumentNullException>().WithParameterName("cache");
    }

    [Fact]
    public async Task ShouldAcquireAndReleaseLeadershipUsingInMemoryCache()
    {
        // Arrange
        using var cache = new ZiggyCreatures.Caching.Fusion.FusionCache(new FusionCacheOptions());
        var settings1 = new FusionCacheSettings
        {
            LockKey = "in-memory-lock",
            InstanceId = "instance-1",
            LockExpiry = TimeSpan.FromSeconds(10),
            RenewInterval = TimeSpan.FromSeconds(2),
            RetryInterval = TimeSpan.FromMilliseconds(100),
        };
        var settings2 = new FusionCacheSettings
        {
            LockKey = "in-memory-lock",
            InstanceId = "instance-2",
            LockExpiry = TimeSpan.FromSeconds(10),
            RenewInterval = TimeSpan.FromSeconds(2),
            RetryInterval = TimeSpan.FromSeconds(30),
        };

        await using var le1 = new FusionCacheLeaderElection(settings1, cache);
        await using var le2 = new FusionCacheLeaderElection(settings2, cache);

        // Act
        await le1.StartAsync(CancellationToken);
        await WaitForLeadershipChange(le1, true, TimeSpan.FromSeconds(5));

        await le2.StartAsync(CancellationToken);
        var acquiredBy2 = await le2.TryAcquireLeadershipAsync(CancellationToken);
        acquiredBy2.Should().BeFalse();
        le2.IsLeader.Should().BeFalse();

        await le1.StopAsync(CancellationToken);

        // Assert - instance 2 can now acquire leadership
        var reacquiredBy2 = await le2.TryAcquireLeadershipAsync(CancellationToken);
        reacquiredBy2.Should().BeTrue();
        le2.IsLeader.Should().BeTrue();

        await le2.StopAsync(CancellationToken);
    }

    [Fact]
    public async Task ShouldHandleExceptionDuringAcquireGracefully()
    {
        // Arrange
        var mockDistributedCache = new Mock<IDistributedCache>();
        mockDistributedCache
            .Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Distributed cache unavailable"));
        mockDistributedCache
            .Setup(c =>
                c.SetAsync(
                    It.IsAny<string>(),
                    It.IsAny<byte[]>(),
                    It.IsAny<DistributedCacheEntryOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ThrowsAsync(new InvalidOperationException("Distributed cache unavailable"));

        using var cache = new ZiggyCreatures.Caching.Fusion.FusionCache(new FusionCacheOptions());
        cache.SetupDistributedCache(
            mockDistributedCache.Object,
            new FusionCacheSystemTextJsonSerializer()
        );

        var timeProvider = new TrackingFakeTimeProvider();
        var settings = new FusionCacheSettings
        {
            LockKey = "error-lock",
            InstanceId = "instance-1",
            RetryInterval = TimeSpan.FromSeconds(30),
            EnableGracefulShutdown = false,
        };
        await using var sut = new FusionCacheLeaderElection(
            settings,
            cache,
            timeProvider: timeProvider
        );

        // Act
        var before = timeProvider.TimerCreatedCount;
        await sut.StartAsync(CancellationToken);
        await timeProvider.WaitForTimerCreatedAsync(before + 1, CancellationToken);

        // Assert
        sut.IsLeader.Should().BeFalse();
    }

    [Fact]
    public async Task ShouldLoseLeadershipWhenRenewalDetectsAnotherOwner()
    {
        // Arrange
        using var cache = new ZiggyCreatures.Caching.Fusion.FusionCache(new FusionCacheOptions());
        var timeProvider = new TrackingFakeTimeProvider();
        var settings = new FusionCacheSettings
        {
            LockKey = "renewal-lost-lock",
            InstanceId = "instance-1",
            LockExpiry = TimeSpan.FromSeconds(10),
            RenewInterval = TimeSpan.FromSeconds(2),
            RetryInterval = TimeSpan.FromSeconds(1),
            RetryJitter = 0,
            EnableGracefulShutdown = false,
        };

        await using var sut = new FusionCacheLeaderElection(
            settings,
            cache,
            timeProvider: timeProvider
        );

        var before = timeProvider.TimerCreatedCount;
        await sut.StartAsync(CancellationToken);
        await timeProvider.WaitForTimerCreatedAsync(before + 1, CancellationToken);
        sut.IsLeader.Should().BeTrue();

        // Simulate another instance overwriting the lock in the cache
        await cache.SetAsync(
            settings.LockKey,
            "other-instance",
            new FusionCacheEntryOptions(TimeSpan.FromSeconds(30)),
            CancellationToken
        );

        // Act - advance to trigger renewal
        await timeProvider.AdvanceAndWaitAsync(settings.RenewInterval, CancellationToken);

        // Assert
        sut.IsLeader.Should().BeFalse();
    }

    [Fact]
    public async Task ShouldLoseLeadershipWhenRenewalThrowsException()
    {
        // Arrange
        var shouldThrow = false;
        var mockDistributedCache = new Mock<IDistributedCache>();
        byte[]? storedBytes = null;

        mockDistributedCache
            .Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(
                (string _, CancellationToken _) =>
                {
                    if (shouldThrow)
                    {
                        throw new InvalidOperationException("Cache error during renewal");
                    }
                    return Task.FromResult(storedBytes);
                }
            );

        mockDistributedCache
            .Setup(c =>
                c.SetAsync(
                    It.IsAny<string>(),
                    It.IsAny<byte[]>(),
                    It.IsAny<DistributedCacheEntryOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns(
                (string _, byte[] value, DistributedCacheEntryOptions _, CancellationToken _) =>
                {
                    if (shouldThrow)
                    {
                        throw new InvalidOperationException("Cache error during renewal");
                    }
                    storedBytes = value;
                    return Task.CompletedTask;
                }
            );

        using var cache = new ZiggyCreatures.Caching.Fusion.FusionCache(new FusionCacheOptions());
        cache.SetupDistributedCache(
            mockDistributedCache.Object,
            new FusionCacheSystemTextJsonSerializer()
        );

        var timeProvider = new TrackingFakeTimeProvider();
        var settings = new FusionCacheSettings
        {
            LockKey = "renewal-error-lock",
            InstanceId = "instance-1",
            LockExpiry = TimeSpan.FromSeconds(10),
            RenewInterval = TimeSpan.FromSeconds(2),
            RetryInterval = TimeSpan.FromSeconds(1),
            RetryJitter = 0,
            EnableGracefulShutdown = false,
        };

        await using var sut = new FusionCacheLeaderElection(
            settings,
            cache,
            timeProvider: timeProvider
        );

        var before = timeProvider.TimerCreatedCount;
        await sut.StartAsync(CancellationToken);
        await timeProvider.WaitForTimerCreatedAsync(before + 1, CancellationToken);
        sut.IsLeader.Should().BeTrue();

        // Act - enable failure and advance to trigger renewal
        shouldThrow = true;
        await timeProvider.AdvanceAndWaitAsync(settings.RenewInterval, CancellationToken);

        // Assert
        sut.IsLeader.Should().BeFalse();
    }

    [Fact]
    public async Task ShouldSkipCacheRemoveWhenReleasingWithinQuietPeriod()
    {
        // Arrange
        using var cache = new ZiggyCreatures.Caching.Fusion.FusionCache(new FusionCacheOptions());
        var timeProvider = new TrackingFakeTimeProvider();
        var settings = new FusionCacheSettings
        {
            LockKey = "quiet-period-lock",
            InstanceId = "instance-1",
            LockExpiry = TimeSpan.FromSeconds(10),
            RenewInterval = TimeSpan.FromSeconds(20), // longer than LockExpiry so no renewal fires
            EnableGracefulShutdown = true,
        };

        await using var sut = new FusionCacheLeaderElection(
            settings,
            cache,
            timeProvider: timeProvider
        );

        var before = timeProvider.TimerCreatedCount;
        await sut.StartAsync(CancellationToken);
        await timeProvider.WaitForTimerCreatedAsync(before + 1, CancellationToken);
        sut.IsLeader.Should().BeTrue();

        // Advance time to within the 50ms quiet period before LockExpiry
        timeProvider.Advance(settings.LockExpiry - TimeSpan.FromMilliseconds(25));

        // Act
        await sut.StopAsync(CancellationToken);

        // Assert - leadership is reset, but cache entry was not explicitly removed
        sut.IsLeader.Should().BeFalse();
        var ownerInCache = await cache.GetOrDefaultAsync<string?>(
            settings.LockKey,
            token: CancellationToken
        );
        ownerInCache.Should().Be("instance-1");
    }

    [Fact]
    public async Task ShouldHandleExceptionDuringReleaseGracefully()
    {
        // Arrange
        var shouldThrow = false;
        var mockDistributedCache = new Mock<IDistributedCache>();
        byte[]? storedBytes = null;

        mockDistributedCache
            .Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(
                (string _, CancellationToken _) =>
                {
                    if (shouldThrow)
                    {
                        throw new InvalidOperationException("Release error");
                    }
                    return Task.FromResult(storedBytes);
                }
            );

        mockDistributedCache
            .Setup(c =>
                c.SetAsync(
                    It.IsAny<string>(),
                    It.IsAny<byte[]>(),
                    It.IsAny<DistributedCacheEntryOptions>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .Returns(
                (string _, byte[] value, DistributedCacheEntryOptions _, CancellationToken _) =>
                {
                    storedBytes = value;
                    return Task.CompletedTask;
                }
            );

        using var cache = new ZiggyCreatures.Caching.Fusion.FusionCache(new FusionCacheOptions());
        cache.SetupDistributedCache(
            mockDistributedCache.Object,
            new FusionCacheSystemTextJsonSerializer()
        );

        var timeProvider = new TrackingFakeTimeProvider();
        var settings = new FusionCacheSettings
        {
            LockKey = "release-error-lock",
            InstanceId = "instance-1",
            LockExpiry = TimeSpan.FromSeconds(10),
            RenewInterval = TimeSpan.FromSeconds(20),
            EnableGracefulShutdown = true,
        };

        await using var sut = new FusionCacheLeaderElection(
            settings,
            cache,
            timeProvider: timeProvider
        );

        var before = timeProvider.TimerCreatedCount;
        await sut.StartAsync(CancellationToken);
        await timeProvider.WaitForTimerCreatedAsync(before + 1, CancellationToken);
        sut.IsLeader.Should().BeTrue();

        // Act
        shouldThrow = true;
        await sut.StopAsync(CancellationToken);

        // Assert
        sut.IsLeader.Should().BeFalse();
    }
}
