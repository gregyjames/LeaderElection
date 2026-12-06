using System.Net;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using LeaderElection.BlobStorage;

namespace LeaderElection.Tests;

public class BlobStorageLeaderElectionUnitTests
{
    [Fact]
    public async Task TryAcquireShouldReuseBlobClientAndSkipUploadWhenBlobExists()
    {
        // Arrange
        var factoryCalls = 0;
        var requests = new List<(RequestMethod Method, string Path, string? Query)>();
        var transport = new StubHttpTransport(req =>
        {
            requests.Add((req.Method, req.Uri.Path, req.Uri.Query));
            return new StubResponse(409, "Conflict").WithHeader(
                "x-ms-error-code",
                BlobErrorCode.LeaseAlreadyPresent.ToString()
            );
        });

        var clientOptions = new BlobClientOptions { Transport = transport };
        var settings = new BlobStorageSettings
        {
            BlobClientFactory = (_, _) =>
            {
                factoryCalls++;
                var client = new BlobClient(
                    new Uri("https://example.blob.core.windows.net/c/b"),
                    clientOptions
                );
                return Task.FromResult(client);
            },
            RetryInterval = TimeSpan.FromSeconds(5),
            RetryJitter = 0,
        };

        var timeProvider = new TrackingFakeTimeProvider();
        await using var sut = new BlobStorageLeaderElection(settings, timeProvider: timeProvider);

        // Act
        var before = timeProvider.TimerCreatedCount;
        await sut.StartAsync(TestContext.Current.CancellationToken);
        await timeProvider.WaitForTimerCreatedAsync(
            before + 1,
            TestContext.Current.CancellationToken
        );

        await timeProvider.AdvanceAndWaitAsync(
            settings.RetryInterval,
            TestContext.Current.CancellationToken
        );
        await timeProvider.AdvanceAndWaitAsync(
            settings.RetryInterval,
            TestContext.Current.CancellationToken
        );

        // Assert
        factoryCalls.Should().Be(1);
        requests.Should().HaveCount(3);
        requests
            .Should()
            .OnlyContain(r =>
                r.Method == RequestMethod.Put && r.Query != null && r.Query.Contains("comp=lease")
            );
    }

    [Fact]
    public async Task TryAcquireShouldCreateBlobAndRetryWhenBlobNotFound()
    {
        // Arrange
        var requests = new List<(RequestMethod Method, string Query)>();
        var callIndex = 0;
        var transport = new StubHttpTransport(req =>
        {
            requests.Add((req.Method, req.Uri.Query));
            callIndex++;
            return callIndex switch
            {
                1 => new StubResponse(404, "Not Found").WithHeader(
                    "x-ms-error-code",
                    BlobErrorCode.BlobNotFound.ToString()
                ),
                2 => new StubResponse(201, "Created"), // UploadAsync
                _ => new StubResponse(201, "Created").WithHeader(
                    "x-ms-lease-id",
                    Guid.NewGuid().ToString()
                ), // AcquireAsync retry
            };
        });

        var clientOptions = new BlobClientOptions { Transport = transport };
        var settings = new BlobStorageSettings
        {
            BlobClientFactory = (_, _) =>
                Task.FromResult(
                    new BlobClient(
                        new Uri("https://example.blob.core.windows.net/c/b"),
                        clientOptions
                    )
                ),
            EnableGracefulShutdown = false,
        };

        var timeProvider = new TrackingFakeTimeProvider();
        await using var sut = new BlobStorageLeaderElection(settings, timeProvider: timeProvider);

        // Act
        var before = timeProvider.TimerCreatedCount;
        await sut.StartAsync(TestContext.Current.CancellationToken);
        await timeProvider.WaitForTimerCreatedAsync(
            before + 1,
            TestContext.Current.CancellationToken
        );

        // Assert
        sut.IsLeader.Should().BeTrue();
        requests.Should().HaveCount(3);
        requests[0].Query.Should().Contain("comp=lease");
        requests[1].Query.Should().NotContain("comp=lease");
        requests[2].Query.Should().Contain("comp=lease");
    }

    [Fact]
    public async Task TryAcquireShouldInvalidateCachedBlobClientOnAuthFailure()
    {
        // Arrange
        var factoryCalls = 0;
        var callIndex = 0;
        var transport = new StubHttpTransport(_ =>
        {
            callIndex++;
            return callIndex == 1
                ? new StubResponse(401, "Unauthorized")
                : new StubResponse(201, "Created").WithHeader(
                    "x-ms-lease-id",
                    Guid.NewGuid().ToString()
                );
        });

        var clientOptions = new BlobClientOptions { Transport = transport };
        var settings = new BlobStorageSettings
        {
            BlobClientFactory = (_, _) =>
            {
                factoryCalls++;
                return Task.FromResult(
                    new BlobClient(
                        new Uri("https://example.blob.core.windows.net/c/b"),
                        clientOptions
                    )
                );
            },
            RetryInterval = TimeSpan.FromSeconds(5),
            RetryJitter = 0,
            EnableGracefulShutdown = false,
        };

        var timeProvider = new TrackingFakeTimeProvider();
        await using var sut = new BlobStorageLeaderElection(settings, timeProvider: timeProvider);

        // Act
        var before = timeProvider.TimerCreatedCount;
        await sut.StartAsync(TestContext.Current.CancellationToken);
        await timeProvider.WaitForTimerCreatedAsync(
            before + 1,
            TestContext.Current.CancellationToken
        );

        await timeProvider.AdvanceAndWaitAsync(
            settings.RetryInterval,
            TestContext.Current.CancellationToken
        );

        // Assert
        factoryCalls.Should().Be(2);
        sut.IsLeader.Should().BeTrue();
    }

    private sealed class StubHttpTransport(Func<Request, Response> handler) : HttpPipelineTransport
    {
        public override Request CreateRequest() => new StubRequest();

        public override void Process(HttpMessage message) =>
            message.Response = handler(message.Request);

        public override ValueTask ProcessAsync(HttpMessage message)
        {
            message.Response = handler(message.Request);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StubRequest : Request
    {
        private readonly Dictionary<string, List<string>> _headers = new(
            StringComparer.OrdinalIgnoreCase
        );

        public override string ClientRequestId { get; set; } = Guid.NewGuid().ToString();

        protected override void SetHeader(string name, string value) => _headers[name] = [value];

        protected override void AddHeader(string name, string value)
        {
            if (!_headers.TryGetValue(name, out var list))
            {
                list = [];
                _headers[name] = list;
            }
            list.Add(value);
        }

        protected override bool TryGetHeader(string name, out string value)
        {
            if (_headers.TryGetValue(name, out var list) && list.Count > 0)
            {
                value = list[0];
                return true;
            }
            value = string.Empty;
            return false;
        }

        protected override bool TryGetHeaderValues(string name, out IEnumerable<string> values)
        {
            if (_headers.TryGetValue(name, out var list))
            {
                values = list;
                return true;
            }
            values = [];
            return false;
        }

        protected override bool ContainsHeader(string name) => _headers.ContainsKey(name);

        protected override bool RemoveHeader(string name) => _headers.Remove(name);

        protected override IEnumerable<HttpHeader> EnumerateHeaders() =>
            _headers.SelectMany(kvp => kvp.Value.Select(v => new HttpHeader(kvp.Key, v)));

        public override void Dispose() { }
    }

    private sealed class StubResponse(int status, string reasonPhrase) : Response
    {
        private readonly Dictionary<string, List<string>> _headers = new(
            StringComparer.OrdinalIgnoreCase
        );

        public override int Status => status;
        public override string ReasonPhrase => reasonPhrase;
        public override Stream? ContentStream { get; set; }
        public override string ClientRequestId { get; set; } = string.Empty;

        public StubResponse WithHeader(string name, string value)
        {
            _headers[name] = [value];
            return this;
        }

        protected override bool ContainsHeader(string name) => _headers.ContainsKey(name);

        protected override IEnumerable<HttpHeader> EnumerateHeaders() =>
            _headers.SelectMany(kvp => kvp.Value.Select(v => new HttpHeader(kvp.Key, v)));

        protected override bool TryGetHeader(string name, out string value)
        {
            if (_headers.TryGetValue(name, out var list) && list.Count > 0)
            {
                value = list[0];
                return true;
            }
            value = string.Empty;
            return false;
        }

        protected override bool TryGetHeaderValues(string name, out IEnumerable<string> values)
        {
            if (_headers.TryGetValue(name, out var list))
            {
                values = list;
                return true;
            }
            values = [];
            return false;
        }

        public override void Dispose() { }
    }
}
