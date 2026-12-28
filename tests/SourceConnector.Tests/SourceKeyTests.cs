using Xunit;

namespace SourceConnector.Tests;

public sealed class SourceKeyTests
{
    [Fact]
    public void Keys_are_the_same_when_every_part_is_to_the_letter()
    {
        Assert.Equal(new SourceKey("a", "1"), new SourceKey(new List<string> { "a", "1" }));
        Assert.True(new SourceKey("a") == new SourceKey("a"));
        Assert.Single(new HashSet<SourceKey> { new("a", "1"), new("a", "1") });

        Assert.NotEqual(new SourceKey("a"), new SourceKey("A"));
        Assert.NotEqual(new SourceKey("a", "b"), new SourceKey("b", "a"));
        Assert.NotEqual(new SourceKey("a, b"), new SourceKey("a", "b"));
    }

    [Fact]
    public void A_key_has_a_part_and_none_is_missing()
    {
        Assert.Throws<ArgumentException>(() => new SourceKey());
        Assert.Throws<ArgumentException>(() => new SourceKey("a", null!));
    }

    [Fact]
    public void A_time_is_compared_in_UTC_to_its_last_digit() =>
        Assert.Equal(
            new SourceCondition("c", SourceComparison.AtLeast, "2025-12-31T15:00:00.0000001Z"),
            SourceCondition.AtLeast("c", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.FromHours(9)).AddTicks(1)));

    [Fact]
    public void Filters_are_put_together_out_of_one_or_more()
    {
        Assert.Throws<ArgumentException>(() => SourceFilter.Any());
        Assert.Throws<ArgumentException>(() => SourceFilter.All(SourceCondition.Empty("c"), null!));
    }
}
