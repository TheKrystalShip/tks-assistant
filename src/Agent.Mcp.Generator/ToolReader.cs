using System;
using System.Linq;
using System.Text;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace TheKrystalShip.Agent.Mcp.Generator;

/// <summary>Reads a tool's declaration into a <see cref="ToolInfo"/>, collecting every problem with it.</summary>
internal static class ToolReader
{
    private const string McpNamespace = "TheKrystalShip.Agent.Mcp";

    private static readonly SymbolDisplayFormat Fq = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public static ToolInfo Read(GeneratorAttributeSyntaxContext context)
    {
        var symbol = (INamedTypeSymbol)context.TargetSymbol;
        var declaration = (ClassDeclarationSyntax)context.TargetNode;
        var attribute = context.Attributes[0];
        var info = new ToolInfo
        {
            TypeDisplay = symbol.ToDisplayString(Fq),
            TypeName = symbol.Name,
            Namespace = symbol.ContainingNamespace.IsGlobalNamespace ? "" : symbol.ContainingNamespace.ToDisplayString(),
            FilePath = declaration.SyntaxTree.FilePath,
            Position = declaration.SpanStart,
            Location = declaration.Identifier.GetLocation(),
            NameLocation = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? declaration.Identifier.GetLocation(),
            IsPartial = declaration.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)),
        };

        for (var container = symbol.ContainingType; container != null; container = container.ContainingType)
            info.Containers.Insert(0, ContainerKeyword(container) + " " + container.Name);

        var args = attribute.ConstructorArguments;
        info.Name = args.Length > 0 ? args[0].Value as string ?? "" : "";
        info.Class = args.Length > 1 && args[1].Value is int c ? c : 0;
        info.Loading = args.Length > 2 && args[2].Value is int l ? l : 0;
        foreach (var named in attribute.NamedArguments)
        {
            switch (named.Key)
            {
                case "ResultLimit": info.ResultLimit = named.Value.Value is int r ? r : 0; break;
                case "TimeoutSeconds": info.TimeoutSeconds = named.Value.Value is int t ? t : 0; break;
                case "Parallel": info.Parallel = !(named.Value.Value is bool p) || p; break;
                case "Replay": info.Replay = !(named.Value.Value is bool y) || y; break;
                case "Repeatable": info.Repeatable = named.Value.Value is true; break;
                case "FailureTolerant": info.FailureTolerant = named.Value.Value is true; break;
                case "Hidden": info.Hidden = named.Value.Value is true; break;
                case "Order": info.Order = named.Value.Value is int o ? o : 0; break;
                case "Title": info.Title = named.Value.Value as string; break;
                case "RuleTitle": info.RuleTitle = named.Value.Value as string; break;
                case "Permission": info.Permission = named.Value.Value is int a ? a : 0; break;
            }
        }

        info.Description = symbol.GetAttributes()
            .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "System.ComponentModel.DescriptionAttribute")
            ?.ConstructorArguments.FirstOrDefault().Value as string;

        if (!info.IsPartial)
            info.Problems.Add(Diagnostic.Create(Descriptors.NotPartial, info.Location, info.TypeName));

        if (symbol.InstanceConstructors.Any(ctor => !ctor.IsImplicitlyDeclared))
            info.Problems.Add(Diagnostic.Create(Descriptors.HasConstructor, info.Location, info.TypeName));

        var argsType = ArgsTypeOf(symbol);
        if (argsType is null)
        {
            info.Problems.Add(Diagnostic.Create(Descriptors.WrongBase, info.Location, info.TypeName));
            return info;
        }

        info.DerivesFromBase = true;
        info.ArgumentsName = argsType.Name;
        if (argsType.ToDisplayString() != McpNamespace + ".NoArguments")
            ReadArgumentNames(info, argsType);

        CheckTitle(info);
        return info;
    }

    // Every name the title fills must be an argument the model writes, or the title would never fill.
    private static void CheckTitle(ToolInfo info)
    {
        var title = info.Title;
        if (string.IsNullOrWhiteSpace(title) || !info.ArgumentsReadable)
            return;

        for (var open = title!.IndexOf('{'); open >= 0; open = title.IndexOf('{', open + 1))
        {
            var close = title.IndexOf('}', open + 1);
            if (close < 0)
                break;
            var name = title.Substring(open + 1, close - open - 1).Trim();
            if (!info.ArgumentNames.Contains(name))
                info.Problems.Add(Diagnostic.Create(Descriptors.UnknownTitleArgument, info.NameLocation, info.TypeName, name));
        }
    }

    private static INamedTypeSymbol? ArgsTypeOf(INamedTypeSymbol tool)
    {
        for (var type = tool.BaseType; type != null; type = type.BaseType)
        {
            if (type.IsGenericType && type.OriginalDefinition.ToDisplayString() == McpNamespace + ".AgentTool<TArgs>"
                && type.TypeArguments[0] is INamedTypeSymbol argsType)
                return argsType;
        }

        return null;
    }

    private static string ContainerKeyword(INamedTypeSymbol type)
    {
        if (type.IsRecord)
            return type.TypeKind == TypeKind.Struct ? "record struct" : "record";
        return type.TypeKind == TypeKind.Struct ? "struct" : type.TypeKind == TypeKind.Interface ? "interface" : "class";
    }

    // The names the model writes: each property's [JsonPropertyName], else its name in camelCase, which is what a
    // context declared with JsonSerializerDefaults.Web writes.
    private static void ReadArgumentNames(ToolInfo info, INamedTypeSymbol argsType)
    {
        var properties = argsType.GetMembers().OfType<IPropertySymbol>()
            .Where(p => !p.IsStatic && !p.IsIndexer && p.DeclaredAccessibility != Accessibility.Private)
            .ToList();
        if (properties.Count == 0)
        {
            var constructor = argsType.InstanceConstructors.OrderByDescending(c => c.Parameters.Length).FirstOrDefault();
            if (constructor is null || constructor.Parameters.Length == 0)
            {
                info.ArgumentsReadable = false;
                info.Problems.Add(Diagnostic.Create(Descriptors.UnreadableArguments, info.Location, info.TypeName, argsType.Name));
                return;
            }
        }

        foreach (var property in properties)
        {
            var named = property.GetAttributes()
                .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonPropertyNameAttribute")
                ?.ConstructorArguments.FirstOrDefault().Value as string;
            var ignored = property.GetAttributes()
                .Any(a => a.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonIgnoreAttribute");
            if (!ignored)
                info.ArgumentNames.Add(named ?? CamelCase(property.Name));
        }
    }

    public static string CamelCase(string name)
    {
        if (name.Length == 0 || char.IsLower(name[0]))
            return name;
        var text = new StringBuilder(name);
        // JsonNamingPolicy.CamelCase lowercases a leading run of capitals, keeping the last one that starts a word.
        for (var i = 0; i < text.Length; i++)
        {
            var hasNext = i + 1 < text.Length;
            if (i > 0 && hasNext && !char.IsUpper(text[i + 1]))
                break;
            text[i] = char.ToLowerInvariant(text[i]);
        }

        return text.ToString();
    }
}
