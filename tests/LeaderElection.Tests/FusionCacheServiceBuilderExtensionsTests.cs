using LeaderElection.FusionCache;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using ZiggyCreatures.Caching.Fusion;

namespace LeaderElection.Tests;

public sealed class FusionCacheServiceBuilderExtensionsTests
{
    // Settings with all properties set to non-default values.
    private readonly FusionCacheSettings _settings = new()
    {
        LockKey = "test-lock",
        LockExpiry = TimeSpan.FromSeconds(10),
        InstanceId = "foo",
        RenewInterval = TimeSpan.FromSeconds(2),
        RetryInterval = TimeSpan.FromSeconds(3),
        RetryBackoffFactor = 1.5,
        RetryJitter = 0.15,
        MaxRetryInterval = TimeSpan.FromSeconds(100),
        EnableGracefulShutdown = false,
    };

    [Fact]
    public async Task ShouldRegisterAllRequiredServices()
    {
        // Arrange
        var mockCache = Mock.Of<IFusionCache>();

        // Act
        await using var serviceProvider = new ServiceCollection()
            .AddLogging()
            .AddSingleton(mockCache)
            .AddFusionCacheLeaderElection(_settings)
            .BuildServiceProvider();

        // Assert
        var leaderElection = serviceProvider.GetService<FusionCacheLeaderElection>();
        leaderElection.Should().NotBeNull();
        serviceProvider.GetService<ILeaderElection>().Should().BeSameAs(leaderElection);
        serviceProvider.GetService<IOptions<FusionCacheSettings>>().Should().NotBeNull();

        var validateOptionsEnumerable = serviceProvider
            .GetServices<IValidateOptions<FusionCacheSettings>>()
            .ToList();
        validateOptionsEnumerable.Should().NotBeEmpty();
        validateOptionsEnumerable.Should().ContainSingle(v => v is FusionCacheSettingsValidator);
    }

    [Fact]
    public async Task ShouldFailValidationWhenSettingsAreInvalid()
    {
        // Arrange
        await using var serviceProvider = new ServiceCollection()
            .AddFusionCacheLeaderElection(options =>
            {
                options.InstanceId = string.Empty;
                options.LockKey = string.Empty;
                options.LockExpiry = TimeSpan.Zero;
            })
            .BuildServiceProvider();

        var optionsProvider = serviceProvider.GetRequiredService<IOptions<FusionCacheSettings>>();

        // Act & Assert
        var ex = Assert.Throws<OptionsValidationException>(() => optionsProvider.Value);
        ex.Failures.Should().Contain(f => f.Contains("InstanceId"));
        ex.Failures.Should().Contain(f => f.Contains("LockKey"));
        ex.Failures.Should().Contain(f => f.Contains("LockExpiry"));
    }

    [Theory]
    [InlineData("foo")]
    [InlineData(null)]
    public async Task ShouldAddOptionsCorrectlyWhenUsingDirectSettings(string? serviceKey)
    {
        // Act
        await using var sp = new ServiceCollection()
            .AddFusionCacheLeaderElection(b => b.WithSettings(_settings), serviceKey: serviceKey)
            .BuildServiceProvider();

        // Assert
        var actualSettings = sp.GetRequiredService<IOptionsMonitor<FusionCacheSettings>>()
            .Get(serviceKey);
        actualSettings.CacheFactory.Should().NotBeNull();
        actualSettings.CacheFactory = null;
        actualSettings.Should().BeEquivalentTo(_settings);
    }

    [Theory]
    [InlineData("foo")]
    [InlineData(null)]
    public async Task ShouldAddOptionsCorrectlyWhenUsingConfiguration(string? serviceKey)
    {
        // Arrange
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["LeaderElection:FusionCache:LockExpiry"] = _settings.LockExpiry.ToString(),
                    ["LeaderElection:FusionCache:LockKey"] = _settings.LockKey,
                    ["LeaderElection:Base:RenewInterval"] = _settings.RenewInterval.ToString(),
                    ["LeaderElection:Base:RetryInterval"] = _settings.RetryInterval.ToString(),
                    ["LeaderElection:Base:RetryBackoffFactor"] =
                        _settings.RetryBackoffFactor.ToString(),
                    ["LeaderElection:Base:RetryJitter"] = _settings.RetryJitter.ToString(),
                    ["LeaderElection:Base:MaxRetryInterval"] =
                        _settings.MaxRetryInterval.ToString(),
                }
            )
            .Build();

        // Act
        await using var sp = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(config)
            .AddFusionCacheLeaderElection(
                builder =>
                    builder
                        .WithConfiguration("LeaderElection:FusionCache")
                        .WithConfiguration(config.GetSection("LeaderElection:Base"))
                        .WithInstanceId(_settings.InstanceId)
                        .WithSettings(s =>
                            s.EnableGracefulShutdown = _settings.EnableGracefulShutdown
                        ),
                serviceKey
            )
            .BuildServiceProvider();

        // Assert
        var actualSettings = sp.GetRequiredService<IOptionsMonitor<FusionCacheSettings>>()
            .Get(serviceKey);
        actualSettings.CacheFactory.Should().NotBeNull();
        actualSettings.CacheFactory = null;
        actualSettings.Should().BeEquivalentTo(_settings);
    }

    [Theory]
    [InlineData("foo", true)]
    [InlineData("foo", false)]
    [InlineData(null, false)]
    public async Task ShouldSetRegisteredCacheFactory(string? serviceKey, bool useKeyedCache)
    {
        // Arrange
        var defaultSettings = new FusionCacheSettings();
        var mockCache = Mock.Of<IFusionCache>();

        // Act
        await using var sp = new ServiceCollection()
            .AddLogging()
            .AddKeyedSingleton(useKeyedCache ? serviceKey : null, mockCache)
            .AddFusionCacheLeaderElection(
                builder => builder.WithSettings(defaultSettings),
                serviceKey
            )
            .BuildServiceProvider();

        // Assert
        var options = sp.GetRequiredService<IOptionsMonitor<FusionCacheSettings>>().Get(serviceKey);
        options.CacheFactory.Should().NotBeNull();
        var actualCache = options.CacheFactory(defaultSettings);
        actualCache.Should().BeSameAs(mockCache);

        var leaderElection = sp.GetRequiredKeyedService<FusionCacheLeaderElection>(serviceKey);
        sp.GetRequiredKeyedService<ILeaderElection>(serviceKey).Should().BeSameAs(leaderElection);
    }

    [Theory]
    [InlineData("foo", true)]
    [InlineData("foo", false)]
    [InlineData(null, false)]
    public async Task ShouldUseRegisteredCacheWhenExplicitlyConfigured(
        string? serviceKey,
        bool useKeyedCache
    )
    {
        // Arrange
        var mockCache = Mock.Of<IFusionCache>();

        // Act
        await using var sp = new ServiceCollection()
            .AddLogging()
            .AddKeyedSingleton(useKeyedCache ? serviceKey : null, mockCache)
            .AddFusionCacheLeaderElection(builder => builder.WithRegisteredCache(), serviceKey)
            .BuildServiceProvider();

        // Assert
        var options = sp.GetRequiredService<IOptionsMonitor<FusionCacheSettings>>().Get(serviceKey);
        options.CacheFactory.Should().NotBeNull();
        var actualCache = options.CacheFactory(_settings);
        actualCache.Should().BeSameAs(mockCache);

        var leaderElection = sp.GetRequiredKeyedService<FusionCacheLeaderElection>(serviceKey);
        sp.GetRequiredKeyedService<ILeaderElection>(serviceKey).Should().BeSameAs(leaderElection);
    }

    [Theory]
    [InlineData("foo")]
    [InlineData(null)]
    public async Task ShouldAddServicesCorrectlyWhenUsingCacheInstance(string? serviceKey)
    {
        // Arrange
        var mockCache = Mock.Of<IFusionCache>();

        // Act
        await using var sp = new ServiceCollection()
            .AddLogging()
            .AddFusionCacheLeaderElection(builder => builder.WithCache(mockCache), serviceKey)
            .BuildServiceProvider();

        // Assert
        var options = sp.GetRequiredService<IOptionsMonitor<FusionCacheSettings>>().Get(serviceKey);
        options.CacheFactory.Should().NotBeNull();
        var actualCache = options.CacheFactory(_settings);
        actualCache.Should().BeSameAs(mockCache);

        var leaderElection = sp.GetRequiredKeyedService<FusionCacheLeaderElection>(serviceKey);
        sp.GetRequiredKeyedService<ILeaderElection>(serviceKey).Should().BeSameAs(leaderElection);
    }

    [Theory]
    [InlineData("foo")]
    [InlineData(null)]
    public async Task ShouldConfigureSettingsWithServiceProviderAndServiceKey(string? serviceKey)
    {
        // Arrange
        var mockCache = Mock.Of<IFusionCache>();
        string? capturedKey = null;

        // Act
        await using var sp = new ServiceCollection()
            .AddLogging()
            .AddSingleton(mockCache)
            .AddFusionCacheLeaderElection(
                builder =>
                    builder.WithSettings(
                        (opts, provider, key) =>
                        {
                            capturedKey = key;
                            opts.InstanceId = key ?? "default-instance";
                            opts.CacheFactory = _ => provider.GetRequiredService<IFusionCache>();
                        }
                    ),
                serviceKey
            )
            .BuildServiceProvider();

        // Assert
        var options = sp.GetRequiredService<IOptionsMonitor<FusionCacheSettings>>().Get(serviceKey);
        capturedKey.Should().Be(serviceKey);
        options.InstanceId.Should().Be(serviceKey ?? "default-instance");
    }

    [Fact]
    public async Task ShouldThrowWhenCacheFactoryReturnsNull()
    {
        // Arrange
        await using var sp = new ServiceCollection()
            .AddLogging()
            .AddFusionCacheLeaderElection(options => options.CacheFactory = _ => null!)
            .BuildServiceProvider();

        // Act & Assert
        var act = () => sp.GetRequiredService<ILeaderElection>();
        act.Should().Throw<InvalidOperationException>().WithMessage("*null*");
    }
}
