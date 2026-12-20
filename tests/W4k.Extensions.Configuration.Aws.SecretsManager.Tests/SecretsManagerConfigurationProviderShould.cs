using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Microsoft.Extensions.Configuration;

namespace W4k.Extensions.Configuration.Aws.SecretsManager;

public class SecretsManagerConfigurationProviderShould
{
    private static readonly GetSecretValueResponse InitialSecretValueResponse = new()
    {
        VersionId = "d6d1b757d46d449d1835a10869dfb9d1",
        SecretString = """
            {
                "AppSettingsKey": "Value"
            }
            """
    };

    [Test]
    public async Task LoadSecret()
    {
        // arrange
        var secretsManagerStub = IAmazonSecretsManager.Mock();
        secretsManagerStub
            .GetSecretValueAsync(Any<GetSecretValueRequest>(), Any<CancellationToken>())
            .Returns(InitialSecretValueResponse);

        var source = new SecretsManagerConfigurationSource { SecretName = "le-secret", SecretsManager = secretsManagerStub.Object };
        var provider = new SecretsManagerConfigurationProvider(source);

        // act
        provider.Load();

        // assert
        var hasKey = provider.TryGet("AppSettingsKey", out var value);
        await Assert.That(hasKey).IsTrue();
        await Assert.That(value).IsEqualTo("Value");
    }

    [Test]
    public async Task ThrowWhenLoadingFails()
    {
        // arrange
        var secretsManagerStub = IAmazonSecretsManager.Mock();
        secretsManagerStub
            .GetSecretValueAsync(Any<GetSecretValueRequest>(), Any<CancellationToken>())
            .Throws(new ResourceNotFoundException("(╯‵□′)╯︵┻━┻"));

        var source = new SecretsManagerConfigurationSource { SecretName = "le-secret", SecretsManager = secretsManagerStub.Object };
        var provider = new SecretsManagerConfigurationProvider(source);

        // act & assert
        var ex = await Assert.That(() => provider.Load()).ThrowsExactly<SecretRetrievalException>();
        await Assert.That(ex!.InnerException).IsNotNull();
        await Assert.That(ex!.InnerException).IsTypeOf<ResourceNotFoundException>();
        await Assert.That(ex!.SecretName).IsEqualTo("le-secret");
        await Assert.That(ex!.Message).Contains("le-secret");
    }

    [Test]
    public async Task NotThrowWhenLoadingFailsWithIgnoringLoadException()
    {
        // arrange
        var secretsManagerStub = IAmazonSecretsManager.Mock();
        secretsManagerStub
            .GetSecretValueAsync(Any<GetSecretValueRequest>(), Any<CancellationToken>())
            .Throws(new ResourceNotFoundException("(╯‵□′)╯︵┻━┻"));

        var source = new SecretsManagerConfigurationSource
        {
            SecretName = "le-secret",
            SecretsManager = secretsManagerStub.Object,
            OnLoadException = ctx => { ctx.Ignore = true; }
        };

        var provider = new SecretsManagerConfigurationProvider(source);

        // act & assert
        await Assert.That(() => provider.Load()).ThrowsNothing();
    }

    [Test]
    public async Task ThrowWhenReloadFails()
    {
        // arrange
        var secretsManagerStub = IAmazonSecretsManager.Mock();
        secretsManagerStub
            .GetSecretValueAsync(Any<GetSecretValueRequest>(), Any<CancellationToken>())
            .Returns(
                InitialSecretValueResponse)
            .Then()
            .Throws(new ResourceNotFoundException("(╯‵□′)╯︵┻━┻"));

        var source = new SecretsManagerConfigurationSource
        {
            SecretName = "le-secret",
            SecretsManager = secretsManagerStub.Object
        };

        var provider = new SecretsManagerConfigurationProvider(source);

        // act & assert
        // 1. execute initial load
        provider.Load();

        // 2. execute reload
        var ex = await Assert.That(() => provider.Reload()).ThrowsExactly<SecretRetrievalException>();
        await Assert.That(ex!.InnerException).IsNotNull();
        await Assert.That(ex!.InnerException).IsTypeOf<ResourceNotFoundException>();
    }

    [Test]
    public async Task NotThrowWhenReloadFailsWithIgnoringReloadException()
    {
        // arrange
        var secretsManagerStub = IAmazonSecretsManager.Mock();
        secretsManagerStub
            .GetSecretValueAsync(Any<GetSecretValueRequest>(), Any<CancellationToken>())
            .Returns(
                InitialSecretValueResponse)
            .Then()
            .Throws(new ResourceNotFoundException("(╯‵□′)╯︵┻━┻"));

        var source = new SecretsManagerConfigurationSource
        {
            SecretName = "le-secret",
            SecretsManager = secretsManagerStub.Object,
            OnReloadException = ctx => { ctx.Ignore = true; }
        };

        var provider = new SecretsManagerConfigurationProvider(source);

        // act & assert
        // 1. execute initial load
        provider.Load();

        // 2. execute reload
        await Assert.That(() => provider.Reload()).ThrowsNothing();
    }

    [Test]
    public async Task NotifyRefreshChangeOnNewValue()
    {
        // arrange
        var newSecretsResponse = new GetSecretValueResponse
        {
            VersionId = "d6d1b757d46d449d1835a10869dfb9d2",
            SecretString = """
                {
                    "AppSettingsKey": "Second value",
                    "NewSettingsKey": "New value"
                }
                """
        };

        var secretsManagerStub = IAmazonSecretsManager.Mock();
        secretsManagerStub
            .GetSecretValueAsync(Any<GetSecretValueRequest>(), Any<CancellationToken>())
            .ReturnsSequentially(InitialSecretValueResponse, newSecretsResponse);

        var source = new SecretsManagerConfigurationSource { SecretName = "le-secret", SecretsManager = secretsManagerStub.Object };
        var provider = new SecretsManagerConfigurationProvider(source);

        // act
        // 1. execute initial load
        provider.Load();

        // 2. execute reload
        var reloadToken = provider.GetReloadToken();
        provider.Reload();

        // assert
        await Assert.That(reloadToken.HasChanged).IsTrue();

        var hasKey = provider.TryGet("NewSettingsKey", out var value);
        await Assert.That(hasKey).IsTrue();
        await Assert.That(value).IsEqualTo("New value");
    }

    [Test]
    public async Task NotNotifyRefreshChangeOnSameValue()
    {
        // arrange
        var secretsManagerStub = IAmazonSecretsManager.Mock();
        secretsManagerStub
            .GetSecretValueAsync(Any<GetSecretValueRequest>(), Any<CancellationToken>())
            .ReturnsSequentially(InitialSecretValueResponse, InitialSecretValueResponse);

        var source = new SecretsManagerConfigurationSource { SecretName = "le-secret", SecretsManager = secretsManagerStub.Object };
        var provider = new SecretsManagerConfigurationProvider(source);

        // act
        // 1. execute initial load
        provider.Load();

        // 2. execute reload
        var reloadToken = provider.GetReloadToken();
        provider.Reload();

        // assert
        await Assert.That(reloadToken.HasChanged).IsFalse();
    }

    [Test]
    public async Task ThrowWhenSourceIsBuiltTwice()
    {
        // arrange
        var secretsManagerStub = IAmazonSecretsManager.Mock();

        var source = new SecretsManagerConfigurationSource { SecretName = "le-secret", SecretsManager = secretsManagerStub.Object };
        var builder = new ConfigurationBuilder();

        // act
        source.Build(builder);
        var ex = await Assert.That(() => source.Build(builder)).ThrowsExactly<InvalidOperationException>();

        // assert
        await Assert.That(ex!.Message).Contains("already been built");
    }

    [Test]
    public async Task ExposeLastLoadStateAfterLoad()
    {
        // arrange
        var secretsManagerStub = IAmazonSecretsManager.Mock();
        secretsManagerStub
            .GetSecretValueAsync(Any<GetSecretValueRequest>(), Any<CancellationToken>())
            .Returns(InitialSecretValueResponse);

        var source = new SecretsManagerConfigurationSource { SecretName = "le-secret", SecretsManager = secretsManagerStub.Object };
        var provider = new SecretsManagerConfigurationProvider(source);

        // assert: nothing loaded yet
        await Assert.That(provider.CurrentVersionId).IsNull();
        await Assert.That(provider.LastLoadedAt).IsNull();

        // act
        var beforeLoad = DateTimeOffset.UtcNow;
        provider.Load();

        // assert
        await Assert.That(provider.CurrentVersionId).IsEqualTo(InitialSecretValueResponse.VersionId);
        await Assert.That(provider.LastLoadedAt).IsNotNull();
        await Assert.That(provider.LastLoadedAt!.Value >= beforeLoad).IsTrue();
    }

    [Test]
    public async Task UpdateLastLoadStateOnReloadWithNewVersion()
    {
        // arrange
        var newSecretsResponse = new GetSecretValueResponse
        {
            VersionId = "d6d1b757d46d449d1835a10869dfb9d2",
            SecretString = """
                {
                    "AppSettingsKey": "Second value"
                }
                """
        };

        var secretsManagerStub = IAmazonSecretsManager.Mock();
        secretsManagerStub
            .GetSecretValueAsync(Any<GetSecretValueRequest>(), Any<CancellationToken>())
            .ReturnsSequentially(InitialSecretValueResponse, newSecretsResponse);

        var source = new SecretsManagerConfigurationSource { SecretName = "le-secret", SecretsManager = secretsManagerStub.Object };
        var provider = new SecretsManagerConfigurationProvider(source);

        // act
        provider.Load();
        provider.Reload();

        // assert
        await Assert.That(provider.CurrentVersionId).IsEqualTo(newSecretsResponse.VersionId);
        await Assert.That(provider.LastLoadedAt).IsNotNull();
    }

    [Test]
    public async Task KeepLastLoadStateWhenReloadIsSkipped()
    {
        // arrange
        var secretsManagerStub = IAmazonSecretsManager.Mock();
        secretsManagerStub
            .GetSecretValueAsync(Any<GetSecretValueRequest>(), Any<CancellationToken>())
            .Returns(InitialSecretValueResponse);

        var source = new SecretsManagerConfigurationSource { SecretName = "le-secret", SecretsManager = secretsManagerStub.Object };
        var provider = new SecretsManagerConfigurationProvider(source);

        // act
        provider.Load();
        var lastLoadedAt = provider.LastLoadedAt;

        provider.Reload();

        // assert
        await Assert.That(provider.CurrentVersionId).IsEqualTo(InitialSecretValueResponse.VersionId);
        await Assert.That(provider.LastLoadedAt).IsEqualTo(lastLoadedAt);
    }

    [Test]
    public async Task LoadWithoutDeadlockingWhenSynchronizationContextIsPresent()
    {
        // arrange
        var secretsManagerStub = IAmazonSecretsManager.Mock();
        secretsManagerStub
            .GetSecretValueAsync(Any<GetSecretValueRequest>(), Any<CancellationToken>())
            .Returns(async () =>
            {
                await Task.Yield();
                return InitialSecretValueResponse;
            });

        var source = new SecretsManagerConfigurationSource { SecretName = "le-secret", SecretsManager = secretsManagerStub.Object };
        var provider = new SecretsManagerConfigurationProvider(source);

        var trackingContext = new TrackingSynchronizationContext();
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(trackingContext);

        try
        {
            // act
            provider.Load();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }

        // assert
        await Assert.That(trackingContext.PostCalls).IsEqualTo(0);
        var hasKey = provider.TryGet("AppSettingsKey", out var value);
        await Assert.That(hasKey).IsTrue();
        await Assert.That(value).IsEqualTo("Value");
    }

    private sealed class TrackingSynchronizationContext : SynchronizationContext
    {
        private int _postCalls;

        public int PostCalls => Volatile.Read(ref _postCalls);

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _postCalls);
            ThreadPool.QueueUserWorkItem(_ => d(state));
        }
    }
}