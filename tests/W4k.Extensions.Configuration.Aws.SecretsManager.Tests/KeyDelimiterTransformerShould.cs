using Amazon.SecretsManager;
using Microsoft.Extensions.Configuration;

namespace W4k.Extensions.Configuration.Aws.SecretsManager;

public class KeyDelimiterTransformerShould
{
    [Test]
    public async Task ReplaceDoubleUnderscoreWithKeyDelimiter()
    {
        var transformer = new KeyDelimiterTransformer();
        var result = transformer.Transform("App__Settings__Key");

        await Assert.That(result).IsEqualTo("App:Settings:Key");
    }

    [Test]
    public async Task ShareDefaultInstanceAcrossSourcesWithoutAffectingSnapshotOnMutation()
    {
        // arrange
        var secretsManagerStub = IAmazonSecretsManager.Mock();
        var source1 = new SecretsManagerConfigurationSource { SecretName = "secret-1", SecretsManager = secretsManagerStub.Object };
        var source2 = new SecretsManagerConfigurationSource { SecretName = "secret-2", SecretsManager = secretsManagerStub.Object };

        // act
        var shared = ReferenceEquals(source1.KeyTransformers[0], source2.KeyTransformers[0]);
        source1.Build(new ConfigurationBuilder());
        source1.KeyTransformers.Clear();

        var data = SecretsProcessor.Json.GetConfigurationData(
            source1,
            """{ "App__Key": "Value" }""");

        // assert
        await Assert.That(shared).IsTrue();
        await Assert.That(source1.KeyTransformers).IsEmpty();
        await Assert.That(source2.KeyTransformers).Count().IsEqualTo(1);
        await Assert.That(data.Keys.Single()).IsEqualTo("App:Key");
    }
}