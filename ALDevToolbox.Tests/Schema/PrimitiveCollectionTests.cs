using ALDevToolbox.Data;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;

namespace ALDevToolbox.Tests.Schema;

/// <summary>
/// #1748: from EF Core 11, <c>Property()</c> on an array or list maps it as an opaque
/// scalar, so a query such as <c>.Where(o =&gt; o.EntraAllowedTenantIds.Contains(tid))</c>
/// no longer translates. Every collection column has to be configured with
/// <c>PrimitiveCollection()</c> instead. This catches the next one added with
/// <c>Property()</c> before a query against it fails at run time.
/// </summary>
public sealed class PrimitiveCollectionTests
{
    [Fact]
    public void Every_collection_column_is_mapped_as_a_primitive_collection()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=model-only")
            .Options;
        using var ctx = new AppDbContext(options);

        var scalars = ctx.Model.GetEntityTypes()
            .SelectMany(e => e.GetProperties())
            .Where(p => IsCollection(p.ClrType) && !p.IsPrimitiveCollection)
            .Select(p => $"{p.DeclaringType.DisplayName()}.{p.Name}")
            .OrderBy(s => s)
            .ToList();

        scalars.Should().BeEmpty("a collection column mapped with Property() cannot be queried element by element on EF Core 11");
    }

    // byte[] is a bytea blob, not a collection of numbers.
    private static bool IsCollection(Type type) =>
        type != typeof(byte[])
        && type != typeof(string)
        && (type.IsArray
            || (type.IsGenericType && type.GetGenericTypeDefinition() is var d
                && (d == typeof(List<>) || d == typeof(IList<>) || d == typeof(ICollection<>)
                    || d == typeof(IReadOnlyList<>) || d == typeof(IReadOnlyCollection<>) || d == typeof(IEnumerable<>)
                    || d == typeof(HashSet<>) || d == typeof(ISet<>) || d == typeof(System.Collections.ObjectModel.Collection<>))));
}
