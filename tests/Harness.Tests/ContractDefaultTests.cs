using System.Reflection;
using System.Runtime.CompilerServices;

using FluentAssertions;

using TheKrystalShip.Agent.Contracts;

namespace TheKrystalShip.Harness.Tests;

/// <summary>
/// A member that the JSON leaves out reads as the contract says. The generated reader gives an <c>init</c> member the default of its
/// type and never the one it declares, so a member with a default of its own is written with <c>set</c>.
/// </summary>
public class ContractDefaultTests
{
    [Fact]
    public void No_init_member_of_a_contract_declares_a_default_that_a_reader_would_lose()
    {
        var lost = typeof(AcpOpening).Assembly.GetExportedTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false, ContainsGenericParameters: false } && t.GetConstructor(Type.EmptyTypes) is not null)
            .SelectMany(t =>
            {
                var plain = Activator.CreateInstance(t);
                return t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(p => IsInit(p) && p.GetIndexParameters().Length == 0 && p.GetCustomAttribute<RequiredMemberAttribute>() is null)
                    .Where(p => !Equals(p.GetValue(plain), p.PropertyType.IsValueType ? Activator.CreateInstance(p.PropertyType) : null))
                    .Select(p => $"{t.Name}.{p.Name}");
            });

        lost.Should().BeEmpty();
    }

    private static bool IsInit(PropertyInfo property) =>
        property.SetMethod?.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit)) == true;
}
