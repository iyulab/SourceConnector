using System.Globalization;
using System.Numerics;
using System.Xml;
using System.Xml.Linq;

namespace SourceConnector.OData;

/// <summary>What a service says it has, read out of its <c>$metadata</c> document (CSDL XML).</summary>
internal sealed class ODataModel
{
    // Names are qualified by a schema's namespace or by its alias; either may be used wherever a type is named.
    private readonly Dictionary<string, (string Name, XElement Declared)> types = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> sets = new(StringComparer.Ordinal);

    private ODataModel()
    {
    }

    /// <summary>The names of the entity sets, in alphabetical order.</summary>
    public IReadOnlyList<string> Sets => [.. sets.Keys.Order(StringComparer.OrdinalIgnoreCase)];

    /// <exception cref="SourceFailureException">The document is not XML.</exception>
    public static ODataModel Read(Stream metadata)
    {
        XDocument document;
        try
        {
            using var reader = XmlReader.Create(metadata, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            document = XDocument.Load(reader);
        }
        catch (XmlException e)
        {
            throw new SourceFailureException(SourceFailureKind.Unexpected, "The source's $metadata is not XML.", e);
        }

        var model = new ODataModel();
        var schemas = document.Descendants().Where(e => e.Name.LocalName == "Schema").ToList();
        foreach (var schema in schemas)
        {
            foreach (var type in schema.Elements().Where(e => e.Name.LocalName is "EntityType" or "EnumType" or "TypeDefinition"))
            {
                foreach (var prefix in new[] { Attribute(schema, "Namespace"), Attribute(schema, "Alias") }.OfType<string>())
                {
                    model.types[$"{prefix}.{Attribute(type, "Name")}"] = ($"{Attribute(schema, "Namespace")}.{Attribute(type, "Name")}", type);
                }
            }
        }

        foreach (var set in schemas.Descendants().Where(e => e.Name.LocalName == "EntitySet"))
        {
            if (Attribute(set, "Name") is { } name)
            {
                model.sets.TryAdd(name, Attribute(set, "EntityType"));
            }
        }

        return model;
    }

    /// <summary>The key and the columns of one entity set, or null when the service has no such set.</summary>
    /// <exception cref="SourceFailureException">The document names a type of the set and does not describe it.</exception>
    public ODataSet? Set(string name)
    {
        if (!sets.TryGetValue(name, out var entityType))
        {
            return null;
        }

        IReadOnlyList<string> key = [];
        var columns = new Dictionary<string, ODataColumn>(StringComparer.Ordinal);

        // a type holds the columns of the types it derives from too, and the key is declared on one of them
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = entityType; current is not null && seen.Add(current);)
        {
            if (!types.TryGetValue(current, out var type) || type.Declared.Name.LocalName != "EntityType")
            {
                throw new SourceFailureException(SourceFailureKind.Unexpected, $"The source's $metadata does not describe '{current}'.");
            }

            foreach (var property in type.Declared.Elements().Where(e => e.Name.LocalName == "Property"))
            {
                // a stream is read at an address of its own and never comes in a row
                if (Attribute(property, "Name") is { } column && Attribute(property, "Type") != "Edm.Stream")
                {
                    columns.TryAdd(column, Column(column, Attribute(property, "Type") ?? ""));
                }
            }

            if (type.Declared.Elements().FirstOrDefault(e => e.Name.LocalName == "Key") is { } declared)
            {
                key = [.. declared.Elements().Select(e => Attribute(e, "Name")).OfType<string>()];
            }

            current = Attribute(type.Declared, "BaseType");
        }

        return new ODataSet(name, key, columns);
    }

    private ODataColumn Column(string name, string type) =>
        !types.TryGetValue(type, out var found) ? new ODataColumn(name, type)
        : found.Declared.Name.LocalName switch
        {
            // another name for a type of the standard's: values are written as that type's
            "TypeDefinition" => new ODataColumn(name, Attribute(found.Declared, "UnderlyingType") ?? ""),
            "EnumType" => new ODataColumn(name, found.Name, [.. found.Declared.Elements().Where(e => e.Name.LocalName == "Member").Select(e => Attribute(e, "Name")).OfType<string>()]),
            _ => new ODataColumn(name, type),
        };

    private static string? Attribute(XElement element, string name) => element.Attribute(name)?.Value;
}

/// <summary>One entity set as the service describes it.</summary>
internal sealed record ODataSet(string Name, IReadOnlyList<string> Key, IReadOnlyDictionary<string, ODataColumn> Columns);

/// <summary>
/// One column: its type (<c>Edm.String</c>, …; a type definition is given as the type it stands for) and, when that is an enumeration, the names
/// of its members.
/// </summary>
internal sealed record ODataColumn(string Name, string Type, IReadOnlyList<string>? Members = null)
{
    /// <summary>What the column holds, told apart as a reader has to.</summary>
    public SourceType Kind => Members is not null ? SourceType.Choice : Type switch
    {
        "Edm.String" => SourceType.Text,
        "Edm.Guid" => SourceType.Uuid,
        "Edm.Byte" or "Edm.SByte" or "Edm.Int16" or "Edm.Int32" or "Edm.Int64" => SourceType.WholeNumber,
        "Edm.Decimal" or "Edm.Double" or "Edm.Single" => SourceType.Number,
        "Edm.Boolean" => SourceType.Boolean,
        "Edm.Date" => SourceType.Date,
        "Edm.TimeOfDay" => SourceType.TimeOfDay,
        "Edm.DateTimeOffset" => SourceType.Timestamp,
        _ => SourceType.Other,
    };

    /// <summary>
    /// <paramref name="value"/> as a filter compares it with this column, or null when it is no value of the column's type, as none is where the
    /// column is of the kind <see cref="SourceType.Other"/> (a structure, a collection, binary). Only what was read as such a value is written, so a value cannot add anything to the filter.
    /// </summary>
    public string? Literal(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (Members is not null)
        {
            return Members.Contains(value, StringComparer.Ordinal) ? $"{Type}'{value}'" : null;
        }

        var invariant = CultureInfo.InvariantCulture;
        return Type switch
        {
            "Edm.String" => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'",
            "Edm.Guid" => Guid.TryParseExact(value, "D", out var id) ? id.ToString("D", invariant) : null,
            "Edm.Byte" => Whole(value, byte.MinValue, byte.MaxValue),
            "Edm.SByte" => Whole(value, sbyte.MinValue, sbyte.MaxValue),
            "Edm.Int16" => Whole(value, short.MinValue, short.MaxValue),
            "Edm.Int32" => Whole(value, int.MinValue, int.MaxValue),
            "Edm.Int64" => Whole(value, long.MinValue, long.MaxValue),
            "Edm.Decimal" => decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, invariant, out var number) ? number.ToString(invariant) : null,
            "Edm.Double" or "Edm.Single" => double.TryParse(value, NumberStyles.Float, invariant, out var real) && double.IsFinite(real) ? real.ToString("R", invariant) : null,
            "Edm.Boolean" => value is "true" or "false" ? value : null,
            "Edm.Date" => DateOnly.TryParseExact(value, "yyyy-MM-dd", invariant, DateTimeStyles.None, out _) ? value : null,
            "Edm.DateTimeOffset" => IsInstant(value) ? value : null,
            "Edm.TimeOfDay" => value.Length > 0 && value.All(c => char.IsAsciiDigit(c) || c is ':' or '.') && TimeOnly.TryParse(value, invariant, out _) ? value : null,
            _ => null,
        };
    }

    private static string? Whole(string value, long least, long most) =>
        BigInteger.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) && number >= least && number <= most
            ? number.ToString(CultureInfo.InvariantCulture)
            : null;

    // kept as written, since a service spells a time with the fraction and the offset it stores: only its characters are checked
    private static bool IsInstant(string value) =>
        value.Length >= 17 && value.Contains('T', StringComparison.Ordinal) && value.All(c => char.IsAsciiDigit(c) || c is '-' or ':' or '.' or '+' or 'T' or 'Z')
        && (value.EndsWith('Z') || value[10..].Any(c => c is '+' or '-'))
        && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}
