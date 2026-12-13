using Microsoft.Extensions.Time.Testing;

namespace W4k.Extensions.Configuration.Aws.SecretsManager;

public class SecretsManagerPollingWatcherShould
{
    private readonly FakeTimeProvider _timeProvider = new(DateTimeOffset.Now);

    [Test]
    public async Task ThrowWhenStartedTwice()
    {
        // arrange
        var interval = TimeSpan.FromMinutes(5);

        var provider = ISecretsManagerConfigurationProvider.Mock();
        var watcher = new SecretsManagerPollingWatcher(interval, _timeProvider);

        // act & assert
        watcher.StartWatching(provider);
        await Assert.That(() => watcher.StartWatching(provider)).ThrowsExactly<InvalidOperationException>();
    }

    [Test]
    public async Task ExecuteReloadAfterInterval()
    {
        // arrange
        var interval = TimeSpan.FromMinutes(5);

        var provider = ISecretsManagerConfigurationProvider.Mock();
        var watcher = new SecretsManagerPollingWatcher(interval, _timeProvider);

        // act
        watcher.StartWatching(provider);

        // assert
        // 1st refresh
        _timeProvider.Advance(interval.Add(TimeSpan.FromSeconds(1)));
        provider.Reload().WasCalled(Times.Once);

        // 2nd refresh
        _timeProvider.Advance(interval.Add(TimeSpan.FromSeconds(1)));
        provider.Reload().WasCalled(Times.Exactly(2));
    }

    [Test]
    public async Task NotSwallowException()
    {
        // arrange
        var interval = TimeSpan.FromMinutes(5);

        var provider = ISecretsManagerConfigurationProvider.Mock();
        provider.Reload().Throws(new InvalidOperationException("Test exception"));

        var watcher = new SecretsManagerPollingWatcher(interval, _timeProvider);

        // act
        watcher.StartWatching(provider);

        // assert
        await Assert.That(() => _timeProvider.Advance(interval.Add(TimeSpan.FromSeconds(1)))).ThrowsExactly<InvalidOperationException>();
    }

    [Test]
    public async Task NotExecuteReloadAfterSopped()
    {
        // arrange
        var interval = TimeSpan.FromMinutes(5);

        var provider = ISecretsManagerConfigurationProvider.Mock();
        var watcher = new SecretsManagerPollingWatcher(interval, _timeProvider);

        // act & assert
        watcher.StartWatching(provider);

        // 1st refresh
        _timeProvider.Advance(interval.Add(TimeSpan.FromSeconds(1)));
        provider.Reload().WasCalled(Times.Once);

        // stop watching
        watcher.StopWatching();

        // 2nd refresh should not be called
        _timeProvider.Advance(interval.Add(TimeSpan.FromSeconds(1)));
        provider.Reload().WasCalled(Times.Once);
    }

    [Test]
    public async Task ThrowWhenMaxJitterIsNegative()
    {
        // arrange
        var interval = TimeSpan.FromMinutes(5);
        var maxJitter = TimeSpan.FromSeconds(-1);

        // act & assert
        await Assert.That(() => new SecretsManagerPollingWatcher(interval, maxJitter, _timeProvider))
            .ThrowsExactly<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ExecuteReloadWithinJitterWindow()
    {
        // arrange
        var interval = TimeSpan.FromMinutes(5);
        var maxJitter = TimeSpan.FromMinutes(1);

        var provider = ISecretsManagerConfigurationProvider.Mock();
        var watcher = new SecretsManagerPollingWatcher(interval, maxJitter, _timeProvider);

        // act
        watcher.StartWatching(provider);

        // assert
        // jitter is non-negative, no reload before interval
        _timeProvider.Advance(interval.Subtract(TimeSpan.FromSeconds(1)));
        provider.Reload().WasCalled(Times.Exactly(0));

        // 1st refresh: due time within [interval, interval + maxJitter]
        _timeProvider.Advance(maxJitter.Add(TimeSpan.FromSeconds(1)));
        provider.Reload().WasCalled(Times.Once);

        // 2nd refresh: rescheduled with fresh jitter
        _timeProvider.Advance(interval.Add(maxJitter));
        provider.Reload().WasCalled(Times.Exactly(2));

        // 3rd refresh: rescheduling continues
        _timeProvider.Advance(interval.Add(maxJitter));
        provider.Reload().WasCalled(Times.Exactly(3));
    }

    [Test]
    public async Task ThrowWhenProviderIsNull()
    {
        // arrange
        using var watcher = new SecretsManagerPollingWatcher(TimeSpan.FromMinutes(5), _timeProvider);

        // act & assert
        await Assert.That(() => watcher.StartWatching(null!)).ThrowsExactly<ArgumentNullException>();
    }

    [Test]
    public async Task ThrowObjectDisposedWhenStartedAfterDispose()
    {
        // arrange
        var provider = ISecretsManagerConfigurationProvider.Mock();
        var watcher = new SecretsManagerPollingWatcher(TimeSpan.FromMinutes(5), _timeProvider);
        watcher.StartWatching(provider);

        // act
        watcher.Dispose();

        // assert
        await Assert.That(() => watcher.StartWatching(provider)).ThrowsExactly<ObjectDisposedException>();
    }

    [Test]
    public async Task ThrowObjectDisposedWhenStartedAfterDisposeAsync()
    {
        // arrange
        var provider = ISecretsManagerConfigurationProvider.Mock();
        var watcher = new SecretsManagerPollingWatcher(TimeSpan.FromMinutes(5), _timeProvider);

        // act
        await watcher.DisposeAsync();

        // assert
        await Assert.That(() => watcher.StartWatching(provider)).ThrowsExactly<ObjectDisposedException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NotExecuteReloadAfterDispose(bool asyncDispose)
    {
        // arrange
        var interval = TimeSpan.FromMinutes(5);
        var provider = ISecretsManagerConfigurationProvider.Mock();
        var watcher = new SecretsManagerPollingWatcher(interval, _timeProvider);
        watcher.StartWatching(provider);

        // act
        if (asyncDispose)
        {
            await watcher.DisposeAsync();
            await watcher.DisposeAsync();
        }
        else
        {
            watcher.Dispose();
            watcher.Dispose();
        }

        watcher.StopWatching();
        _timeProvider.Advance(interval * 3);

        // assert
        provider.Reload().WasCalled(Times.Exactly(0));
    }

    [Test]
    public async Task NotExecuteReloadAgainWhenDisposedFromReloadCallback()
    {
        // arrange
        var interval = TimeSpan.FromMinutes(5);
        SecretsManagerPollingWatcher? watcher = null;

        var reloadCalls = 0;
        var provider = ISecretsManagerConfigurationProvider.Mock();
        provider.Reload().Callback(() =>
        {
            reloadCalls++;
            watcher!.Dispose();
        });

        watcher = new SecretsManagerPollingWatcher(interval, _timeProvider);
        watcher.StartWatching(provider);

        // act
        _timeProvider.Advance(interval.Add(TimeSpan.FromSeconds(1)));
        _timeProvider.Advance(interval * 3);

        // assert
        await Assert.That(reloadCalls).IsEqualTo(1);
    }

    [Test]
    public async Task AllowOnlyOneOfConcurrentStarts()
    {
        // arrange
        var guard = TimeSpan.FromSeconds(5);
        var time = new BlockingTimeProvider();
        var provider = ISecretsManagerConfigurationProvider.Mock().Object;
        using var watcher = new SecretsManagerPollingWatcher(TimeSpan.FromMinutes(5), time);

        // act
        var first = Task.Run(() => watcher.StartWatching(provider));
        await time.Entered.Task.WaitAsync(guard);

        var second = Task.Run(() => watcher.StartWatching(provider));
        time.Release.TrySetResult();

        await first.WaitAsync(guard);
        var ex = await Assert.That(async () => await second.WaitAsync(guard)).ThrowsExactly<InvalidOperationException>();

        // assert
        await Assert.That(ex!.Message).Contains("already started");
        await Assert.That(time.CreatedTimers).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DisposeTimerWhenDisposedConcurrentlyWithStart(bool asyncDispose)
    {
        // arrange
        var guard = TimeSpan.FromSeconds(5);
        var interval = TimeSpan.FromMinutes(5);
        var time = new BlockingTimeProvider();
        var provider = ISecretsManagerConfigurationProvider.Mock();
        var watcher = new SecretsManagerPollingWatcher(interval, time);

        // act
        var start = Task.Run(() => watcher.StartWatching(provider));
        await time.Entered.Task.WaitAsync(guard);

        var dispose = asyncDispose
            ? Task.Run(async () => await watcher.DisposeAsync())
            : Task.Run(watcher.Dispose);

        time.Release.TrySetResult();

        await start.WaitAsync(guard);
        await dispose.WaitAsync(guard);

        time.Inner.Advance(interval * 3);

        // assert
        await Assert.That(time.CreatedTimers).IsEqualTo(1);
        await Assert.That(time.DisposedTimers).IsEqualTo(1);
        provider.Reload().WasCalled(Times.Exactly(0));
        await Assert.That(() => watcher.StartWatching(provider)).ThrowsExactly<ObjectDisposedException>();
    }

    private sealed class BlockingTimeProvider : TimeProvider
    {
        private int _createdTimers;
        private int _disposedTimers;

        public FakeTimeProvider Inner { get; } = new(DateTimeOffset.UtcNow);

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int CreatedTimers => Volatile.Read(ref _createdTimers);

        public int DisposedTimers => Volatile.Read(ref _disposedTimers);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Entered.TrySetResult();
            Release.Task.Wait(TimeSpan.FromSeconds(5));

            Interlocked.Increment(ref _createdTimers);
            return new TrackingTimer(Inner.CreateTimer(callback, state, dueTime, period), () => Interlocked.Increment(ref _disposedTimers));
        }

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