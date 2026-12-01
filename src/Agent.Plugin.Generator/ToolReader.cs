using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace TheKrystalShip.Agent.Plugin.Generator;

/// <summary>Reads a tool's declaration into a <see cref="ToolInfo"/>, collecting every problem with it.</summary>
internal static class ToolReader
{
    private const string PluginNamespace = "TheKrystalShip.Agent.Plugin";

    private static readonly string[] ClassNames = { "read", "search", "fetch", "write", "reversible" };

    private static readonly string[] PermissionNames = { "", "allow", "ask", "deny" };

    private static readonly SymbolDisplayFormat Fq = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public static string ClassName(int toolClass) => toolClass >= 0 && toolClass < ClassNames.Length ? ClassNames[toolClass] : ClassNames[0];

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
        var toolClass = args.Length > 1 && args[1].Value is int c ? c : 0;
        info.ClassName = ClassName(toolClass);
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
                case "Order": info.Order = named.Value.Value is int o ? o : 0; break;
                case "Title": info.Title = named.Value.Value as string; break;
                case "RuleTitle": info.RuleTitle = named.Value.Value as string; break;
                case "Permission":
                    info.Permission = named.Value.Value is int a && a > 0 && a < PermissionNames.Length ? PermissionNames[a] : "";
                    break;
            }
        }

        info.Description = symbol.GetAttributes()
            .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "System.ComponentModel.DescriptionAttribute")
            ?.ConstructorArguments.FirstOrDefault().Value as string;

        if (!info.IsPartial)
            info.Problems.Add(Diagnostic.Create(Descriptors.NotPartial, info.Location, info.TypeName));

        var argsType = ArgsTypeOf(symbol);
        if (argsType is null)
        {
            info.Problems.Add(Diagnostic.Create(Descriptors.WrongBase, info.Location, info.TypeName));
            return info;
        }

        info.DerivesFromBase = true;
        info.ArgsDisplay = argsType.ToDisplayString(Fq);
        if (argsType.ToDisplayString() == PluginNamespace + ".NoArguments")
            info.IsNoArguments = true;
        else
            ReadArguments(info, argsType);

        CheckTitle(info);
        return info;
    }

    // Every name the title fills must be an argument the model writes, or the title would never fill.
    private static void CheckTitle(ToolInfo info)
    {
        var title = info.Title;
        if (string.IsNullOrWhiteSpace(title))
            return;

        for (var open = title!.IndexOf('{'); open >= 0; open = title.IndexOf('{', open + 1))
        {
            var close = title.IndexOf('}', open + 1);
            if (close < 0)
                break;
            var name = title.Substring(open + 1, close - open - 1).Trim();
            if (!info.Args.Any(a => a.Wire == name))
                info.Problems.Add(Diagnostic.Create(Descriptors.UnknownTitleArgument, info.NameLocation, info.TypeName, name));
        }
    }

    private static INamedTypeSymbol? ArgsTypeOf(INamedTypeSymbol tool)
    {
        for (var type = tool.BaseType; type != null; type = type.BaseType)
        {
            if (type.IsGenericType && type.OriginalDefinition.ToDisplayString() == PluginNamespace + ".AssistantTool<TArgs, TPrincipal>"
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

    private static void ReadArguments(ToolInfo info, INamedTypeSymbol argsType)
    {
        var constructor = argsType.InstanceConstructors
            .Where(c => (c.DeclaredAccessibility == Accessibility.Public || c.DeclaredAccessibility == Accessibility.Internal)
                && !(c.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(c.Parameters[0].Type, argsType)))
            .OrderByDescending(c => c.Parameters.Length)
            .FirstOrDefault();

        if (constructor is null)
        {
            info.Problems.Add(Diagnostic.Create(
                Descriptors.UnsupportedArgument, info.Location, "(arguments)", info.TypeName,
                "the argument type " + argsType.Name + " has no accessible constructor"));
            return;
        }

        var properties = argsType.GetMembers().OfType<IPropertySymbol>().Where(p => !p.IsStatic && !p.IsIndexer).ToList();
        if (constructor.Parameters.Length > 0)
        {
            info.UsesConstructor = true;
            foreach (var parameter in constructor.Parameters)
            {
                var property = properties.FirstOrDefault(p => string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
                var arg = ReadMember(info, parameter.Name, parameter.Type, parameter, property,
                    required: !parameter.HasExplicitDefaultValue && !IsOptionalType(parameter.Type));
                if (arg is null)
                    continue;
                if (parameter.HasExplicitDefaultValue)
                    arg.DefaultExpression = DefaultOf(parameter);
                info.Args.Add(arg);
            }
        }
        else
        {
            foreach (var property in properties.Where(p => p.SetMethod != null
                && (p.SetMethod.DeclaredAccessibility == Accessibility.Public || p.SetMethod.DeclaredAccessibility == Accessibility.Internal)
                && (p.DeclaredAccessibility == Accessibility.Public || p.DeclaredAccessibility == Accessibility.Internal)))
            {
                var arg = ReadMember(info, property.Name, property.Type, null, property, required: property.IsRequired);
                if (arg != null)
                    info.Args.Add(arg);
            }
        }

        foreach (var group in info.Args.GroupBy(a => a.Wire, StringComparer.Ordinal).Where(g => g.Count() > 1))
            info.Problems.Add(Diagnostic.Create(Descriptors.DuplicateArgument, info.Location, info.TypeName, group.Key));
    }

    private static bool IsOptionalType(ITypeSymbol type) =>
        type.NullableAnnotation == NullableAnnotation.Annotated
        || type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;

    private static string? DefaultOf(IParameterSymbol parameter)
    {
        var value = parameter.ExplicitDefaultValue;
        if (value is null)
            return "default!";
        if (parameter.Type.TypeKind == TypeKind.Enum || (parameter.Type is INamedTypeSymbol { TypeArguments.Length: 1 } n
            && n.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T && n.TypeArguments[0].TypeKind == TypeKind.Enum))
        {
            var enumType = parameter.Type.TypeKind == TypeKind.Enum ? parameter.Type : ((INamedTypeSymbol)parameter.Type).TypeArguments[0];
            return "(" + enumType.ToDisplayString(Fq) + ")" + Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
        }

        // The suffix keeps the literal the type the parameter is.
        switch (value)
        {
            case decimal d: return d.ToString(System.Globalization.CultureInfo.InvariantCulture) + "m";
            case float f: return f.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "f";
            case double r: return r.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "d";
            case long l: return l.ToString(System.Globalization.CultureInfo.InvariantCulture) + "L";
            case uint u: return u.ToString(System.Globalization.CultureInfo.InvariantCulture) + "u";
        }

        return SymbolDisplay.FormatPrimitive(value, quoteStrings: true, useHexadecimalNumbers: false);
    }

    private static ArgInfo? ReadMember(
        ToolInfo tool, string member, ITypeSymbol type, IParameterSymbol? parameter, IPropertySymbol? property, bool required)
    {
        var wire = AttributeText(property, parameter, "System.Text.Json.Serialization.JsonPropertyNameAttribute") ?? SnakeCase(member);
        var arg = new ArgInfo
        {
            Member = member,
            Wire = wire,
            Description = AttributeText(property, parameter, "System.ComponentModel.DescriptionAttribute"),
            Required = required,
            TypeDisplay = type.ToDisplayString(Fq),
            Verbatim = HasAttribute(property, parameter, PluginNamespace + ".VerbatimAttribute"),
        };

        var scalar = Unwrap(type);
        if (IsTextMap(scalar))
        {
            arg.Kind = ArgKind.Map;
            arg.TargetDisplay = "global::System.Collections.Generic.Dictionary<string, string>";
            return arg;
        }

        var element = ElementOf(scalar, out var isArray);
        if (element != null)
        {
            arg.IsList = true;
            arg.IsArray = isArray;
            scalar = Unwrap(element);
        }

        if (!Classify(arg, scalar))
        {
            tool.Problems.Add(Diagnostic.Create(
                Descriptors.UnsupportedArgument, tool.Location, member, tool.TypeName,
                "the type " + type.ToDisplayString() + " cannot be read from JSON; use string, bool, a number, an enum, or a list of those"));
            return null;
        }

        arg.TargetDisplay = scalar.ToDisplayString(Fq);
        ApplyRange(arg, property, parameter);
        return arg;
    }

    private static ITypeSymbol Unwrap(ITypeSymbol type) =>
        type is INamedTypeSymbol { IsGenericType: true } named && named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            ? named.TypeArguments[0]
            : type;

    // A dictionary of text to text: the one object shape an argument may take.
    private static bool IsTextMap(ITypeSymbol type)
    {
        if (!(type is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 2 } named))
            return false;

        if (named.TypeArguments[0].SpecialType != SpecialType.System_String || named.TypeArguments[1].SpecialType != SpecialType.System_String)
            return false;

        switch (named.OriginalDefinition.ToDisplayString())
        {
            case "System.Collections.Generic.Dictionary<TKey, TValue>":
            case "System.Collections.Generic.IDictionary<TKey, TValue>":
            case "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>":
                return true;
            default:
                return false;
        }
    }

    private static ITypeSymbol? ElementOf(ITypeSymbol type, out bool isArray)
    {
        isArray = false;
        if (type is IArrayTypeSymbol array)
        {
            isArray = true;
            return array.ElementType;
        }

        if (type is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } named)
        {
            switch (named.OriginalDefinition.ToDisplayString())
            {
                case "System.Collections.Generic.List<T>":
                case "System.Collections.Generic.IList<T>":
                case "System.Collections.Generic.IReadOnlyList<T>":
                case "System.Collections.Generic.IEnumerable<T>":
                case "System.Collections.Generic.ICollection<T>":
                case "System.Collections.Generic.IReadOnlyCollection<T>":
                    return named.TypeArguments[0];
            }
        }

        return null;
    }

    private static bool Classify(ArgInfo arg, ITypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Enum)
        {
            arg.Kind = ArgKind.Choice;
            var enumType = (INamedTypeSymbol)type;
            foreach (var field in enumType.GetMembers().OfType<IFieldSymbol>().Where(f => f.IsConst))
            {
                arg.EnumWire.Add(AttributeText(field, null, "System.Text.Json.Serialization.JsonStringEnumMemberNameAttribute") ?? SnakeCase(field.Name));
                arg.EnumValues.Add(enumType.ToDisplayString(Fq) + "." + field.Name);
            }

            return arg.EnumWire.Count > 0;
        }

        switch (type.SpecialType)
        {
            case SpecialType.System_String:
                arg.Kind = ArgKind.Text;
                return true;
            case SpecialType.System_Boolean:
                arg.Kind = ArgKind.Flag;
                return !arg.IsList;
            case SpecialType.System_SByte: SetWhole(arg, sbyte.MinValue, sbyte.MaxValue); return true;
            case SpecialType.System_Byte: SetWhole(arg, byte.MinValue, byte.MaxValue); return true;
            case SpecialType.System_Int16: SetWhole(arg, short.MinValue, short.MaxValue); return true;
            case SpecialType.System_UInt16: SetWhole(arg, ushort.MinValue, ushort.MaxValue); return true;
            case SpecialType.System_Int32: SetWhole(arg, int.MinValue, int.MaxValue); return true;
            case SpecialType.System_UInt32: SetWhole(arg, uint.MinValue, uint.MaxValue); return true;
            case SpecialType.System_Int64: SetWhole(arg, long.MinValue, long.MaxValue); return true;
            case SpecialType.System_Single:
            case SpecialType.System_Double:
            case SpecialType.System_Decimal:
                arg.Kind = ArgKind.Real;
                return true;
            default:
                return false;
        }
    }

    private static void SetWhole(ArgInfo arg, long min, long max)
    {
        arg.Kind = ArgKind.Whole;
        arg.Min = min;
        arg.Max = max;
        arg.TypeMin = min;
        arg.TypeMax = max;
    }

    private static void ApplyRange(ArgInfo arg, IPropertySymbol? property, IParameterSymbol? parameter)
    {
        var range = Attributes(property, parameter)
            .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "System.ComponentModel.DataAnnotations.RangeAttribute");
        if (range is null || range.ConstructorArguments.Length < 2)
            return;

        var low = range.ConstructorArguments[0].Value;
        var high = range.ConstructorArguments[1].Value;
        if (low is null || high is null || low is ITypeSymbol)
            return;

        arg.HasRange = true;
        if (arg.Kind == ArgKind.Whole)
        {
            arg.Min = Math.Max(arg.Min, Convert.ToInt64(Math.Ceiling(Convert.ToDouble(low, System.Globalization.CultureInfo.InvariantCulture))));
            arg.Max = Math.Min(arg.Max, Convert.ToInt64(Math.Floor(Convert.ToDouble(high, System.Globalization.CultureInfo.InvariantCulture))));
        }
        else if (arg.Kind == ArgKind.Real)
        {
            arg.RealMin = Convert.ToDouble(low, System.Globalization.CultureInfo.InvariantCulture);
            arg.RealMax = Convert.ToDouble(high, System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static IEnumerable<AttributeData> Attributes(ISymbol? first, ISymbol? second) =>
        (first?.GetAttributes() ?? System.Collections.Immutable.ImmutableArray<AttributeData>.Empty)
            .Concat(second?.GetAttributes() ?? System.Collections.Immutable.ImmutableArray<AttributeData>.Empty);

    private static bool HasAttribute(ISymbol? first, ISymbol? second, string name) =>
        Attributes(first, second).Any(a => a.AttributeClass?.ToDisplayString() == name);

    private static string? AttributeText(ISymbol? first, ISymbol? second, string name) =>
        Attributes(first, second)
            .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == name)
            ?.ConstructorArguments.FirstOrDefault().Value as string;

    public static string SnakeCase(string name)
    {
        var text = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                var afterLower = i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1]));
                var acronymEnd = i > 0 && char.IsUpper(name[i - 1]) && i + 1 < name.Length && char.IsLower(name[i + 1]);
                if (afterLower || acronymEnd)
                    text.Append('_');
                text.Append(char.ToLowerInvariant(c));
            }
            else
            {
                text.Append(c);
            }
        }

        return text.ToString();
    }
}
