using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace TheKrystalShip.Agent.Mcp.Generator;

/// <summary>
/// From each <c>[AgentTool]</c> type and its <c>[Description]</c>, writes the tool's constructor and declaration
/// and the registration <c>AddGeneratedTools()</c>; fails the build on a tool without a description, a duplicate
/// name, a type that cannot take the generated members, a skill named as the harness's own, and a skill whose
/// <c>allowed-tools</c> names no declared tool.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ToolGenerator : IIncrementalGenerator
{
    private const string AttributeName = "TheKrystalShip.Agent.Mcp.AgentToolAttribute";

    private static readonly Regex ToolName = new Regex("^[a-z][a-z0-9_]{0,63}$", RegexOptions.CultureInvariant);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var tools = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                AttributeName,
                static (node, _) => node is Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax,
                static (ctx, _) => ToolReader.Read(ctx))
            .Collect();

        var skills = context.AdditionalTextsProvider
            .Where(static text => string.Equals(System.IO.Path.GetFileName(text.Path), "SKILL.md", StringComparison.OrdinalIgnoreCase))
            .Select(static (text, token) => SkillReader.Read(text, token))
            .Collect();

        context.RegisterSourceOutput(
            tools.Combine(skills).Combine(context.CompilationProvider),
            static (output, input) => Emit(output, input.Left.Left, input.Left.Right, input.Right.AssemblyName ?? "Agent"));
    }

    private static void Emit(
        SourceProductionContext output, ImmutableArray<ToolInfo> found, ImmutableArray<SkillInfo> skills, string assembly)
    {
        var tools = found.OrderBy(t => t.Order).ThenBy(t => t.FilePath, StringComparer.Ordinal).ThenBy(t => t.Position).ToList();

        // A tool read earlier may be handed to this step again, so the problems found here are kept apart
        // from the ones its declaration already carries.
        var problems = tools.ToDictionary(t => t, t => new List<Diagnostic>(t.Problems));
        foreach (var tool in tools)
        {
            if (!ToolName.IsMatch(tool.Name))
                problems[tool].Add(Diagnostic.Create(Descriptors.BadName, tool.NameLocation, tool.Name));
            if (TheKrystalShip.Agent.Contracts.ReservedToolNames.Contains(tool.Name))
                problems[tool].Add(Diagnostic.Create(Descriptors.ReservedName, tool.NameLocation, tool.TypeName, tool.Name));
            if (string.IsNullOrWhiteSpace(tool.Description))
                problems[tool].Add(Diagnostic.Create(Descriptors.MissingDescription, tool.Location, tool.Name.Length > 0 ? tool.Name : tool.TypeName));
        }

        foreach (var group in tools.Where(t => t.Name.Length > 0).GroupBy(t => t.Name, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            var holders = group.ToList();
            foreach (var tool in holders)
            {
                var other = holders.First(h => !ReferenceEquals(h, tool));
                problems[tool].Add(Diagnostic.Create(Descriptors.DuplicateName, tool.NameLocation, group.Key, tool.TypeName, other.TypeName));
            }
        }

        foreach (var tool in tools)
            foreach (var problem in problems[tool])
                output.ReportDiagnostic(problem);

        foreach (var skill in skills.Where(s => TheKrystalShip.Agent.Contracts.ReservedSkillNames.Contains(s.Name)))
            output.ReportDiagnostic(Diagnostic.Create(Descriptors.ReservedSkillName, skill.Location, skill.Name));

        var declared = new HashSet<string>(tools.Select(t => t.Name), StringComparer.Ordinal);
        if (declared.Count > 0)
        {
            foreach (var skill in skills)
                foreach (var allowed in skill.AllowedTools.Where(a => !declared.Contains(a.Key) && a.Key != TheKrystalShip.Agent.Contracts.ReservedToolNames.WriteKnowledge))
                    output.ReportDiagnostic(Diagnostic.Create(Descriptors.UnknownSkillTool, allowed.Value, skill.Name, allowed.Key));
        }

        var clean = tools.Where(t => problems[t].Count == 0).ToList();
        foreach (var tool in clean)
        {
            var hint = tool.TypeDisplay.Replace("global::", "").Replace('<', '_').Replace('>', '_') + ".AgentTool.g.cs";
            output.AddSource(hint, SourceText.From(Emitter.Tool(tool), Encoding.UTF8));
        }

        if (clean.Count > 0)
            output.AddSource("AgentTools.Registry.g.cs", SourceText.From(Emitter.Registry(assembly, clean), Encoding.UTF8));
    }
}

/// <summary>Reads the <c>allowed-tools</c> of a <c>SKILL.md</c> frontmatter.</summary>
internal static class SkillReader
{
    public static SkillInfo Read(AdditionalText file, CancellationToken token)
    {
        var info = new SkillInfo { Path = file.Path };
        var directory = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(file.Path) ?? "");
        info.Name = directory.Length > 0 ? directory : file.Path;

        var text = file.GetText(token);
        if (text is null)
            return info;

        info.Location = Location.Create(file.Path, new TextSpan(0, 0), text.Lines.GetLinePositionSpan(new TextSpan(0, 0)));

        var lines = text.Lines;
        var at = 0;
        while (at < lines.Count && text.ToString(lines[at].Span).Trim().Length == 0)
            at++;
        if (at >= lines.Count || text.ToString(lines[at].Span).TrimEnd() != "---")
            return info;

        for (var i = at + 1; i < lines.Count; i++)
        {
            var line = text.ToString(lines[i].Span);
            if (line.TrimEnd() == "---")
                break;
            if (!line.StartsWith("allowed-tools:", StringComparison.Ordinal))
                continue;

            var value = line.Substring("allowed-tools:".Length);
            var valueStart = lines[i].Start + "allowed-tools:".Length;
            if (value.Trim().Length > 0)
            {
                AddNames(info, file, text, value, valueStart);
                break;
            }

            // A block list: the "- name" lines that follow.
            for (var j = i + 1; j < lines.Count; j++)
            {
                var item = text.ToString(lines[j].Span);
                if (item.TrimEnd() == "---" || !(item.Length > 0 && (char.IsWhiteSpace(item[0]) || item[0] == '-')))
                    break;
                var trimmed = item.TrimStart();
                if (!trimmed.StartsWith("- ", StringComparison.Ordinal))
                    continue;
                var offset = item.Length - trimmed.Length + 2;
                AddNames(info, file, text, item.Substring(offset), lines[j].Start + offset);
            }

            break;
        }

        return info;
    }

    private static void AddNames(SkillInfo info, AdditionalText file, SourceText text, string value, int start)
    {
        var index = 0;
        while (index < value.Length)
        {
            while (index < value.Length && (char.IsWhiteSpace(value[index]) || value[index] == ',' || value[index] == '[' || value[index] == ']'))
                index++;
            var begin = index;
            while (index < value.Length && !(char.IsWhiteSpace(value[index]) || value[index] == ',' || value[index] == '[' || value[index] == ']'))
                index++;
            if (index == begin)
                continue;

            var name = value.Substring(begin, index - begin).Trim('"', '\'');
            if (name.Length == 0)
                continue;
            var span = new TextSpan(start + begin, index - begin);
            info.AllowedTools.Add(new KeyValuePair<string, Location>(name, Location.Create(file.Path, span, text.Lines.GetLinePositionSpan(span))));
        }
    }
}
