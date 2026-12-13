using Amazon;
using Amazon.Runtime;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace W4k.Extensions.Configuration.Aws.SecretsManager;

public class SecretsManagerConfigurationProviderDisposalShould
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    private static GetSecretValueResponse FirstSecret => new()
    {
        VersionId = "d6d1b757d46d449d1835a10869dfb9d1",
        SecretString = """{ "Key": "one" }""",
    };

    private static GetSecretValueResponse SecondSecret => new()
    {
        VersionId = "d6d1b757d46d449d1835a10869dfb9d2",
        SecretString = """{ "Key": "two" }""",
    };

    [Test]
    public async Task StopPollingAndDisposeTimerWhenConfigurationRootIsDisposed()
    {
        // arrange
        var time = new TrackingTimeProvider();
        var client = new FakeSecretsClient((_, _) => Task.FromResult(FirstSecret));

        var root = new ConfigurationBuilder()
            .AddSecretsManager("le-secret", b => b.WithSecretsManager(client).WithPollingWatcher(Interval, time))
            .Build();

        time.Inner.Advance(Interval + TimeSpan.FromSeconds(1));
        await Assert.That(client.Calls).IsEqualTo(2);
        await Assert.That(time.TimerDisposeCalls).IsEqualTo(0);

        // act
        ((IDisposable)root).Dispose();
        time.Inner.Advance(Interval * 3);

        // assert
        await Assert.That(client.Calls).IsEqualTo(2);
        await Assert.That(time.TimerDisposeCalls).IsEqualTo(1);
    }

    [Test]
    public async Task StopPollingWhenConfigurationManagerIsDisposed()
    {
        // arrange
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var client = new FakeSecretsClient((_, _) => Task.FromResult(FirstSecret));

        var manager = new ConfigurationManager();
        manager.AddSecretsManager("le-secret", (_, b) => b.WithSecretsManager(client).WithPollingWatcher(Interval, time));

        time.Advance(Interval + TimeSpan.FromSeconds(1));
        await Assert.That(client.Calls).IsEqualTo(2);

        // act
        manager.Dispose();
        time.Advance(Interval * 3);

        // assert
        await Assert.That(client.Calls).IsEqualTo(2);
    }

    [Test]
    public async Task StopButNotDisposeCallerSuppliedWatcher()
    {
        // arrange
        var watcher = new WatcherLifetimeShould.RecordingWatcher();
        var client = new FakeSecretsClient((_, _) => Task.FromResult(FirstSecret));

        var root = new ConfigurationBuilder()
            .AddSecretsManager("le-secret", b => b.WithSecretsManager(client).WithConfigurationWatcher(watcher))
            .Build();

        // act
        ((IDisposable)root).Dispose();

        // assert
        await Assert.That(watcher.StartCalls).IsEqualTo(1);
        await Assert.That(watcher.StopCalls).IsEqualTo(1);
        await Assert.That(watcher.DisposeCalls).IsEqualTo(0);
    }

    [Test]
    public async Task StartWatcherOnlyOnceWhenConfigurationRootIsReloaded()
    {
        // arrange
        var watcher = new WatcherLifetimeShould.RecordingWatcher();
        var client = new FakeSecretsClient((_, _) => Task.FromResult(FirstSecret));

        using var root = (ConfigurationRoot)new ConfigurationBuilder()
            .AddSecretsManager("le-secret", b => b.WithSecretsManager(client).WithConfigurationWatcher(watcher))
            .Build();

        // act
        root.Reload();

        // assert
        await Assert.That(watcher.StartCalls).IsEqualTo(1);
        await Assert.That(root["Key"]).IsEqualTo("one");
    }

    [Test]
    public async Task StartWatcherOnceAfterIgnoredInitialFailureResolvesOnLaterLoad()
    {
        // arrange
        var watcher = new WatcherLifetimeShould.RecordingWatcher();
        var client = new FakeSecretsClient((call, _) => call == 1
            ? throw new ResourceNotFoundException("missing")
            : Task.FromResult(FirstSecret));

        var source = new SecretsManagerConfigurationSource
        {
            SecretName = "le-secret",
            SecretsManager = client,
            ConfigurationWatcher = watcher,
            OnLoadException = ctx => ctx.Ignore = true,
        };

        using var provider = new SecretsManagerConfigurationProvider(source);

        // act
        provider.Load();
        await Assert.That(watcher.StartCalls).IsEqualTo(0);

        provider.Load();
        provider.Load();

        // assert
        await Assert.That(watcher.StartCalls).IsEqualTo(1);
    }

    [Test]
    public async Task CaptureWatcherAtProviderConstruction()
    {
        // arrange
        var original = new WatcherLifetimeShould.RecordingWatcher();
        var replacement = new WatcherLifetimeShould.RecordingWatcher();

        var source = new SecretsManagerConfigurationSource
        {
            SecretName = "le-secret",
            SecretsManager = new FakeSecretsClient((_, _) => Task.FromResult(FirstSecret)),
            ConfigurationWatcher = original,
        };

        var provider = new SecretsManagerConfigurationProvider(source);
        source.ConfigurationWatcher = replacement;

        // act
        provider.Load();
        provider.Dispose();

        // assert
        await Assert.That(original.StartCalls).IsEqualTo(1);
        await Assert.That(original.StopCalls).IsEqualTo(1);
        await Assert.That(replacement.StartCalls).IsEqualTo(0);
    }

    [Test]
    public async Task IgnoreReloadAfterDispose()
    {
        // arrange
        var client = new FakeSecretsClient((_, _) => Task.FromResult(FirstSecret));
        var provider = new SecretsManagerConfigurationProvider(
            new SecretsManagerConfigurationSource { SecretName = "le-secret", SecretsManager = client });

        provider.Load();
        var reloadToken = provider.GetReloadToken();
        provider.Dispose();

        // act
        provider.Reload();

        // assert
        await Assert.That(client.Calls).IsEqualTo(1);
        await Assert.That(reloadToken.HasChanged).IsFalse();
    }

    [Test]
    public async Task ThrowObjectDisposedOnLoadAfterDispose()
    {
        // arrange
        var client = new FakeSecretsClient((_, _) => Task.FromResult(FirstSecret));
        var provider = new SecretsManagerConfigurationProvider(
            new SecretsManagerConfigurationSource { SecretName = "le-secret", SecretsManager = client });

        provider.Load();
        provider.Dispose();

        // act & assert
        await Assert.That(() => provider.Load()).ThrowsExactly<ObjectDisposedException>();
        await Assert.That(client.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task CancelInFlightReloadAndUnblockJoiningWatcherOnDispose()
    {
        // arrange
        var fetchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reloadErrors = 0;

        var client = new FakeSecretsClient(async (call, ct) =>
        {
            if (call == 1)
            {
                return FirstSecret;
            }

            fetchEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return SecondSecret;
        });

        Task? worker = null;
        var stopJoinedWorker = false;
        var watcher = new WatcherLifetimeShould.RecordingWatcher
        {
            OnStart = p => worker = Task.Run(p.Reload),
            OnStop = () => stopJoinedWorker = worker!.Wait(HangGuard),
        };

        var source = new SecretsManagerConfigurationSource
        {
            SecretName = "le-secret",
            SecretsManager = client,
            ConfigurationWatcher = watcher,
            OnReloadException = _ => Interlocked.Increment(ref reloadErrors),
        };

        var provider = new SecretsManagerConfigurationProvider(source);
        provider.Load();
        await fetchEntered.Task.WaitAsync(HangGuard);

        // act
        await Task.Run(provider.Dispose).WaitAsync(HangGuard);
        await worker!.WaitAsync(HangGuard);

        // assert
        await Assert.That(stopJoinedWorker).IsTrue();
        await Assert.That(reloadErrors).IsEqualTo(0);
        await Assert.That(watcher.StopCalls).IsEqualTo(1);
        await Assert.That(provider.CurrentVersionId).IsEqualTo(FirstSecret.VersionId);
    }

    [Test]
    public async Task ExposeAndDisposePollingWatcherConfiguredViaBuilderEvenWhenNeverStarted()
    {
        // arrange
        var client = new FakeSecretsClient((_, _) => Task.FromResult(FirstSecret));
        var startedSource = new SecretsManagerConfigurationBuilder("le-secret")
            .WithSecretsManager(client)
            .WithPollingWatcher(Interval, new FakeTimeProvider())
            .Build();

        var startedWatcher = startedSource.ConfigurationWatcher as SecretsManagerPollingWatcher;
        await Assert.That(startedWatcher).IsNotNull();

        var startedProvider = new SecretsManagerConfigurationProvider(startedSource);
        startedProvider.Load();

        var unstartedSource = new SecretsManagerConfigurationBuilder("le-secret")
            .WithSecretsManager(new FakeSecretsClient((_, _) => throw new ResourceNotFoundException("missing")))
            .WithPollingWatcher(Interval, new FakeTimeProvider())
            .OnLoadException(ctx => ctx.Ignore = true)
            .Build();

        var unstartedWatcher = unstartedSource.ConfigurationWatcher as SecretsManagerPollingWatcher;
        await Assert.That(unstartedWatcher).IsNotNull();

        var unstartedProvider = new SecretsManagerConfigurationProvider(unstartedSource);
        unstartedProvider.Load();

        // act
        startedProvider.Dispose();
        unstartedProvider.Dispose();

        // assert
        await Assert.That(() => startedWatcher!.StartWatching(startedProvider)).ThrowsExactly<ObjectDisposedException>();
        await Assert.That(() => unstartedWatcher!.StartWatching(unstartedProvider)).ThrowsExactly<ObjectDisposedException>();
    }

    [Test]
    public async Task SkipPublishingWhenReloadFetchCompletesAfterDispose()
    {
        // arrange
        var fetchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var client = new FakeSecretsClient(async (call, _) =>
        {
            if (call == 1)
            {
                return FirstSecret;
            }

            fetchEntered.TrySetResult();
            await releaseFetch.Task.WaitAsync(HangGuard);
            return SecondSecret;
        });

        var source = new SecretsManagerConfigurationSource
        {
            SecretName = "le-secret",
            SecretsManager = client,
        };

        var provider = new SecretsManagerConfigurationProvider(source);
        provider.Load();
        var reloadToken = provider.GetReloadToken();

        var reloadTask = Task.Run(provider.Reload);
        await fetchEntered.Task.WaitAsync(HangGuard);

        // act
        provider.Dispose();
        releaseFetch.SetResult();
        await reloadTask.WaitAsync(HangGuard);

        // assert
        await Assert.That(provider.CurrentVersionId).IsEqualTo(FirstSecret.VersionId);
        await Assert.That(reloadToken.HasChanged).IsFalse();
        await Assert.That(provider.TryGet("Key", out var value)).IsTrue();
        await Assert.That(value).IsEqualTo("one");
    }

    [Test]
    public async Task NotSwallowNonCancellationExceptionDuringReloadWhenDisposed()
    {
        // arrange
        var fetchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reloadErrors = 0;

        var client = new FakeSecretsClient(async (call, _) =>
        {
            if (call == 1)
            {
                return FirstSecret;
            }

            fetchEntered.TrySetResult();
            await releaseFetch.Task.WaitAsync(HangGuard);
            throw new InvalidOperationException("unexpected failure");
        });

        var source = new SecretsManagerConfigurationSource
        {
            SecretName = "le-secret",
            SecretsManager = client,
            OnReloadException = _ => Interlocked.Increment(ref reloadErrors),
        };

        var provider = new SecretsManagerConfigurationProvider(source);
        provider.Load();

        var reloadTask = Task.Run(provider.Reload);
        await fetchEntered.Task.WaitAsync(HangGuard);

        // act
        provider.Dispose();
        releaseFetch.SetResult();
        var ex = await Assert.That(async () => await reloadTask.WaitAsync(HangGuard)).ThrowsExactly<SecretRetrievalException>();

        // assert
        await Assert.That(ex!.InnerException).IsTypeOf<InvalidOperationException>();
        await Assert.That(reloadErrors).IsEqualTo(1);
    }

    [Test]
    public async Task HandleExceptionNormallyWhenReloadNotificationThrowsWithoutDisposal()
    {
        // arrange
        var client = new FakeSecretsClient((_, _) => Task.FromResult(FirstSecret));
        var provider = new SecretsManagerConfigurationProvider(
            new SecretsManagerConfigurationSource { SecretName = "le-secret", SecretsManager = client });

        _ = provider.GetReloadToken().RegisterChangeCallback(
            _ => throw new InvalidOperationException("notification failed"),
            null);

        // act
        var ex = await Assert.That(() => provider.Load()).ThrowsExactly<SecretRetrievalException>();

        // assert
        var aggregate = await Assert.That(ex!.InnerException).IsTypeOf<AggregateException>();
        await Assert.That(aggregate!.InnerException).IsTypeOf<InvalidOperationException>();
    }

    [Test]
    public async Task ResetReloadGuardWhenLoggerCreationThrows()
    {
        // arrange
        var loggerFactory = ILoggerFactory.Mock();
        loggerFactory
            .CreateLogger(Any<string>())
            .Returns(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
            .Then()
            .Throws(new ObjectDisposedException("LoggerFactory"))
            .Then()
            .Returns(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        var client = new FakeSecretsClient((call, _) => Task.FromResult(call == 1 ? FirstSecret : SecondSecret));
        var source = new SecretsManagerConfigurationSource
        {
            SecretName = "le-secret",
            SecretsManager = client,
            LoggerFactory = loggerFactory.Object,
        };

        using var provider = new SecretsManagerConfigurationProvider(source);
        provider.Load();

        // act
        await Assert.That(() => provider.Reload()).ThrowsExactly<SecretRetrievalException>();
        provider.Reload();

        // assert
        await Assert.That(provider.CurrentVersionId).IsEqualTo(SecondSecret.VersionId);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task DisposePollingWatcherForAllBuilderOverloads(int overload)
    {
        // arrange
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var client = new FakeSecretsClient((_, _) => Task.FromResult(FirstSecret));
        var builder = new SecretsManagerConfigurationBuilder("le-secret")
            .WithSecretsManager(client);

        _ = overload switch
        {
            0 => builder.WithPollingWatcher(Interval),
            1 => builder.WithPollingWatcher(Interval, time),
            2 => builder.WithPollingWatcher(Interval, TimeSpan.FromSeconds(5)),
            3 => builder.WithPollingWatcher(Interval, TimeSpan.FromSeconds(5), time),
            _ => throw new ArgumentOutOfRangeException(nameof(overload)),
        };

        var source = builder.Build();
        var watcher = source.ConfigurationWatcher as SecretsManagerPollingWatcher;
        await Assert.That(watcher).IsNotNull();

        var provider = new SecretsManagerConfigurationProvider(source);
        provider.Load();

        // act
        provider.Dispose();

        // assert
        await Assert.That(() => watcher!.StartWatching(provider)).ThrowsExactly<ObjectDisposedException>();
    }

    [Test]
    public async Task NotStartPollingWhenWatcherIsClearedBeforeProviderCreation()
    {
        // arrange
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var client = new FakeSecretsClient((_, _) => Task.FromResult(FirstSecret));
        var source = new SecretsManagerConfigurationBuilder("le-secret")
            .WithSecretsManager(client)
            .WithPollingWatcher(Interval, time)
            .Build();

        source.ConfigurationWatcher = null;

        // act
        using var provider = new SecretsManagerConfigurationProvider(source);
        provider.Load();
        time.Advance(Interval * 3);

        // assert
        await Assert.That(client.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task AllowCrossThreadReloadDuringWatcherStart()
    {
        // arrange
        var watcher = new WatcherLifetimeShould.RecordingWatcher
        {
            OnStart = p => Task.Run(p.Reload).WaitAsync(HangGuard).GetAwaiter().GetResult(),
        };

        var client = new FakeSecretsClient((call, _) => Task.FromResult(call == 1 ? FirstSecret : SecondSecret));
        var source = new SecretsManagerConfigurationSource
        {
            SecretName = "le-secret",
            SecretsManager = client,
            ConfigurationWatcher = watcher,
        };

        using var provider = new SecretsManagerConfigurationProvider(source);

        // act
        await Task.Run(provider.Load).WaitAsync(HangGuard);

        // assert
        await Assert.That(client.Calls).IsEqualTo(2);
        await Assert.That(provider.CurrentVersionId).IsEqualTo(SecondSecret.VersionId);
        await Assert.That(provider.TryGet("Key", out var value)).IsTrue();
        await Assert.That(value).IsEqualTo("two");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReleaseWatcherWhenCancellationCallbackThrowsDuringDispose(bool libraryOwned)
    {
        // arrange
        var fetchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var client = new FakeSecretsClient(async (call, ct) =>
        {
            if (call == 1)
            {
                return FirstSecret;
            }

            await using var registration = ct.Register(() => throw new InvalidOperationException("cancel callback failed"));
            fetchEntered.TrySetResult();

            await releaseFetch.Task.WaitAsync(HangGuard);
            throw new OperationCanceledException(ct);
        });

        var watcher = new WatcherLifetimeShould.RecordingWatcher();
        var source = new SecretsManagerConfigurationSource
        {
            SecretName = "le-secret",
            SecretsManager = client,
        };

        if (libraryOwned)
        {
            source.SetOwnedConfigurationWatcher(watcher);
        }
        else
        {
            source.ConfigurationWatcher = watcher;
        }

        var provider = new SecretsManagerConfigurationProvider(source);
        provider.Load();

        var reloadTask = Task.Run(provider.Reload);
        await fetchEntered.Task.WaitAsync(HangGuard);

        // act
        try
        {
            await Assert.That(() => provider.Dispose()).ThrowsExactly<AggregateException>();
        }
        finally
        {
            releaseFetch.TrySetResult();
        }

        await reloadTask.WaitAsync(HangGuard);

        // assert
        await Assert.That(watcher.StopCalls).IsEqualTo(1);
        await Assert.That(watcher.DisposeCalls).IsEqualTo(libraryOwned ? 1 : 0);
    }

    private sealed class FakeSecretsClient : AmazonSecretsManagerClient
    {
        private readonly Func<int, CancellationToken, Task<GetSecretValueResponse>> _handler;
        private int _calls;

        public FakeSecretsClient(Func<int, CancellationToken, Task<GetSecretValueResponse>> handler)
            : base(new AnonymousAWSCredentials(), new AmazonSecretsManagerConfig { RegionEndpoint = RegionEndpoint.USEast1 })
        {
            _handler = handler;
        }

        public int Calls => Volatile.Read(ref _calls);

        public override Task<GetSecretValueResponse> GetSecretValueAsync(
            GetSecretValueRequest request,
            CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            return _handler(call, cancellationToken);
        }
    }

    private sealed class TrackingTimeProvider : TimeProvider
    {
        private int _timerDisposeCalls;

        public FakeTimeProvider Inner { get; } = new(DateTimeOffset.UtcNow);

        public int TimerDisposeCalls => Volatile.Read(ref _timerDisposeCalls);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new TrackingTimer(Inner.CreateTimer(callback, state, dueTime, period), () => Interlocked.Increment(ref _timerDisposeCalls));

        private sealed class TrackingTimer(ITimer inner, Action onDispose) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

            public void Dispose()
            {
                onDispose();
                inner.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                onDispose();
                return inner.DisposeAsync();
            }
        }
    }
}