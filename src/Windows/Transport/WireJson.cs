using System.Buffers;
using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace BackThread.Transport;

public static class WireJson
{
    public static Dictionary<string, object?> Object(params (string Name, object? Value)[] properties) =>
        properties.ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);

    private static readonly List<IJsonTypeInfoResolver> Resolvers = [TransportJsonContext.Default];
    private static readonly object Gate = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, JsonConverterFactory> NamedEnums = new();

    public static void RegisterNamedEnum<T>() where T : struct, Enum =>
        NamedEnums.TryAdd(typeof(T), new JsonStringEnumConverter<T>());

    private sealed class WireEnumConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) => NamedEnums.ContainsKey(typeToConvert);
        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
            NamedEnums[typeToConvert].CreateConverter(typeToConvert, options)!;
    }

    public static void Register(IJsonTypeInfoResolver resolver)
    {
        lock (Gate)
            Resolvers.Add(resolver);
    }

    public static JsonSerializerOptions Numeric { get; } = CreateOptions();
    public static JsonSerializerOptions Named { get; } = CreateOptions(namedEnums: true);

    private static JsonSerializerOptions CreateOptions(bool namedEnums = false)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            MaxDepth = 16,
            TypeInfoResolver = new Resolver()
        };
        if (namedEnums)
            options.Converters.Add(new WireEnumConverterFactory());
        options.MakeReadOnly();
        return options;
    }

    private sealed class Resolver : IJsonTypeInfoResolver
    {
        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
        {
            lock (Gate)
            {
                // Resolving metadata can load a module that registers another context on this thread.
                for (int index = 0; index < Resolvers.Count; index++)
                {
                    JsonTypeInfo? contract = Resolvers[index].GetTypeInfo(type, options);
                    if (contract is not null)
                        return contract;
                }
            }
            return null;
        }
    }

    public static T? Read<T>(string json, JsonSerializerOptions? options = null) =>
        (T?)JsonSerializer.Deserialize(json, (options ?? Numeric).GetTypeInfo(typeof(T)));

    public static T? Read<T>(JsonElement json, JsonSerializerOptions? options = null) =>
        (T?)JsonSerializer.Deserialize(json, (options ?? Numeric).GetTypeInfo(typeof(T)));

    public static string String(object? value, JsonSerializerOptions? options = null) =>
        System.Text.Encoding.UTF8.GetString(Bytes(value, options));

    public static JsonElement Element(object? value, JsonSerializerOptions? options = null)
    {
        if (value is JsonElement element)
            return element;
        using var json = JsonDocument.Parse(Bytes(value, options));
        return json.RootElement.Clone();
    }

    public static byte[] Bytes(object? value, JsonSerializerOptions? options = null)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        Write(writer, value, options ?? Numeric);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static void Write(Utf8JsonWriter writer, object? value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonElement element:
                element.WriteTo(writer);
                break;
            case IReadOnlyDictionary<string, object?> map:
                writer.WriteStartObject();
                foreach (var property in map)
                {
                    writer.WritePropertyName(options.PropertyNamingPolicy!.ConvertName(property.Key));
                    Write(writer, property.Value, options);
                }
                writer.WriteEndObject();
                break;
            case IEnumerable list when value is not string and not byte[] and not IDictionary:
                writer.WriteStartArray();
                foreach (object? item in list)
                    Write(writer, item, options);
                writer.WriteEndArray();
                break;
            default:
#if BACKTHREAD_LEGACY_JSON
                var metadata = options.TypeInfoResolver!.GetTypeInfo(value.GetType(), options);
                if (metadata is null)
                {
                    JsonSerializer.Serialize(writer, value, value.GetType(), Message.Json);
                    break;
                }
                JsonSerializer.Serialize(writer, value, metadata);
#else
                JsonSerializer.Serialize(writer, value, options.GetTypeInfo(value.GetType()));
#endif
                break;
        }
    }
}
