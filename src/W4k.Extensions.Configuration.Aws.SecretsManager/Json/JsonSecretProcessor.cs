using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace W4k.Extensions.Configuration.Aws.SecretsManager.Json;

internal sealed class JsonSecretProcessor : ISecretProcessor
{
    private static readonly JsonDocumentOptions DefaultJsonDocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
        MaxDepth = 16,
    };

    public Dictionary<string, string?> GetConfigurationData(SecretsManagerConfigurationSource source, string secretString)
    {
        if (!IsPossiblyJsonValue(secretString))
        {
            throw CreateFormatException(source.SecretName);
        }

        using var document = ParseDocument(source.SecretName, secretString);
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var keyTransformers = source.GetKeyTransformers();

        VisitElement(document.RootElement, source.ConfigurationKeyPrefix, keyTransformers, data);

        return data;
    }

    private static JsonDocument ParseDocument(string secretName, string secretString)
    {
        try
        {
            return JsonDocument.Parse(secretString, DefaultJsonDocumentOptions);
        }
        catch (JsonException)
        {
            throw CreateFormatException(secretName);
        }
    }

    // Tokenization inspired by `JsonConfigurationFileParser` from `Microsoft.Extensions.Configuration.Json`
    // https://github.com/dotnet/runtime/blob/main/src/libraries/Microsoft.Extensions.Configuration.Json/src/JsonConfigurationFileParser.cs
    private static void VisitElement(
        JsonElement element,
        string prefix,
        ReadOnlySpan<IConfigurationKeyTransformer> keyTransformers,
        Dictionary<string, string?> data)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    VisitElement(property.Value, ComposeKey(prefix, property.Name), keyTransformers, data);
                }

                break;

            case JsonValueKind.Array:
                var idx = 0;
                foreach (var arrayItem in element.EnumerateArray())
                {
                    VisitElement(arrayItem, ComposeKey(prefix, idx), keyTransformers, data);
                    ++idx;
                }

                break;

            case JsonValueKind.Undefined:
            case JsonValueKind.Null:
                data[TransformKey(prefix, keyTransformers)] = null;
                break;

            case JsonValueKind.Number:
                data[TransformKey(prefix, keyTransformers)] = element.GetRawText();
                break;

            case JsonValueKind.String:
                data[TransformKey(prefix, keyTransformers)] = element.GetString();
                break;

            case JsonValueKind.True:
                data[TransformKey(prefix, keyTransformers)] = bool.TrueString;
                break;

            case JsonValueKind.False:
                data[TransformKey(prefix, keyTransformers)] = bool.FalseString;
                break;

            // Should Not Happen™
            default:
                throw new FormatException("Unsupported JSON token");
        }
    }

    private static string TransformKey(string key, ReadOnlySpan<IConfigurationKeyTransformer> keyTransformers)
    {
        var transformedKey = key;
        foreach (var transformer in keyTransformers)
        {
            transformedKey = transformer.Transform(transformedKey);
        }

        return transformedKey;
    }

    private static string ComposeKey(string prefix, string key) =>
        string.IsNullOrEmpty(prefix)
            ? key
            : $"{prefix}{ConfigurationPath.KeyDelimiter}{key}";

    private static string ComposeKey(string prefix, int key) =>
        string.IsNullOrEmpty(prefix)
            ? key.ToString(NumberFormatInfo.InvariantInfo)
            : string.Create(CultureInfo.InvariantCulture, $"{prefix}{ConfigurationPath.KeyDelimiter}{key}");

    private static bool IsPossiblyJsonValue(string secret)
    {
        var secretSpan = secret.AsSpan().Trim();
        if (secretSpan.Length < 2)
        {
            return false;
        }

        var startChar = secretSpan[0];
        var endChar = secretSpan[^1];

        return (startChar == '{' && endChar == '}') || (startChar == '[' && endChar == ']');
    }

    private static FormatException CreateFormatException(string secretName) =>
        new($"Secret '{secretName}' cannot be parsed, have you used appropriate secrets processor?");
}