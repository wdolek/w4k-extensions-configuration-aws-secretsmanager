using W4k.Extensions.Configuration.Aws.SecretsManager.Json;

namespace W4k.Extensions.Configuration.Aws.SecretsManager;

public class JsonSecretProcessorShould
{
    [Test]
    public async Task ParseJsonValueWithCommentAndTrailingComma()
    {
        // arrange
        var secret = """
            {
                // secret agent name
                "name": "James Bond",
                "gadgets": [
                    "Jetpack",
                    "Lotus Esprit S1",
                    "Dentonite Toothpaste",
                ]
            }
            """;

        var source = new SecretsManagerConfigurationSource { SecretName = "le-secret" };
        var processor = new JsonSecretProcessor();

        // act
        var result = processor.GetConfigurationData(source, secret);

        // assert
        await Assert.That(result).Count().IsEqualTo(4);
        await Assert.That(result["name"]).IsEqualTo("James Bond");
        await Assert.That(result["gadgets:0"]).IsEqualTo("Jetpack");
        await Assert.That(result["gadgets:1"]).IsEqualTo("Lotus Esprit S1");
        await Assert.That(result["gadgets:2"]).IsEqualTo("Dentonite Toothpaste");
    }

    [Test]
    [MethodDataSource(nameof(GenerateInvalidJsonValues))]
    public async Task ThrowWhenParsingInvalidJsonValue(string input)
    {
        // arrange
        var source = new SecretsManagerConfigurationSource { SecretName = "le-secret" };
        var processor = new JsonSecretProcessor();

        // act & assert
        await Assert.That(() => processor.GetConfigurationData(source, input)).ThrowsExactly<FormatException>();
    }

    [Test]
    public async Task ThrowWhenParsingNonJsonValue()
    {
        // arrange
        var invalidSecret = "This is not a JSON string.";
        var source = new SecretsManagerConfigurationSource { SecretName = "le-secret" };
        var processor = new JsonSecretProcessor();

        // act & assert
        await Assert.That(() => processor.GetConfigurationData(source, invalidSecret)).ThrowsExactly<FormatException>();
    }

    [Test]
    public async Task NotAddDelimiterWhenPrefixIsEmpty()
    {
        // arrange
        var json = """
            {
                "key": "value"
            }
            """;

        var source = new SecretsManagerConfigurationSource { SecretName = "le-secret" };
        var processor = new JsonSecretProcessor();

        // act
        var result = processor.GetConfigurationData(source, json);

        // assert
        await Assert.That(result.Keys.Single()).IsEqualTo("key");
    }

    [Test]
    public async Task ReturnKeyValuePairsWhenTokenizingObject()
    {
        // arrange
        var json = """
            {
                "name": "James Bond",
                "age": 45,
                "gadgets": [
                    "Jetpack",
                    "Lotus Esprit S1",
                    "Dentonite Toothpaste"
                ],
                "hasLicenseToKill": true,
                "married": null,
                "permissions": {
                    "kill": true
                }
            }
            """;

        var source = new SecretsManagerConfigurationSource
        {
            SecretName = "le-secret",
            ConfigurationKeyPrefix = "MI6",
        };
        var processor = new JsonSecretProcessor();

        // act
        var result = processor.GetConfigurationData(source, json);

        // assert
        await Assert.That(result).Count().IsEqualTo(8);
        await Assert.That(result["MI6:name"]).IsEqualTo("James Bond");
        await Assert.That(result["MI6:age"]).IsEqualTo("45");
        await Assert.That(result["MI6:gadgets:0"]).IsEqualTo("Jetpack");
        await Assert.That(result["MI6:gadgets:1"]).IsEqualTo("Lotus Esprit S1");
        await Assert.That(result["MI6:gadgets:2"]).IsEqualTo("Dentonite Toothpaste");
        await Assert.That(result["MI6:hasLicenseToKill"]).IsEqualTo("True");
        await Assert.That(result["MI6:married"]).IsNull();
        await Assert.That(result["MI6:permissions:kill"]).IsEqualTo("True");
    }

    [Test]
    public async Task NotTokenizeJsonStringValue()
    {
        // arrange
        var json = """
            {
                "key": "{ \"subkey\": \"value\" }"
            }
            """;

        var source = new SecretsManagerConfigurationSource { SecretName = "le-secret" };
        var processor = new JsonSecretProcessor();

        // act
        var result = processor.GetConfigurationData(source, json);

        // assert
        await Assert.That(result.Keys.Single()).IsEqualTo("key");
        await Assert.That(result["key"]).IsEqualTo("{ \"subkey\": \"value\" }");
    }

    [Test]
    public async Task MapFalseBooleanToFalseString()
    {
        // arrange
        var json = """
            {
                "enabled": false
            }
            """;

        var source = new SecretsManagerConfigurationSource { SecretName = "le-secret" };
        var processor = new JsonSecretProcessor();

        // act
        var result = processor.GetConfigurationData(source, json);

        // assert
        await Assert.That(result["enabled"]).IsEqualTo("False");
    }

    [Test]
    public async Task TokenizeRootLevelArray()
    {
        // arrange
        var json = """["alpha", "beta"]""";
        var source = new SecretsManagerConfigurationSource { SecretName = "le-secret" };
        var processor = new JsonSecretProcessor();

        // act
        var result = processor.GetConfigurationData(source, json);

        // assert
        await Assert.That(result).Count().IsEqualTo(2);
        await Assert.That(result["0"]).IsEqualTo("alpha");
        await Assert.That(result["1"]).IsEqualTo("beta");
    }

    [Test]
    [Arguments("{}")]
    [Arguments("[]")]
    public async Task ReturnEmptyDictionaryForEmptyContainers(string json)
    {
        // arrange
        var source = new SecretsManagerConfigurationSource { SecretName = "le-secret" };
        var processor = new JsonSecretProcessor();

        // act
        var result = processor.GetConfigurationData(source, json);

        // assert
        await Assert.That(result).IsEmpty();
    }

    [Test]
    public async Task ThrowWhenExceedingMaxDepth()
    {
        // arrange
        const int depth = 17;
        var json = string.Concat(Enumerable.Repeat("{\"a\":", depth))
            + "1"
            + string.Concat(Enumerable.Repeat("}", depth));

        var source = new SecretsManagerConfigurationSource { SecretName = "le-secret" };
        var processor = new JsonSecretProcessor();

        // act & assert
        await Assert.That(() => processor.GetConfigurationData(source, json)).ThrowsExactly<FormatException>();
    }

    public static IEnumerable<string> GenerateInvalidJsonValues()
    {
        yield return "";
        yield return "{";
        yield return "[";
        yield return "{]";
        yield return "  ]  ";
        yield return """
            {
                "key": Well, this doesn't really work as JSON, does it?
            }
            """;
    }
}