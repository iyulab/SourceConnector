using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace SourceConnector;

/// <summary>
/// What names a row in its set: the value of the key column as text or, where several columns together are the key, the value of each, in the order
/// of the key. Two keys are equal when their parts are, to the letter.
/// </summary>
[SuppressMessage("Naming", "CA1710:Identifiers should have correct suffix", Justification = "It is a key that has parts, not a collection of keys.")]
public sealed class SourceKey : IReadOnlyList<string>, IEquatable<SourceKey>
{
    private readonly string[] parts;

    /// <summary>A key of the given parts, in order.</summary>
    /// <exception cref="ArgumentException">There is no part, or one is missing.</exception>
    public SourceKey(params IEnumerable<string> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        this.parts = [.. parts];
        if (this.parts.Length == 0 || this.parts.Contains(null))
        {
            throw new ArgumentException("A key has at least one part, and each is given.", nameof(parts));
        }
    }

    /// <inheritdoc />
    public int Count => parts.Length;

    /// <inheritdoc />
    public string this[int index] => parts[index];

    /// <summary>Whether both have the same parts in the same order.</summary>
    public static bool operator ==(SourceKey? left, SourceKey? right) => left is null ? right is null : left.Equals(right);

    /// <summary>Whether they differ in a part or in the order.</summary>
    public static bool operator !=(SourceKey? left, SourceKey? right) => !(left == right);

    /// <inheritdoc />
    public bool Equals(SourceKey? other) => other is not null && parts.AsSpan().SequenceEqual(other.parts);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as SourceKey);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = default(HashCode);
        foreach (var part in parts)
        {
            hash.Add(part, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }

    /// <inheritdoc />
    public IEnumerator<string> GetEnumerator() => ((IEnumerable<string>)parts).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>The parts for a person to read. Different keys may read the same: compare the keys, not this.</summary>
    public override string ToString() => string.Join(", ", parts);
}
