using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

using ModelContextProtocol;

namespace TheKrystalShip.Agent.Mcp;

/// <summary>
/// The JSON options every call passes: the product's own source-generated context first, this package's
/// context next, then the SDK's, all with <see cref="JsonSerializerDefaults.Web"/> naming. A type nobody
/// registered has no metadata here, so it fails at once rather than falling back to reflection.
/// </summary>
public sealed class AgentJson
{
    /// <param name="product">The product's own context.</param>
    /// <param name="packaged">The metadata of records a host's own package declares as hidden tools' arguments, beside this package's.</param>
    public AgentJson(JsonSerializerContext product, IJsonTypeInfoResolver? packaged = null)
    {
        if (product.Options.PropertyNamingPolicy != JsonNamingPolicy.CamelCase || !product.Options.PropertyNameCaseInsensitive)
            throw new InvalidOperationException(
                $"The JSON context {product.GetType().Name} must be declared with [JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]: "
                + "the harness reads and writes camelCase, case-insensitively.");

        Product = product;
        var options = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions);
        options.TypeInfoResolverChain.Insert(0, AgentMcpCoreJsonContext.Default);
        if (packaged is not null)
            options.TypeInfoResolverChain.Insert(0, packaged);
        options.TypeInfoResolverChain.Insert(0, product);
        options.MakeReadOnly();
        Options = options;
    }

    /// <summary>The product's own context.</summary>
    public JsonSerializerContext Product { get; }

    /// <summary>The options a tool's schema is built with and its arguments are read with.</summary>
    public JsonSerializerOptions Options { get; }

    /// <summary>The metadata of <typeparamref name="T"/> from the product's context, or an error naming the type.</summary>
    public JsonTypeInfo<T> Of<T>()
    {
        if (Product.GetTypeInfo(typeof(T)) is JsonTypeInfo<T> info)
            return info;
        throw new InvalidOperationException(
            $"{typeof(T).Name} is not registered in {Product.GetType().Name}; add [JsonSerializable(typeof({typeof(T).Name}))].");
    }
}
