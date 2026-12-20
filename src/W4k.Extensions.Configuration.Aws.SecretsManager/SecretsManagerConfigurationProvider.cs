using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using W4k.Extensions.Configuration.Aws.SecretsManager.Diagnostics;

namespace W4k.Extensions.Configuration.Aws.SecretsManager;

/// <summary>
/// AWS Secrets Manager configuration provider.
/// </summary>
/// <remarks>
/// Disposing the provider (which configuration roots do on their own disposal) cancels any secret fetch in progress
/// and stops the configuration watcher. A watcher created by the library (via
/// <see cref="SecretsManagerConfigurationBuilder.WithPollingWatcher(TimeSpan)"/>) is also disposed;
/// a caller-supplied watcher is only stopped.
/// </remarks>
public sealed class SecretsManagerConfigurationProvider : ConfigurationProvider, ISecretsManagerConfigurationProvider, IDisposable
{
    private const string SecretIdTagName = "aws.secretsmanager.secret.id";
    private const string VersionIdTagName = "aws.secretsmanager.secret.version_id";

    private readonly SecretFetcher _secretFetcher;
    private readonly WatcherLifetime? _watcher;

    // has no timer or WaitHandle and is cancel-only so concurrent FetchSecret calls reading its token never race Dispose()
    private readonly CancellationTokenSource _disposeCts = new();

    private int _disposed;
    private int _reloadInProgress;
    private string? _currentSecretVersionId;
    private long _lastLoadedUtcTicks;

    /// <summary>
    /// Initializes a new instance of the <see cref="SecretsManagerConfigurationProvider"/> class.
    /// </summary>
    /// <param name="source">The <see cref="SecretsManagerConfigurationSource"/>.</param>
    public SecretsManagerConfigurationProvider(SecretsManagerConfigurationSource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        _secretFetcher = new SecretFetcher(source.SecretsManager);
        _watcher = WatcherLifetime.From(source);
        Source = source;
    }

    /// <summary>
    /// Gets associated <see cref="SecretsManagerConfigurationSource"/>.
    /// </summary>
    public SecretsManagerConfigurationSource Source { get; }

    /// <summary>
    /// Gets version id of the last successfully loaded secret,
    /// <see langword="null"/> when the secret has not been loaded yet.
    /// </summary>
    public string? CurrentVersionId => Volatile.Read(ref _currentSecretVersionId);

    /// <summary>
    /// Gets UTC timestamp of the last successful load,
    /// <see langword="null"/> when the secret has not been loaded yet.
    /// </summary>
    /// <remarks>
    /// A skipped reload (secret version unchanged) does not update the timestamp.
    /// </remarks>
    public DateTimeOffset? LastLoadedAt
    {
        get
        {
            var utcTicks = Volatile.Read(ref _lastLoadedUtcTicks);
            return utcTicks == 0
                ? null
                : new DateTimeOffset(utcTicks, TimeSpan.Zero);
        }
    }

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <inheritdoc/>
    public override string ToString() => $"{nameof(SecretsManagerConfigurationProvider)}: {Source.SecretName}";

    /// <summary>
    /// Stops the configuration watcher and cancels any secret fetch in progress.
    /// </summary>
    /// <remarks>
    /// Disposal is final and idempotent, and does not wait for an in-flight load or reload to finish.
    /// The watcher is stopped only if it was started by this provider, and disposed only if created by the library.
    /// </remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _disposeCts.Cancel();
        }
        finally
        {
            _watcher?.Dispose();
        }
    }

    /// <inheritdoc cref="ConfigurationProvider.Load"/>
    /// <exception cref="ObjectDisposedException">Thrown when the provider has been disposed.</exception>
    public override void Load()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        var secretName = Source.SecretName;
        var secretVersion = Source.Version;
        var secretProcessor = Source.Processor;

        using var activity = ActivityDescriptors.Source.StartActivity(ActivityDescriptors.LoadActivityName);
        activity?.SetTag(SecretIdTagName, secretName);

        var secretIdTag = new KeyValuePair<string, object?>(SecretIdTagName, secretName);
        MeterDescriptors.Loads.Add(1, secretIdTag);

        ILogger? logger = null;

        try
        {
            logger = Source.LoggerFactory.CreateLogger<SecretsManagerConfigurationProvider>();

            var secret = FetchSecret(secretName, secretVersion);
            activity?.SetTag(VersionIdTagName, secret.VersionId);

            var data = secretProcessor.GetConfigurationData(Source, secret.Value);
            SetData(versionId: secret.VersionId, data: data);

            activity?
                .AddEvent(new ActivityEvent("loaded"))
                .SetStatus(ActivityStatusCode.Ok, "Secret loaded");

            logger.SecretLoaded(secretName, secret.VersionId);

            // requires initial load to succeed (even when secret is optional)
            if (!IsDisposed)
            {
                _watcher?.EnsureStarted(this);
            }
        }
        catch (Exception ex)
        {
            MeterDescriptors.LoadFailures.Add(1, secretIdTag);

            activity?
                .AddException(ex)
                .SetStatus(ActivityStatusCode.Error, "Error loading secret");

            logger?.FailedToLoadSecret(ex, secretName);
            HandleException(ex, Source.OnLoadException);
        }
    }

    /// <inheritdoc/>
    public void Reload()
    {
        if (IsDisposed || Interlocked.Exchange(ref _reloadInProgress, 1) == 1)
        {
            return;
        }

        try
        {
            ReloadCore();
        }
        finally
        {
            Interlocked.Exchange(ref _reloadInProgress, 0);
        }
    }

    private void ReloadCore()
    {
        var secretName = Source.SecretName;
        var secretVersion = Source.Version;
        var secretProcessor = Source.Processor;

        using var activity = ActivityDescriptors.Source.StartActivity(ActivityDescriptors.ReloadActivityName);
        activity?.SetTag(SecretIdTagName, secretName);

        var secretIdTag = new KeyValuePair<string, object?>(SecretIdTagName, secretName);
        ILogger? logger = null;

        try
        {
            logger = Source.LoggerFactory.CreateLogger<SecretsManagerConfigurationProvider>();

            var secret = FetchSecret(secretName, secretVersion);
            if (IsDisposed)
            {
                return;
            }

            activity?.SetTag(VersionIdTagName, secret.VersionId);

            var currentVersionId = Volatile.Read(ref _currentSecretVersionId);
            if (string.Equals(secret.VersionId, currentVersionId, StringComparison.Ordinal))
            {
                MeterDescriptors.ReloadsSkipped.Add(1, secretIdTag);

                activity?
                    .AddEvent(new ActivityEvent("skipped"))
                    .SetStatus(ActivityStatusCode.Ok, "Secret up-to-date");

                logger.SecretAlreadyLoaded(secretName, secret.VersionId);
                return;
            }

            var data = secretProcessor.GetConfigurationData(Source, secret.Value);
            SetData(versionId: secret.VersionId, data: data);

            MeterDescriptors.Reloads.Add(1, secretIdTag);

            activity?
                .AddEvent(new ActivityEvent("reloaded"))
                .SetStatus(ActivityStatusCode.Ok, "Secret reloaded");

            logger.SecretRefreshed(secretName, currentVersionId ?? "N/A", secret.VersionId);
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            MeterDescriptors.ReloadFailures.Add(1, secretIdTag);

            activity?
                .AddException(ex)
                .SetStatus(ActivityStatusCode.Error, "Error reloading secret");

            logger?.FailedToRefreshSecret(ex, secretName);
            HandleException(ex, Source.OnReloadException);
        }
    }

    [StackTraceHidden]
    private void HandleException(Exception exception, Action<SecretsManagerExceptionContext>? callback)
    {
        var ignore = false;
        if (callback is not null)
        {
            var exceptionContext = new SecretsManagerExceptionContext(this, exception);

            callback(exceptionContext);
            ignore = exceptionContext.Ignore;
        }

        if (!ignore)
        {
            throw new SecretRetrievalException(
                $"Failed to fetch secret '{Source.SecretName}'",
                Source.SecretName,
                exception);
        }
    }

    [SuppressMessage("ReSharper", "AccessToDisposedClosure", Justification = "Task is blocked, disposing cts is safe")]
    private SecretValue FetchSecret(string secretName, SecretVersion? secretVersion)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        cts.CancelAfter(Source.Timeout);

        // avoid Task.Run allocations and a ThreadPool hop when there is no SynchronizationContext to deadlock on
        if (SynchronizationContext.Current is null)
        {
            cts.Token.ThrowIfCancellationRequested();
            return _secretFetcher
                .GetSecret(secretName, secretVersion, cts.Token)
                .GetAwaiter()
                .GetResult();
        }

        // offload to the ThreadPool so an active SynchronizationContext cannot deadlock on sync-over-async
        return Task
            .Run(() => _secretFetcher.GetSecret(secretName, secretVersion, cts.Token), cts.Token)
            .GetAwaiter()
            .GetResult();
    }

    private void SetData(string versionId, Dictionary<string, string?> data)
    {
        Volatile.Write(ref _currentSecretVersionId, versionId);
        Volatile.Write(ref _lastLoadedUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
        Data = data;

        OnReload();
    }
}

internal static partial class LoggerExtensions
{
    [LoggerMessage(555_2368_11, LogLevel.Information, "Secret {SecretName}:{VersionId} has been loaded", EventName = "SecretLoaded")]
    public static partial void SecretLoaded(this ILogger logger, string secretName, string versionId);

    [LoggerMessage(555_2368_10, LogLevel.Error, "Failed to load secret {SecretName}", EventName = "FailedToLoadSecret")]
    public static partial void FailedToLoadSecret(this ILogger logger, Exception exception, string secretName);

    [LoggerMessage(555_2368_22, LogLevel.Information, "Secret {SecretName}:{VersionId} is already loaded, skipping", EventName = "SecretAlreadyLoaded")]
    public static partial void SecretAlreadyLoaded(this ILogger logger, string secretName, string versionId);

    [LoggerMessage(555_2368_21, LogLevel.Information, "Secret {SecretName}:{PreviousVersionId}->{VersionId} has been reloaded", EventName = "SecretReloaded")]
    public static partial void SecretRefreshed(this ILogger logger, string secretName, string previousVersionId, string versionId);

    [LoggerMessage(555_2368_20, LogLevel.Error, "Failed to reload secret {SecretName}", EventName = "FailedToReloadSecret")]
    public static partial void FailedToRefreshSecret(this ILogger logger, Exception exception, string secretName);
}